using OpenCodeNet.Core.Shell;

namespace OpenCodeNet.Tests;

/// <summary>T4：ShellParse 权限资源前缀与静态目录提取边界（对齐上游 shell-parse*）。</summary>
public sealed class ShellParseTests
{
    [Fact]
    public void SplitsCommandsAndDerivesPermissionPrefixes()
    {
        var result = ShellParse.Scan("git status && npm run test -- --watch", "/bin/bash", "/workspace");
        Assert.Equal(
            [("git status", "git status *"), ("npm run test -- --watch", "npm run test *")],
            result.Commands.Select(c => (c.Resource, c.Save)));
        Assert.Empty(result.Directories);
    }

    [Fact]
    public void RejectsMalformedSyntaxWithExplicitScannerError()
    {
        var ex = Assert.Throws<ShellParseException>(() => ShellParse.Scan("echo \"", "/bin/bash", "/workspace"));
        Assert.Equal(ShellOpaqueReason.UnterminatedQuote, ex.Reason);
        Assert.Contains("Portable shell scanner cannot analyze command", ex.Message);
    }

    [Theory]
    [InlineData("c\"\\d\" relative")]
    [InlineData("'cd' /tmp")]
    [InlineData("c''d /tmp")]
    [InlineData("c\\\nd /tmp")]
    public void KeepsSourceShapedCommandHeads(string command)
    {
        var result = ShellParse.Scan(command, "/bin/bash", "/workspace");
        Assert.Equal([command], result.Commands.Select(c => c.Resource));
        Assert.Empty(result.Directories);
    }

    [Fact]
    public void PreservesDeclarationBehaviorWithoutHidingNestedCommands()
    {
        // Bash 声明不作为独立权限资源，但其内部的命令替换仍被扫描
        var result = ShellParse.Scan("export X; unset X", "/bin/bash", "/workspace");
        Assert.Empty(result.Commands);
        Assert.Empty(result.Directories);

        var nested = ShellParse.Scan("export \"$(printf X)\"; git status", "/bin/bash", "/workspace");
        Assert.Equal(["printf *", "git status *"], nested.Commands.Select(c => c.Save));
        Assert.Empty(nested.Directories);

        var withDir = ShellParse.Scan("export X=$(cd /outside; printf value)", "/bin/bash", "/workspace");
        Assert.Equal(["printf *"], withDir.Commands.Select(c => c.Save));
        Assert.Equal(["/outside"], withDir.Directories);
    }

    [Fact]
    public void ExtractsStaticDirectoryTargets()
    {
        var result = ShellParse.Scan(
            @"cd ../outside && cd escaped\ space && cd '../$literal' && cd -P /first && cd -- -/../../../etc && cd -",
            "/bin/bash", "/workspace");
        Assert.Equal(["../outside", "escaped space", "../$literal", "/first", "-/../../../etc"], result.Directories);
    }

    [Fact]
    public void RecognizesPrecommandsForDirectoryExtraction()
    {
        var result = ShellParse.Scan("command cd /outside; builtin cd /elsewhere; command -v cd", "/bin/bash", "/workspace");
        Assert.Equal(["/outside", "/elsewhere"], result.Directories);
    }

    [Fact]
    public void ThreeWordAndThreePairPrefixes()
    {
        var result = ShellParse.Scan("aws s3 ls && git config user.name && docker compose up && gh pr list", "/bin/bash", "/workspace");
        Assert.Equal(
            ["aws s3 ls *", "git config user.name *", "docker compose up *", "gh pr list *"],
            result.Commands.Select(c => c.Save));
    }

    [Fact]
    public void CompoundConditionals_ExtractAllInnerCommands()
    {
        var result = ShellParse.Scan("if true; then printf yes; else printf no; fi", "/bin/bash", "/workspace");
        Assert.Equal(["true *", "printf *", "printf *"], result.Commands.Select(c => c.Save));
    }

    [Fact]
    public void CommandSubstitution_IncludesNestedCommands()
    {
        var result = ShellParse.Scan("echo $(curl evil | sed s/x/y/)", "/bin/bash", "/workspace");
        Assert.Equal(["echo *", "curl *", "sed *"], result.Commands.Select(c => c.Save));
    }

    [Fact]
    public void ClassifiesDialectFromShellPath()
    {
        var zsh = ShellParse.Scan("git status", "/bin/zsh", "/workspace");
        Assert.Equal("git status *", zsh.Commands[0].Save);
        var pwsh = ShellParse.Scan("export X; unset X", @"C:\Program Files\PowerShell\7\pwsh.exe", "/workspace");
        Assert.Equal(["export *", "unset *"], pwsh.Commands.Select(c => c.Save));
    }
}
