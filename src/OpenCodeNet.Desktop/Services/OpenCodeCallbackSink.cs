using System;
using System.Collections.Generic;

namespace OpenCodeNet.Desktop.Services;

/// <summary>
/// 接收来自单实例二次激活或首次启动参数中的 opencodenet:// 协议回调 URL。
/// ViewModel 在设备码登录轮询期间消费这些回调，以立即触发令牌交换并置前窗口。
/// </summary>
public static class OpenCodeCallbackSink
{
    private static readonly Queue<string> Pending = new();
    private static readonly object Gate = new();

    public static void Push(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        lock (Gate) Pending.Enqueue(url);
    }

    public static bool TryTake(out string url)
    {
        lock (Gate)
        {
            if (Pending.Count > 0)
            {
                url = Pending.Dequeue();
                return true;
            }
        }
        url = "";
        return false;
    }

    public static void Clear()
    {
        lock (Gate) Pending.Clear();
    }
}
