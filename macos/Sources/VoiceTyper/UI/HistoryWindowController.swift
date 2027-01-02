import AppKit
import Foundation

/// 独立「最近结果」全文查看窗口（内存 20 条，支持全文阅读、复制单条、全部复制、一键添加为词汇与清空；对齐 Windows `RecognitionHistoryForm`）。
@MainActor
final class HistoryWindowController: NSWindowController, NSTableViewDataSource, NSTableViewDelegate {
    private let history: DictationHistory
    private let onCopy: (String) -> Void
    private let onAddVocabulary: ((DictationHistory.Entry) -> Void)?
    private var snapshot: [DictationHistory.Entry] = []

    private let tableView = NSTableView()
    private let textView = NSTextView()
    private let statusLabel = NSTextField(labelWithString: "")
    private let copySelectedButton = NSButton(title: "", target: nil, action: nil)
    private let addVocabularyButton = NSButton(title: "", target: nil, action: nil)
    private let copyAllButton = NSButton(title: "", target: nil, action: nil)
    private let clearButton = NSButton(title: "", target: nil, action: nil)

    private static let timeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "MM-dd HH:mm:ss"
        return f
    }()

    init(
        history: DictationHistory,
        onCopy: @escaping (String) -> Void,
        onAddVocabulary: ((DictationHistory.Entry) -> Void)? = nil
    ) {
        self.history = history
        self.onCopy = onCopy
        self.onAddVocabulary = onAddVocabulary
        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 640, height: 500),
            styleMask: [.titled, .closable, .resizable, .miniaturizable],
            backing: .buffered,
            defer: false
        )
        win.title = L("最近结果")
        win.minSize = NSSize(width: 480, height: 340)
        // 由 AppCoordinator 长期持有并在关闭后复用，避免 AppKit 默认释放导致重开崩溃。
        win.isReleasedWhenClosed = false
        win.center()
        super.init(window: win)
        buildUI(in: win)
        reloadEntries()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    func present() {
        reloadEntries()
        NSApp.activate(ignoringOtherApps: true)
        showWindow(nil)
        window?.makeKeyAndOrderFront(nil)
    }

    func reloadEntries() {
        let selectedID: UUID? = (tableView.selectedRow >= 0 && tableView.selectedRow < snapshot.count)
            ? snapshot[tableView.selectedRow].id
            : nil
        snapshot = history.entries
        tableView.reloadData()
        if let selectedID, let idx = snapshot.firstIndex(where: { $0.id == selectedID }) {
            tableView.selectRowIndexes(IndexSet(integer: idx), byExtendingSelection: false)
        } else if !snapshot.isEmpty {
            tableView.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
        }
        updateDetail()
    }

    private func buildUI(in win: NSWindow) {
        let root = NSView()
        win.contentView = root

        let hint = NSTextField(labelWithString: LF("最近 %d 条，新到旧排列；仅保存在内存中，退出即清除。", DictationHistory.capacity))
        hint.font = .systemFont(ofSize: 12)
        hint.textColor = .secondaryLabelColor
        hint.translatesAutoresizingMaskIntoConstraints = false

        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("entry"))
        column.resizingMask = .autoresizingMask
        tableView.addTableColumn(column)
        tableView.columnAutoresizingStyle = .uniformColumnAutoresizingStyle
        tableView.sizeLastColumnToFit()
        tableView.headerView = nil
        tableView.rowHeight = 26
        tableView.usesAlternatingRowBackgroundColors = true
        tableView.dataSource = self
        tableView.delegate = self

        let listScroll = NSScrollView()
        listScroll.documentView = tableView
        listScroll.hasVerticalScroller = true
        listScroll.borderType = .bezelBorder
        listScroll.translatesAutoresizingMaskIntoConstraints = false

        textView.isEditable = false
        textView.isSelectable = true
        textView.font = .systemFont(ofSize: 13)
        textView.textContainerInset = NSSize(width: 8, height: 8)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.minSize = NSSize(width: 0, height: 0)
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = true
        textView.textContainer?.containerSize = NSSize(width: 0, height: CGFloat.greatestFiniteMagnitude)

        let detailScroll = NSScrollView()
        detailScroll.documentView = textView
        detailScroll.hasVerticalScroller = true
        detailScroll.hasHorizontalScroller = false
        detailScroll.borderType = .bezelBorder
        detailScroll.translatesAutoresizingMaskIntoConstraints = false

        copySelectedButton.title = L("复制所选条目")
        copySelectedButton.bezelStyle = .rounded
        copySelectedButton.keyEquivalent = "\r"
        copySelectedButton.target = self
        copySelectedButton.action = #selector(handleCopySelected)

        addVocabularyButton.title = L("添加为词汇…")
        addVocabularyButton.bezelStyle = .rounded
        addVocabularyButton.target = self
        addVocabularyButton.action = #selector(handleAddVocabulary)

        copyAllButton.title = L("全部复制（旧到新）")
        copyAllButton.bezelStyle = .rounded
        copyAllButton.target = self
        copyAllButton.action = #selector(handleCopyAll)

        clearButton.title = L("清空最近结果")
        clearButton.bezelStyle = .rounded
        clearButton.target = self
        clearButton.action = #selector(handleClear)

        statusLabel.font = .systemFont(ofSize: 12)
        statusLabel.textColor = .secondaryLabelColor
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        let buttonStack = NSStackView(views: [copySelectedButton, addVocabularyButton, copyAllButton, clearButton, NSView(), statusLabel])
        buttonStack.orientation = .horizontal
        buttonStack.spacing = 8
        buttonStack.translatesAutoresizingMaskIntoConstraints = false

        root.addSubview(hint)
        root.addSubview(listScroll)
        root.addSubview(detailScroll)
        root.addSubview(buttonStack)

        NSLayoutConstraint.activate([
            hint.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            hint.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            hint.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),

            listScroll.topAnchor.constraint(equalTo: hint.bottomAnchor, constant: 8),
            listScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            listScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            listScroll.heightAnchor.constraint(equalTo: detailScroll.heightAnchor, multiplier: 0.85),

            detailScroll.topAnchor.constraint(equalTo: listScroll.bottomAnchor, constant: 10),
            detailScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            detailScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),

            buttonStack.topAnchor.constraint(equalTo: detailScroll.bottomAnchor, constant: 12),
            buttonStack.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            buttonStack.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            buttonStack.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -14),
        ])
    }

    func numberOfRows(in tableView: NSTableView) -> Int { snapshot.count }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard row >= 0, row < snapshot.count else { return nil }
        let entry = snapshot[row]
        let id = NSUserInterfaceItemIdentifier("HistoryCell")
        let cell = (tableView.makeView(withIdentifier: id, owner: self) as? NSTableCellView) ?? {
            let v = NSTableCellView()
            v.identifier = id
            let tf = NSTextField(labelWithString: "")
            tf.lineBreakMode = .byTruncatingTail
            tf.font = .systemFont(ofSize: 12.5)
            tf.translatesAutoresizingMaskIntoConstraints = false
            v.addSubview(tf)
            v.textField = tf
            NSLayoutConstraint.activate([
                tf.leadingAnchor.constraint(equalTo: v.leadingAnchor, constant: 6),
                tf.trailingAnchor.constraint(equalTo: v.trailingAnchor, constant: -6),
                tf.centerYAnchor.constraint(equalTo: v.centerYAnchor),
            ])
            return v
        }()
        cell.textField?.stringValue = "\(Self.timeFormatter.string(from: entry.createdAt))  \(DictationHistory.menuTitle(for: entry))"
        return cell
    }

    func tableViewSelectionDidChange(_ notification: Notification) {
        updateDetail()
    }

    private func updateDetail() {
        let row = tableView.selectedRow
        if row >= 0, row < snapshot.count {
            textView.string = snapshot[row].text
            copySelectedButton.isEnabled = true
            addVocabularyButton.isEnabled = true
        } else {
            textView.string = ""
            copySelectedButton.isEnabled = false
            addVocabularyButton.isEnabled = false
        }
        copyAllButton.isEnabled = !snapshot.isEmpty
        clearButton.isEnabled = !snapshot.isEmpty
        statusLabel.stringValue = snapshot.isEmpty ? L("暂无识别记录") : ""
    }

    @objc private func handleCopySelected() {
        let row = tableView.selectedRow
        guard row >= 0, row < snapshot.count else { return }
        onCopy(snapshot[row].text)
        statusLabel.stringValue = L("已复制")
    }

    @objc private func handleAddVocabulary() {
        let row = tableView.selectedRow
        guard row >= 0, row < snapshot.count else { return }
        onAddVocabulary?(snapshot[row])
    }

    @objc private func handleCopyAll() {
        let all = history.allText()
        guard !all.isEmpty else { return }
        onCopy(all)
        statusLabel.stringValue = L("已复制")
    }

    @objc private func handleClear() {
        history.clear()
        reloadEntries()
    }
}
