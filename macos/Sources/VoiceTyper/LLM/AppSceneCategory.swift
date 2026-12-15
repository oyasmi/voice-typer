import Foundation

/// 零隐私粗粒度应用语境分类：
/// 仅依据前台应用的静态 `bundleIdentifier` 映射为 4 类粗粒度标签，绝不读取窗口标题、
/// 浏览器 URL、光标周围文本或剪贴板内容，也不发送真实 Bundle ID 给云端服务。
enum AppSceneCategory: String, Sendable, Equatable {
    case general
    case code
    case chat
    case document

    /// 供 `<scene>` 协议标签使用；`.general` 返回 nil，保持通用请求与既有形态逐字节一致。
    var promptTag: String? {
        switch self {
        case .general: return nil
        case .code, .chat, .document: return rawValue
        }
    }

    private static let codeBundleIDs: Set<String> = [
        "com.microsoft.vscode",
        "com.microsoft.vscodeinsiders",
        "com.todesktop.230313mzl4w4u92", // Cursor
        "com.apple.dt.xcode",
        "com.apple.terminal",
        "com.googlecode.iterm2",
        "dev.warp.warp-stable",
        "dev.warp.warp-preview",
        "com.mitchellh.ghostty",
        "org.alacritty",
        "net.kovidgoyal.kitty",
        "com.github.wez.wezterm",
        "dev.zed.zed",
        "dev.zed.zed-preview",
        "com.sublimetext.4",
        "com.sublimetext.3",
        "com.exafunction.windsurf",
        "com.panic.nova",
        "com.trae.app",
        "com.google.android.studio",
    ]

    private static let chatBundleIDs: Set<String> = [
        "com.tencent.xinwechat",
        "com.tencent.qq",
        "com.tencent.weworkmac",
        "com.alibaba.dingtalkmac",
        "com.electron.lark",
        "com.bytedance.feishu",
        "com.larksuite.larkapp",
        "com.tinyspeck.slackmacgap",
        "com.hnc.discord",
        "ru.keepcoder.telegram",
        "org.telegram.desktop",
        "com.apple.mobilesms",
        "net.whatsapp.whatsapp",
        "com.microsoft.teams2",
        "com.microsoft.teams",
    ]

    private static let documentBundleIDs: Set<String> = [
        "com.apple.notes",
        "com.apple.iwork.pages",
        "com.apple.mail",
        "com.apple.textedit",
        "notion.id",
        "md.obsidian",
        "net.shinyfrog.bear",
        "com.lukilabs.lukiapp", // Craft
        "abnerworks.typora",
        "com.microsoft.word",
        "com.microsoft.outlook",
        "com.microsoft.onenote.mac",
        "com.kingsoft.wpsoffice.mac",
        "com.ulyssesapp.mac",
        "pro.writer.mac",
    ]

    static func from(bundleIdentifier: String?) -> AppSceneCategory {
        guard let raw = bundleIdentifier?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty else {
            return .general
        }
        let id = raw.lowercased()
        if codeBundleIDs.contains(id) || id.hasPrefix("com.jetbrains.") {
            return .code
        }
        if chatBundleIDs.contains(id) {
            return .chat
        }
        if documentBundleIDs.contains(id) {
            return .document
        }
        return .general
    }
}
