using System.Collections.Generic;

namespace VoiceTyper.Support;

/// <summary>
/// 英文文案表。键是中文原文（见 <see cref="L10n"/>），值是对等的英文表述。
///
/// 要求与中文一样"把话说清楚"：不做字面直译，也不因为是第二语言就把长句砍成短提示——
/// 中英双语同等程度支持是这张表存在的前提。措辞尽量与 macOS 侧
/// <c>Strings+en.swift</c> 保持一致，两个平台的英文界面应该读起来像同一个产品。
///
/// 新增 <c>L10n.T(...)</c> / <c>L10n.F(...)</c> 调用后必须在这里补一条，
/// 否则 <c>LocalizationTests</c> 会失败。占位符（<c>{0}</c>…）的个数与顺序必须与中文一致。
/// </summary>
internal static partial class L10n
{
    private static readonly Dictionary<string, string> EnglishTable = new()
    {
        ["清空历史"] = "Clear Recent Results",
        ["自动选择"] = "Automatic selection",
        ["跟随系统默认"] = "Follow system default",
        ["选择指定设备..."] = "Choose a specific device…",
        ["（结果卡片）"] = " (result card)",
        ["（未输入）"] = " (not inserted)",
        ["（已取消）"] = " (canceled)",
        ["（部分结果）"] = " (partial)",
        ["使用 Ctrl + Tab"] = "Use Ctrl + Tab",
        ["首选右 Ctrl；没有此键时可用 Ctrl + Tab（将替代应用的切换标签页快捷键）。"] = "Right Ctrl is recommended. If unavailable, use Ctrl + Tab (replaces tab switching in apps).",
        ["字母、数字、F1–F12、Tab 或右 Ctrl。"] = "Letters, digits, F1–F12, Tab or Right Ctrl.",
        ["近期识别历史..."] = "Recent Results…",
        ["近期识别历史"] = "Recent Results",
        ["最近 {0} 条，新到旧排列；仅保存在内存中，退出即清除。"] = "Last {0} entries, newest first. Kept in memory only and cleared on exit.",
        ["识别记录列表"] = "Recent results list",
        ["所选记录全文"] = "Full text of selected result",
        ["复制所选条目"] = "Copy Selected",
        ["全部复制（旧到新）"] = "Copy All (Oldest First)",
        ["关闭"] = "Close",
        ["暂无识别记录"] = "No recent results yet",
        // ── 设置窗口与下载诊断 ────────────────────────────────
        ["API Key 已更新，但配置保存失败，请重试保存。"] = "The API key was updated, but saving the configuration failed. Please save again.",
        ["配置保存失败，请检查配置目录的写入权限。"] = "Saving the configuration failed. Check write access to the configuration folder.",
        ["安全连接失败，请检查系统时间、代理和证书信任。"] = "Secure connection failed. Check the system clock, proxy, and certificate trust.",
        ["按住说话，或按一次开始、再按一次结束。"] = "Hold to speak, or press once to start and again to finish.",
        ["帮助与诊断"] = "Diagnostics & Help",
        ["保存后重启应用，使全部界面文本生效。"] = "Restart the app after saving to apply the language throughout the interface.",
        ["不透明度"] = "Opacity",
        ["查看下载详情"] = "Download details",
        ["超时（秒）"] = "Timeout (seconds)",
        ["超时后仍使用原识别文本。"] = "Use the raw transcript if the request times out.",
        ["撤销更改"] = "Discard Changes",
        ["触发方式"] = "Trigger mode",
        ["打开日志目录"] = "Open log folder",
        ["代理连接失败，请检查系统代理设置。"] = "Proxy connection failed. Check the system proxy settings.",
        ["调整浮窗显示和应用启动方式。"] = "Customize the dictation overlay and app startup.",
        ["服务地址"] = "Service URL",
        ["服务器返回了不匹配的下载范围，请重试。"] = "The server returned an unexpected download range. Please retry.",
        ["浮窗位置"] = "Overlay position",
        ["高级设置"] = "Advanced settings",
        ["检查麦克风访问状态，查看故障与使用说明。"] = "Check microphone access, troubleshoot problems, and find help.",
        ["界面语言"] = "Interface language",
        ["空闲卸载（分钟）"] = "Unload when idle (minutes)",
        ["快捷键"] = "Shortcut",
        ["麦克风访问"] = "Microphone access",
        ["模型保存在本机，准备完成后即可离线听写。"] = "The model is stored on this computer for offline dictation.",
        ["模型名称"] = "Model name",
        ["启动时预加载模型"] = "Preload the model on startup",
        ["请处理上述问题后手动重试。"] = "Address the issues above, then retry manually.",
        ["请录制有效快捷键；组合键至少需要一个修饰键。"] = "Record a valid shortcut; combinations require at least one modifier.",
        ["如果无法向以管理员身份运行的应用输入文字，请让两个应用以相同权限运行。"] = "If text cannot be inserted into an app running as administrator, run both apps with the same privileges.",
        ["设为 0 时自动按本机性能校准。"] = "Set to 0 to calibrate automatically for this computer.",
        ["设置"] = "Settings",
        ["设置已保存，但开机自启更新失败，请重试。"] = "Settings were saved, but updating startup registration failed. Please retry.",
        ["识别语言"] = "Recognition language",
        ["手动编辑快捷键"] = "Edit shortcut manually",
        ["所有更改已保存"] = "All changes saved",
        ["提前准备识别引擎，减少首次听写的等待。"] = "Prepare the engine ahead of time to reduce the wait for the first dictation.",
        ["填写服务提供方支持的模型名称。"] = "Enter a model name supported by your provider.",
        ["听写"] = "Dictate",
        ["听写浮窗"] = "Dictation overlay",
        ["通常使用自动识别，也可以指定语言。"] = "Auto detection works in most cases; you can also choose a language.",
        ["外观与通用"] = "Appearance & General",
        ["无法解析下载服务器地址，请检查网络和 DNS。"] = "Cannot resolve the download server. Check the network and DNS.",
        ["无法写入模型目录，请检查目录权限。"] = "Cannot write to the model folder. Check folder permissions.",
        ["下载 {0} 失败，请查看各下载源的结果。"] = "Downloading {0} failed. Review the results for each source.",
        ["下载连接中断，请检查网络后重试。"] = "The download connection was interrupted. Check the network and retry.",
        ["下载诊断详情"] = "Download diagnostics",
        ["拖动时立即预览并弹出示例；撤销后恢复。"] = "Drag to preview immediately with a sample overlay; discard to restore the saved value.",
        ["选择输入方式，按下快捷键即可开始说话。"] = "Choose your input preferences and press the shortcut to start speaking.",
        ["选择听写反馈在屏幕上的位置；修改时会弹出示例。"] = "Choose where dictation feedback appears on screen; a sample overlay appears when you change it.",
        ["已下载 {0:F1} / {1:F1} MB · {2}%"] = "Downloaded {0:F1} / {1:F1} MB · {2}%",
        ["应用"] = "Application",
        ["有未保存的更改"] = "Unsaved changes",
        ["语音输入"] = "Voice input",
        ["预览窗口（秒）"] = "Preview window (seconds)",
        ["运行方式"] = "Model lifecycle",
        ["诊断与帮助"] = "Diagnostics & Help",
        ["主键"] = "Primary key",
        ["自动模式优先避免蓝牙通话模式影响声音。"] = "Auto mode avoids Bluetooth call mode when possible.",
        // ── 托盘菜单 / 应用级 ────────────────────────────────
        ["启动中"] = "Starting up",
        ["热键：{0}"] = "Hotkey: {0}",
        ["引擎：{0}"] = "Engine: {0}",
        ["检查中"] = "checking",
        ["设置..."] = "Settings…",
        ["暂停听写"] = "Pause Dictation",
        ["恢复听写"] = "Resume Dictation",
        ["开机自启"] = "Launch at Login",
        ["关于 {0}"] = "About {0}",
        ["退出"] = "Quit",
        ["VoiceTyper 已经在运行（请检查系统托盘）。"] = "VoiceTyper is already running (check the system tray).",
        ["VoiceTyper 启动失败：\n\n{0}"] = "VoiceTyper failed to start:\n\n{0}",

        // ── 应用状态 ────────────────────────────────────────
        ["需要完成设置"] = "Setup required",
        ["需要下载语音模型"] = "Speech model required",
        ["下载模型 {0}%"] = "Downloading model {0}%",
        ["模型加载中…"] = "Loading model…",
        ["就绪"] = "Ready",
        ["录音中..."] = "Recording…",
        ["识别中..."] = "Recognizing…",
        ["输入中..."] = "Inserting…",
        ["已暂停"] = "Paused",
        ["错误：{0}"] = "Error: {0}",

        // ── HUD 浮窗 ────────────────────────────────────────
        ["录音中"] = "Recording",
        ["识别中"] = "Recognizing",
        ["正在输入…"] = "Typing…",
        ["{0} · {1}s"] = "{0} · {1}s",
        ["录音中 · 模型加载中…"] = "Recording · Loading model…",
        ["已输入"] = "Inserted",
        ["错误"] = "Error",
        ["服务异常"] = "Service error",
        ["已取消"] = "Canceled",
        ["识别提示"] = "Recognition notice",
        ["识别超时，已把已识别的部分复制到剪贴板"] = "Recognition timed out; the recognized part was copied to the clipboard",

        // ── 设置窗口：通用 ──────────────────────────────────
        ["{0} 设置"] = "{0} Settings",
        ["版本 {0}"] = "Version {0}",
        ["保存并应用"] = "Save & Apply",
        ["保存中..."] = "Saving…",
        ["设置已保存并生效。"] = "Settings saved and applied.",
        ["保存失败：{0}"] = "Save failed: {0}",
        ["重新检测"] = "Check Again",

        // ── 设置窗口：识别页 ────────────────────────────────
        ["模型目录：{0}"] = "Model folder: {0}",
        ["取消下载"] = "Cancel Download",
        ["开始下载模型"] = "Download Model",
        ["加载中..."] = "Loading…",
        ["重新加载模型"] = "Reload Model",
        ["重试加载"] = "Retry Loading",
        ["正在下载模型..."] = "Downloading the model…",
        ["需要下载语音模型（约 230 MB）"] = "The speech model needs to be downloaded (about 230 MB)",
        ["模型加载中..."] = "Loading model…",
        ["SenseVoice-Small（int8）· 已就绪"] = "SenseVoice-Small (int8) · ready",
        ["引擎已空闲卸载（下次录音自动重新加载）"] =
            "Engine unloaded after being idle (it reloads automatically on your next recording)",
        ["引擎未加载（空闲卸载后会在下次录音时自动重新加载）"] =
            "Engine not loaded (after an idle unload it reloads automatically on your next recording)",
        ["模型加载失败：{0}"] = "Model failed to load: {0}",
        ["温度"] = "Temperature",
        ["最大 Token"] = "Max Tokens",
        ["无法读取已保存的 API Key，请重新填写并保存。"] =
            "Could not read the saved API key. Please enter it again and save.",

        // ── 设置窗口：热键页 ────────────────────────────────
        ["至少选择一个修饰键（Ctrl/Alt/Shift/Win），否则会拦截普通输入。"] =
            "Select at least one modifier (Ctrl/Alt/Shift/Win); otherwise the hotkey would swallow ordinary typing.",

        // ── 设置窗口：权限页 ────────────────────────────────
        ["打开麦克风设置"] = "Open Microphone Settings",
        ["麦克风可用"] = "Microphone available",
        ["麦克风不可用：被系统隐私设置阻止"] = "Microphone unavailable: blocked by system privacy settings",
        ["未检测到麦克风设备"] = "No microphone device detected",
        ["麦克风打开失败：可能被其他应用占用"] = "Could not open the microphone: another app may be using it",
        ["麦克风状态未知"] = "Microphone status unknown",
        ["麦克风权限可能被禁用：请在 Windows 设置 → 隐私和安全 → 麦克风中允许桌面应用访问。"] =
            "Microphone access may be disabled. Allow desktop apps to use the microphone in Windows Settings → Privacy & security → Microphone.",
        ["未检测到麦克风设备：请插入麦克风或在系统声音设置中启用输入设备。"] =
            "No microphone detected. Plug one in, or enable an input device in the system sound settings.",
        ["麦克风设备打开失败：可能被其他应用独占，或驱动异常。"] =
            "The microphone could not be opened: another app may have exclusive use of it, or the driver is failing.",

        // ── 识别语言 ────────────────────────────────────────
        ["自动"] = "Auto",
        ["中文"] = "Chinese",
        ["英文"] = "English",
        ["粤语"] = "Cantonese",
        ["日语"] = "Japanese",
        ["韩语"] = "Korean",

        // ── 听写流程 ────────────────────────────────────────
        ["配置加载失败"] = "Failed to load configuration",
        ["未知错误"] = "Unknown error",
        ["输入设备已变化，本次录音已结束"] = "The input device changed; this recording has ended",
        ["热键监听已失效，正在尝试自动恢复"] = "Hotkey listening stopped working; trying to recover automatically",
        ["上一段听写尚未完成，请稍候再试"] = "The previous dictation is not finished; try again shortly",
        ["麦克风权限被拒绝，请在 Windows 设置中允许应用访问麦克风"] =
            "Microphone access was denied. Allow apps to use the microphone in Windows Settings.",
        ["开始录音失败"] = "Failed to start recording",
        ["目标窗口已切换，结果已复制到剪贴板"] =
            "Target window changed; result copied to clipboard",
        ["目标窗口已变化，且复制到剪贴板也失败了，请重新听写"] =
            "The target window changed and copying to the clipboard failed too; please dictate again",
        ["检测到有修饰键按住，未自动粘贴，结果已复制到剪贴板"] =
            "A modifier key was held down, so nothing was pasted automatically; the result is on the clipboard",
        ["检测到有修饰键按住，且复制到剪贴板失败，请重新听写"] =
            "A modifier key was held down and copying to the clipboard failed; please dictate again",
        ["插入失败，且复制到剪贴板也失败了，请重新听写"] =
            "Insertion failed and copying to the clipboard failed too; please dictate again",
        ["目标窗口以管理员身份运行，Windows 安全机制阻止了输入注入，已复制到剪贴板，可手动粘贴"] =
            "The target window runs as administrator and Windows blocked the input injection. The result is on the clipboard and can be pasted manually.",
        ["无法判断目标窗口权限，输入注入未生效，已复制到剪贴板，可手动粘贴"] =
            "The target window's privilege level could not be determined and the input injection had no effect. The result is on the clipboard and can be pasted manually.",
        ["插入失败，已复制到剪贴板，可手动粘贴"] =
            "Insertion failed; the result is on the clipboard and can be pasted manually",
        ["正在录音/识别/输入，请等待当前听写完成后再保存此项设置"] =
            "Recording, recognition or insertion is in progress — wait for the current dictation to finish before saving this setting",
        ["API Key 写入失败，请重试（配置尚未保存）"] =
            "Writing the API key failed; please retry (the configuration was not saved)",
        ["正在听写，请等待当前听写完成后再重新加载模型"] =
            "A dictation is in progress; wait for it to finish before reloading the model",
        ["热键监听失败：{0}"] = "Hotkey listening failed: {0}",

        // ── 引擎 / 下载 / LLM ───────────────────────────────
        ["下载中 {0}%"] = "downloading {0}%",
        ["引擎已就绪"] = "engine ready",
        ["引擎已空闲卸载，下次录音自动加载"] = "engine unloaded after idle, reloads at your next recording",
        ["引擎未加载"] = "engine not loaded",
        ["模型加载失败"] = "Model failed to load",
        ["模型加载失败: {0}"] = "Model failed to load: {0}",
        ["模型下载失败: {0}"] = "Model download failed: {0}",
        ["识别模型缺失，请在设置中下载模型"] = "The speech model is missing; download it in Settings",
        ["文件 {0} 校验失败，可能是下载损坏，请重试。"] =
            "Checksum verification failed for {0}. The download may be corrupted; please retry.",
            ["下载 {0} 失败。"] = "Downloading {0} failed.",
            ["没有可用的模型下载地址：{0}"] = "No model download address is available for {0}.",
        ["下载 {0} 连接超时（{1:F0}s 未响应），将重试。"] =
            "Downloading {0} timed out while connecting (no response for {1:F0}s); retrying.",
        ["下载 {0} 失败（HTTP {1}）。"] = "Downloading {0} failed (HTTP {1}).",
        ["下载 {0} 停滞（{1:F0}s 无数据），将重试。"] =
            "Downloading {0} stalled ({1:F0}s without data); retrying.",
        ["音频帧长度 {0} 不是 4 的倍数，已丢弃"] = "Audio frame length {0} is not a multiple of 4; it was discarded",
        ["录音已达 {0} 秒上限，自动结束本次听写"] =
            "Reached the {0}-second limit; this dictation ended automatically",
        ["识别超时"] = "Recognition timed out",
        ["识别引擎加载超时，请稍后重试"] = "Loading the speech engine timed out; please try again shortly",
        ["已使用识别原文（纠错未成功）"] = "Used raw transcript (proofreading failed)",
        ["智能纠错未成功，已使用识别原文"] = "AI proofreading did not succeed; used raw transcript",
        ["已跳过纠错，使用识别原文"] = "Proofreading skipped; used raw transcript",
        ["正在加载识别模型…"] = "Loading the recognition model…",
        ["LLM 请求超时"] = "The LLM request timed out",
        ["LLM 服务连接失败: {0}"] = "Could not connect to the LLM service: {0}",
        ["LLM API 错误 ({0})"] = "LLM API error ({0})",
        ["LLM 响应格式无法解析"] = "The LLM response could not be parsed",
        ["Base URL 格式不合法，请检查协议头（http/https）与地址。"] =
            "The base URL is malformed; check the scheme (http/https) and the address.",
        ["{0} 是公网地址，明文 HTTP 只允许本机或局域网地址，公网请使用 https://。"] =
            "{0} is a public address. Plain HTTP is only allowed for loopback or private networks; use https:// for public hosts.",
        ["麦克风访问被拒绝，请在 Windows 设置中允许应用访问麦克风"] =
            "Microphone access was denied. Allow apps to use the microphone in Windows Settings.",
        ["未找到可用麦克风设备"] = "No usable microphone device was found",
        ["启动录音失败: {0}"] = "Failed to start recording: {0}",
        ["不支持的热键主键: {0}"] = "Unsupported hotkey main key: {0}",
        ["安装键盘钩子失败 (Win32 error {0})"] = "Installing the keyboard hook failed (Win32 error {0})",
        // ── 首启引导 ────────────────────────────────────────
        ["欢迎使用 {0}"] = "Welcome to {0}",
        ["上一步"] = "Back",
        ["下一步"] = "Next",
        ["先跳过"] = "Skip for now",
        ["完成"] = "Done",
        ["第 {0} 步，共 {1} 步"] = "Step {0} of {1}",
        ["欢迎"] = "Welcome",
        ["麦克风"] = "Microphone",
        ["语音模型"] = "Speech Model",
        ["试一试"] = "Try It",
        ["按住 {0} 说话，松开后识别结果会出现在光标所在的位置。"] =
            "Hold {0} and speak; when you let go, the recognized text appears at the cursor.",
        ["按一次 {0} 开始说话，再按一次结束，识别结果会出现在光标所在的位置。"] =
            "Press {0} once to start speaking and again to stop; the recognized text appears at the cursor.",
        ["一键三用：听写 · 改写 · 回复"] = "One hotkey, three ways: Dictate · Rewrite · Reply",
        ["同一个热键 {0} 搞定三种用法；语音识别完全在这台电脑离线完成，录音不离开设备。"] =
            "One {0} hotkey covers all three modes. Speech recognition runs offline on this PC — audio never leaves your device.",
        ["默认离线"] = "Offline by default",
        ["插入光标处"] = "Insert at cursor",
        ["按住 {0} 说话，松开就上屏"] = "Hold {0} to speak, release to type",
        ["按一下 {0} 说话，再按一下上屏"] = "Press {0} to speak, press again to type",
        ["没有选中文字时直接写进光标处，看到浮窗再开口；随时按 Esc 取消。"] =
            "With nothing selected, words land right at your cursor. Wait for the overlay to appear before speaking; press Esc anytime to cancel.",
        ["改写"] = "Rewrite",
        ["可选 AI"] = "Optional AI",
        ["可编辑处原地替换"] = "Replace in place (editable)",
        ["选中文字说怎么改，松开就改好"] = "Select text, say the edit, release to rewrite",
        ["选中文字说怎么改，再按一下改好"] = "Select text, say the edit, press again to rewrite",
        ["用同一热键说出要求：翻译、润色、改语气、续写，或直接说出新内容。"] =
            "Use the same hotkey to say what you want: translate, polish, change tone, continue, or just say the new content.",
        ["回复"] = "Reply",
        ["结果卡片 · 原文不动"] = "Result card · Keeps original",
        ["选中文字提问或回消息，松开出回复"] = "Select text, ask or respond, release for a reply",
        ["选中文字提问或回消息，再按一下出回复"] = "Select text, ask or respond, press again for a reply",
        ["用同一热键说出想法：回答你的提问，或替你回复对方（如问代码含义、总结要点、起草邮件与消息）。"] =
            "Use the same hotkey to explain what you need: answers your question, or replies for you (explain code, summarize, or draft emails and messages).",
        ["麦克风已打开，但只收到静音"] = "The microphone opened, but only silence was received",
        ["请确认 Windows 设置 → 隐私和安全性 → 麦克风中「让桌面应用访问你的麦克风」已打开，并且麦克风没有被静音（包括键盘 / 耳机上的静音键）。也可能只是当前环境太安静——可以直接进入下一步试说一句话。"] =
            "Make sure “Let desktop apps access your microphone” is on under Windows Settings → Privacy & security → Microphone, and that the microphone is not muted (including mute keys on the keyboard or headset). It may also just be very quiet here — you can continue and try speaking.",
        ["麦克风已打开但只收到静音：请确认「让桌面应用访问你的麦克风」已打开，且麦克风没有被静音。"] =
            "The microphone opened but only silence was received. Make sure “Let desktop apps access your microphone” is on and that the microphone is not muted.",
        ["正在检测麦克风..."] = "Checking the microphone…",
        ["Windows 没有单独的授权弹窗；能打开麦克风就说明桌面应用被允许访问了。"] =
            "Windows has no separate permission prompt; if the microphone opens, desktop apps are allowed to use it.",
        ["请在 Windows 设置 → 隐私和安全性 → 麦克风中，打开「麦克风访问」和「让桌面应用访问你的麦克风」，然后点「重新检测」。"] =
            "In Windows Settings → Privacy & security → Microphone, turn on “Microphone access” and “Let desktop apps access your microphone”, then click “Check Again”.",
        ["请插入麦克风，或在 Windows 设置 → 系统 → 声音 → 输入中启用一个输入设备，然后点「重新检测」。"] =
            "Plug in a microphone, or enable an input device in Windows Settings → System → Sound → Input, then click “Check Again”.",
        ["请关闭正在独占麦克风的应用（会议软件、录音软件等），然后点「重新检测」。"] =
            "Close apps that are holding the microphone exclusively (conferencing or recording software), then click “Check Again”.",
        ["正在下载模型 {0}%"] = "Downloading model {0}%",
        ["模型约 230 MB，只需下载一次，之后完全离线使用。可以先点「下一步」，下载在后台继续。"] =
            "The model is about 230 MB and only needs to be downloaded once; afterwards everything works offline. You can click “Next” now and the download continues in the background.",
        ["语音模型已就绪"] = "Speech model is ready",
        ["按 {0} 即可开始听写。"] = "Press {0} to start dictating.",
        ["模型下载失败"] = "Model download failed",
        ["可以到设置 → 语音模型中重新加载，或重新下载模型。"] = "Reload it in Settings → Speech Model, or download the model again.",
        ["重试下载"] = "Retry Download",
        ["点一下下面的输入框，然后试说一句话："] = "Click the box below, then try speaking a sentence:",
        ["麦克风还不可用，请回到上一步处理。"] = "The microphone is not available yet. Go back one step to fix it.",
        ["语音模型还没准备好，请等待或回到上一步重试下载。"] = "The speech model is not ready yet. Wait, or go back one step and retry the download.",
        ["采到了声音，但没有识别出文字。请靠近麦克风、放慢一点再试一次。"] =
            "Audio was captured, but no speech was recognized. Move closer to the microphone, speak a little slower, and try again.",
        ["正在录音…"] = "Recording…",
        ["说一句话，然后{0}。"] = "Say a sentence, then {0}.",
        ["松开热键"] = "release the hotkey",
        ["再按一次热键"] = "press the hotkey again",
        ["识别中…"] = "Recognizing…",
        ["本地引擎正在处理这段音频。"] = "The local engine is processing this audio.",
        ["全部跑通了"] = "Everything is working",
        ["已插入：{0}"] = "Inserted: {0}",
        ["没有采到声音"] = "No audio captured",
        ["热键与识别链路是通的，但这段录音几乎是静音。请检查麦克风是否被静音、「设置 → 系统 → 声音 → 输入」里选中的设备是否正确，然后再试一次。"] =
            "The hotkey and recognition chain work, but this recording was almost silent. Check that the microphone is not muted and that the right device is selected under Settings → System → Sound → Input, then try again.",
        ["按 Esc 可以随时取消，识别结果不会被插入。再试一次吧。"] =
            "Press Esc at any time to cancel; the result will not be inserted. Give it another try.",
        ["没有成功"] = "Did not work",
        ["还不能开始"] = "Cannot start yet",

        // ── 热键 / 通用设置新增项 ───────────────────────────
        ["使用右 Ctrl"] = "Use Right Ctrl",
        ["录制热键"] = "Record Hotkey",
        ["停止录制"] = "Stop Recording",
        ["正在听写，请等这一段结束后再录制热键。"] = "A dictation is in progress; wait for it to finish before recording a hotkey.",
        ["请按下要使用的快捷键（Esc 取消）……"] = "Press the shortcut you want to use (Esc to cancel)…",
        ["已取消录制。"] = "Recording canceled.",
        ["这个键不能用作热键，请换一个（字母、数字、F1–F12、方向键等）。"] = "That key can't be used as a hotkey. Try another (letters, digits, F1–F12, arrow keys, etc.).",
        ["已录制：{0}，点「保存并应用」生效。"] = "Recorded: {0}. Click “Save & Apply” to use it.",
        ["右 Ctrl"] = "Right Ctrl",
        ["右 Alt"] = "Right Alt",
        ["按住说话"] = "Hold to speak",
        ["按一次开始，再按一次结束"] = "Press once to start, again to stop",
        ["底部居中"] = "Bottom center",
        ["右下角"] = "Bottom right",
        ["跟随光标"] = "Follow cursor",
        ["不显示（仅出错时提示）"] = "Hidden (errors only)",
        ["自动（戴蓝牙耳机时改用内置麦克风）"] = "Automatic (use the built-in microphone when a Bluetooth headset is in use)",
        ["跟随系统默认输入"] = "Follow system default input",
        ["（已保存的设备，当前未连接）"] = "(saved device, not connected)",

        // ── 托盘菜单 / 更新检查 ─────────────────────────────
        ["使用引导..."] = "Setup Guide…",
        ["检查更新..."] = "Check for Updates…",
        ["已是最新版本"] = "You are up to date",
        ["当前版本 {0}。"] = "Current version {0}.",
        ["有新版本可用"] = "A new version is available",
        ["最新版本 {0}，当前版本 {1}。"] = "Latest version {0}; you have {1}.",
        ["是否打开发布页？"] = "Open the releases page?",
        ["无法比较版本号"] = "Could not compare version numbers",
        ["已获取到最新的发布信息，但无法解析版本号。请自行到发布页确认。"] =
            "Fetched the latest release info but could not parse its version number. Please check the releases page yourself.",
        ["无法检查更新"] = "Could not check for updates",
        ["{0}\n可以稍后重试，或直接到 GitHub 发布页查看。"] =
            "{0}\nTry again later, or check the GitHub releases page directly.",
        ["GitHub 返回 HTTP {0}"] = "GitHub returned HTTP {0}",
        ["GitHub 接口访问过于频繁（已触发速率限制），请稍后再试或直接访问发布页。"] =
            "GitHub API rate limit exceeded. Please try again later or open the releases page directly.",
        ["无法解析 GitHub 的响应"] = "Could not parse GitHub's response",

        // ── HUD 新增状态 ────────────────────────────────────
        ["没有识别到内容"] = "Nothing recognized",
        ["没听到说话内容，请确认麦克风未静音、输入设备选择正确。"] =
            "No speech was heard. Check that your microphone is not muted and that the right input device is selected.",
        ["没有检测到声音，请检查麦克风与输入设备"] = "No sound detected — check the microphone and input device",
        ["未采集到麦克风音频，请检查输入设备"] = "No audio was captured from the microphone — check the input device",
        ["麦克风音频中断，已结束本次录音"] = "Microphone audio stopped — recording ended",
        ["麦克风音频中断，原文未修改"] = "Microphone audio stopped — original text was not changed",
        ["麦克风启动中…"] = "Starting microphone…",
        ["本次录音太短"] = "Recording too short",
        ["没有录到足够的声音。请看到「录音中」再开口。"] =
            "Wait until the overlay shows “Recording” before you speak. Too little audio was captured.",
        ["还不能听写"] = "Cannot dictate yet",

        // ── 就绪门禁 / 下载重试 ─────────────────────────────
        ["语音模型正在下载（{0}%），完成后即可开始听写。"] =
            "The speech model is downloading ({0}%). You can dictate once it finishes.",
        ["语音模型还没有下载，无法开始听写。"] = "The speech model has not been downloaded yet, so dictation is unavailable.",
        ["语音模型加载失败：{0}"] = "Failed to load the speech model: {0}",
        ["识别引擎正在加载，请稍候再试。"] = "The speech engine is loading; please try again in a moment.",
        ["还有准备工作没有完成。"] = "Setup is not finished yet.",
        ["{0} 将在 {1} 秒后自动重试（第 {2}/{3} 次）。"] = "{0} Retrying automatically in {1} s (attempt {2} of {3}).",

        ["下载 {0} 失败（连接提前结束）。"] = "Downloading {0} failed (the connection ended early).",

        ["注意：{0} 是系统、输入法或通用编辑的常用快捷键，设为听写热键后它在其他应用里将被拦截、无法使用。建议换一个不常用的组合。"] =
            "Note: {0} is a common system, input-method or editing shortcut. As the dictation hotkey it will be intercepted and stop working in other apps. Consider a less common combination.",

        // ── 托盘：复制上一次识别结果 ─────────────────────────
        ["复制上一次识别结果"] = "Copy Last Result",
        ["已复制"] = "Copied",
        ["上一次的识别结果已复制到剪贴板，可手动粘贴。"] = "The last result is on the clipboard. Paste it wherever you need it.",
        ["复制到剪贴板失败，请重试。"] = "Copying to the clipboard failed. Please try again.",
        ["正在听写，请等这一段结束后再复制"] = "Dictation in progress. Wait for it to finish before copying.",

        // ── 剪贴板兜底 / 浮窗预览 / 诊断信息 ───────────────────
        ["读取剪贴板超时，未自动粘贴。可在托盘菜单中复制上一次识别结果。"] =
            "Reading the clipboard timed out, so nothing was pasted. Use “Copy Last Result” in the tray menu to get the result.",
        ["上一段识别结果未能自动粘贴，已复制到剪贴板"] =
            "The previous result could not be pasted automatically and was copied to the clipboard.",
        ["上一段识别结果未能自动粘贴，且复制到剪贴板失败"] =
            "The previous result could not be pasted automatically, and copying it to the clipboard also failed.",
        ["热键监听线程已退出"] = "The hotkey listener thread has exited.",
        ["热键监听线程没有响应"] = "The hotkey listener thread is not responding.",
        ["结束"] = "Finish",
        ["跳过"] = "Skip",
        ["录音将在 {0} 秒后自动结束"] = "Recording ends automatically in {0} s",
        ["浮窗预览"] = "Overlay preview",
        ["听写时，识别出的文字会实时显示在这里。"] = "While you dictate, the recognized text appears here in real time.",
        ["最近听写"] = "Recent dictations",
        ["最近 20 次的耗时（毫秒），不含任何识别内容。ready = 按下到可开口，done = 松键到完成，asr = 终稿识别，wait = 终稿排队，preview = 预览平均。"] =
            "Timings of the last 20 dictations in milliseconds; no recognized text is included. ready = key press to speak-ready, done = key release to finished, asr = final recognition, wait = final queueing, preview = average preview latency.",
        ["（还没有听写记录）"] = "(No dictations yet)",
        ["复制诊断信息"] = "Copy Diagnostics",
        ["诊断信息已复制到剪贴板。"] = "Diagnostics copied to the clipboard.",
        ["复制失败，请重试。"] = "Copy failed. Please try again.",

        // ── 下载进度 / 麦克风测试 ────────────────────────────────
        ["超过 1 小时"] = "more than 1 hour",
        ["{0} 秒"] = "{0} s",
        ["{0} 分 {1} 秒"] = "{0} min {1} s",
        ["{0:F1} MB/s，约剩 {1}"] = "{0:F1} MB/s, about {1} left",
        ["语音模型正在后台下载：{0}%"] = "The speech model is downloading in the background: {0}%",
        ["麦克风设备："] = "Microphone:",
        ["测试麦克风"] = "Test Microphone",
        ["停止测试"] = "Stop Test",
        ["请对着麦克风说话，条形应随声音跳动。"] = "Speak into the microphone; the bar should move with your voice.",
        ["能听到声音了，这支麦克风可以用。"] = "Sound detected. This microphone works.",
        ["没有检测到声音。请确认麦克风未静音、选中的设备正确，再对着它说话。"] =
            "No sound detected. Make sure the microphone is not muted and the right device is selected, then speak into it.",
        ["测试已停止。"] = "Test stopped.",
        ["测试已自动停止。"] = "The test stopped automatically.",
        ["已开始听写，测试已停止。"] = "Dictation started, so the microphone test was stopped.",
        ["输入设备已变化，测试已停止。"] = "The input device changed, so the test stopped.",
        ["正在听写，请等这一段结束后再测试麦克风。"] = "Dictation is in progress. Wait for it to finish before testing the microphone.",
        ["保存失败"] = "Save failed",

        // ── LLM 探测 ────────────────────────────────────────
        ["该服务不支持关闭深度思考的参数，已自动改为不带该参数请求。"] =
            "This service does not accept the parameter that disables thinking mode; requests now omit it automatically.",
        ["已带上关闭深度思考的参数（服务接受）。"] = "The parameter that disables thinking mode was sent (accepted by the service).",

        // ── 暂停听写 / 配置异常恢复 / 麦克风超时 ────────────────
        ["将在这段听写结束后暂停"] = "Dictation will pause once this one finishes",
        ["配置文件无法解析"] = "Couldn't read the settings file",
        ["已暂时改用默认设置，原文件已另存为 {0}。"] =
            "Default settings are in use for now. The original file was saved as {0}.",
        ["打开麦克风超时（{0:F0}s 无响应）"] = "Opening the microphone timed out (no response for {0:F0} s)",

        // ── 自定义词汇（英文与 macOS 同一措辞） ──────────────────
        ["词汇"] = "Vocabulary",
        ["关"] = "Off",
        ["轻"] = "Light",
        ["标准"] = "Standard",
        ["强"] = "Strong",
        ["列出容易认错的人名、产品名和术语，识别时会优先往这些写法靠。全部在本机完成。"] =
            "List names, product names and terms that tend to be misrecognized; recognition will lean toward these spellings. Everything stays on this PC.",
        ["识别偏向"] = "Recognition bias",
        ["强度"] = "Strength",
        ["越强越容易认出表里的词，也越可能把读音相近的普通词认成它。发音明显不同的词不会被改。觉得被误改时调低一档。"] =
            "Stronger settings recognize listed words more readily, but are also more likely to turn similar-sounding ordinary words into them. Words that sound clearly different are never changed. If you see unwanted changes, go down one level.",
        ["词汇表"] = "Vocabulary list",
        ["「听起来像」可选，写常被识别成的样子，多个用逗号分隔；英文的大小写、空格和连字符变体无需另写。"] =
            "“Sounds like” is optional: write how the word tends to be recognized, separating several with commas. Case, space and hyphen variants of English words are handled automatically.",
        ["写法"] = "Spelling",
        ["听起来像（可选，逗号分隔）"] = "Sounds like (optional, comma-separated)",
        ["听起来像"] = "Sounds like",
        ["正确写法"] = "Correct spelling",
        ["状态"] = "Status",
        ["已生效"] = "Active",
        ["模型加载后检查"] = "Checked once the model is loaded",
        ["保存后检查"] = "Checked once saved",
        ["识别偏向已关闭，仍会做替换"] = "Recognition bias is off; replacements still apply",
        ["只有一个字 / 一个词片，不参与识别偏向，仍会做替换"] =
            "Only one character or word piece, so it is not used for recognition bias; replacements still apply",
        ["含无法识别的字符，不参与识别偏向，仍会做替换"] =
            "Contains characters the model cannot output, so it is not used for recognition bias; replacements still apply",
        ["词汇过多，本条未参与识别偏向，仍会做替换"] =
            "Too many vocabulary entries; this one is not used for recognition bias, but replacements still apply",
        ["添加词汇"] = "Add entry",
        ["删除选中的词汇"] = "Remove selected entries",
        ["{0} / {1} 条"] = "{0} / {1} entries",
        ["最多 {0} 条词汇。"] = "Up to {0} vocabulary entries.",
        ["从最近结果添加…"] = "Add from Recent Results…",
        ["从最近结果添加词汇"] = "Add Vocabulary from Recent Results",
        ["已加入词汇表，点「保存并应用」生效。"] = "Added to the list. Click “Save & Apply” to use it.",
        ["试一试替换"] = "Try replacement",
        ["输入一句识别结果，例如：用克劳德写一个voice typer的插件"] =
            "Type a recognition result, e.g. write a voice typer plugin with klod",
        ["这里只演示替换，用的是表格里尚未保存的内容；识别偏向的效果请保存后直接听写体验。"] =
            "This previews replacements only, using the list as currently edited (even unsaved). To try recognition bias, save and then dictate.",
        ["还没有最近结果。听写一次后再来；最近结果只保存在内存里，退出应用即清空。"] =
            "No recent results yet. Dictate something first; recent results are kept in memory only and are cleared when you quit.",
        ["添加"] = "Add",
        ["取消"] = "Cancel",
        ["，"] = ", ",

        // ── 校对效果诊断记录 ────────────────────────────────────
        ["记录校对日志（用于效果评估）"] = "Record proofreading log (for evaluation)",
        ["日志路径"] = "Log path",
        ["留空默认 %TEMP%\\VoiceTyper\\correction_trace.jsonl"] = "Leave empty for %TEMP%\\VoiceTyper\\correction_trace.jsonl",
        ["开启后会将识别原文、声学备选与校对结果保存在本机，不会上传。默认写到系统临时目录；如需长期保留可自定义路径。"] =
            "When enabled, raw transcripts, acoustic hints, and proofreading outputs are saved locally and never uploaded. Written to the system temp folder by default; set a custom path to keep logs longer.",
        ["清空日志"] = "Clear Log",
        ["清空校对日志"] = "Clear Proofreading Log",
        ["确定删除本机保存的全部校对日志？此操作不可撤销。"] =
            "Delete all locally saved proofreading logs? This action cannot be undone.",
        ["已清空本机校对日志。"] = "Local proofreading log cleared.",

        // ── 流式校对开关 ────────────────────────────────────────
        ["流式显示校对进度"] = "Stream proofreading progress",
        ["开启后通过流式接口在浮窗实时预览校对进度，待整段校验通过后再一次性上屏；默认关闭以兼容所有接口网关。"] =
            "Streams incremental proofreading progress in the overlay via SSE and inserts only after full validation. Off by default for broad gateway compatibility.",

        // ── 改写与回复 ──────────────────────────────────────────
        ["模型输出未通过安全校验（{0}）"] = "Model output failed safety validation ({0})",
        ["改写与回复"] = "Rewrite & Reply",
        ["改写与回复（在设置中配置）"] = "Rewrite & Reply (configure in Settings)",
        ["麦克风启动中… · 只读"] = "Starting mic… · Read-only",
        ["选区已变化，结果已复制到剪贴板"] = "Selection changed; result copied to clipboard",
        ["生成"] = "Generate",
        ["识别指令中"] = "Recognizing instruction",
        ["处理中…"] = "Working…",
        ["改写中…"] = "Rewriting…",
        ["回复中…"] = "Replying…",
        ["生成中…"] = "Generating…",
        ["已改写"] = "Rewritten",
        ["撤销"] = "Undo",
        ["已生成"] = "Generated",
        ["已跳过"] = "Skipped",
        ["选区无法确认，请重新选择文字"] = "Could not verify the selection. Select the text again.",
        ["请先选中文字"] = "Select some text first",
        ["当前剪贴板含受保护内容，已跳过"] = "Clipboard contains protected content; skipped",
        ["当前终端窗口不支持剪贴板读取选区，已跳过"] = "Clipboard selection capture is disabled in terminals; skipped",
        ["选中的文字超过 {0} 字，已跳过"] = "Selection exceeds {0} characters; skipped",
        ["请先在「改写与回复」设置中配置模型与 API Key"] = "Set up a model and API key in Rewrite & Reply settings first",
        ["处理失败，原文未修改"] = "Couldn't complete; original text unchanged",
        ["API Key 无效，原文未修改"] = "Invalid API key; original text unchanged",
        ["请求超时，原文未修改"] = "Request timed out; original text unchanged",
        ["输出不完整，原文未修改"] = "Incomplete output. Original text unchanged.",
        ["请求过于频繁，原文未修改"] = "Too many requests; original text unchanged",
        ["独立 API Key 写入失败，请重试（配置尚未保存）"] = "Failed to save independent API key. Please try again (settings not saved).",
        ["无法读取已保存的独立 API Key，请重新填写并保存。"] = "Could not read the saved independent API key. Please re-enter and save it.",
        ["选中文字说出指令即可改写或回复：可编辑文字原地替换（支持 Ctrl+Z 一步撤销），只读或无法确认的文字与所有回复展示在结果卡片中并暂存剪贴板。"] =
            "Select text and speak an instruction to rewrite or reply: editable text is replaced in place (single-step Ctrl+Z undo), while read-only or unconfirmed text and all replies appear in a result card staged to the clipboard.",
        ["开关与触发"] = "Activation & Trigger",
        ["启用改写与回复"] = "Enable Rewrite & Reply",
        ["仅在按下热键瞬间按需读取当前选区，绝不在后台轮询或读屏；关闭本项时完全保持原听写行为。"] =
            "Reads the current selection only on hotkey press — never polls or inspects the screen in the background. When off, standard dictation is completely unchanged.",
        ["选择复用主听写热键或独立热键。"] = "Choose whether to share the primary dictation hotkey or use a dedicated hotkey.",
        ["复用主热键（有选区时改写或回复，无选区时听写）"] = "Share primary hotkey (rewrite or reply when text is selected, dictate otherwise)",
        ["使用独立专属热键"] = "Use dedicated hotkey",
        ["复用主热键时，无选区将直接开始常规听写。若常用应用无法自动识别选区，可切换为独立专属热键（支持安全剪贴板读取）。"] =
            "When sharing the primary hotkey, no selection starts normal dictation. If an app cannot expose its selection via UI Automation, switch to a dedicated hotkey (supports safe clipboard read).",
        ["录制独立热键"] = "Record Dedicated Hotkey",
        ["使用 Ctrl + Alt + Space"] = "Use Ctrl + Alt + Space",
        ["使用 Ctrl + Shift + Space"] = "Use Ctrl + Shift + Space",
        ["按键模式"] = "Key Mode",
        ["字母、数字、F1–F12、Space 或 Tab。"] = "Letters, digits, F1–F12, Space, or Tab.",
        ["手动编辑独立快捷键"] = "Edit dedicated shortcut manually",
        ["无选区时按口述指令直接生成内容"] = "Generate text from spoken instruction when nothing is selected",
        ["开启后在没有选中文本时按独立热键，将直接根据语音指令生成正文并插入光标；默认关闭以避免误触发。"] =
            "When enabled, pressing the dedicated hotkey with no selection generates text directly at the cursor. Off by default to prevent accidental triggers.",
        ["模型"] = "Model",
        ["模型来源"] = "Model Source",
        ["沿用智能校对模型"] = "Reuse AI Proofreading model",
        ["同服务商，仅换用更强模型"] = "Same provider, stronger model",
        ["完全独立配置（独立地址、密钥与模型）"] = "Independent configuration (custom URL, key & model)",
        ["当前复用：{0}"] = "Currently reusing: {0}",
        ["复用接口地址：{0}"] = "Reused Base URL: {0}",
        ["独立服务的 OpenAI 兼容 API 地址。"] = "OpenAI-compatible Base URL for the independent service.",
        ["独立 API Key"] = "Independent API Key",
        ["清除独立 API Key"] = "Clear Independent API Key",
        ["可填更强指令遵循模型（如 gpt-4.1 / qwen-max / claude-sonnet-4）。"] =
            "Enter a stronger instruction-following model (e.g. gpt-4.1 / qwen-max / claude-sonnet-4).",
        ["高级参数"] = "Advanced Parameters",
        ["默认 0.3，兼顾输出自然度与指令遵循稳定度。"] = "Default 0.3 for balanced naturalness and instruction adherence.",
        ["最大输出 Token"] = "Max Output Tokens",
        ["默认 2048；较长选区会自动按选区字数放大上限。"] = "Default 2048; longer selections automatically raise the limit.",
        ["默认 20 秒；长选区与推理模型会自动放宽上限。"] = "Default 20 s; automatically extended for long selections and reasoning models.",
        ["启用流式预览"] = "Enable streaming preview",
        ["默认开启：通过流式接口在浮窗实时预览进度并即时区分改写/回复，待整段安全校验通过后再落盘。"] =
            "On by default: streams progress in the overlay via SSE and updates Rewrite/Reply status immediately; commits only after full validation succeeds.",
        ["允许推理模型深度思考"] = "Allow thinking mode for reasoning models",
        ["默认关闭以追求低延迟；仅在使用推理模型（如 o3/R1/Qwen3）做复杂重构时建议开启，会增加首字耗时。"] =
            "Off by default for lower latency. Enable only when using reasoning models (e.g., o3/R1/Qwen3) for complex rewrites; increases time-to-first-token.",
        ["测试"] = "Test",
        ["正在测试..."] = "Testing…",
        ["未标注"] = "Unspecified",
        ["测试成功（耗时 {0:F2} 秒）。\n改写样例（模式：{1}）：{2}\n回复样例（模式：{3}）：{4}"] =
            "Test succeeded ({0:F2} s).\nRewrite sample (mode: {1}): {2}\nReply sample (mode: {3}): {4}",
        ["该模型未标注处理模式。未标注的结果会显示在卡片中，原文保持不变。"] =
            "This model omitted the mode tag. Untagged results appear on a card and leave the original text unchanged.",
        ["测试失败：{0}"] = "Test failed: {0}",
        ["测试失败：{0}（耗时 {1:F2} 秒）。"] = "Test failed: {0} ({1:F2} s).",
        ["安全上限"] = "Safety Limit",
        ["最大选中文本字数"] = "Max Selected Characters",
        ["选中字数超过上限时将直接跳过且不会覆盖原文，防止误全选整篇长文时意外发送给模型。"] =
            "Selections above this limit are skipped without touching the original text, preventing accidental full-document sends.",
        ["请为改写与回复设置有效的专属快捷键；组合键至少需要一个修饰键。"] =
            "Set a valid dedicated shortcut for Rewrite & Reply; key combinations require at least one modifier.",
        ["独立热键不能与主听写热键（{0}）冲突。"] =
            "Dedicated hotkey cannot conflict with the primary dictation hotkey ({0}).",
        ["Base URL 无法解析为合法请求地址。"] = "Base URL cannot be resolved to a valid request address.",
        ["请填写独立服务的 Base URL。"] = "Enter the independent service Base URL.",
        ["请填写模型名称。"] = "Enter the model name.",
        ["请填写独立 API Key（本机 localhost 服务可留空）。"] =
            "Enter the independent API key (may be blank for localhost).",
        ["模型配置不完整。"] = "Model configuration is incomplete.",

        // ── 结果卡片 ────────────────────────────────────────────
        ["（连接提前结束，内容不完整）"] = "(Connection ended early. Output incomplete.)",
        ["处理结果 · 已复制"] = "Result · Copied",
        ["处理结果 · 内容不完整"] = "Result · Incomplete",
        ["内容不完整 · 未复制"] = "Incomplete · Not copied",
        ["未复制"] = "Not copied",
        ["可从近期识别历史复制"] = "Copy from Recent Results",
        ["复制失败，可从近期识别历史找回"] = "Copy failed. Find the result in Recent Results.",
        ["正在读取选区…"] = "Reading selection…",
        ["录音中 · 未确认选区，按听写处理"] = "Recording · Unconfirmed selection, dictating",
        ["录音中 · {0}"] = "Recording · {0}",
        ["改写 · 已复制"] = "Rewrite · Copied",
        ["回复 · 已复制"] = "Reply · Copied",
        ["改写 · 内容不完整"] = "Rewrite · Incomplete",
        ["回复 · 内容不完整"] = "Reply · Incomplete",
        ["粘贴"] = "Paste",
        ["改写中 · 保留原文"] = "Rewriting · Keeping original",

        // ── 设置页 Fluent 2 视觉升级与服务商预设 ─────────────────
        ["通义千问（DashScope）"] = "Qwen (DashScope)",
        ["硅基流动（SiliconFlow）"] = "SiliconFlow",
        ["Ollama（本机）"] = "Ollama (Local)",
        ["常用服务商预设"] = "Provider presets",
        ["快速填充 ▾"] = "Quick fill ▾",
        ["一键填入服务地址与推荐模型；独立 API Key 需自行填写。"] = "Fill Base URL and recommended model in one click; enter your independent API key separately.",
        ["已填入 {0} 预设，请补充 API Key 后保存。"] = "Filled {0} preset. Enter your API key and save to apply.",
        ["已填入 {0} 预设，请补充独立 API Key 后保存。"] = "Filled {0} preset. Enter your independent API key and save to apply.",
        ["显示"] = "Show",
        ["隐藏"] = "Hide",
        ["留空则自动保存到系统临时目录，重启后可随时清理。"] = "Leave blank to save in the system temp folder, which can be cleared anytime.",
        ["登录 Windows 时自动启动到系统托盘。"] = "Start automatically in the system tray when signing in to Windows.",
        ["还没有自定义词汇"] = "No custom vocabulary yet",
        ["添加专有名词或人名后，离线识别与后处理会优先匹配你的写法。"] = "Add names or terminology so offline recognition and replacement prefer your spelling.",

        // ── 低延迟开麦与连续听写快速响应 ─────────────────────────
        ["连续听写快速响应"] = "Fast consecutive dictation",
        ["听写结束后 15 秒内保持麦克风待命（绝不缓存音频），减少连续说话时开头漏字；期间系统托盘麦克风图标会短暂停留，超时或锁屏自动释放。"] =
            "Keep the microphone ready for 15 s after dictation (no audio is buffered) to avoid clipping opening syllables. The system tray mic icon stays briefly and releases on timeout or lock.",
        ["麦克风就绪提示音"] = "Microphone ready sound",
        ["麦克风真正开始收音时播放一声轻提示音，避免在启动完成前抢先开口。"] =
            "Play a soft tone once the microphone starts capturing so you don't speak too early.",

        // ── 双端体验对齐新增文案 ─────────────────────────────────
        ["搜索词汇…"] = "Search vocabulary…",
        ["导入…"] = "Import…",
        ["导出…"] = "Export…",
        ["导入自定义词汇"] = "Import Custom Vocabulary",
        ["导出自定义词汇"] = "Export Custom Vocabulary",
        ["文本或 CSV 文件 (*.txt;*.csv)|*.txt;*.csv|所有文件 (*.*)|*.*"] = "Text or CSV files (*.txt;*.csv)|*.txt;*.csv|All files (*.*)|*.*",
        ["文本文件 (*.txt)|*.txt|CSV 文件 (*.csv)|*.csv"] = "Text files (*.txt)|*.txt|CSV files (*.csv)|*.csv",
        ["文件中未找到可导入的词汇行。"] = "No importable vocabulary lines were found in the file.",
        ["已导入：新增 {0} 条、合并 {1} 条、跳过 {2} 条；点「保存并应用」生效。"] =
            "Imported: {0} added, {1} merged, {2} skipped. Click “Save & Apply” to use them.",
        ["导入失败：{0}"] = "Import failed: {0}",
        ["导出失败：{0}"] = "Export failed: {0}",
        ["再试一次"] = "Try Again",
        ["前往更换热键…"] = "Change Hotkey…",
        ["指定设备（未连接）"] = "Specific device (disconnected)",
        ["立即重启"] = "Restart Now",
        ["界面语言已保存。点击「立即重启」使全部界面文本生效。"] =
            "Interface language saved. Click “Restart Now” to apply all UI text.",
        ["纠错 API Key 无效或无权限，已使用识别原文"] = "Proofreading API key is invalid or unauthorized; used raw transcript",
        ["纠错超时，已使用识别原文"] = "Proofreading timed out; used raw transcript",
        ["纠错请求频繁受限，已使用识别原文"] = "Proofreading rate limited; used raw transcript",
        ["纠错网络连接失败，已使用识别原文"] = "Proofreading network error; used raw transcript",
        ["耗时 {0:F2} 秒"] = "Elapsed {0:F2} s",
        ["返回结果：{0}"] = "Result: {0}",
        ["设置窗口有尚未保存的更改，直接退出将丢失这些修改。确定要退出吗？"] =
            "Settings has unsaved changes that will be lost if you quit. Quit anyway?",
        ["有未保存的设置"] = "Unsaved Settings",

        // ── 双语体验补齐（标点拼接 / 引擎错误 / 测试样例） ──────────
        ["{0}（{1}）"] = "{0} ({1})",
        ["{0}（{1}，0x{2:X8}）"] = "{0} ({1}, 0x{2:X8})",
        ["{0}：{1}"] = "{0}: {1}",
        ["呃，这个功能和并之后应该可以用了吧"] =
            "Um, once this feature is, uh, merjed, it should work right",
        ["不好意思，这个需求因为接口联调卡住了，估计得推迟两天才能上线。"] =
            "Sorry, this feature is blocked by API integration and will probably slip by two days before launch.",
        ["翻译成自然地道的英文"] =
            "Rewrite this in a concise, polite tone for a status update",
        ["周五下午三点你有空一起过一下上线清单吗？"] =
            "Are you free Friday at 3 PM to walk through the release checklist together?",
        ["帮我回一下，周五下午没空，改周四上午可以"] =
            "Reply that I'm not free Friday afternoon, but Thursday morning works",
        ["am.mvn 解析失败或均值/方差维度不一致: {0}"] =
            "Failed to parse am.mvn or mismatched mean/variance dimensions: {0}",
        ["tokens.json 格式不是字符串数组: {0}"] =
            "tokens.json is not a valid JSON string array: {0}",
        ["模型参数不自洽，请检查侧载模型的 config.yaml 与 am.mvn: {0}"] =
            "Inconsistent model parameters; check config.yaml and am.mvn: {0}",
        ["模型参数不自洽，请检查侧载模型的 config.yaml: fs={0}，但采集链路固定 {1}"] =
            "Inconsistent model parameters in config.yaml: fs={0}, but audio capture requires {1} Hz",
        ["lfr_m({0}) × n_mels({1}) = {2}，但 am.mvn 维度为 means={3} vars={4}"] =
            "lfr_m({0}) × n_mels({1}) = {2}, but am.mvn has means={3} and vars={4}",
        ["tokens.json 词表为空或只有 1 个 token"] =
            "tokens.json vocabulary is empty or contains only 1 token",
        ["模型 I/O 与 SenseVoice-Small 契约不符：期望输入 [{0}] 输出 [{1}]，实际输入 [{2}] 输出 [{3}]"] =
            "Model I/O does not match the SenseVoice-Small contract: expected inputs [{0}] and outputs [{1}], got inputs [{2}] and outputs [{3}]",
        ["推理输出缺失 ctc_logits/encoder_out_lens"] =
            "Inference output is missing ctc_logits or encoder_out_lens",
        ["模型输出 vocab 维度({0}) 与词表大小({1}) 不一致"] =
            "Model output vocab dimension ({0}) does not match vocabulary size ({1})",
        ["语音输入状态指示"] = "Voice typing status indicator",
        ["试说输入框"] = "Practice dictation box",
        ["点击此处开始试说…"] = "Click here and start speaking…",
        ["模型下载进度"] = "Model download progress",
        ["实时音量"] = "Live volume level",
        // ── 5 步引导、方案 A、术语统一与卡片/历史增强 ────────────
        ["10 分钟"] = "10 min",
        ["30 分钟"] = "30 min",
        ["5 分钟"] = "5 min",
        ["AI 增强"] = "AI Enhancement",
        ["AI 增强（改写 · 回复 · 智能校对）"] = "AI Enhancement (Rewrite · Reply · AI Proofreading)",
        ["一键填入服务地址与推荐模型；本机回环地址（localhost / 127.0.0.1）可留空 API Key。"] = "Fill Base URL and recommended model in one click; API key can be left blank for localhost / 127.0.0.1.",
        ["使用独立 DPAPI 密钥槽加密保存，与智能校对互不干扰。"] = "Encrypted with Windows DPAPI in an independent slot separate from AI Proofreading.",
        ["保存并下一步"] = "Save & Next",
        ["保存并关闭"] = "Save & Close",
        ["关闭窗口前是否保存更改？"] = "Save your changes before closing?",
        ["兼容 OpenAI 的 API 地址（同样可供「改写与回复」复用）。"] = "OpenAI-compatible Base URL (also reusable by Rewrite & Reply).",
        ["前往「智能校对」页配置服务商"] = "Configure Provider in AI Proofreading",
        ["可编辑的文字原地替换（可 Ctrl+Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。引导中即可一键配置 AI 服务，开箱畅享「听写 · 改写 · 回复」完整体验；之后随时可从托盘菜单的「使用引导...」再次打开。"] = "Editable text is replaced in place (single-step Ctrl+Z undo); read-only or unconfirmed text and all replies appear in a result card staged to the clipboard. Set up an AI provider right in this guide to enjoy the full Dictate · Rewrite · Reply experience out of the box. You can reopen this guide anytime from “Setup Guide…” in the tray menu.",
        ["同时开启日常听写「智能校对」（自动修正同音别字与专有名词）"] = "Also enable daily “AI Proofreading” (auto-fix homophones and proper nouns)",
        ["启用「改写与回复」（选中文字说怎么改 / 提问出回复）"] = "Enable “Rewrite & Reply” (select text to rewrite or ask for a reply)",
        ["启用日常自动智能校对（LLM）"] = "Enable daily automatic AI Proofreading (LLM)",
        ["启用智能校对时必须填写模型名称。"] = "Model name is required when AI Proofreading is enabled.",
        ["复制"] = "Copy",
        ["密钥由 Windows 加密保存；本机 localhost 服务可留空。"] = "Encrypted by Windows DPAPI; may be left blank for local localhost services.",
        ["尚未配置智能校对服务商"] = "AI Proofreading provider not configured yet",
        ["已填入 {0} 预设（本机服务免填 API Key），点击「保存并应用」生效。"] = "Filled {0} preset (no API key needed for local service). Click “Save & Apply” to take effect.",
        ["常驻（0）"] = "Always On (0)",
        ["打开 GitHub 项目主页"] = "Open GitHub Repository",
        ["支持关闭日常「智能校对」仅单独启用改写与回复；独立密钥单独加密保存。"] = "Works even when daily AI Proofreading is off; independent keys are encrypted separately.",
        ["放弃更改"] = "Discard Changes",
        ["数值越低，校对结果越稳定。"] = "Lower values produce more consistent proofreading results.",
        ["智能校对"] = "AI Proofreading",
        ["智能校对与 AI 服务商"] = "AI Proofreading & Provider",
        ["智能校对（在设置中配置）"] = "AI Proofreading (configure in Settings)",
        ["智能校对（记录中）"] = "AI Proofreading (logging)",
        ["暂时跳过（先用本地离线听写）"] = "Skip for Now (Offline Dictation Only)",
        ["本地优先的离线语音输入工具：支持离线听写、改写与回复，录音与识别完全在本机完成，绝不上传音频。"] = "Local-first offline voice typing tool supporting dictation, Rewrite & Reply. Audio recording and speech recognition stay completely on your device.",
        ["本机服务可留空"] = "Optional for local services",
        ["校对中…"] = "Proofreading…",
        ["检测到本机服务地址（localhost / 127.0.0.1），无需填写 API Key。"] = "Local service detected (localhost / 127.0.0.1) — no API key required.",
        ["正在保存 AI 配置…"] = "Saving AI configuration…",
        ["正在测试连接…"] = "Testing connection…",
        ["测试连接"] = "Test Connection",
        ["添加为词汇…"] = "Add to Vocabulary…",
        ["用兼容 OpenAI 的接口在听写上屏前修正同音错字与口语填充词。"] = "Use an OpenAI-compatible API to fix homophones and filler words before inserting dictated text.",
        ["设为 0 时保持模型常驻（约 510 MB，按热键零等待）；内存紧张可设为 5、10 或 30 分钟自动卸载。"] = "Set to 0 to keep the model resident (~510 MB, zero wait on hotkey). Set 5, 10, or 30 minutes to unload when idle on memory-constrained PCs.",
        ["请先在「智能校对」页填写 API Key，或切换为「完全独立配置」。"] = "Enter the API key in AI Proofreading, or switch to Independent configuration.",
        ["请先在「智能校对」页填写模型名称，或选择「同服务商，仅换用更强模型」。"] = "Enter a model name in AI Proofreading, or choose “Same provider, stronger model”.",
        ["请先在「智能校对」页配置服务地址，或切换为「完全独立配置」。"] = "Configure the Base URL in AI Proofreading, or switch to Independent configuration.",
        ["请先填写服务地址（Base URL）。"] = "Enter a Base URL first.",
        ["请先选择预设或填写 Base URL。"] = "Select a preset or enter a Base URL first.",
        ["请填写 API Key（本机 localhost 服务可留空）。"] = "Enter an API key (may be blank for localhost).",
        ["趁语音模型在后台准备期间，可选配好一个 OpenAI 兼容服务商，走完引导即可畅享改写、回复与日常智能校对。暂时不配也可以直接跳过，先用离线听写。"] = "While the speech model prepares in the background, you can set up an OpenAI-compatible provider to unlock Rewrite, Reply, and daily AI Proofreading right away — or skip for now and use offline dictation.",
        ["连接失败：{0}"] = "Connection failed: {0}",
        ["连接测试失败：{0}"] = "Connection test failed: {0}",
        ["连接测试成功，配置可用。"] = "Connection test succeeded; configuration is ready.",
        ["选一条最近结果，可选划选被认错的部分，直接填上正确写法即可添加。"] = "Pick a recent result, optionally highlight the misrecognized part, and enter the correct spelling to add.",
        ["选择「放弃更改」将恢复为当前已生效的配置，不保留未保存草稿。"] = "Choosing “Discard Changes” reverts controls to the currently active configuration without keeping unsaved drafts.",
        ["选择常用服务商预设："] = "Choose a provider preset:",
        ["配置主 AI 服务商与日常自动校对：仅发送识别后的文字，不发送音频。即使关闭日常自动校对，此处服务商仍可供「改写与回复」复用。"] = "Configure your primary AI provider and daily automatic proofreading. Only recognized text is sent, never audio. Your provider can still be reused by Rewrite & Reply even when daily proofreading is off.",
        ["限制单次校对响应的长度。"] = "Limit the length of a single proofreading response.",
        ["（可选，在上面选中错词片段）"] = "(optional — select misrecognized text above)",

    };

