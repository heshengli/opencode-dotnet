namespace OpenCodeNet.Core.Tools;

public static class BuiltInTools
{
    /// <summary>对齐 origin/dev 的内置工具集（基础文件/shell 工具 + 扩展工具）。</summary>
    public static IReadOnlyList<IAgentTool> CreateAll() =>
    [
        new ReadTool(),
        new WriteTool(),
        new EditTool(),
        new BashTool(),
        new GlobTool(),
        new GrepTool(),
        new PatchTool(),
        new TodoWriteTool(),
        new WebFetchTool(),
        new WebSearchTool(),
        new FileDiffTool(),
        new QuestionTool(),
        new SkillTool(),
    ];
}
