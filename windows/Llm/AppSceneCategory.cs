using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace VoiceTyper.Llm;

/// <summary>
/// 零隐私粗粒度应用语境分类（对齐 macOS <c>AppSceneCategory</c>）：
/// 仅依据前台进程的可执行文件名映射为 4 类粗粒度标签，绝不读取窗口标题、
/// 浏览器 URL、光标周围文本或剪贴板内容，也不发送真实进程名给云端服务。
/// </summary>
internal enum AppSceneCategory
{
    General,
    Code,
    Chat,
    Document,
}

internal static class AppSceneCategoryClassifier
{
    private static readonly HashSet<string> CodeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "code",
        "code - insiders",
        "cursor",
        "devenv",
        "rider64",
        "idea64",
        "pycharm64",
        "webstorm64",
        "clion64",
        "goland64",
        "datagrip64",
        "phpstorm64",
        "rubymine64",
        "rustrover64",
        "fleet",
        "studio64",
        "windowsterminal",
        "wt",
        "powershell",
        "pwsh",
        "cmd",
        "mintty",
        "wezterm-gui",
        "alacritty",
        "warp",
        "tabby",
        "notepad++",
        "zed",
        "sublime_text",
        "windsurf",
        "trae",
    };

    private static readonly HashSet<string> ChatProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wechat",
        "weixin",
        "qq",
        "wxwork",
        "dingtalk",
        "feishu",
        "lark",
        "slack",
        "discord",
        "telegram",
        "ms-teams",
        "teams",
        "whatsapp",
    };

    private static readonly HashSet<string> DocumentProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "winword",
        "wps",
        "notepad",
        "obsidian",
        "notion",
        "typora",
        "outlook",
        "olk",
        "onenote",
    };

    /// <summary>供 <c>&lt;scene&gt;</c> 协议标签使用；<see cref="AppSceneCategory.General"/> 返回 null，保持通用请求逐字节不变。</summary>
    public static string? ToPromptTag(this AppSceneCategory category) => category switch
    {
        AppSceneCategory.Code => "code",
        AppSceneCategory.Chat => "chat",
        AppSceneCategory.Document => "document",
        _ => null,
    };

    public static AppSceneCategory FromProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return AppSceneCategory.General;
        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        if (CodeProcesses.Contains(name)) return AppSceneCategory.Code;
        if (ChatProcesses.Contains(name)) return AppSceneCategory.Chat;
        if (DocumentProcesses.Contains(name)) return AppSceneCategory.Document;
        return AppSceneCategory.General;
    }

    /// <summary>根据前台窗口 PID 静默解析粗粒度场景；进程已退出或权限受限时安全回落为 <see cref="AppSceneCategory.General"/>。</summary>
    public static AppSceneCategory FromProcessId(uint processId)
    {
        if (processId == 0) return AppSceneCategory.General;
        try
        {
            using var proc = Process.GetProcessById((int)processId);
            return FromProcessName(proc.ProcessName);
        }
        catch
        {
            return AppSceneCategory.General;
        }
    }
}
