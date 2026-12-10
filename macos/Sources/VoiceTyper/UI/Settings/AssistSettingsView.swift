import SwiftUI

/// 「改写」设置页（AS-7 §9.3）：三段式信息架构（开关与触发 / 三档改写模型与沙盒测试 / 安全上限）。
struct AssistSettingsView: View {
    @Bindable var vm: SettingsViewModel
    @State private var showAdvancedParams = false

    var body: some View {
        Form {
            Section {
                Toggle(L("启用「选中文本 + 语音改写」"), isOn: $vm.assistEnabled)
                Text(L("仅在按下热键瞬间按需读取当前选区，绝不在后台轮询或读屏；关闭本项时完全保持原听写行为。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)

                if vm.assistEnabled {
                    Picker(L("触发方式"), selection: $vm.assistTrigger) {
                        Text(L("复用主热键（有选区自动改写，无选区正常听写）")).tag(AssistTrigger.sharedHotkey)
                        Text(L("使用独立专属热键")).tag(AssistTrigger.dedicatedHotkey)
                    }
                    .pickerStyle(.radioGroup)

                    if vm.assistTrigger == .sharedHotkey {
                        Text(L("复用主热键时，无选区将直接开始常规听写。若常用应用无法自动识别选区，可切换为独立专属改写热键（支持安全剪贴板读取）。"))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    } else {
                        HStack {
                            Text(L("改写快捷键"))
                            Spacer()
                            HotkeyRecorder(
                                config: vm.assistHotkeyConfig,
                                cancelNonce: vm.assistHotkeyRecordingCancelNonce,
                                onBegin: { vm.beginAssistHotkeyRecording() },
                                onCapture: { vm.setDraftAssistRecordedHotkey($0) },
                                onCancel: { vm.cancelAssistHotkeyRecording() },
                                onValidationMessage: { vm.reportAssistHotkeyValidationMessage($0) }
                            )
                            .frame(width: 240, height: 30)
                        }
                        HStack {
                            Button(L("使用 ⌃⌥Space（推荐）")) { vm.resetAssistHotkeyToDefault() }
                            Button(L("使用右 ⌥")) { vm.resetAssistHotkeyToRightOption() }
                        }
                        Picker(L("按键模式"), selection: Binding(
                            get: { vm.assistHotkeyConfig.mode },
                            set: { vm.setDraftAssistHotkeyMode($0) }
                        )) {
                            ForEach(HotkeyMode.allCases, id: \.self) { mode in
                                Text(mode.displayName).tag(mode)
                            }
                        }
                        Toggle(L("无选区时按口述指令直接生成内容"), isOn: $vm.assistGenerateWithoutSelection)
                            .help(L("开启后在没有选中文本时按改写热键，将直接根据语音指令生成正文并插入光标；默认关闭以避免误触发。"))
                    }
                }
            } header: {
                Text(L("开关与触发"))
            }

            if vm.assistEnabled {
                Section {
                    Picker(L("模型来源"), selection: $vm.assistLLMSource) {
                        Text(L("沿用智能校对模型")).tag(AssistLLMSource.reuseCorrection)
                        Text(L("同服务商，仅换用更强模型")).tag(AssistLLMSource.sameProviderModel)
                        Text(L("完全独立配置（独立地址、密钥与模型）")).tag(AssistLLMSource.custom)
                    }

                    switch vm.assistLLMSource {
                    case .reuseCorrection:
                        HStack {
                            Text(L("当前复用"))
                            Spacer()
                            Text(vm.sharedCorrectionSummary)
                                .font(.callout)
                                .foregroundStyle(vm.hasSharedCorrectionProvider ? Color.secondary : Color.orange)
                                .lineLimit(1)
                                .truncationMode(.middle)
                        }
                        if !vm.hasSharedCorrectionProvider {
                            HStack {
                                Spacer()
                                Button(L("前往「识别」页配置服务商")) {
                                    vm.openRecognitionSettings()
                                }
                                .controlSize(.small)
                            }
                        }
                    case .sameProviderModel:
                        HStack {
                            Text(L("复用接口地址"))
                            Spacer()
                            Text(vm.sharedCorrectionSummary)
                                .font(.callout)
                                .foregroundStyle(vm.hasSharedCorrectionProvider ? Color.secondary : Color.orange)
                                .lineLimit(1)
                                .truncationMode(.middle)
                        }
                        if !vm.hasSharedCorrectionProvider {
                            HStack {
                                Spacer()
                                Button(L("前往「识别」页配置服务商")) {
                                    vm.openRecognitionSettings()
                                }
                                .controlSize(.small)
                            }
                        }
                        TextField(
                            L("改写模型名称"),
                            text: $vm.assistLLMModel,
                            prompt: Text("gpt-4.1 / qwen-max / claude-sonnet-4")
                        )
                    case .custom:
                        HStack {
                            Text(L("常用服务商预设"))
                            Spacer()
                            Menu(L("快速填充…")) {
                                ForEach(LLMProviderPreset.allCases) { preset in
                                    Button(preset.displayName) {
                                        vm.applyAssistLLMPreset(preset)
                                    }
                                }
                            }
                            .fixedSize()
                        }
                        TextField("Base URL", text: $vm.assistLLMBaseURL, prompt: Text("https://api.openai.com/v1"))
                        HStack {
                            SecureField(L("独立 API Key"), text: $vm.assistLLMAPIKey)
                            if !vm.assistLLMAPIKey.isEmpty {
                                Button(L("清除")) { vm.clearAssistAPIKey() }
                                    .controlSize(.small)
                            }
                        }
                        TextField(
                            L("改写模型名称"),
                            text: $vm.assistLLMModel,
                            prompt: Text("gpt-4.1 / qwen-max / claude-sonnet-4")
                        )
                    }

                    DisclosureGroup(L("高级参数"), isExpanded: $showAdvancedParams) {
                        HStack {
                            Text(L("温度"))
                            Slider(value: $vm.assistLLMTemperature, in: 0...1, step: 0.1)
                                .accessibilityLabel(L("改写温度"))
                            Text(String(format: "%.1f", vm.assistLLMTemperature))
                                .font(.callout.monospacedDigit())
                                .foregroundStyle(.secondary)
                                .frame(width: 28, alignment: .trailing)
                        }
                        HStack {
                            Text(L("最大输出 Token"))
                            Spacer()
                            TextField("", value: $vm.assistLLMMaxTokens, format: .number)
                                .accessibilityLabel(L("最大输出 Token"))
                                .frame(width: 72)
                                .multilineTextAlignment(.trailing)
                            Stepper(
                                "",
                                value: $vm.assistLLMMaxTokens,
                                in: AssistConfig.minMaxTokens...AssistConfig.maxMaxTokens,
                                step: 256
                            )
                            .labelsHidden()
                            .accessibilityLabel(L("调整最大输出 Token"))
                        }
                        HStack {
                            Text(L("超时（秒）"))
                            Spacer()
                            TextField("", value: $vm.assistLLMTimeout, format: .number)
                                .accessibilityLabel(L("改写超时（秒）"))
                                .frame(width: 56)
                                .multilineTextAlignment(.trailing)
                            Stepper(
                                "",
                                value: $vm.assistLLMTimeout,
                                in: AssistConfig.minTimeout...AssistConfig.maxTimeout,
                                step: 5
                            )
                            .labelsHidden()
                            .accessibilityLabel(L("调整改写超时秒数"))
                        }
                        Toggle(L("启用流式预览"), isOn: $vm.assistLLMStream)
                            .help(L("开启后通过流式接口在浮窗实时预览改写进度，待整段安全校验通过后再一次性替换选区。"))
                        Toggle(L("允许推理模型深度思考"), isOn: $vm.assistLLMAllowThinking)
                            .help(L("默认关闭以追求低延迟；仅在使用推理模型（如 o3/R1/Qwen3）做复杂重构时建议开启，会增加首字耗时。"))
                    }
                } header: {
                    Text(L("改写模型"))
                } footer: {
                    Text(L("支持关闭日常「智能校对」仅单独启用改写。独立密钥存储在系统钥匙串独立槽位中，与智能校对互不干扰。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Section {
                    HStack {
                        Text(L("最大选中文本字数"))
                        Spacer()
                        TextField("", value: $vm.assistMaxSelectionChars, format: .number)
                            .accessibilityLabel(L("最大选中文本字数"))
                            .frame(width: 76)
                            .multilineTextAlignment(.trailing)
                        Stepper(
                            "",
                            value: $vm.assistMaxSelectionChars,
                            in: AssistConfig.minSelectionChars...AssistConfig.maxSelectionCharsLimit,
                            step: 500
                        )
                        .labelsHidden()
                        .accessibilityLabel(L("调整最大选中文本字数"))
                    }
                    Text(L("选中字数超过上限时将拒绝改写且不会覆盖选区，防止误全选整篇长文时意外发送给模型。"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                } header: {
                    Text(L("安全上限"))
                }
            }

            Section {
                HStack {
                    if vm.isAssistDraftDirty {
                        Label(L("有未保存的更改"), systemImage: "circle.fill")
                            .font(.caption)
                            .foregroundStyle(.orange)
                    }
                    Spacer()
                    if vm.assistEnabled {
                        Button(L("测试改写")) { vm.testLLMAssist() }
                    }
                    Button(L("保存并应用")) { vm.saveAssistSettings() }
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                        .disabled(!vm.isAssistDraftDirty)
                }
                .disabled(vm.assistBusy)

                if !vm.assistMessage.isEmpty {
                    Text(vm.assistMessage)
                        .font(.callout)
                        .foregroundStyle(vm.assistMessageKind.color)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
            }
        }
        .formStyle(.grouped)
    }
}
