namespace OpenCodeNet.Core.Shell;

public sealed record ShellParseCommand(string Resource, string Save);

public sealed record ShellParseResult(
    IReadOnlyList<ShellParseCommand> Commands,
    IReadOnlyList<string> Directories);

/// <summary>扫描器无法静态分析命令时抛出（对齐上游 ShellParse.OpaqueError）。</summary>
public sealed class ShellParseException : Exception
{
    public ShellOpaqueReason Reason { get; }

    public ShellParseException(ShellOpaqueReason reason)
        : base($"Portable shell scanner cannot analyze command: {reason.ToString().ToLowerInvariant()}")
    {
        Reason = reason;
    }
}

/// <summary>
/// 基于 ShellScan 的 shell 权限资源与静态工作目录提取（对齐 origin/dev packages/core/src/shell/parse.ts）：
/// 把每条命令映射为权限前缀（如 `git status` → `git status *`、`npm run test` → `npm run test *`），
/// 并从 cd/pushd 等命令提取静态目录，供权限匹配与会话工作目录解析使用。
/// </summary>
public static class ShellParse
{
    private static readonly HashSet<string> TwoWord = new(StringComparer.Ordinal)
    {
        "bazel", "brew", "bun", "cargo", "cdk", "cf", "cmake", "composer", "consul", "crictl",
        "deno", "docker", "eksctl", "firebase", "flyctl", "git", "go", "gradle", "helm", "heroku",
        "hugo", "ip", "kind", "kubectl", "kustomize", "make", "mc", "minikube", "mongosh", "mysql",
        "mvn", "ng", "npm", "npx", "nvm", "nx", "openssl", "pip", "pipenv", "pnpm", "poetry",
        "podman", "psql", "pulumi", "python", "pyenv", "rake", "sfdx", "terraform", "uv", "vault",
        "yarn", "yarnpkg",
    };

    private static readonly HashSet<string> ThreeWord = new(StringComparer.Ordinal)
    {
        "aws", "az", "doctl", "gcloud", "gh", "sfdx",
    };

    private static readonly HashSet<string> ThreePair = new(StringComparer.Ordinal)
    {
        "bun run", "bun x", "cargo add", "cargo run", "consul kv", "deno task",
        "docker builder", "docker compose", "docker container", "docker image", "docker network", "docker volume",
        "eksctl create", "git config", "git remote", "git stash", "ip addr", "ip link", "ip netns", "ip route",
        "kind create", "kubectl kustomize", "kubectl rollout", "mc admin", "npm exec", "npm init", "npm run",
        "npm view", "openssl req", "openssl x509", "pnpm dlx", "pnpm exec", "pnpm run",
        "podman container", "podman image", "pulumi stack", "terraform workspace", "vault auth", "vault kv",
        "yarn dlx", "yarn run",
    };

