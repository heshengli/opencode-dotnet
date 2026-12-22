namespace OpenCodeNet.AwaUI.AntDesign.Components.X;

/// <summary>
/// Ant Design X 气泡内的通用内容块（heading / paragraph / bullet / numbered / code / quote / table / system）。
/// 与宿主 UI 的 Markdown 解析解耦，由调用方把领域块映射为通用块。
/// </summary>
public sealed record XContentBlock(string Kind, string Text);
