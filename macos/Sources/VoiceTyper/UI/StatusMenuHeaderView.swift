import AppKit

/// 菜单栏下拉菜单顶部的自定义状态视图（挂在首个 NSMenuItem.view 上）。
/// 两行布局：状态点 + 应用名·状态；副行显示热键与本地识别引擎状态。不可点击。
@MainActor
final class StatusMenuHeaderView: NSView {
    private let dotView = NSView()
    private let titleLabel = NSTextField(labelWithString: AppConstants.appName)
    private let subtitleLabel = NSTextField(wrappingLabelWithString: "")
    /// 第三行：安全输入等需要用户知道的说明。无内容时隐藏，高度自动收回到两行。
    private let warningLabel = NSTextField(wrappingLabelWithString: "")
    private let textStack = NSStackView()

    private static let minWidth: CGFloat = 280
    private static let minHeight: CGFloat = 54
    private static let verticalPadding: CGFloat = 10

    init() {
        super.init(frame: NSRect(x: 0, y: 0, width: Self.minWidth, height: Self.minHeight))
        autoresizingMask = [.width]
        buildUI()
    }

    required init?(coder: NSCoder) { fatalError() }

    private func buildUI() {
        let textMaxWidth = Self.minWidth - 15 - 8 - 9 - 14

        dotView.translatesAutoresizingMaskIntoConstraints = false
        dotView.wantsLayer = true
        dotView.layer?.cornerRadius = 4
        dotView.layer?.backgroundColor = NSColor.secondaryLabelColor.cgColor

        titleLabel.font = .systemFont(ofSize: 13, weight: .semibold)
        titleLabel.textColor = .labelColor
        titleLabel.lineBreakMode = .byTruncatingTail

        subtitleLabel.font = .systemFont(ofSize: 11, weight: .regular)
        subtitleLabel.textColor = .secondaryLabelColor
        subtitleLabel.maximumNumberOfLines = 2
        subtitleLabel.lineBreakMode = .byWordWrapping
        subtitleLabel.preferredMaxLayoutWidth = textMaxWidth

        warningLabel.font = .systemFont(ofSize: 11, weight: .regular)
        warningLabel.textColor = .systemOrange
        warningLabel.maximumNumberOfLines = 0
        warningLabel.lineBreakMode = .byWordWrapping
        warningLabel.preferredMaxLayoutWidth = textMaxWidth
        warningLabel.isHidden = true

        textStack.setViews([titleLabel, subtitleLabel, warningLabel], in: .leading)
        textStack.orientation = .vertical
        textStack.alignment = .leading
        textStack.spacing = 3
        textStack.detachesHiddenViews = true
        textStack.translatesAutoresizingMaskIntoConstraints = false

        addSubview(dotView)
        addSubview(textStack)

        NSLayoutConstraint.activate([
            dotView.widthAnchor.constraint(equalToConstant: 8),
            dotView.heightAnchor.constraint(equalToConstant: 8),
            dotView.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 15),
            // 状态点对齐首行标题中线，避免多行副标题/警告展开时圆点悬空在中部。
            dotView.centerYAnchor.constraint(equalTo: titleLabel.centerYAnchor),

            textStack.leadingAnchor.constraint(equalTo: dotView.trailingAnchor, constant: 9),
            textStack.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -14),
            textStack.topAnchor.constraint(equalTo: topAnchor, constant: Self.verticalPadding),
            textStack.bottomAnchor.constraint(lessThanOrEqualTo: bottomAnchor, constant: -Self.verticalPadding),
        ])
    }

    /// 设置或清除第三行说明，并动态重算视图高度避免文字被裁切。
    func setWarning(_ text: String?) {
        let hasWarning = !(text ?? "").isEmpty
        warningLabel.stringValue = text ?? ""
        warningLabel.isHidden = !hasWarning
        updatePreferredSize()
    }

    func update(state: AppState, hotkeyDisplay: String, engineStatus: String) {
        titleLabel.stringValue = "\(AppConstants.appName) · \(state.menuTitle)"
        subtitleLabel.stringValue = "\(hotkeyDisplay) · \(engineStatus)"
        dotView.layer?.backgroundColor = Self.dotColor(for: state).cgColor
        updatePreferredSize()
    }

    private func updatePreferredSize() {
        let width = max(frame.width, Self.minWidth)
        let textWidth = max(160, width - 15 - 8 - 9 - 14)
        subtitleLabel.preferredMaxLayoutWidth = textWidth
        warningLabel.preferredMaxLayoutWidth = textWidth
        layoutSubtreeIfNeeded()
        let contentHeight = ceil(textStack.fittingSize.height) + Self.verticalPadding * 2
        let targetHeight = max(Self.minHeight, contentHeight)
        if abs(frame.height - targetHeight) > 0.5 || abs(frame.width - width) > 0.5 {
            setFrameSize(NSSize(width: width, height: targetHeight))
        }
    }

    private static func dotColor(for state: AppState) -> NSColor {
        switch state {
        case .idle:
            return .systemGreen
        case .recording:
            return .systemRed
        case .recognizing:
            return .systemOrange
        case .inserting:
            return .systemBlue
        case .modelLoading, .downloadingModel:
            return .systemYellow
        case .setupRequired, .modelMissing:
            return .systemOrange
        case .paused:
            return .secondaryLabelColor
        case .error:
            return .systemRed
        case .booting:
            return .secondaryLabelColor
        }
    }
}