    private static readonly HashSet<string> CwdCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cd", "chdir", "popd", "pushd", "push-location", "set-location",
    };

    private static readonly HashSet<string> Precommands = new(StringComparer.Ordinal)
    {
        "builtin", "command", "time", "coproc", "!",
    };

    public static string SavePrefix(IReadOnlyList<string> words)
    {
        if (words.Count == 0) return "*";
        var head = words[0];
        var take = 1;
        if (words.Count >= 2 && ThreePair.Contains(head + " " + words[1])) take = 3;
        else if (ThreeWord.Contains(head)) take = 3;
        else if (TwoWord.Contains(head)) take = 2;
        return string.Join(' ', words.Take(Math.Min(take, words.Count))) + " *";
    }

    public static ShellParseResult Scan(string command, string? shell = null, string? cwd = null)
    {
        var dialect = ClassifyDialect(shell);
        var result = ShellScan.Scan(command, dialect);
        if (result is not ShellScanResult.Scanned scanned)
            throw new ShellParseException(((ShellScanResult.Opaque)result).Reason);

        var parsed = new List<ShellParseCommand>(scanned.Commands.Count);
        var directories = new List<string>();
        foreach (var item in scanned.Commands)
        {
            // 声明本身不作为独立权限资源，但其中的嵌套命令替换仍保留
            if (item.Declaration) continue;
            if (item.RedirectPrefixEnd >= 0)
            {
                var head = item.Resource[..item.RedirectPrefixEnd];
                parsed.Add(new ShellParseCommand(item.Resource, $"{head} *"));
                continue;
            }
            var words = item.RedirectWordCount >= 0 && item.RedirectWordCount < item.RawWords.Count
                ? item.RawWords.Take(item.RedirectWordCount).ToArray()
                : item.RawWords;
            // 纯 cd/pushd 等目录命令只贡献目录，不作为独立权限资源（对齐上游 directoryCommand === parts）
            var directoryOnly = ExtractDirectories(item, directories);
            if (directoryOnly) continue;
            parsed.Add(new ShellParseCommand(item.Resource, SavePrefix(words)));
        }
        return new ShellParseResult(parsed, directories);
    }

    private static ShellDialect ClassifyDialect(string? shell)
    {
        if (shell is null) return ShellDialect.Posix;
        var s = shell.ToLowerInvariant();
        if (s.Contains("zsh")) return ShellDialect.Zsh;
        if (s.Contains("pwsh") || s.Contains("powershell")) return ShellDialect.PowerShell;
        if (s.Contains("bash") || s.Contains("sh")) return ShellDialect.Bash;
        return ShellDialect.Posix;
    }

    /// <summary>返回 true 表示这是纯目录命令（head 直接为 CWD 命令且所有操作数静态可解析）。</summary>
    private static bool ExtractDirectories(ShellScanCommand command, List<string> directories)
    {
        var raw = command.RawWords;
        var words = command.Words;
        var direct = raw.Count > 0 && CwdCommands.Contains(raw[0]);
        var idx = 0;
        if (!direct)
        {
            // 展开 builtin / command 等前缀，但 `command -v cd` 不解析目录
            var start = idx;
            while (idx < raw.Count && Precommands.Contains(raw[idx]))
            {
                var wrapper = raw[idx];
                idx++;
                while (idx < raw.Count && raw[idx].StartsWith('-'))
                {
                    var flag = raw[idx];
                    idx++;
                    if (flag == "--") break;
                    if (wrapper == "command" && System.Text.RegularExpressions.Regex.IsMatch(flag, @"^-[p]*[vV]"))
                        return false;
                }
            }
            if (idx == start || idx >= raw.Count || !CwdCommands.Contains(raw[idx])) return false;
        }

        var endOfOptions = false;
        var sawOperand = false;
        var complete = true;
        for (var i = idx + 1; i < raw.Count; i++)
        {
            var rawArg = raw[i];
            var arg = i < words.Count ? words[i] : rawArg;
            if (!endOfOptions && rawArg == "--") { endOfOptions = true; continue; }
            if (!endOfOptions && rawArg.StartsWith('-') && rawArg.Length > 1) continue;
            sawOperand = true;
            // 动态路径（未加引号的 $ / ` 展开）不可静态确定
            if (!IsStaticWord(rawArg)) { complete = false; continue; }
            if (arg == "-") { complete = false; continue; }
            if (arg.Length > 0) directories.Add(arg);
        }
        return direct && sawOperand && complete;
    }

    /// <summary>无引号 $ / ` / &lt;( / &gt;( 引入动态值，静态目录提取需跳过。</summary>
    private static bool IsStaticWord(string raw)
    {
        var quote = '\0';
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (quote != '\0')
            {
                if (quote == '\'' && ch == '\'') quote = '\0';
                else if (quote == '"')
                {
                    if (ch == '\\' && i + 1 < raw.Length) i++;
                    else if (ch == '"') quote = '\0';
                }
                else if (quote == '$')
                {
                    if (ch == '\\' && i + 1 < raw.Length) i++;
                    else if (ch == '\'') quote = '\0';
                }
                continue;
            }
            if (ch == '\\') { i++; continue; }
            if (ch == '\'') { quote = '\''; continue; }
            if (ch == '"') { quote = '"'; continue; }
            if (ch == '$' && i + 1 < raw.Length && raw[i + 1] == '\'') { quote = '$'; i++; continue; }
            if (ch == '$' || ch == '`') return false;
            if ((ch == '<' || ch == '>') && i + 1 < raw.Length && raw[i + 1] == '(') return false;
        }
        return quote == '\0';
    }
}
