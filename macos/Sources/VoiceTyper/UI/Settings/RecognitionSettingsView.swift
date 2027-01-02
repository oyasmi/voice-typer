import SwiftUI

struct RecognitionSettingsView: View {
    @Bindable var vm: SettingsViewModel
    @State private var showingClearTraceConfirm = false
    @State private var showLLMAPIKey = false
    @State private var showAdvancedLLM = false

    var body: some View {
        Form {
            Section {
                modelCard
                Picker(L("空闲多久后卸载模型"), selection: Binding(
                    get: { vm.idleUnloadMinutes },
                    set: { vm.idleUnloadMinutes = $0; vm.commitIdleUnloadMinutes() }
                )) {
                    Text(L("5 分钟")).tag(5)
                    Text(L("10 分钟")).tag(10)
                    Text(L("30 分钟")).tag(30)
                    Text(L("从不")).tag(0)
                    if ![5, 10, 30, 0].contains(vm.idleUnloadMinutes) {
                        Text(LF("%d 分钟", vm.idleUnloadMinutes)).tag(vm.idleUnloadMinutes)
                    }
                }

                Toggle(L("启动时预加载模型"), isOn: Binding(
                    get: { vm.preloadOnLaunch },
                    set: { vm.preloadOnLaunch = $0; vm.commitPreloadOnLaunch() }
                ))
                .help(L("关闭时首次按热键才加载模型，加载与录音并行，约 1 秒；开机自启的场景下能省下常驻内存。"))

                Picker(L("识别语言"), selection: Binding(
                    get: { vm.language },
                    set: { vm.language = $0; vm.commitLanguage() }
                )) {
                    ForEach(ASRLanguage.allCases, id: \.self) { lang in
                        Text(lang.displayName).tag(lang)
                    }
                }
                .help(L("SenseVoice 支持自动判断语种，也可指定为固定语言以提升准确率。"))

                if !vm.modelMessage.isEmpty {
                    Text(vm.modelMessage)
                        .font(.callout)
                        .foregroundStyle(vm.modelMessageKind.color)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
            } header: {
                Text(L("语音模型"))
            }

            Section {
                Toggle(L("启用智能校对"), isOn: $vm.llmEnabled)
                HStack {
                    Text(L("常用服务商预设"))
                    Spacer()
                    Menu(L("快速填充…")) {
                        ForEach(LLMProviderPreset.allCases) { preset in
                            Button(preset.displayName) {
                                vm.applyLLMPreset(preset, enableCorrection: vm.llmEnabled)
                            }
                        }
                    }
                    .fixedSize()
                }
                TextField("Base URL", text: $vm.llmBaseURL, prompt: Text("https://api.openai.com/v1"))
                HStack {
                    if showLLMAPIKey {
                        TextField("API Key", text: $vm.llmAPIKey)
                    } else {
                        SecureField("API Key", text: $vm.llmAPIKey)
                    }
                    Button {
                        showLLMAPIKey.toggle()
                    } label: {
                        Image(systemName: showLLMAPIKey ? "eye.slash" : "eye")
                    }
                    .buttonStyle(.borderless)
                    .help(showLLMAPIKey ? L("隐藏 API Key") : L("显示 API Key"))
                    .accessibilityLabel(showLLMAPIKey ? L("隐藏 API Key") : L("显示 API Key"))
                }
                if LLMEndpoint.allowsEmptyAPIKey(for: vm.llmBaseURL) {
                    Text(L("本机服务（localhost / 127.0.0.1）可留空 API Key。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                TextField(L("模型"), text: $vm.llmModel, prompt: Text("gpt-4o-mini"))

                DisclosureGroup(L("高级设置"), isExpanded: $showAdvancedLLM) {
                    HStack {
                        Text(L("温度"))
                        Slider(value: $vm.llmTemperature, in: 0...1, step: 0.1)
                            .accessibilityLabel(L("温度"))
                        Text(String(format: "%.1f", vm.llmTemperature))
                            .font(.callout.monospacedDigit())
                            .foregroundStyle(.secondary)
                            .frame(width: 28, alignment: .trailing)
                    }
                    HStack {
                        Text(L("最大 Token"))
                        Spacer()
                        TextField("", value: $vm.llmMaxTokens, format: .number)
                            .accessibilityLabel(L("最大 Token"))
                            .frame(width: 68)
                            .multilineTextAlignment(.trailing)
                        Stepper("", value: $vm.llmMaxTokens, in: 64...8192, step: 64)
                            .labelsHidden()
                            .accessibilityLabel(L("调整最大 Token"))
                    }
                    .help(L("限制单次校对响应的最大长度，较长口述会自动适当放宽。"))
                    HStack {
                        Text(L("超时（秒）"))
                        Spacer()
                        TextField("", value: $vm.llmTimeout, format: .number)
                            .accessibilityLabel(L("超时（秒）"))
                            .frame(width: 56)
                            .multilineTextAlignment(.trailing)
                        Stepper("", value: $vm.llmTimeout, in: 1...120, step: 1)
                            .labelsHidden()
                            .accessibilityLabel(L("调整超时秒数"))
                    }
                    .help(L("建议 5–15 秒；较长口述会自动适当放宽上限，避免无谓超时。"))
                    Toggle(L("流式显示校对进度"), isOn: $vm.llmStream)
                        .help(L("开启后通过流式接口在浮窗实时预览校对进度，待整段校验通过后再一次性上屏；默认关闭以兼容所有接口网关。"))
                    Toggle(L("记录校对日志（用于效果评估）"), isOn: $vm.llmTraceLog)
                    if vm.llmTraceLog {
                        TextField(
                            L("日志路径"),
                            text: $vm.llmTraceLogPath,
                            prompt: Text(L("留空默认 /tmp/voice_typer/correction_trace.jsonl"))
                        )
                        VStack(alignment: .leading, spacing: 2) {
                            Text(L("开启后会将识别原文、声学备选与校对结果保存在本机，不会上传。"))
                            Text(L("默认写到 /tmp/，重启后自动清空；如需长期保留可自定义路径。"))
                        }
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        HStack {
                            Spacer()
                            Button(L("在访达中显示")) { vm.revealTraceLog() }
                            Button(L("清空日志"), role: .destructive) { showingClearTraceConfirm = true }
                        }
                        .disabled(vm.recognitionBusy)
                    }
                }

                HStack {
                    if vm.isLLMDraftDirty {
                        Label(L("有未保存的更改"), systemImage: "circle.fill")
                            .font(.caption)
                            .foregroundStyle(.orange)
                    }
                    Spacer()
                    Button(L("测试连接")) { vm.testLLMCorrection() }
                        .disabled(vm.llmBaseURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    Button(L("保存并应用")) { vm.saveRecognitionSettings() }
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                        .disabled(!vm.isLLMDraftDirty)
                }
                .disabled(vm.recognitionBusy)

                if !vm.recognitionMessage.isEmpty {
                    Text(vm.recognitionMessage)
                        .font(.callout)
                        .foregroundStyle(vm.recognitionMessageKind.color)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
            } header: {
                Text(L("智能校对与 AI 服务商"))
            } footer: {
                Text(L("此处配置的主 AI 服务商同时可供「改写与回复」复用；即使不开启日常自动校对，也可直接保存服务商配置。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .alert(L("清空校对日志"), isPresented: $showingClearTraceConfirm) {
            Button(L("取消"), role: .cancel) {}
            Button(L("清空日志"), role: .destructive) { vm.clearTraceLog() }
        } message: {
            Text(L("确定删除本机保存的全部校对日志？此操作不可撤销。"))
        }
    }

    @ViewBuilder
    private var modelCard: some View {
        switch vm.asrState {
        case .ready:
            HStack(spacing: 10) {
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                VStack(alignment: .leading, spacing: 2) {
                    Text(L("SenseVoice-Small · int8 · 已就绪"))
                        .font(.subheadline.weight(.semibold))
                    Text(L("离线识别引擎已加载，可直接使用。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button(L("重新加载")) { vm.reloadModel() }
                    .disabled(vm.modelActionBusy)
            }
        case .suspendedForIdle:
            HStack(spacing: 10) {
                Image(systemName: "moon.zzz").foregroundStyle(.secondary)
                VStack(alignment: .leading, spacing: 2) {
                    // 这个状态既可能是空闲卸载后的，也可能是"启动时没有预加载"的初始态，
                    // 文案要对两种情况都成立，不能一口咬定"已卸载"。
                    Text(L("模型已就绪，引擎未常驻内存"))
                        .font(.subheadline.weight(.semibold))
                    Text(L("下次录音会自动加载（约 1 秒），无需手动操作。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
            }
        case .loading:
            HStack(spacing: 10) {
                ProgressView().controlSize(.small)
                Text(L("模型加载中…"))
                    .foregroundStyle(.secondary)
                Spacer()
            }
        case .modelMissing:
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 10) {
                    Image(systemName: "arrow.down.circle").foregroundStyle(.orange)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(vm.downloadProgress == nil ? L("语音模型尚未就绪") : L("正在准备语音模型"))
                            .font(.subheadline.weight(.semibold))
                        Text(modelMissingDetail)
                            .font(.caption)
                            .foregroundStyle(vm.modelDownloadError == nil ? Color.secondary : Color.red)
                    }
                    Spacer()
                    if vm.downloadProgress == nil {
                        Button(vm.modelDownloadError == nil ? L("立即下载") : L("重试下载")) {
                            vm.startModelDownload()
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(vm.modelActionBusy)
                    }
                }
            }
        case .unloaded:
            HStack(spacing: 10) {
                Image(systemName: "clock").foregroundStyle(.secondary)
                Text(L("正在检查本地语音模型…"))
                    .foregroundStyle(.secondary)
                Spacer()
            }
        case .failed(let message):
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 10) {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.red)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(L("模型加载失败"))
                            .font(.subheadline.weight(.semibold))
                        Text(message)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button(L("重试")) { vm.reloadModel() }
                        .disabled(vm.modelActionBusy)
                }
            }
        }

        if let progress = vm.downloadProgress {
            VStack(alignment: .leading, spacing: 6) {
                ProgressView(value: progress)
                HStack {
                    Text(vm.downloadDetail ?? LF("下载中 %d%%", Int(progress * 100)))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button(L("取消")) { vm.cancelModelDownload() }
                        .font(.caption)
                }
            }
        }
    }

    private var modelMissingDetail: String {
        if let error = vm.modelDownloadError {
            return LF("自动下载失败：%@", error)
        }
        if vm.downloadProgress != nil {
            return L("SenseVoice-Small · 约 230 MB，完成后会自动校验、加载并进入离线可用状态。")
        }
        return L("SenseVoice-Small · 约 230 MB，下载并校验完成后可完全离线使用。")
    }
}