    /// <summary>英文单复数文案表（供 <see cref="P"/> 使用）。</summary>
    private static readonly Dictionary<string, (string Singular, string Plural)> EnglishPluralTable = new()
    {
        ["{0} 字"] = ("{0} char", "{0} chars"),
        ["已选 {0} 字"] = ("Selected {0} char", "Selected {0} chars"),
        ["已选 {0} 字 ·「{1}」"] = ("Selected {0} char · “{1}”", "Selected {0} chars · “{1}”"),
        ["已选 {0} 字 · 只读"] = ("Selected {0} char · Read-only", "Selected {0} chars · Read-only"),
        ["已选 {0} 字 · 只读 ·「{1}」"] = ("Selected {0} char · Read-only · “{1}”", "Selected {0} chars · Read-only · “{1}”"),
        ["录音中 · 已选 {0} 字 · 保留原文"] = ("Recording · {0} char · Keep original", "Recording · {0} chars · Keep original"),
        ["已导出 {0} 条词汇。"] = ("Exported {0} vocabulary entry.", "Exported {0} vocabulary entries."),
        ["{0} 已自动重试 {1} 次仍未成功，请检查网络后手动重试。"] = (
            "{0} Automatic retry failed {1} time. Check your network, then retry manually.",
            "{0} Automatic retries failed {1} times. Check your network, then retry manually."
        ),
    };
}
