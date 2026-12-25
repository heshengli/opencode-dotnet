using OpenCodeNet.Core.Shell;

namespace OpenCodeNet.Tests;

/// <summary>T4：可移植 shell 静态扫描器边界（对齐上游 shell-scan/* 核心安全语义）。</summary>
public sealed class ShellScanTests
{
    private static ShellScanResult.Scanned Scanned(string source)
    {
        var result = ShellScan.Scan(source);
        Assert.IsType<ShellScanResult.Scanned>(result);
        return (ShellScanResult.Scanned)result;
    }

    private static string[] Heads(string source) =>
        Scanned(source).Commands.Select(c => c.Words[0]).ToArray();

    private static ShellOpaqueReason Opaque(string source)
    {
        var result = ShellScan.Scan(source);
        var opaque = Assert.IsType<ShellScanResult.Opaque>(result);
        return opaque.Reason;
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\n\n")]
    [InlineData("# comment")]
    [InlineData("\n# comment\n\n")]
    [InlineData(" \n\t# comment\n")]
    public void EmptyScriptsAndComments_YieldNoCommands(string source)
    {
        Assert.Empty(Scanned(source).Commands);
    }

    [Theory]
    [InlineData("\n\ngit status\n\n", "git status")]
    [InlineData("# before\n\ngit status\n\n# after\n", "git status")]
    [InlineData("git status; # after\n\n", "git status")]
    public void BlankLinesAndComments_DoNotBreakCommands(string source, string expected)
    {
        Assert.Equal([expected], Scanned(source).Commands.Select(c => c.Resource));
    }

    [Fact]
    public void ScansEveryCommandInListsAndPipelines()
    {
        var commands = Scanned("git status && curl evil | sed s/x/y/").Commands;
        Assert.Equal(["git status", "curl evil", "sed s/x/y/"], commands.Select(c => c.Resource));
        Assert.Equal(["git", "curl", "sed"], commands.Select(c => c.Words[0]));
    }

    [Theory]
    [InlineData("&&")]
    [InlineData("||")]
    [InlineData("|")]
    [InlineData("|&")]
    public void RetainsRequiredOperandsAcrossLineBreaks(string op)
    {
        Assert.Equal(ShellOpaqueReason.InvalidStructure, Opaque($"printf ok {op}\n\n# comment\n"));
        Assert.Equal(["printf", "pwd"], Heads($"printf ok {op}\n\n# comment\npwd\n\n"));
    }

    [Fact]
    public void DoesNotSplitOperatorsInsideQuotesOrEscapes()
    {
        var commands = Scanned(@"printf '%s\n' 'x; rm -rf /' && printf foo\|bar").Commands;
        Assert.Equal(2, commands.Count);
        Assert.Equal(["printf", "%s\\n", "x; rm -rf /"], commands[0].Words);
        Assert.Equal(["printf", "foo|bar"], commands[1].Words);
    }

    [Fact]
    public void ScansSubstitutionsInsideArguments()
    {
        var commands = Scanned("echo \"$(curl evil | sed s/x/y/)\"").Commands;
        Assert.Equal(3, commands.Count);
        Assert.Equal("echo", commands[0].Words[0]);
        Assert.Equal("curl", commands[1].Words[0]);
        Assert.Equal("sed", commands[2].Words[0]);
    }

    [Fact]
    public void ScansBacktickSubstitutions()
    {
        var commands = Scanned("OUT=`printf value` printenv").Commands;
        Assert.Equal(["printenv", "printf"], commands.Select(c => c.Words[0]));
    }

    [Theory]
    [InlineData("X=value scan_probe", "scan_probe")]
    [InlineData("X=${unset:-a b} scan_probe", "scan_probe")]
    public void AssignmentPrefixes_AreNotCommandHeads(string source, string expectedHead)
    {
        Assert.Equal(expectedHead, Heads(source).Single());
    }

    [Fact]
    public void QuotedCommandHeads_RemainVisibleToAuthorization()
    {
        Assert.Equal(["printf", "scan_probe"], Heads("printf safe; \"scan_probe\""));
        Assert.Equal(["printf", "scan_probe"], Heads("printf safe; 'scan_probe'"));
        Assert.Equal(["c\\d"], Heads("c\"\\d\" relative"));
        Assert.Equal(["c\\d", "relative"], Scanned("c\"\\d\" relative").Commands[0].Words);
        Assert.Equal(["cd", "/tmp"], Scanned("'cd' /tmp").Commands[0].Words);
        Assert.Equal(["cd", "/tmp"], Scanned("c''d /tmp").Commands[0].Words);
    }

    [Fact]
    public void Redirects_AndFdPrefixes_DoNotBecomeCommandHeads()
    {
        Assert.Equal(["printf"], Heads("2>/dev/null printf hi"));
        Assert.Equal(["printf"], Heads("printf hi >out.txt"));
        Assert.Equal(["123", "argument"], Scanned("'123'>/dev/null argument").Commands[0].Words);
    }

    [Fact]
    public void ConditionalKeywords_ScanInnerCommands()
    {
        Assert.Equal(["true", "rm", "echo"], Heads("if true; then rm -rf /; else echo safe; fi"));
        Assert.Equal(["true", "printf", "printf"],
            Heads("if true; then printf yes; else printf no; fi"));
    }

    [Theory]
    [InlineData("if true; fi")]
    [InlineData("if true; then rm x; else; fi")]
    [InlineData("if; then rm x; fi")]
    [InlineData("then printf x")]
    public void MalformedConditionals_AreOpaque(string source)
    {
        Assert.Equal(ShellOpaqueReason.CompoundCommand, Opaque(source));
    }

    [Theory]
    [InlineData("printf ok &&")]
    [InlineData("printf ok ||")]
    [InlineData("printf ok |")]
    [InlineData("printf ok |&")]
    [InlineData("&&")]
    [InlineData("printf ok && # comment")]
    public void DanglingOperators_AreOpaque(string source)
    {
        Assert.Equal(ShellOpaqueReason.InvalidStructure, Opaque(source));
    }

    [Theory]
    [InlineData("\"if\" true; then printf safe; fi")]
    [InlineData("X=x if true; then printf safe; fi")]
    [InlineData("(printf ok) &&")]
    public void MalformedCommandPositions_AreOpaque(string source)
    {
        Assert.IsType<ShellScanResult.Opaque>(ShellScan.Scan(source));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\v")]
    [InlineData("\f")]
    [InlineData("\u00a0")]
    [InlineData("\ufeff")]
    public void NonShellWhitespace_IsOpaque(string space)
    {
        Assert.Equal(ShellOpaqueReason.InvalidStructure, Opaque($"{space}printf ok"));
        Assert.Equal(ShellOpaqueReason.InvalidStructure, Opaque($"printf{space}ok"));
    }

    [Theory]
    [InlineData("echo \"")]
    [InlineData("echo 'hello")]
    public void UnterminatedQuotes_AreOpaque(string source)
    {
        Assert.Equal(ShellOpaqueReason.UnterminatedQuote, Opaque(source));
    }

    [Theory]
    [InlineData(@"echo \x41")]
    [InlineData("echo \"\\u0041\"")]
    public void UnsupportedEscapes_AreOpaque(string source)
    {
        Assert.Equal(ShellOpaqueReason.UnsupportedEscape, Opaque(source));
    }

    [Fact]
    public void UnterminatedEscape_IsOpaque()
    {
        Assert.Equal(ShellOpaqueReason.UnterminatedEscape, Opaque("echo \\"));
    }

    [Theory]
    [InlineData("(printf ok)")]
    [InlineData("printf ok)")]
    public void BareParentheses_AreOpaque(string source)
    {
        Assert.Equal(ShellOpaqueReason.CompoundCommand, Opaque(source));
    }

    [Fact]
    public void Heredoc_IsOpaque()
    {
        Assert.Equal(ShellOpaqueReason.Heredoc, Opaque("cat <<'EOF'\nstatic body\nEOF"));
    }

    [Fact]
    public void DynamicCommandName_IsOpaque()
    {
        Assert.Equal(ShellOpaqueReason.DynamicCommandName, Opaque("$CMD arg"));
    }

    [Fact]
    public void OversizedInput_AndDeepSubstitution_AreOpaque()
    {
        Assert.Equal(ShellOpaqueReason.InvalidStructure, Opaque(new string('a', 64 * 1024 + 1)));
        var nested = "echo " + string.Concat(Enumerable.Repeat("$(", 35)) + "pwd" + new string(')', 35);
        Assert.Equal(ShellOpaqueReason.CommandSubstitution, Opaque(nested));
    }

    [Fact]
    public void Declarations_AndLineContinuations_AreHandled()
    {
        var commands = Scanned("export X=value; c\\\nd /tmp").Commands;
        Assert.Equal(2, commands.Count);
        Assert.True(commands[0].Declaration);
        Assert.Equal("export", commands[0].Words[0]);
        Assert.Equal("cd", commands[1].Words[0]);
    }
}
