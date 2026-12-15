import Foundation

/// 最近的听写结果，只保存在内存里：退出即清，不落盘、不进日志。
///
/// 存在的意义：Esc 取消、焦点变化、插入失败、识别超时，用户说过的话不能就此找不回来。
@MainActor
final class DictationHistory {
    enum Source: Equatable, Sendable {
        case dictate
        case rewrite
        case reply
        case generate
    }

    enum Kind: Equatable, Sendable {
        case inserted
        case resultCard
        case copiedFocusChanged
        case copiedInsertFailed
        case cancelled
        case partialAfterTimeout
        case partialAfterFailure
    }

    struct Entry: Identifiable, Equatable {
        let id: UUID
        let text: String
        let createdAt: Date
        let kind: Kind
        let source: Source

        init(id: UUID, text: String, createdAt: Date, kind: Kind, source: Source = .dictate) {
            self.id = id
            self.text = text
            self.createdAt = createdAt
            self.kind = kind
            self.source = source
        }
    }

    static let capacity = 20

    /// 菜单里条目标题保留的字符数。
    private static let menuTitleLimit = 30

    /// 新的在前。
    private(set) var entries: [Entry] = []
    var onChange: (() -> Void)?

    /// 空白文本忽略；与最新一条文本相同时只更新 kind、source 与时间，避免重复条目。
    func record(_ text: String, kind: Kind, source: Source = .dictate, now: Date = Date()) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        if let latest = entries.first, latest.text == text {
            entries[0] = Entry(id: latest.id, text: text, createdAt: now, kind: kind, source: source)
        } else {
            entries.insert(Entry(id: UUID(), text: text, createdAt: now, kind: kind, source: source), at: 0)
            if entries.count > Self.capacity {
                entries.removeLast(entries.count - Self.capacity)
            }
        }
        onChange?()
    }

    func clear() {
        guard !entries.isEmpty else { return }
        entries.removeAll()
        onChange?()
    }

    /// 按时间正序（旧到新）拼接全部正文，不含时间戳与标签（对齐 Windows `RecognitionHistory.AllText`）。
    func allText() -> String {
        entries.reversed().map(\.text).joined(separator: "\n")
    }

    // MARK: - 菜单展示

    /// 来源标签：区分听写 / 改写 / 回复 / 生成。
    static func sourceLabel(for source: Source) -> String {
        switch source {
        case .dictate: return L("听写")
        case .rewrite: return L("改写")
        case .reply: return L("回复")
        case .generate: return L("生成")
        }
    }

    /// 非正常输入的条目带后缀，一眼分清「已经输入过」还是「结果卡片 / 需要手动粘贴」。
    static func suffix(for kind: Kind) -> String? {
        switch kind {
        case .inserted: return nil
        case .resultCard: return L("（结果卡片）")
        case .copiedFocusChanged, .copiedInsertFailed: return L("（未输入）")
        case .cancelled: return L("（已取消）")
        case .partialAfterTimeout, .partialAfterFailure: return L("（部分）")
        }
    }

    /// 菜单标题：`[来源] 正文`（换行替换为空格，前 30 个字符，超出加 `…`），再接状态后缀。
    /// 刻意不设 toolTip：完整文本不应该因为悬停而被展示在菜单之外。
    static func menuTitle(for entry: Entry) -> String {
        let flattened = entry.text
            .components(separatedBy: .newlines)
            .joined(separator: " ")
            .trimmingCharacters(in: .whitespaces)
        let characters = Array(flattened)
        let body = characters.count > menuTitleLimit
            ? String(characters.prefix(menuTitleLimit)) + "…"
            : flattened
        let tagged = "[\(sourceLabel(for: entry.source))] \(body)"
        guard let suffix = suffix(for: entry.kind) else { return tagged }
        // 中文后缀紧贴正文；英文后缀前留一个空格。
        return tagged + (L10n.current == .en ? " " : "") + suffix
    }
}
