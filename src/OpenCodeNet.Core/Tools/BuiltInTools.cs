namespace OpenCodeNet.Core.Tools;

public static class BuiltInTools
{
    public static IReadOnlyList<IAgentTool> CreateAll() =>
    [
        new ReadTool(),
        new WriteTool(),
        new EditTool(),
        new BashTool(),
        new GlobTool(),
        new GrepTool(),
    ];
}
