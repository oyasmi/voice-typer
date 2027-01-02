import AppKit
import SwiftUI

/// 提示框里的一个按钮。用普通值而不是 `@ViewBuilder` 泛型参数，省掉"这次到底传没传
/// 按钮"的类型体操，调用处也更好读。
struct OnboardingCalloutAction: Identifiable {
    let id = UUID()
    let title: String
    var isProminent: Bool = false
    let run: () -> Void
}

/// 首启引导。五步：欢迎 → 系统权限 → 语音模型 → AI 增强 → 试一试。
///
/// 最后一步是重点：让用户在**引导窗口自己的输入框里**真正完成一次听写。
/// 只有这一步能同时验证「热键 → 麦克风 → 识别 → 文本插入」四个环节，
/// 并在失败时告诉用户断在哪里——而不是等用户回到自己的工作场景里撞上"按了没反应"。
struct OnboardingView: View {
    @Bindable var vm: OnboardingViewModel
    @FocusState private var trialFieldFocused: Bool
    @State private var showAIAPIKey = false

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            ScrollView {
                content
                    .padding(.horizontal, 28)
                    .padding(.vertical, 20)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            Divider()
            footer
        }
        .onChange(of: vm.step) { _, newStep in
            trialFieldFocused = (newStep == .trial)
        }
        // 用户可能在模型还没下载完时就翻到了「试一试」：那时输入框是禁用的，聚焦不会生效。
        // 等它真正可用了再补一次聚焦，省掉一次"为什么打不进去"的困惑。
        .onChange(of: vm.canRunTrial) { _, ready in
            if ready, vm.step == .trial {
                trialFieldFocused = true
            }
        }
    }

    // MARK: - 头部 / 底部

    private var header: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text("\(AppConstants.appName) · \(vm.step.title)")
                    .font(.system(size: 15, weight: .semibold))
                Text(LF("第 %d 步 / 共 %d 步", vm.step.rawValue + 1, OnboardingStep.allCases.count))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button {
                vm.onSelectInterfaceLanguage?(L10n.current == .zh ? .en : .zh)
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: "globe")
                    Text(L10n.current == .zh ? "English" : "中文")
                }
                .font(.caption)
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
            .help(L("切换界面语言并立即重启"))
            .accessibilityLabel(L("界面语言"))
            HStack(spacing: 6) {
                ForEach(OnboardingStep.allCases, id: \.rawValue) { step in
                    Circle()
                        .fill(step.rawValue <= vm.step.rawValue ? Color.accentColor : Color.secondary.opacity(0.3))
                        .frame(width: 7, height: 7)
                }
            }
            .accessibilityHidden(true)
        }
        .padding(.horizontal, 24)
        .padding(.vertical, 14)
    }

    @ViewBuilder
    private var footer: some View {
        HStack {
            if vm.canGoBack {
                Button(L("上一步")) { vm.goBack() }
                    .disabled(vm.aiSaving)
            }
            Spacer()
            if vm.step == .trial, case .succeeded = vm.trial {
                Button(L("完成")) { vm.finish() }
                    .buttonStyle(.borderedProminent)
                    .keyboardShortcut(.defaultAction)
            } else if vm.step == .trial {
                // 试用没成功也允许离开：引导不该把人困住。用「先跳过」而不是「完成」，
                // 措辞上明确这次没验证通过。
                Button(vm.primaryActionTitle) { vm.goForward() }
                    .buttonStyle(.bordered)
            } else if vm.step == .aiSetup {
                if vm.hasValidAIConfigInput {
                    Button(vm.primaryActionTitle) { vm.goForward() }
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                        .disabled(vm.aiSaving)
                } else {
                    Button(vm.primaryActionTitle) { vm.goForward() }
                        .buttonStyle(.bordered)
                        .disabled(vm.aiSaving)
                }
            } else {
                Button(vm.primaryActionTitle) { vm.goForward() }
                    .buttonStyle(.borderedProminent)
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(.horizontal, 24)
        .padding(.vertical, 14)
    }

    @ViewBuilder
    private var content: some View {
        switch vm.step {
        case .welcome: welcomeStep
        case .permissions: permissionsStep
        case .model: modelStep
        case .aiSetup: aiSetupStep
        case .trial: trialStep
        }
    }

    // MARK: - ① 欢迎

    private var welcomeStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .center, spacing: 14) {
                if let icon = NSApp?.applicationIconImage {
                    Image(nsImage: icon)
                        .resizable()
                        .interpolation(.high)
                        .frame(width: 54, height: 54)
                        .accessibilityHidden(true)
                }
                VStack(alignment: .leading, spacing: 5) {
                    Text(L("一键三用：听写 · 改写 · 回复"))
                        .font(.system(size: 20, weight: .bold))
                        .fixedSize(horizontal: false, vertical: true)
                    Text(LF("同一个热键 %@ 搞定三种用法；语音识别完全在这台 Mac 离线完成，录音不离开设备。", vm.hotkeyDisplay))
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            VStack(spacing: 10) {
                welcomeModeCard(
                    symbol: "mic.fill",
                    tint: .green,
                    title: L("听写"),
                    badge: L("默认离线"),
                    outcome: L("插入光标处"),
                    headline: vm.hotkeyMode == .hold
                        ? LF("按住 %@ 说话，松开就上屏", vm.hotkeyDisplay)
                        : LF("按一下 %@ 说话，再按一下上屏", vm.hotkeyDisplay),
                    detail: L("没有选中文字时直接写进光标处，看到浮窗再开口；随时按 Esc 取消。")
                )
                welcomeModeCard(
                    symbol: "wand.and.stars",
                    tint: .purple,
                    title: L("改写"),
                    badge: L("可选 AI"),
                    outcome: L("可编辑处原地替换"),
                    headline: vm.hotkeyMode == .hold
                        ? L("选中文字说怎么改，松开就改好")
                        : L("选中文字说怎么改，再按一下改好"),
                    detail: L("用同一热键说出要求：翻译、润色、改语气、续写，或直接说出新内容。")
                )
                welcomeModeCard(
                    symbol: "bubble.left.and.bubble.right.fill",
                    tint: .indigo,
                    title: L("回复"),
                    badge: L("可选 AI"),
                    outcome: L("结果卡片 · 原文不动"),
                    headline: vm.hotkeyMode == .hold
                        ? L("选中文字提问或回消息，松开出回复")
                        : L("选中文字提问或回消息，再按一下出回复"),
                    detail: L("用同一热键说出想法：回答你的提问，或替你回复对方（如问代码含义、总结要点、起草邮件与消息）。")
                )
            }

            Text(L("可编辑的文字原地替换（可 ⌘Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。引导中即可一键配置 AI 服务，开箱畅享「听写 · 改写 · 回复」完整体验。"))
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            welcomeBackgroundModelBanner

            if let warning = vm.fnConflictWarning {
                calloutBox(
                    symbol: "exclamationmark.triangle.fill",
                    tint: .orange,
                    title: L("先改一个系统设置，否则按 Fn 会同时触发系统功能"),
                    detail: warning,
                    actions: [
                        OnboardingCalloutAction(title: L("打开键盘设置"), isProminent: true) {
                            vm.onOpenKeyboardSettings?()
                        },
                        OnboardingCalloutAction(title: L("已改好，重新检测")) {
                            vm.onRefreshStatus?()
                        },
                    ]
                )
            }

            if CodeSigningInfo.mayLosePermissionsOnUpdate {
                DisclosureGroup(L("关于更新后重新授权")) {
                    Text(L("这份 VoiceTyper 使用本机（ad-hoc）签名。系统的权限记录以代码签名为键，所以更新到新版本后，下一步的三项权限可能需要重新授权一次。这是未签名分发的固有限制。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.top, 4)
                }
                .font(.callout)
            }
        }
    }

    // MARK: - ② 权限

    private var permissionsStep: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(LF("已完成 %d / %d 项", vm.grantedPermissionCount, PermissionKind.allCases.count))
                    .font(.system(size: 17, weight: .semibold))
                ProgressView(
                    value: Double(vm.grantedPermissionCount),
                    total: Double(PermissionKind.allCases.count)
                )
                Text(L("三项缺一不可。点「授权」，系统会弹出授权窗口或跳到对应设置页；「输入监控」通常不会自动弹窗，需要在系统设置里手动打开开关。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            VStack(spacing: 4) {
                ForEach(PermissionKind.allCases, id: \.self) { kind in
                    PermissionRow(
                        kind: kind,
                        status: vm.permissions.status(for: kind),
                        onRequest: { vm.onRequestPermission?(kind) },
                        onOpenSystemSettings: { vm.onOpenSystemSettings?(kind) }
                    )
                    if kind != PermissionKind.allCases.last {
                        Divider()
                    }
                }
            }
            .padding(12)
            .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 10))

            HStack(spacing: 10) {
                if vm.permissions.allRequiredGranted {
                    Label(L("权限已齐全"), systemImage: "checkmark.seal.fill")
                        .foregroundStyle(.green)
                } else {
                    Text(L("授权完成后本页会自动更新；也可以手动重新检测。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                if vm.permissions.inputMonitoring != .authorized {
                    Button(L("已开启仍未生效？重启并继续引导")) {
                        vm.onRelaunchToContinueOnboarding?()
                    }
                    .controlSize(.small)
                }
                Button(L("重新检测")) { vm.onRefreshStatus?() }
            }
        }
    }

    // MARK: - ③ 模型

    private var modelStep: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(L("语音模型"))
                    .font(.system(size: 17, weight: .semibold))
                Text(L("SenseVoice-Small，约 230 MB，只需下载这一次。下载与上一步的授权是并行的，不必等它结束再去授权。完成后 VoiceTyper 完全离线可用。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            VStack(alignment: .leading, spacing: 10) {
                modelStatusCard
            }
            .padding(12)
            .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 10))
        }
    }

    @ViewBuilder
    private var modelStatusCard: some View {
        if vm.isModelReady {
            statusLine("checkmark.circle.fill", .green, L("模型已就绪"), L("离线识别引擎可以直接使用。"))
        } else if let progress = vm.downloadProgress {
            statusLine("arrow.down.circle", .accentColor, vm.downloadDetail ?? LF("正在下载 %d%%", Int(progress * 100)),
                       L("支持断点续传，取消后可以随时继续。"))
            ProgressView(value: progress)
            HStack {
                Spacer()
                Button(L("取消")) { vm.onCancelModelDownload?() }
            }
        } else if case .failed(let message) = vm.asrState {
            statusLine("exclamationmark.triangle.fill", .red, L("模型加载失败"), message)
            // 这里接的是"重新下载"而不是"重新加载"，是刻意的：`downloadAll` 会先按 sha256
            // 校验已有文件，文件完好就直接跳过、随后照样触发一次 `asrService.reload()`。
            // 于是同一个按钮既能修"文件损坏"也能修"只是加载失败"，引导里不必让用户去分辨
            // 自己遇到的是哪一种。
            trailingButton(L("重试")) { vm.onStartModelDownload?() }
        } else if let error = vm.modelDownloadError {
            statusLine("exclamationmark.triangle.fill", .red, L("下载失败"), error)
            trailingButton(L("重试下载")) { vm.onStartModelDownload?() }
        } else if vm.asrState == .modelMissing {
            statusLine("arrow.down.circle", .orange, L("尚未下载"), L("点右侧按钮开始下载。"))
            trailingButton(L("开始下载")) { vm.onStartModelDownload?() }
        } else if vm.asrState == .loading {
            HStack(alignment: .top, spacing: 10) {
                ProgressView()
                    .controlSize(.small)
                    .padding(.top, 2)
                VStack(alignment: .leading, spacing: 2) {
                    Text(L("正在加载语音模型…")).font(.subheadline.weight(.semibold))
                    Text(L("离线识别引擎正在初始化，很快就好。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer(minLength: 0)
            }
        } else {
            statusLine("clock", .secondary, L("正在准备…"), L("正在检查本地模型并加载识别引擎。"))
        }
    }

    // MARK: - ④ AI 增强

    private var aiSetupStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            VStack(alignment: .leading, spacing: 6) {
                Text(L("AI 增强（改写 · 回复 · 智能校对）"))
                    .font(.system(size: 17, weight: .semibold))
                Text(L("趁语音模型在后台准备期间，可选配好一个 OpenAI 兼容服务商，走完引导即可畅享改写、回复与日常智能校对。暂时不配也可以直接跳过，先用离线听写。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            VStack(alignment: .leading, spacing: 10) {
                Text(L("选择常用服务商预设"))
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.secondary)

                LazyVGrid(
                    columns: [GridItem(.adaptive(minimum: 112), spacing: 6)],
                    alignment: .leading,
                    spacing: 6
                ) {
                    ForEach(LLMProviderPreset.allCases) { preset in
                        let selected = vm.aiBaseURL.trimmingCharacters(in: .whitespacesAndNewlines) == preset.baseURL
                        Button(preset.displayName) {
                            vm.applyAIPreset(preset)
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .tint(selected ? .accentColor : nil)
                    }
                }

                Grid(alignment: .leading, horizontalSpacing: 10, verticalSpacing: 8) {
                    GridRow {
                        Text("Base URL")
                            .font(.callout)
                            .frame(width: 72, alignment: .leading)
                        TextField("", text: $vm.aiBaseURL, prompt: Text("https://api.openai.com/v1"))
                            .textFieldStyle(.roundedBorder)
                            .accessibilityLabel("Base URL")
                    }
                    GridRow {
                        Text("API Key")
                            .font(.callout)
                        HStack(spacing: 6) {
                            if showAIAPIKey {
                                TextField("", text: $vm.aiAPIKey, prompt: Text(vm.aiBaseURLAllowsEmptyKey ? L("本机服务可留空") : "sk-…"))
                                    .textFieldStyle(.roundedBorder)
                                    .accessibilityLabel("API Key")
                            } else {
                                SecureField("", text: $vm.aiAPIKey, prompt: Text(vm.aiBaseURLAllowsEmptyKey ? L("本机服务可留空") : "sk-…"))
                                    .textFieldStyle(.roundedBorder)
                                    .accessibilityLabel("API Key")
                            }
                            Button {
                                showAIAPIKey.toggle()
                            } label: {
                                Image(systemName: showAIAPIKey ? "eye.slash" : "eye")
                            }
                            .buttonStyle(.borderless)
                            .help(showAIAPIKey ? L("隐藏 API Key") : L("显示 API Key"))
                            .accessibilityLabel(showAIAPIKey ? L("隐藏 API Key") : L("显示 API Key"))
                        }
                    }
                    GridRow {
                        Text(L("模型"))
                            .font(.callout)
                        TextField("", text: $vm.aiModel, prompt: Text("gpt-4o-mini"))
                            .textFieldStyle(.roundedBorder)
                            .accessibilityLabel(L("模型"))
                    }
                }

                if vm.aiBaseURLAllowsEmptyKey {
                    Text(L("检测到本机服务地址（localhost / 127.0.0.1），无需填写 API Key。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Divider()

                Toggle(L("启用「改写与回复」（选中文字说怎么改 / 提问出回复）"), isOn: $vm.aiEnableAssist)
                    .font(.callout)
                Toggle(L("同时开启日常听写「智能校对」（自动修正同音别字与专有名词）"), isOn: $vm.aiEnableCorrection)
                    .font(.callout)

                HStack(spacing: 10) {
                    Button(L("测试连接")) {
                        vm.testAIConnection()
                    }
                    .disabled(vm.aiTesting || vm.aiSaving)
                    if vm.aiTesting {
                        ProgressView()
                            .controlSize(.small)
                    }
                    Spacer()
                    Text(L("API Key 仅保存在本机系统钥匙串中"))
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }

                if !vm.aiMessage.isEmpty {
                    Text(vm.aiMessage)
                        .font(.caption)
                        .foregroundStyle(vm.aiMessageKind.color)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(12)
            .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 10))
        }
    }

    @ViewBuilder
    private var welcomeBackgroundModelBanner: some View {
        if let progress = vm.downloadProgress {
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 8) {
                    Image(systemName: "arrow.down.circle.fill")
                        .foregroundStyle(Color.accentColor)
                    Text(vm.downloadDetail ?? LF("正在后台下载语音模型 %d%%", Int(progress * 100)))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                    Spacer()
                }
                ProgressView(value: progress)
                    .progressViewStyle(.linear)
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
            .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 8))
        } else if vm.isModelReady {
            HStack(spacing: 8) {
                Image(systemName: "checkmark.circle.fill")
                    .foregroundStyle(.green)
                Text(L("本地语音模型已就绪，离线识别随时可用。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
            .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 8))
        }
    }

    // MARK: - ⑤ 试一试

    private var trialStep: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(L("在下面的输入框里试一次"))
                    .font(.system(size: 17, weight: .semibold))
                Text(vm.hotkeyMode == .hold
                     ? LF("把光标放进输入框，按住 %@ 说一句话，然后松开。", vm.hotkeyDisplay)
                     : LF("把光标放进输入框，按一下 %@ 开始说话，说完再按一下结束。", vm.hotkeyDisplay))
                    .foregroundStyle(.secondary)
                Text(L("这一步会真正跑一遍「热键 → 麦克风 → 本地识别 → 文本插入」，任何一环有问题都会在下面直接指出来。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            TextField(L("识别结果会出现在这里"), text: $vm.trialText, axis: .vertical)
                .textFieldStyle(.roundedBorder)
                .font(.body)
                .lineLimit(2...4)
                .focused($trialFieldFocused)
                .disabled(!vm.canRunTrial)

            if case .recording = vm.trial {
                HStack(spacing: 8) {
                    Image(systemName: "waveform")
                        .foregroundStyle(.red)
                        .accessibilityHidden(true)
                    ProgressView(value: Double(min(max(vm.trialCurrentLevel, 0), 1)))
                        .progressViewStyle(.linear)
                        .tint(vm.trialCurrentLevel > 0.10 ? .red : .secondary)
                        .accessibilityLabel(L("麦克风实时音量"))
                }
            }

            if let hint = vm.trialBlockingHint {
                calloutBox(
                    symbol: "exclamationmark.triangle.fill",
                    tint: .orange,
                    title: L("还不能试"),
                    detail: hint
                )
            } else if let summary = vm.trialSummary {
                calloutBox(
                    symbol: summary.symbol,
                    tint: summary.tint,
                    title: summary.title,
                    detail: summary.detail,
                    actions: retryActions
                )
            }

            DisclosureGroup(L("按下热键完全没反应？")) {
                VStack(alignment: .leading, spacing: 8) {
                    troubleshooting(L("「输入监控」权限没给全——回到上一步确认三项都是绿色。"))
                    if let secureInputWarning = vm.secureInputWarning {
                        troubleshooting(secureInputWarning)
                    }
                    troubleshooting(L("热键与系统快捷键冲突（如 Spotlight 的 ⌘Space、切换输入法的 ⌃Space）；可以在「设置 → 通用」里换一个热键。"))
                    troubleshooting(L("刚更新过版本：本机签名的构建在更新后可能需要重新授权，先到「系统设置 → 隐私与安全性」把 VoiceTyper 移除再重新添加。"))
                    HStack {
                        Spacer()
                        Button(L("前往更换热键…")) {
                            vm.onOpenHotkeySettings?()
                        }
                        .controlSize(.small)
                    }
                    .padding(.top, 2)
                }
                .padding(.top, 6)
            }
            .font(.callout)
        }
    }

    /// 只有"还没成功"的结果才提供「再试一次」。
    private var retryActions: [OnboardingCalloutAction] {
        switch vm.trial {
        case .succeeded, .idle, .recording, .recognizing:
            return []
        case .noSpeech, .cancelled, .failed, .blocked:
            return [OnboardingCalloutAction(title: L("再试一次")) {
                vm.resetTrial()
                vm.trialText = ""
                trialFieldFocused = true
            }]
        }
    }

    // MARK: - 小组件

    private func welcomeModeCard(
        symbol: String,
        tint: Color,
        title: String,
        badge: String,
        outcome: String,
        headline: String,
        detail: String
    ) -> some View {
        HStack(alignment: .top, spacing: 14) {
            Image(systemName: symbol)
                .font(.system(size: 16, weight: .semibold))
                .foregroundStyle(tint)
                .frame(width: 36, height: 36)
                .background(tint.opacity(0.15), in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                .accessibilityHidden(true)

            VStack(alignment: .leading, spacing: 4) {
                HStack(alignment: .center, spacing: 6) {
                    Text(title)
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundStyle(.primary)
                        .layoutPriority(1)
                    Text(badge)
                        .font(.caption2.weight(.medium))
                        .foregroundStyle(tint)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 1.5)
                        .background(tint.opacity(0.14), in: Capsule())
                        .layoutPriority(1)
                    Spacer(minLength: 8)
                    Text(outcome)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }

                Text(headline)
                    .font(.system(size: 15, weight: .semibold))
                    .foregroundStyle(.primary)
                    .fixedSize(horizontal: false, vertical: true)

                Text(detail)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .background(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .fill(tint.opacity(0.055))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(tint.opacity(0.18), lineWidth: 1)
        )
        .accessibilityElement(children: .combine)
    }

    private func statusLine(_ symbol: String, _ tint: Color, _ title: String, _ detail: String) -> some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: symbol).foregroundStyle(tint)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 13, weight: .semibold))
                Text(detail)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 0)
        }
    }

    private func trailingButton(_ title: String, run: @escaping () -> Void) -> some View {
        HStack {
            Spacer()
            Button(title, action: run)
                .buttonStyle(.borderedProminent)
        }
    }

    private func calloutBox(
        symbol: String,
        tint: Color,
        title: String,
        detail: String,
        actions: [OnboardingCalloutAction] = []
    ) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            statusLine(symbol, tint, title, detail)
            if !actions.isEmpty {
                HStack(spacing: 8) {
                    Spacer()
                    ForEach(actions) { action in
                        if action.isProminent {
                            Button(action.title, action: action.run)
                                .buttonStyle(.borderedProminent)
                        } else {
                            Button(action.title, action: action.run)
                        }
                    }
                }
            }
        }
        .padding(12)
        .background(tint.opacity(0.10), in: RoundedRectangle(cornerRadius: 10))
    }

    private func troubleshooting(_ text: String) -> some View {
        HStack(alignment: .top, spacing: 8) {
            Text("·").foregroundStyle(.secondary)
            Text(text)
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }
}
