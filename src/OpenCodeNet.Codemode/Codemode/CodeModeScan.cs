using Acornima;
using Acornima.Ast;

namespace OpenCodeNet.Core.Codemode;

/// <summary>静态扫描结果（对齐 @opencode/codemode scan.ts 的 scanTools / scanProgram）。</summary>
public abstract record CodeModeScanResult
{
    public sealed record Ok(IReadOnlyList<string> Tools, IReadOnlyList<string> Modules) : CodeModeScanResult;
    public sealed record Fail(CodeModeDiagnostic Diagnostic) : CodeModeScanResult;
}

/// <summary>
/// Code Mode 程序静态扫描器：提取所有 tools.&lt;path&gt;(...) 静态调用（按首次出现顺序），
/// 拒绝动态下标、别名/传递 tools 对象、import/require 及语法错误。
/// </summary>
public static partial class CodeModeScan
{
    public static CodeModeScanResult ScanTools(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return new CodeModeScanResult.Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.ParseError, "Code cannot be empty."));
        var parsed = Parse(code, out var error);
        if (parsed is null) return new CodeModeScanResult.Fail(error!);
        return ScanProgram(parsed, []);
    }

    private static Script? Parse(string code, out CodeModeDiagnostic? error)
    {
        error = null;
        var parser = new Parser(new ParserOptions
        {
            AllowAwaitOutsideFunction = true,
            AllowReturnOutsideFunction = true,
        });
        try { return parser.ParseScript(code); }
        catch (ParseErrorException pe)
        {
            var kind = pe.Message.Contains("import", StringComparison.OrdinalIgnoreCase) ||
                       pe.Message.Contains("export", StringComparison.OrdinalIgnoreCase)
                ? CodeModeDiagnosticKind.UnsupportedSyntax : CodeModeDiagnosticKind.ParseError;
            error = new CodeModeDiagnostic(kind, pe.Message,
                pe.LineNumber > 0 ? pe.LineNumber : null, pe.Column);
            return null;
        }
    }

    /// <summary>扫描已解析程序的静态工具调用、全局引用与字面量模块加载。</summary>
    public static CodeModeScanResult ScanProgram(Script program, IReadOnlyList<string> globals)
    {
        var tools = new List<string>();
        var modules = new List<string>();
        var scopes = new List<HashSet<string>> { CollectScope(program.Body, true) };
        var ancestors = new List<Node>();

        CodeModeDiagnostic? Fail(Node node, string message)
        {
            var loc = node.Location;
            return new CodeModeDiagnostic(CodeModeDiagnosticKind.UnsupportedSyntax, message,
                loc.Start.Line, loc.Start.Column + 1);
        }

        bool IsReference(Node node)
        {
            // Visit 在把 node 压入 ancestors 之前调用本方法，因此直接父节点是栈顶。
            var parent = ancestors.Count > 0 ? ancestors[^1] : null;
            if (parent is null) return true;
            if (parent is ImportSpecifier or ImportDefaultSpecifier or ImportNamespaceSpecifier) return false;
            if (parent is MemberExpression me && ReferenceEquals(me.Property, node) && !me.Computed) return false;
            if (parent is Property p && ReferenceEquals(p.Key, node) && !p.Computed && !p.Shorthand) return false;
            if (parent is MethodDefinition md && ReferenceEquals(md.Key, node) && !md.Computed) return false;
            if ((parent is LabeledStatement or BreakStatement or ContinueStatement) &&
                (ReferenceEquals(((dynamic)parent).Label, node))) return false;
            if ((parent is FunctionDeclaration or FunctionExpression or ClassDeclaration or ClassExpression) &&
                ReferenceEquals(((dynamic)parent).Id, node)) return false;
            if (parent is VariableDeclarator vd && ReferenceEquals(vd.Id, node)) return false;
            return true;
        }

        static string? MemberName(MemberExpression me)
        {
            if (!me.Computed && me.Property is Identifier id) return id.Name;
            if (me.Computed && me.Property is Literal lit && lit.Value is string s) return s;
            return null;
        }

        CodeModeDiagnostic? ReadStaticToolCall(Node root)
        {
            var segments = new List<string>();
            var current = root;
            // root 尚未压入 ancestors，第一个待检查的父节点位于栈顶。
            var index = ancestors.Count - 1;
            while (index >= 0)
            {
                var parent = ancestors[index];
                if (parent is ChainExpression ce && ReferenceEquals(ce.Expression, current))
                {
                    current = parent;
                    index--;
                    continue;
                }
                if (parent is not MemberExpression me || !ReferenceEquals(me.Object, current)) break;
                var member = MemberName(me);
                if (member is null)
                    return Fail(me.Property,
                        "Automation code must reference tools statically (e.g. tools.slack.read_thread), not with dynamic bracket expressions.");
                segments.Add(member);
                current = parent;
                index--;
            }
            var callParent = index >= 0 ? ancestors[index] : null;
            if (segments.Count == 0 || callParent is not CallExpression call || !ReferenceEquals(call.Callee, current))
                return Fail(current, "Automation code must call tools directly as tools.<name>(...), not alias or pass the tools object.");
            var path = string.Join('.', segments);
            if (!tools.Contains(path, StringComparer.Ordinal)) tools.Add(path);
            return null;
        }

        CodeModeDiagnostic? Visit(Node? node)
        {
            if (node is null) return null;
            if (node is Identifier id && (globals.Count > 0 || id.Name == "tools") && IsReference(node))
            {
                var shadowed = scopes.Any(s => s.Contains(id.Name));
                if (!shadowed && id.Name == "tools")
                {
                    var err = ReadStaticToolCall(node);
                    if (err is not null) return err;
                }
            }

            var loaded = LoadedModule(node);
            if (loaded is not null)
                return Fail(node, "Automation code must call tools directly as tools.<name>(...), not import or require them.");

            var pushed = EnterScope(node);
            if (pushed is not null) scopes.Add(pushed);
            ancestors.Add(node);
            CodeModeDiagnostic? error = null;
            foreach (var child in node.ChildNodes)
            {
                error = Visit(child);
                if (error is not null) break;
            }
            ancestors.RemoveAt(ancestors.Count - 1);
            if (pushed is not null) scopes.RemoveAt(scopes.Count - 1);
            return error;
        }

        // Top-level statements already seeded in scopes[0]; walk each statement with root as ancestor.
        ancestors.Add(program);
        foreach (var stmt in program.Body)
        {
            var err = Visit(stmt);
            if (err is not null)
                return new CodeModeScanResult.Fail(err);
        }
        ancestors.RemoveAt(ancestors.Count - 1);
        return new CodeModeScanResult.Ok(tools, modules);
    }

    /// <summary>返回 import / require 加载的字面量模块名；null 表示非模块加载。</summary>
    private static string? LoadedModule(Node node)
    {
        Expression? specifier = node switch
        {
            ImportDeclaration imp => imp.Source,
            ImportExpression ie => ie.Source,
            CallExpression { Callee: Identifier { Name: "require" } } call when call.Arguments.Count > 0
                => call.Arguments[0] as Expression,
            _ => null,
        };
        if (specifier is null) return null;
        return specifier is Literal { Value: string s } ? s : "";
    }

    private static HashSet<string>? EnterScope(Node node)
    {
        switch (node)
        {
            case FunctionDeclaration or FunctionExpression or ArrowFunctionExpression:
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                dynamic fn = node;
                if (fn.Id is Identifier fid) names.Add(fid.Name);
                foreach (var param in (IReadOnlyList<Node>)fn.Params) CollectPattern(param, names);
                if (fn.Body is BlockStatement block)
                    foreach (var n in CollectScope(block.Body, true)) names.Add(n);
                return names;
            }
            case StaticBlock sb:
                return CollectScope(sb.Body, true);
            case BlockStatement bs:
                return CollectScope(bs.Body, false);
            case SwitchStatement sw:
                return CollectScope(sw.Cases.SelectMany(c => c.Consequent), false);
            case CatchClause cc:
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                if (cc.Param is not null) CollectPattern(cc.Param, names);
                return names;
            }
            case ForStatement fs:
                return LoopHeadScope(fs.Init as VariableDeclaration);
            case ForInStatement fi:
                return LoopHeadScope(fi.Left as VariableDeclaration);
            case ForOfStatement fo:
                return LoopHeadScope(fo.Left as VariableDeclaration);
            default: return null;
        }
    }

    private static HashSet<string>? LoopHeadScope(VariableDeclaration? decl)
    {
        if (decl is null || decl.Kind == VariableDeclarationKind.Var) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in decl.Declarations) CollectPattern(d.Id, names);
        return names;
    }

    private static HashSet<string> CollectScope(IEnumerable<Statement> body, bool includeVar)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stmt in body)
        {
            if (stmt is ImportDeclaration imp)
                foreach (var spec in imp.Specifiers) names.Add(spec.Local.Name);
            if (stmt is FunctionDeclaration { Id: not null } fd) names.Add(fd.Id.Name);
            if (stmt is ClassDeclaration { Id: not null } cd) names.Add(cd.Id.Name);
            if (stmt is VariableDeclaration vd && (includeVar || vd.Kind != VariableDeclarationKind.Var))
                foreach (var decl in vd.Declarations) CollectPattern(decl.Id, names);
        }
        if (includeVar)
        {
            foreach (var stmt in body)
                WalkNestedVars(stmt, names);
        }
        return names;
    }

    private static void WalkNestedVars(Node? node, HashSet<string> names)
    {
        if (node is null) return;
        if (node is FunctionDeclaration or FunctionExpression or ArrowFunctionExpression or StaticBlock) return;
        if (node is VariableDeclaration { Kind: VariableDeclarationKind.Var } vd)
            foreach (var decl in vd.Declarations) CollectPattern(decl.Id, names);
        foreach (var child in node.ChildNodes) WalkNestedVars(child, names);
    }

    private static void CollectPattern(Node pattern, HashSet<string> names)
    {
        switch (pattern)
        {
            case Identifier id: names.Add(id.Name); break;
            case AssignmentPattern ap: CollectPattern(ap.Left, names); break;
            case RestElement re: CollectPattern(re.Argument, names); break;
            case ArrayPattern arp:
                foreach (var el in arp.Elements) if (el is not null) CollectPattern(el, names);
                break;
            case ObjectPattern obp:
                foreach (var p in obp.Properties)
                {
                    if (p is RestElement r) CollectPattern(r.Argument, names);
                    else if (p is Property prop) CollectPattern(prop.Value, names);
                }
                break;
        }
    }
}
