import SwiftUI

struct GeneralSettingsView: View {
    @Bindable var vm: SettingsViewModel

    var body: some View {
        Form {
            HotkeySettingsView(vm: vm)

            Section(L("通用")) {
                Toggle(L("开机自启"), isOn: Binding(
                    get: { vm.launchAtLogin },
                    set: { vm.setLaunchAtLogin($0) }
                ))
                if vm.launchAtLoginStatus == .requiresApproval {
                    HStack(spacing: 8) {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .foregroundStyle(.orange)
                        Text(L("开机自启需在系统设置中批准后生效。"))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button(L("打开登录项设置")) {
                            LaunchAtLogin.openSystemSettingsLoginItems()
                        }
                        .controlSize(.small)
                    }
                }

                // 语言切换只重建一部分界面是做不到的：菜单栏、主菜单、已经构造好的窗口
                // 都带着启动时的文案。与其做半套实时刷新，不如明确要求重启（提供一键重启入口）。
                Picker(L("界面语言"), selection: Binding(
                    get: { vm.interfaceLanguage },
                    set: { vm.interfaceLanguage = $0; vm.commitInterfaceLanguage() }
                )) {
                    ForEach(AppLanguage.allCases, id: \.self) { language in
                        Text(language.displayName).tag(language)
                    }
                }
                .help(L("切换后请重启 VoiceTyper，界面文本才会全部改用新语言。"))
                Text(L("界面语言切换后需要重启 VoiceTyper 才会全面生效。识别语言在「识别」页单独设置。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                if !vm.generalMessage.isEmpty || vm.needsRestartForLanguage {
                    HStack(spacing: 8) {
                        if !vm.generalMessage.isEmpty {
                            Text(vm.generalMessage)
                                .font(.caption)
                                .foregroundStyle(vm.generalMessageKind.color)
                        }
                        Spacer()
                        if vm.needsRestartForLanguage {
                            Button(L("立即重启")) { vm.relaunchApp() }
                                .buttonStyle(.borderedProminent)
                                .controlSize(.small)
                        }
                    }
                }
            }

            Section {
                HStack(spacing: 8) {
                    Picker(L("麦克风"), selection: Binding(
                        get: { vm.audioInputPolicy },
                        set: { vm.audioInputPolicy = $0; vm.commitAudioInputPolicy() }
                    )) {
                        Text(L("自动（戴蓝牙耳机时使用内置麦克风）")).tag(AudioInputPolicy.automatic)
                        Text(L("跟随系统默认输入")).tag(AudioInputPolicy.systemDefault)
                        if !vm.availableInputDevices.isEmpty {
                            Divider()
                            ForEach(vm.availableInputDevices, id: \.uid) { device in
                                Text(device.name).tag(AudioInputPolicy.device(uid: device.uid))
                            }
                        }
                        if case .device(let uid) = vm.audioInputPolicy,
                           !vm.availableInputDevices.contains(where: { $0.uid == uid }) {
                            Text(L("指定设备（未连接）")).tag(vm.audioInputPolicy)
                        }
                    }
                    Button {
                        vm.refreshInputDevices(bypassCache: true)
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                    .buttonStyle(.borderless)
                    .help(L("刷新麦克风设备列表"))
                    .accessibilityLabel(L("刷新麦克风设备列表"))
                }

                VStack(alignment: .leading, spacing: 6) {
                    HStack(spacing: 10) {
                        Button(vm.isTestingMicrophone ? L("停止测试") : L("测试麦克风")) {
                            vm.toggleMicrophoneTest()
                        }
                        .disabled(vm.isDictating)
                        if vm.isTestingMicrophone {
                            ProgressView(value: Double(min(max(vm.microphoneTestLevel, 0), 1)))
                                .progressViewStyle(.linear)
                                .tint(vm.microphoneTestLevel > 0.12 ? .green : .secondary)
                                .accessibilityLabel(L("麦克风实时音量"))
                        } else {
                            Text(L("说话确认所选麦克风有音量响应。"))
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                    if vm.isTestingMicrophone {
                        switch vm.micTestFeedback {
                        case .heardSound:
                            Text(L("能听到声音了，这支麦克风可以用。"))
                                .font(.caption)
                                .foregroundStyle(.green)
                        case .noSoundHint:
                            Text(L("3 秒内未检测到声音，请检查麦克风是否静音或在上方切换输入设备。"))
                                .font(.caption)
                                .foregroundStyle(.orange)
                        case .listening:
                            EmptyView()
                        }
                    }

                    Toggle(L("麦克风就绪时播放轻提示音"), isOn: Binding(
                        get: { vm.readySound },
                        set: { vm.readySound = $0; vm.commitReadySound() }
                    ))
                    .help(L("麦克风开始收音时播放一声 48ms 轻提示音（默认关闭）。"))
                }
            } header: {
                Text(L("麦克风"))
            } footer: {
                Text(L("戴蓝牙耳机时，耳机麦克风走通话模式，音质较差，还会让耳机里的音乐变差。自动模式会改用电脑自带的麦克风；如果电脑离你较远，请选择跟随系统或直接指定麦克风。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Section {
                Picker(L("位置"), selection: Binding(
                    get: { vm.hudPosition },
                    set: { vm.hudPosition = $0; vm.commitHUDPosition() }
                )) {
                    ForEach(HUDPosition.allCases, id: \.self) { position in
                        Text(position.displayName).tag(position)
                    }
                }
                .help(L("「跟随输入位置」把浮窗放在输入光标下方，取不到输入位置时跟随鼠标；「不显示」只隐藏录音与预览，出错时仍会提示。"))

                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text(L("HUD 背景不透明度"))
                        Spacer()
                        Text(String(format: "%.0f%%", vm.hudOpacity * 100))
                            .font(.callout.monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                    Slider(
                        value: Binding(
                            get: { vm.hudOpacity },
                            set: { vm.hudOpacityPreview($0) }
                        ),
                        in: 0.4...1.0,
                        onEditingChanged: { editing in
                            if !editing { vm.commitHUDOpacity() }
                        }
                    )
                    .accessibilityLabel(L("HUD 背景不透明度"))
                }
                // 位置设为"不显示"时透明度没有意义，也没有实时预览可看。
                .disabled(vm.hudPosition == .hidden)
            } header: {
                Text(L("悬浮窗"))
            } footer: {
                Text(vm.hudPosition == .hidden
                     ? L("已关闭浮窗。录音、实时预览与「已输入」确认都不再显示；识别失败、没有采到声音这类提示仍会浮出来——那些信息在别处看不到。")
                     : L("拖动不透明度时会临时预览浮窗效果，松手后保存生效。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Section {
                VStack(alignment: .leading, spacing: 8) {
                    if vm.recentMetricsLines.isEmpty {
                        Text(L("尚无本次运行的听写耗时记录。"))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    } else {
                        ScrollView {
                            Text(vm.recentMetricsLines.joined(separator: "\n"))
                                .font(.system(size: 11, design: .monospaced))
                                .textSelection(.enabled)
                                .frame(maxWidth: .infinity, alignment: .leading)
                        }
                        .frame(maxHeight: 120)
                    }
                    HStack {
                        Button(L("复制诊断信息")) {
                            vm.copyDiagnosticsReport()
                        }
                        if !vm.diagnosticsMessage.isEmpty {
                            Text(vm.diagnosticsMessage)
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                }
            } header: {
                Text(L("诊断与最近耗时"))
            } footer: {
                Text(L("仅包含系统版本、状态与最近 20 次毫秒级耗时，绝不含识别内容、词表或 API Key。"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

        }
        .formStyle(.grouped)
        .onDisappear { vm.stopMicrophoneTest() }
    }
}
