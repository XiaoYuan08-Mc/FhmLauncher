using System;

namespace FhmLauncher.Services;

/// <summary>页面内的轻量提示统一走这里，由主窗口渲染成底部浮层 toast。</summary>
public static class NotifyCenter
{
    public static event Action<string> Message;

    public static void Show(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Message?.Invoke(text);
    }
}
