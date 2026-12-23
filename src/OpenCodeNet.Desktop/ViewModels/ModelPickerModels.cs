using System.Collections.Generic;

namespace OpenCodeNet.Desktop.ViewModels;

/// <summary>模型选择弹层中的单个模型项（对齐 OpenCode desktop 模型选择器）。</summary>
public sealed record ModelPickerEntry(
    string Id,
    string Name,
    string ProviderId,
    string ProviderLabel,
    bool Free);

/// <summary>模型选择弹层中的供应商分组。</summary>
public sealed record ModelPickerGroup(
    string ProviderId,
    string ProviderName,
    IReadOnlyList<ModelPickerEntry> Models);
