using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Shell;

/// <summary>上游 ShellScan 支持的方言。</summary>
public enum ShellDialect
{
    Posix,
    Bash,
    Zsh,
    PowerShell,
}

/// <summary>扫描器无法静态分析时的原因（对齐上游 OpaqueReason，语义为"解析受限"而非权限判定）。</summary>
public enum ShellOpaqueReason
{
    CommandSubstitution,
    CompoundCommand,
    DynamicCommandName,
    DynamicExecution,
    Heredoc,
    InvalidRedirect,
    InvalidStructure,
    UnsupportedEscape,
    UnterminatedEscape,
    UnterminatedQuote,
}

public sealed record ShellScanCommand(
    string Resource,
    IReadOnlyList<string> Words,
    IReadOnlyList<string> RawWords,
    bool Declaration = false,
    int RedirectWordCount = -1,
    int RedirectPrefixEnd = -1);

public abstract record ShellScanResult
{
    public sealed record Scanned(IReadOnlyList<ShellScanCommand> Commands) : ShellScanResult;
    public sealed record Opaque(ShellOpaqueReason Reason) : ShellScanResult;
}

/// <summary>
/// 可移植 shell 静态扫描器（对齐 origin/dev packages/core/src/shell/scan.ts 的核心安全语义）：
/// 拆分命令列表与管道、识别引号/转义/赋值/重定向/命令替换，并对无法静态确认的结构 fail-closed 返回 Opaque。
/// 用于权限资源提取，避免 `printf safe; "scan_probe"` 之类的命令头绕过。
/// </summary>
public static class ShellScan
{
    private const int MaxInputLength = 64 * 1024;
    private const int MaxSubstitutionDepth = 32;

    private static readonly string[] RedirectOps =
        ["&>>", "&>", "<<<", "<<-", "<<", "<>", "<&", ">&", ">|", ">>", ">", "<"];

