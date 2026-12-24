using System.Text;

namespace OpenCodeNet.Core.Agents;

public enum AgentKind
{
    Build,
    Plan,
}

public static class PromptBuilder
{
    public static string Build(AgentKind kind, string workspaceRoot, string? agentsMd, string? codeModeInstructions = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are OpenCodeNet, an open-source coding agent working inside the user's workspace.");
        sb.AppendLine($"Workspace root: {workspaceRoot}");
        sb.AppendLine("Use the provided tools to inspect and modify the workspace. Rules:");
        sb.AppendLine("- Read files before modifying them; never invent file contents or command output.");
        sb.AppendLine("- Prefer read/glob/grep tools over shell commands for reading and searching files.");
        sb.AppendLine("- Use edit for targeted changes to existing files; use write for new files or full rewrites.");
        sb.AppendLine("- Use bash for builds, tests, git and other commands; keep commands non-interactive.");
        sb.AppendLine("- When a tool call is denied by policy or the user, do not retry the same call; adapt your approach or ask the user.");
        sb.AppendLine("- Be concise. After changes, verify with build/tests when reasonable and briefly summarize what changed.");
        sb.AppendLine("- Reply in the user's language (Chinese by default); keep code, paths and identifiers as-is.");

        if (kind == AgentKind.Plan)
        {
            sb.AppendLine();
            sb.AppendLine("MODE: PLAN (read-only). You may only read and search files. Do NOT modify files and do NOT run commands. Investigate, then produce a concrete step-by-step plan with file references and risks.");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("MODE: BUILD. You may read, search, modify files and run commands, subject to the permission system.");
        }

        if (!string.IsNullOrWhiteSpace(agentsMd))
        {
            sb.AppendLine();
            sb.AppendLine("# Project instructions (AGENTS.md)");
            sb.AppendLine(agentsMd.Trim());
        }

        if (!string.IsNullOrWhiteSpace(codeModeInstructions))
        {
            sb.AppendLine();
            sb.AppendLine("# Code Mode (`execute` tool)");
            sb.AppendLine(codeModeInstructions.Trim());
        }

        return sb.ToString();
    }
}