    private static readonly Regex AssignmentRe = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(?:\[[^\]]*\])?\+?=", RegexOptions.Compiled);

    private static readonly Regex DigitsRe = new(@"^\d+$", RegexOptions.Compiled);

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "then", "elif", "else", "fi", "for", "while", "until", "do", "done",
        "case", "esac", "select", "function", "{", "}", "!",
    };

    private static readonly HashSet<string> Declarations = new(StringComparer.Ordinal)
    {
        "declare", "typeset", "export", "readonly", "local", "unset", "unsetenv",
    };

    private sealed class Structure(string kind, string phase)
    {
        public string Kind { get; } = kind;
        public string Phase { get; set; } = phase;
        public bool HeaderHadCommand { get; set; }
        public bool BranchHasCommand { get; set; }
        public bool SeenElse { get; set; }
    }

    public static ShellScanResult Scan(string input, ShellDialect dialect = ShellDialect.Posix)
    {
        if (input.Length > MaxInputLength)
            return new ShellScanResult.Opaque(ShellOpaqueReason.InvalidStructure);
        // 非 shell 空白不做归一化，防止不同 shell 解析分歧
        foreach (var c in input)
            if (c is '\r' or '\v' or '\f' or '\u00a0' or '\ufeff')
                return new ShellScanResult.Opaque(ShellOpaqueReason.InvalidStructure);
        return ScanInternal(input, 0, dialect);
    }

    private static ShellScanResult ScanInternal(string input, int depth, ShellDialect dialect)
    {
        if (depth > MaxSubstitutionDepth)
            return new ShellScanResult.Opaque(ShellOpaqueReason.CommandSubstitution);

        var bash = dialect != ShellDialect.PowerShell;
        var commands = new List<ShellScanCommand>();
        var nestedCommands = new List<ShellScanCommand>();
        var words = new List<string>();
        var rawWords = new List<string>();
        var wordEnds = new List<int>();
        var structures = new List<Structure>();

        var word = new StringBuilder();
        var wordStarted = false;
        var wordStart = 0;
        var wordQuoted = false;
        var commandWordIndex = -1;
        var commandStart = -1;
        var wordEnd = 0;
        var hasRedirect = false;
        var hasFileRedirect = false;
        var redirectTarget = false;
        var dupRedirect = false;
        var redirectWordCount = -1;
        var redirectPrefixEnd = -1;
        var cannotStartOperator = false;
        var dangling = false;
        ShellOpaqueReason? invalid = null;
        var pos = 0;

        void FinishWord()
        {
            if (!wordStarted) return;
            wordStarted = false;
            wordEnd = pos;
            var rawText = input[wordStart..pos];
            if (redirectTarget)
            {
                redirectTarget = false;
                if (!dupRedirect && !DigitsRe.IsMatch(rawText))
                    hasFileRedirect = true;
                redirectPrefixEnd = wordEnd;
                word.Clear();
                return;
            }

            var text = word.ToString();
            word.Clear();

            if (bash && commandWordIndex < 0 && !hasRedirect && !wordQuoted &&
                !words.Any(AssignmentRe.IsMatch) && Keywords.Contains(text))
            {
                if (!HandleKeyword(text, structures, ref invalid))
                    return;
                commandStart = -1;
                return;
            }

            if (bash && commandWordIndex < 0 && !wordQuoted)
            {
                if (text.StartsWith('$') && (text.Contains("$(") || text.Contains('`')))
                    invalid ??= ShellOpaqueReason.DynamicCommandName;
                else if (text.StartsWith('$') && !text.StartsWith("${"))
                    invalid ??= ShellOpaqueReason.DynamicCommandName;
            }

            if (commandWordIndex < 0 && !(bash && AssignmentRe.IsMatch(rawText)))
                commandWordIndex = words.Count;

            words.Add(text);
            rawWords.Add(rawText);
            wordEnds.Add(wordEnd);
        }

        void FinishCommand(bool newline = false)
        {
            FinishWord();
            if (redirectTarget)
            {
                invalid ??= ShellOpaqueReason.InvalidRedirect;
                redirectTarget = false;
            }

            var name = commandWordIndex;
            var header = bash && structures.Count > 0 && structures[^1].Phase == "header";

            if (name >= 0 && commandStart >= 0)
            {
                var resource = input[commandStart..wordEnd].Trim(' ', '\t', '\n');
                var declaration = bash && name == 0 && !hasRedirect &&
                    Declarations.Contains(rawWords[0]) &&
                    resource.StartsWith(rawWords[0], StringComparison.Ordinal);
                var rwCount = redirectWordCount >= 0 && redirectWordCount < words.Count
                    ? redirectWordCount - name
                    : -1;
                commands.Add(new ShellScanCommand(
                    resource,
                    words.GetRange(name, words.Count - name),
                    rawWords.GetRange(name, rawWords.Count - name),
                    declaration,
                    rwCount,
                    redirectPrefixEnd));
                if (structures.Count > 0)
                {
                    if (header) structures[^1].HeaderHadCommand = true;
                    else structures[^1].BranchHasCommand = true;
                }
            }
            else if (name < 0 && commandStart >= 0 && hasFileRedirect && redirectPrefixEnd > commandStart)
            {
                var rawSpan = input[commandStart..wordEnd].TrimStart(' ', '\t', '\n');
                var prefixEnd = Math.Max(1, Math.Min(rawSpan.Length, redirectPrefixEnd - commandStart));
                var head = rawSpan[..prefixEnd];
                var resource = rawSpan.TrimEnd(' ', '\t', '\n');
                if (resource.Length > 0)
                    commands.Add(new ShellScanCommand(resource, [head], [head], false, -1, prefixEnd));
            }

            commands.AddRange(nestedCommands);
            nestedCommands.Clear();

            words.Clear();
            rawWords.Clear();
            wordEnds.Clear();
            commandWordIndex = -1;
            commandStart = -1;
            hasRedirect = false;
            hasFileRedirect = false;
            redirectTarget = false;
            dupRedirect = false;
            redirectWordCount = -1;
            redirectPrefixEnd = -1;
            cannotStartOperator = false;
        }

        // 返回 false 表示结构错误，已写入 invalid
        bool ReadSubstitution(int at, int nextDepth)
        {
            if (nextDepth > MaxSubstitutionDepth)
            {
                invalid ??= ShellOpaqueReason.CommandSubstitution;
                return false;
            }
            var kind = input[at] == '`' ? '`' : input[at + 1];
            int innerStart;
            int innerEnd;
            if (kind == '`')
            {
                innerStart = at + 1;
                innerEnd = input.IndexOf('`', innerStart);
                if (innerEnd < 0)
                {
                    invalid ??= ShellOpaqueReason.UnterminatedQuote;
                    return false;
                }
                pos = innerEnd + 1;
            }
            else if (kind == '{')
            {
                innerStart = at + 2;
                var brace = 1;
                var i = innerStart;
                while (i < input.Length && brace > 0)
                {
                    var ch = input[i];
                    if (ch == '\\' && i + 1 < input.Length) { i += 2; continue; }
                    if (ch == '\'')
                    {
                        i++;
                        while (i < input.Length && input[i] != '\'') i++;
                        if (i >= input.Length) break;
                        i++;
                        continue;
                    }
                    if (ch == '"')
                    {
                        i++;
                        while (i < input.Length && input[i] != '"')
                        {
                            if (input[i] == '\\' && i + 1 < input.Length) i++;
                            i++;
                        }
                        if (i >= input.Length) break;
                        i++;
                        continue;
                    }
                    if (ch == '{') brace++;
                    else if (ch == '}') brace--;
                    if (brace > 0) i++;
                }
                if (brace > 0)
                {
                    invalid ??= ShellOpaqueReason.UnterminatedQuote;
                    return false;
                }
                innerEnd = i;
                pos = innerEnd + 1;
                // 参数展开运算符内部仍可能藏有 $(...) / `...`
                ScanParameterSubstitutions(input[innerStart..innerEnd], nextDepth, dialect, nestedCommands);
                return true;
            }
            else if (kind == '(')
            {
                innerStart = at + 2;
                var paren = 1;
                var i = innerStart;
                while (i < input.Length && paren > 0)
                {
                    var ch = input[i];
                    if (ch == '\\') { i += 2; continue; }
                    if (ch == '\'')
                    {
                        i++;
                        while (i < input.Length && input[i] != '\'') i++;
                        if (i >= input.Length) break;
                        i++;
                        continue;
                    }
                    if (ch == '"')
                    {
                        i++;
                        while (i < input.Length && input[i] != '"')
                        {
                            if (input[i] == '\\' && i + 1 < input.Length) i++;
                            i++;
                        }
                        if (i >= input.Length) break;
                        i++;
                        continue;
                    }
                    if (ch == '(') paren++;
                    else if (ch == ')') paren--;
                    if (paren > 0) i++;
                }
                if (paren > 0)
                {
                    invalid ??= ShellOpaqueReason.UnterminatedQuote;
                    return false;
                }
                innerEnd = i;
                pos = innerEnd + 1;
            }
            else
            {
                invalid ??= ShellOpaqueReason.InvalidStructure;
                return false;
            }

            var scanned = ScanInternal(input[innerStart..innerEnd], nextDepth, dialect);
            if (scanned is ShellScanResult.Opaque opaque)
            {
                invalid ??= opaque.Reason;
                return false;
            }
            nestedCommands.AddRange(((ShellScanResult.Scanned)scanned).Commands);
            return true;
        }

        while (pos < input.Length)
        {
            var c = input[pos];

            if (c is ' ' or '\t' or '\n')
            {
                FinishWord();
                if (c == '\n' && !dangling && !cannotStartOperator)
                    FinishCommand(newline: true);
                pos++;
                continue;
            }

            if (c == '#' && !wordStarted)
            {
                while (pos < input.Length && input[pos] != '\n') pos++;
                continue;
            }

            if (c is ';' or '&' or '|')
            {
                FinishWord();
                var two = pos + 1 < input.Length ? input.Substring(pos, 2) : "";
                var three = pos + 2 < input.Length ? input.Substring(pos, 3) : "";
                var op = three is ";;&" ? three
                    : two is "&&" or "||" or "|&" or ";;" or ";&" or ";|" ? two
                    : c is ';' or '|' or '&' ? c.ToString() : "";
                if (op.Length == 0 || cannotStartOperator)
                {
                    invalid ??= ShellOpaqueReason.InvalidStructure;
                    break;
                }
                FinishCommand();
                cannotStartOperator = true;
                dangling = op is "&&" or "||" or "|" or "|&";
                pos += op.Length;
                continue;
            }

            if (c is '(' or ')')
            {
                FinishWord();
                invalid ??= ShellOpaqueReason.CompoundCommand;
                break;
            }

            if (c is '<' or '>')
            {
                // 未加引号的纯数字 fd 前缀（2>/dev/null）不成为命令头
                if (wordStarted && !wordQuoted && commandWordIndex < 0 && !hasRedirect &&
                    DigitsRe.IsMatch(word.ToString()))
                {
                    wordStarted = false;
                    word.Clear();
                }
                else
                {
                    FinishWord();
                }
                var rest = input[pos..];
                var len = 1;
                foreach (var candidate in RedirectOps)
                {
                    if (!rest.StartsWith(candidate, StringComparison.Ordinal)) continue;
                    len = candidate.Length;
                    break;
                }
                if (rest.StartsWith("<<", StringComparison.Ordinal) &&
                    !rest.StartsWith("<<<", StringComparison.Ordinal))
                {
                    invalid ??= ShellOpaqueReason.Heredoc;
                    break;
                }
                if (commandStart < 0) commandStart = pos;
                hasRedirect = true;
                if (redirectWordCount < 0) redirectWordCount = words.Count;
                redirectTarget = true;
                dupRedirect = rest.StartsWith("<&", StringComparison.Ordinal) ||
                              rest.StartsWith(">&", StringComparison.Ordinal);
                cannotStartOperator = false;
                dangling = false;
                pos += len;
                continue;
            }

            cannotStartOperator = false;
            dangling = false;
            if (commandStart < 0) commandStart = pos;
            if (!wordStarted)
            {
                wordStarted = true;
                wordStart = pos;
                wordQuoted = false;
            }

            if (c == '\'')
            {
                wordQuoted = true;
                pos++;
                var closed = false;
                while (pos < input.Length)
                {
                    if (input[pos] == '\'') { pos++; closed = true; break; }
                    word.Append(input[pos++]);
                }
                if (!closed) { invalid ??= ShellOpaqueReason.UnterminatedQuote; break; }
            }
            else if (c == '"' || (c == '$' && pos + 1 < input.Length && input[pos + 1] == '\''))
            {
                var ansiC = c == '$';
                wordQuoted = true;
                pos += ansiC ? 2 : 1;
                var closed = false;
                while (pos < input.Length)
                {
                    var ch = input[pos];
                    if (ch == '\'')
                    {
                        if (ansiC) { pos++; closed = true; break; }
                        word.Append(ch); pos++; continue;
                    }
                    if (ch == '"')
                    {
                        if (!ansiC) { pos++; closed = true; break; }
                        word.Append(ch); pos++; continue;
                    }
                    if (ch == '\\')
                    {
                        if (pos + 1 >= input.Length)
                        {
                            invalid ??= ShellOpaqueReason.UnterminatedEscape;
                            break;
                        }
                        var next = input[pos + 1];
                        if (next == '\n') { pos += 2; continue; }
                        if (next is 'x' or 'u' or 'U' || char.IsAsciiDigit(next))
                        {
                            invalid ??= ShellOpaqueReason.UnsupportedEscape;
                            break;
                        }
                        if (ansiC)
                            word.Append(next is 'n' ? '\n' : next is 't' ? '\t' : next is 'r' ? '\r' : next);
                        else if (next is '$' or '`' or '"' or '\\')
                            word.Append(next);
                        else
                        {
                            // Bash 双引号仅转义 $ ` " \ 与换行，其余反斜杠按字面保留
                            word.Append('\\');
                            word.Append(next);
                        }
                        pos += 2;
                        continue;
                    }
                    if (!ansiC && (ch == '$' || ch == '`') &&
                        (ch == '`' || (pos + 1 < input.Length && input[pos + 1] is '(' or '{' or '\'' or '"')))
                    {
                        var subStart = pos;
                        if (!ReadSubstitution(pos, depth + 1)) break;
                        word.Append(input[subStart..pos]);
                        continue;
                    }
                    word.Append(ch);
                    pos++;
                }
                if (invalid is not null) break;
                if (!closed) { invalid ??= ShellOpaqueReason.UnterminatedQuote; break; }
            }
            else if (c == '$' && pos + 1 < input.Length && input[pos + 1] is '(' or '{')
            {
                wordQuoted = true;
                var subStart = pos;
                if (!ReadSubstitution(pos, depth + 1)) break;
                word.Append(input[subStart..pos]);
            }
            else if (c == '`')
            {
                wordQuoted = true;
                var subStart = pos;
                if (!ReadSubstitution(pos, depth + 1)) break;
                word.Append(input[subStart..pos]);
            }
            else if (c == '\\')
            {
                wordQuoted = true;
                if (pos + 1 >= input.Length)
                {
                    invalid ??= ShellOpaqueReason.UnterminatedEscape;
                    break;
                }
                var next = input[pos + 1];
                if (next == '\n') { pos += 2; continue; }
                if (next is 'x' or 'u' or 'U' || char.IsAsciiDigit(next))
                {
                    invalid ??= ShellOpaqueReason.UnsupportedEscape;
                    break;
                }
                word.Append(next);
                pos += 2;
            }
            else
            {
                word.Append(c);
                pos++;
            }

        }

        FinishCommand();
        if (invalid is not null)
            return new ShellScanResult.Opaque(invalid.Value);
        if (dangling)
            return new ShellScanResult.Opaque(ShellOpaqueReason.InvalidStructure);
        if (structures.Count > 0)
            return new ShellScanResult.Opaque(ShellOpaqueReason.CompoundCommand);
        return new ShellScanResult.Scanned(commands);
    }

    /// <summary>扫描 ${...} 参数运算符内部嵌套的 $(...) / `...` 命令替换。</summary>
    private static void ScanParameterSubstitutions(
        string inner, int depth, ShellDialect dialect, List<ShellScanCommand> nested)
    {
        var i = 0;
        while (i < inner.Length)
        {
            var ch = inner[i];
            if (ch == '\'')
            {
                i++;
                while (i < inner.Length && inner[i] != '\'') i++;
                i++;
                continue;
            }
            if (ch == '"')
            {
                i++;
                while (i < inner.Length && inner[i] != '"')
                {
                    if (inner[i] == '\\' && i + 1 < inner.Length) i++;
                    i++;
                }
                i++;
                continue;
            }
            if (ch == '\\') { i += 2; continue; }
            if (ch == '$' && i + 1 < inner.Length && inner[i + 1] == '(')
            {
                var open = i + 2;
                var paren = 1;
                var j = open;
                while (j < inner.Length && paren > 0)
                {
                    if (inner[j] == '\\') { j += 2; continue; }
                    if (inner[j] == '(') paren++;
                    else if (inner[j] == ')') paren--;
                    if (paren > 0) j++;
                }
                if (paren == 0)
                {
                    var scanned = ScanInternal(inner[open..j], depth, dialect);
                    if (scanned is ShellScanResult.Scanned ok) nested.AddRange(ok.Commands);
                    i = j + 1;
                    continue;
                }
            }
            else if (ch == '`')
            {
                var end = inner.IndexOf('`', i + 1);
                if (end > i)
                {
                    var scanned = ScanInternal(inner[(i + 1)..end], depth, dialect);
                    if (scanned is ShellScanResult.Scanned ok) nested.AddRange(ok.Commands);
                    i = end + 1;
                    continue;
                }
            }
            i++;
        }
    }

    private static bool HandleKeyword(string keyword, List<Structure> structures, ref ShellOpaqueReason? invalid)
    {
        switch (keyword)
        {
            case "if":
            case "for":
            case "while":
            case "until":
            case "case":
            case "select":
                structures.Add(new Structure(keyword, "header"));
                return true;
            case "{":
                structures.Add(new Structure("{", "body"));
                return true;
            case "then":
                if (structures.Count == 0 || structures[^1].Kind != "if" ||
                    structures[^1].Phase != "header" || !structures[^1].HeaderHadCommand)
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures[^1].Phase = "body";
                structures[^1].BranchHasCommand = false;
                return true;
            case "elif":
                if (structures.Count == 0 || structures[^1].Kind != "if" ||
                    structures[^1].Phase != "body" || !structures[^1].BranchHasCommand)
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures[^1].Phase = "header";
                structures[^1].HeaderHadCommand = false;
                return true;
            case "else":
                if (structures.Count == 0 || structures[^1].Kind != "if" ||
                    structures[^1].Phase != "body" || !structures[^1].BranchHasCommand ||
                    structures[^1].SeenElse)
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures[^1].Phase = "else";
                structures[^1].SeenElse = true;
                structures[^1].BranchHasCommand = false;
                return true;
            case "do":
                if (structures.Count == 0 || structures[^1].Phase != "header")
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures[^1].Phase = "body";
                structures[^1].BranchHasCommand = false;
                return true;
            case "fi":
                if (structures.Count == 0 || structures[^1].Kind != "if" ||
                    structures[^1].Phase == "header" || !structures[^1].BranchHasCommand)
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures.RemoveAt(structures.Count - 1);
                return true;
            case "done":
                if (structures.Count == 0 ||
                    structures[^1].Kind is not ("for" or "while" or "until" or "select") ||
                    structures[^1].Phase != "body")
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures.RemoveAt(structures.Count - 1);
                return true;
            case "esac":
                if (structures.Count == 0 || structures[^1].Kind != "case")
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures.RemoveAt(structures.Count - 1);
                return true;
            case "}":
                if (structures.Count == 0 || structures[^1].Kind != "{")
                {
                    invalid ??= ShellOpaqueReason.CompoundCommand;
                    return false;
                }
                structures.RemoveAt(structures.Count - 1);
                return true;
            case "!":
                return true;
            default:
                return true;
        }
    }
}
