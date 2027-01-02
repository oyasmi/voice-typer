import Foundation

/// 英文文案表。键是中文原文（见 `L10n`），值是对等的英文表述。
///
/// 要求与中文一样"把话说清楚"：不做字面直译，也不因为是第二语言就把长句砍成短提示——
/// 中英双语同等程度支持是这张表存在的前提。
///
/// 新增 `L(...)` / `LF(...)` 调用后必须在这里补一条，否则 `LocalizationTests` 会失败。
/// 占位符（`%@` / `%d` / `%.2f`）的个数与顺序必须与中文一致。
extension L10n {
    static let englishTable: [String: String] = [
        // MARK: - 菜单栏 / 主菜单
        "暂停听写": "Pause Dictation",
        "恢复听写": "Resume Dictation",
        "权限与设置…": "Permissions & Settings…",
        "使用引导…": "Setup Guide…",
        "检查更新…": "Check for Updates…",
        "开机自启": "Launch at Login",
        "关于 %@": "About %@",
        "退出": "Quit",
        "退出 %@": "Quit %@",
        "编辑": "Edit",
        "撤销": "Undo",
        "重做": "Redo",
        "剪切": "Cut",
        "拷贝": "Copy",
        "粘贴": "Paste",
        "全选": "Select All",
        "无法更改开机自启设置": "Could not change the launch-at-login setting",
        "本地优先的离线语音输入工具": "A local-first, offline voice input tool",
        "音频仅在设备端处理": "Audio is processed entirely on this device",
        "GitHub 项目主页 ↗": "GitHub project page ↗",

        // MARK: - 应用状态
        "启动中": "Starting up",
        "需要完成授权与设置": "Permissions and setup required",
        "需要下载语音模型": "Speech model required",
        "下载模型 %d%%": "Downloading model %d%%",
        "模型加载中…": "Loading model…",
        "就绪": "Ready",
        "录音中...": "Recording…",
        "识别中...": "Recognizing…",
        "输入中...": "Inserting…",
        "已暂停": "Paused",
        "错误: %@": "Error: %@",

        // MARK: - HUD 浮窗
        "录音中": "Recording",
        "录音中 · 未确认选区，按听写处理": "Recording · Unconfirmed selection, dictating",
        "录音中 · %@": "Recording · %@",
        "识别中": "Recognizing",
        "识别中…": "Recognizing…",
        "校对中…": "Proofreading…",
        "已输入": "Inserted",
        "错误": "Error",
        "服务异常": "Service error",
        "没有识别到内容": "Nothing recognized",
        "没听到说话内容，请确认麦克风未静音、输入设备选择正确。":
            "No speech was heard. Check that your microphone is not muted and that the right input device is selected.",
        "已取消": "Canceled",
        "识别提示": "Recognition notice",
        "背景预览": "Background preview",
        "正在聆听…": "Listening…",

        // MARK: - 设置窗口：分页与通用
        "权限": "Permissions",
        "识别": "Recognition",
        "通用": "General",
        "%@ 设置": "%@ Settings",
        "内部错误：测试通道不可用": "Internal error: the test channel is unavailable",
        "保存并应用": "Save & Apply",
        "设置已保存并生效。": "Settings saved and applied.",
        "保存失败：%@": "Save failed: %@",
        "取消": "Cancel",
        "重试": "Retry",
        "重新检测": "Check Again",
        "界面语言": "Interface Language",
        "切换后请重启 VoiceTyper，界面文本才会全部改用新语言。":
            "After switching, restart VoiceTyper so that every piece of interface text uses the new language.",
        "界面语言切换后需要重启 VoiceTyper 才会全面生效。识别语言在「识别」页单独设置。":
            "A new interface language takes full effect after you restart VoiceTyper. The recognition language is set separately on the Recognition tab.",
        "界面语言已保存。请重启 VoiceTyper 使全部界面文本生效。":
            "Interface language saved. Restart VoiceTyper to apply it to all interface text.",
        "界面语言保存失败：%@": "Could not save the interface language: %@",
        "位置": "Position",
        "「跟随输入位置」把浮窗放在输入光标下方，取不到输入位置时跟随鼠标；「不显示」只隐藏录音与预览，出错时仍会提示。":
            "“Follow insertion point” places the overlay below the text cursor, and falls back to the pointer when the insertion point is unavailable. “Hidden” only hides recording and preview — errors are still shown.",
        "HUD 背景不透明度": "Overlay background opacity",
        "悬浮窗": "Overlay",
        "已关闭浮窗。录音、实时预览与「已输入」确认都不再显示；识别失败、没有采到声音这类提示仍会浮出来——那些信息在别处看不到。":
            "The overlay is off. Recording, live preview and the “Inserted” confirmation are no longer shown; failures and “no audio captured” notices still appear, because that information is not available anywhere else.",
        "拖动不透明度时会临时预览浮窗效果，松手后保存生效。":
            "Dragging the opacity slider previews the overlay live; the value is saved when you release it.",

        // MARK: - 设置窗口：权限页
        "授权": "Grant",
        "系统设置": "System Settings",
        "权限检查通过": "Permission check passed",
        "仍需完成授权": "Permissions still missing",
        "权限已就绪；识别引擎的状态请查看「识别」页。":
            "Permissions are ready. See the Recognition tab for the state of the speech engine.",
        "请先完成上方未授权项，处理完成后本窗口会自动更新状态。":
            "Grant the missing permissions above; this window updates itself once you do.",
        "关于更新后重新授权": "Re-granting permissions after an update",
        "当前这份 VoiceTyper 使用本机（ad-hoc）签名，没有稳定的开发者签名标识。系统的权限授权记录以代码签名为键，因此更新到新版本后，上面三项权限可能需要重新授权一次。这是未签名分发的固有限制，不是出了故障。":
            "This build of VoiceTyper is ad-hoc signed on your own machine and has no stable developer signing identity. macOS keys its permission records by code signature, so after updating to a new version you may have to grant the three permissions above again. This is inherent to unsigned distribution, not a malfunction.",
        "麦克风": "Microphone",
        "辅助功能": "Accessibility",
        "输入监控": "Input Monitoring",
        "用于录音": "Used for recording",
        "用于插入文本": "Used for inserting text",
        "用于监听全局热键（尤其是 Fn 键）": "Used for the global hotkey (especially the Fn key)",
        "已授权": "Granted",
        "未授权": "Not granted",
        "待请求": "Not requested yet",
        "请在系统设置中允许“输入监控”": "Allow “Input Monitoring” in System Settings",
        "macOS 通常不会直接弹出“输入监控”的授权窗口。点击“打开系统设置”后，请在“隐私与安全性 > 输入监控”中启用 VoiceTyper，然后返回本窗口。":
            "macOS usually does not prompt for “Input Monitoring” on its own. Click “Open System Settings”, enable VoiceTyper under Privacy & Security > Input Monitoring, then come back to this window.",
        "打开系统设置": "Open System Settings",

        // MARK: - 设置窗口：识别页
        "空闲多久后卸载模型": "Unload model after idle time",
        "5 分钟": "5 minutes",
        "10 分钟": "10 minutes",
        "30 分钟": "30 minutes",
        "从不": "Never",
        "启动时预加载模型": "Preload model at launch",
        "关闭时首次按热键才加载模型，加载与录音并行，约 1 秒；开机自启的场景下能省下常驻内存。":
            "When off, the model loads on the first hotkey press, in parallel with recording (about one second). Useful for saving resident memory when VoiceTyper starts at login.",
        "识别语言": "Recognition language",
        "SenseVoice 支持自动判断语种，也可指定为固定语言以提升准确率。":
            "SenseVoice can detect the language automatically, or you can fix it to one language for better accuracy.",
        "语音模型": "Speech Model",
        "启用智能校对": "Enable AI proofreading",
        "模型": "Model",
        "温度": "Temperature",
        "超时（秒）": "Timeout (seconds)",
        "智能校对": "AI Proofreading",
        "%d 分钟": "%d min",
        "请等待当前听写完成后再复制": "Wait for the current dictation to finish before copying",
        "SenseVoice-Small · int8 · 已就绪": "SenseVoice-Small · int8 · ready",
        "离线识别引擎已加载，可直接使用。": "The offline speech engine is loaded and ready to use.",
        "重新加载": "Reload",
        "模型已就绪，引擎未常驻内存": "Model ready, engine not resident in memory",
        "下次录音会自动加载（约 1 秒），无需手动操作。":
            "It loads automatically on your next recording (about one second); no manual action needed.",
        "语音模型尚未就绪": "Speech model not ready yet",
        "正在准备语音模型": "Preparing the speech model",
        "立即下载": "Download Now",
        "重试下载": "Retry Download",
        "正在检查本地语音模型…": "Checking for a local speech model…",
        "模型加载失败": "Model failed to load",
        "下载中 %d%%": "Downloading %d%%",
        "自动下载失败：%@": "Automatic download failed: %@",
        "SenseVoice-Small · 约 230 MB，完成后会自动校验、加载并进入离线可用状态。":
            "SenseVoice-Small · about 230 MB. It is verified and loaded automatically, after which everything works offline.",
        "SenseVoice-Small · 约 230 MB，下载并校验完成后可完全离线使用。":
            "SenseVoice-Small · about 230 MB. Once downloaded and verified, it works fully offline.",
        "无法从 Keychain 读取已保存的 API Key，请重新填写并保存。":
            "Could not read the saved API key from the Keychain. Please enter it again and save.",
        "正在测试校对…": "Testing proofreading…",
        "校对测试成功：模型正常响应（耗时 %.2f 秒）。返回结果：%@":
            "Proofreading test succeeded: the model responded normally (%.2f s). Result: %@",
        "校对测试失败：%@（耗时 %.2f 秒）。": "Proofreading test failed: %@ (%.2f s).",
        "%@设置未保存。": "%@ Settings were not saved.",
        "正在保存并应用设置…": "Saving and applying settings…",
        "启动预加载设置保存失败：%@": "Could not save the preload-at-launch setting: %@",
        "空闲卸载时长保存失败：%@": "Could not save the idle-unload interval: %@",
        "识别语言保存失败：%@": "Could not save the recognition language: %@",
        "HUD 透明度保存失败：%@": "Could not save the overlay opacity: %@",
        "浮窗位置保存失败：%@": "Could not save the overlay position: %@",
        "检查中": "checking",

        // MARK: - 设置窗口：热键
        "快捷键": "Shortcut",
        "使用 Fn🌐（推荐）": "Use Fn🌐 (recommended)",
        "触发方式": "Trigger mode",
        "长段口述（写邮件、写文档）时不必一直按住热键，可以改成按一次开始、再按一次结束。":
            "For long dictation (emails, documents) you do not have to hold the hotkey down — switch to press once to start, press again to stop.",
        "热键": "Hotkey",
        "点击右侧输入框后按下想要的快捷键即可捕获。推荐使用 Fn；外接键盘没有 Fn 时可单击右 ⌘ 或右 ⌥（按住它再按别的键仍是普通快捷键，但麦克风指示点会短暂闪一下）；也可设为组合键，如 ⌃⌥Space。录制期间全局热键会临时暂停。无论哪种触发方式，录音中和识别中都可以按 Esc 取消。":
            "Click the field on the right and press the shortcut you want. Fn is recommended. On an external keyboard without Fn you can tap Right ⌘ or Right ⌥ on its own (holding it and pressing another key still works as a normal shortcut, but the menu-bar microphone indicator flickers briefly). A combination such as ⌃⌥Space works too. The global hotkey is suspended while recording a shortcut. In either trigger mode you can press Esc to cancel during recording and recognition.",
        "使用右 ⌘（外接键盘推荐）": "Use Right ⌘ (recommended for external keyboards)",
        "松开用 %@ 或继续组合…": "Release for %@ or press another key…",
        "不支持单独使用该键，推荐右 ⌘ 或右 ⌥。": "That key cannot be used on its own. Right ⌘ or Right ⌥ is recommended.",
        "右 ⌘": "Right ⌘",
        "右 ⌥": "Right ⌥",
        "左 ⌥": "Left ⌥",
        "右 ⌃": "Right ⌃",
        "自动（戴蓝牙耳机时使用内置麦克风）": "Automatic (use the built-in microphone when Bluetooth headphones are connected)",
        "跟随系统默认输入": "Follow system default input",
        "指定设备（未连接）": "Specific device (disconnected)",
        "戴蓝牙耳机时，耳机麦克风走通话模式，音质较差，还会让耳机里的音乐变差。自动模式会改用电脑自带的麦克风；如果电脑离你较远，请选择跟随系统或直接指定麦克风。":
            "With Bluetooth headphones, the headset microphone runs in call mode: the audio is poor and the music in your headphones gets worse too. Automatic mode records from the computer's built-in microphone instead. If the computer is far from you, choose Follow system or pick a specific microphone.",
        "麦克风设置保存失败：%@": "Could not save the microphone setting: %@",
        "已关闭深度思考。": "Thinking mode was disabled.",
        "该服务不支持关闭深度思考的参数，已自动改用普通请求。":
            "This service does not support the parameter that disables thinking mode, so a standard request was used instead.",
        "打开键盘设置": "Open Keyboard Settings",
        "已改好，重新检测": "I changed it, check again",
        "不支持该键，请重试。": "That key is not supported. Try another.",
        "请至少同时按住一个修饰键（⌘/⌃/⌥/⇧）。": "Hold at least one modifier key (⌘/⌃/⌥/⇧).",
        "按下快捷键…": "Press a shortcut…",
        "不支持的主键 %@。可用：字母 a–z、数字 0–9、space、tab、enter、F1–F12。":
            "Unsupported main key %@. Allowed: letters a–z, digits 0–9, space, tab, enter, F1–F12.",
        "%@ 必须搭配至少一个修饰键（⌘/⌃/⌥/⇧），否则会在任何应用里把这个键变成录音热键。":
            "%@ needs at least one modifier (⌘/⌃/⌥/⇧); otherwise that key would start recording in every app.",
        "热键已更新为 %@。": "Hotkey changed to %@.",
        "触发方式已改为「%@」。": "Trigger mode changed to “%@”.",
        "正在听写中，请稍后再录制热键。": "A dictation is in progress; record the hotkey again afterwards.",
        "正在录制：按下想要的快捷键（Esc 取消，Delete 恢复默认）。":
            "Recording: press the shortcut you want (Esc to cancel, Delete to restore the default).",
        "按住说话": "Hold to speak",
        "按一次开始，再按一次结束": "Press once to start, again to stop",
        "不执行任何操作": "Do Nothing",
        "更改输入法": "Change Input Source",
        "显示表情与符号": "Show Emoji & Symbols",
        "开始听写": "Start Dictation",
        "未知设置（%d）": "unknown setting (%d)",
        "系统默认": "system default",
        "当前为系统默认设置": "currently the system default",
        "当前是「%@」": "currently “%@”",
        "「系统设置 → 键盘 → 按下🌐键」建议设为「不执行任何操作」（%@）。否则按住 Fn 说话时，系统自己的 Fn 功能也会同时触发——松手的一瞬间可能弹出表情面板或切走输入法。":
            "System Settings → Keyboard → “Press 🌐 key to” should be set to “Do Nothing” (%@). Otherwise, holding Fn to speak also triggers the system's own Fn action — the moment you let go, the emoji panel may pop up or your input source may switch.",

        // MARK: - 识别语言 / HUD 位置
        "自动": "Auto",
        "中文": "Chinese",
        "英文": "English",
        "粤语": "Cantonese",
        "日语": "Japanese",
        "韩语": "Korean",
        "底部居中": "Bottom center",
        "右下角": "Bottom right",
        "跟随输入位置": "Follow insertion point",
        "不显示（仅出错时提示）": "Hidden (errors only)",

        // MARK: - 使用引导
        "%@ 使用引导": "%@ Setup Guide",
        "第 %d 步 / 共 %d 步": "Step %d of %d",
        "上一步": "Back",
        "下一步": "Next",
        "完成": "Done",
        "先跳过": "Skip for now",
        "欢迎": "Welcome",
        "系统权限": "System permissions",
        "试一试": "Try It",
        "一键三用：听写 · 改写 · 回复": "One hotkey, three ways: Dictate · Rewrite · Reply",
        "同一个热键 %@ 搞定三种用法；语音识别完全在这台 Mac 离线完成，录音不离开设备。":
            "One %@ hotkey covers all three modes. Speech recognition runs offline on this Mac — audio never leaves your device.",
        "听写": "Dictate",
        "默认离线": "Offline by default",
        "插入光标处": "Insert at cursor",
        "按住 %@ 说话，松开就上屏": "Hold %@ to speak, release to type",
        "按一下 %@ 说话，再按一下上屏": "Press %@ to speak, press again to type",
        "没有选中文字时直接写进光标处，看到浮窗再开口；随时按 Esc 取消。":
            "With nothing selected, words land right at your cursor. Wait for the overlay to appear before speaking; press Esc anytime to cancel.",
        "可选 AI": "Optional AI",
        "可编辑处原地替换": "Replace in place (editable)",
        "选中文字说怎么改，松开就改好": "Select text, say the edit, release to rewrite",
        "选中文字说怎么改，再按一下改好": "Select text, say the edit, press again to rewrite",
        "用同一热键说出要求：翻译、润色、改语气、续写，或直接说出新内容。":
            "Use the same hotkey to say what you want: translate, polish, change tone, continue, or just say the new content.",
        "回复": "Reply",
        "结果卡片 · 原文不动": "Result card · Keeps original",
        "选中文字提问或回消息，松开出回复": "Select text, ask or respond, release for a reply",
        "选中文字提问或回消息，再按一下出回复": "Select text, ask or respond, press again for a reply",
        "用同一热键说出想法：回答你的提问，或替你回复对方（如问代码含义、总结要点、起草邮件与消息）。":
            "Use the same hotkey to explain what you need: answers your question, or replies for you (explain code, summarize, or draft emails and messages).",
        "先改一个系统设置，否则按 Fn 会同时触发系统功能":
            "Change one system setting first, or pressing Fn will also trigger a system action",
        "这份 VoiceTyper 使用本机（ad-hoc）签名。系统的权限记录以代码签名为键，所以更新到新版本后，下一步的三项权限可能需要重新授权一次。这是未签名分发的固有限制。":
            "This build of VoiceTyper is ad-hoc signed on your own machine. macOS keys permission records by code signature, so after an update you may need to grant the three permissions in the next step again. This is inherent to unsigned distribution.",
        "已完成 %d / %d 项": "%d of %d granted",
        "三项缺一不可。点「授权」，系统会弹出授权窗口或跳到对应设置页；「输入监控」通常不会自动弹窗，需要在系统设置里手动打开开关。":
            "All three are required. Click “Grant” and macOS either prompts you or opens the matching settings page; “Input Monitoring” usually does not prompt, so you have to switch it on manually in System Settings.",
        "权限已齐全": "All permissions granted",
        "授权完成后本页会自动更新；也可以手动重新检测。":
            "This page updates itself once you grant them; you can also check again manually.",
        "SenseVoice-Small，约 230 MB，只需下载这一次。下载与上一步的授权是并行的，不必等它结束再去授权。完成后 VoiceTyper 完全离线可用。":
            "SenseVoice-Small, about 230 MB, downloaded only once. The download runs in parallel with the previous step, so there is no need to wait before granting permissions. Afterwards VoiceTyper works fully offline.",
        "模型已就绪": "Model ready",
        "离线识别引擎可以直接使用。": "The offline speech engine is ready to use.",
        "正在下载 %d%%": "Downloading %d%%",
        "支持断点续传，取消后可以随时继续。": "The download resumes where it left off, so you can cancel and continue any time.",
        "下载失败": "Download failed",
        "尚未下载": "Not downloaded yet",
        "点右侧按钮开始下载。": "Use the button on the right to start the download.",
        "开始下载": "Start Download",
        "正在准备…": "Preparing…",
        "正在检查本地模型并加载识别引擎。": "Checking for a local model and loading the speech engine.",
        "在下面的输入框里试一次": "Try it once in the field below",
        "把光标放进输入框，按住 %@ 说一句话，然后松开。":
            "Place the cursor in the field, hold %@, say a sentence, then release.",
        "把光标放进输入框，按一下 %@ 开始说话，说完再按一下结束。":
            "Place the cursor in the field, press %@ once to start speaking, and press it again when you are done.",
        "这一步会真正跑一遍「热键 → 麦克风 → 本地识别 → 文本插入」，任何一环有问题都会在下面直接指出来。":
            "This step really runs the whole chain — hotkey → microphone → local recognition → text insertion — and points out below exactly which link fails.",
        "识别结果会出现在这里": "The recognized text will appear here",
        "还不能试": "Not ready to try yet",
        "还有系统权限没有授予，请回到上一步完成授权。":
            "Some system permissions are still missing; go back a step and grant them.",
        "语音模型还没准备好，请等待或回到上一步重试下载。":
            "The speech model is not ready yet; wait, or go back a step and retry the download.",
        "按下热键完全没反应？": "Nothing happens when you press the hotkey?",
        "「输入监控」权限没给全——回到上一步确认三项都是绿色。":
            "Input Monitoring is not fully granted — go back a step and check that all three are green.",
        "热键与系统快捷键冲突（如 Spotlight 的 ⌘Space、切换输入法的 ⌃Space）；可以在「设置 → 通用」里换一个热键。":
            "The hotkey conflicts with a system shortcut (such as Spotlight's ⌘Space or the input-source switch ⌃Space); pick a different hotkey in Settings → General.",
        "刚更新过版本：本机签名的构建在更新后可能需要重新授权，先到「系统设置 → 隐私与安全性」把 VoiceTyper 移除再重新添加。":
            "You just updated: ad-hoc signed builds may need permissions again after an update. In System Settings → Privacy & Security, remove VoiceTyper and add it back.",
        "再试一次": "Try Again",
        "采到了声音，但没有识别出文字。请靠近麦克风、放慢一点再试一次。":
            "Audio was captured, but no speech was recognized. Move closer to the microphone, speak a little slower, and try again.",
        "正在录音…": "Recording…",
        "说一句话，然后%@。": "Say a sentence, then %@.",
        "松开热键": "release the hotkey",
        "再按一次热键": "press the hotkey again",
        "本地引擎正在处理这段音频。": "The local engine is processing this audio.",
        "全部跑通了": "Everything is working",
        "已插入：%@": "Inserted: %@",
        "没有采到声音": "No audio captured",
        "热键与识别链路是通的，但这段录音几乎是静音。请检查麦克风是否被静音、「系统设置 → 声音 → 输入」里选中的设备是否正确，然后再试一次。":
            "The hotkey and the recognition chain work, but this recording is almost silent. Check whether the microphone is muted and whether the right device is selected in System Settings → Sound → Input, then try again.",
        "按 Esc 可以随时取消，识别结果不会被插入。再试一次吧。":
            "You can press Esc at any time to cancel; nothing gets inserted. Give it another try.",
        "没有成功": "Did not work",
        "还不能开始": "Cannot start yet",

        // MARK: - 听写流程 / 协调器
        "配置加载失败": "Failed to load configuration",
        "配置文件无法读取": "Could not read the configuration file",
        "已暂时使用默认设置。原配置文件已另存为 %@，在设置里保存一次后会写入新的配置。":
            "Default settings are in use for now. The original file was saved as %@; saving once in Settings writes a new configuration.",
        "应用未就绪": "The app is not ready",
        "上一段听写尚未完成": "The previous dictation is not finished",
        "输入设备已变化，本次录音已结束": "The input device changed; this recording has ended",
        "开始录音失败": "Failed to start recording",
        "没有检测到声音，请检查麦克风与输入设备": "No sound detected — check the microphone and input device",
        "未采集到麦克风音频，请检查输入设备": "No audio was captured from the microphone — check the input device",
        "麦克风音频中断，已结束本次录音": "Microphone audio stopped — recording ended",
        "麦克风音频中断，原文未修改": "Microphone audio stopped — original text was not changed",
        "目标窗口已切换，结果已复制到剪贴板": "Target window changed; result copied to clipboard",
        "目标应用响应太慢，文字可能稍后出现；结果已复制到剪贴板":
            "The target app responded too slowly, so the text may still appear; the result was also copied to the clipboard",
        "插入失败，已复制到剪贴板，可手动粘贴":
            "Insertion failed; the result is on the clipboard and can be pasted manually",
        "语音模型还没准备好，无法开始听写。": "The speech model is not ready, so dictation cannot start.",
        "语音模型正在下载（%d%%），完成后即可开始听写。":
            "The speech model is downloading (%d%%); dictation becomes available once it finishes.",
        "识别引擎正在加载，请稍候再试。": "The speech engine is loading; please try again in a moment.",
        "还有准备工作没有完成。": "Some setup is still incomplete.",
        "还缺「%@」权限，暂时无法听写。": "The “%@” permission is still missing, so dictation is unavailable.",
        "热键监听失败: %@": "Hotkey listening failed: %@",
        "模型加载失败: %@": "Model failed to load: %@",
        "模型下载失败: %@": "Model download failed: %@",
        "%@将在 %d 秒后自动重试（第 %d/%d 次）。": "%@ Retrying automatically in %d s (attempt %d of %d).",
        "Base URL 无法解析为合法请求地址": "The base URL cannot be resolved into a valid request address",
        "无法检查更新": "Could not check for updates",
        "%@\n可以稍后重试，或直接到 GitHub 发布页查看。":
            "%@\nTry again later, or check the GitHub releases page directly.",
        "已是最新版本": "You are up to date",
        "当前版本 %@。": "Current version %@.",
        "有新版本可用": "A new version is available",
        "最新版本 %@，当前版本 %@。": "Latest version %@, current version %@.",
        "打开发布页": "Open Releases Page",
        "无法比较版本号": "Could not compare version numbers",
        "已获取到最新的发布信息，但无法解析版本号。请自行到发布页确认。":
            "The latest release information was fetched, but its version number could not be parsed. Please check the releases page yourself.",
        "打开": "Open",
        "好": "OK",
        "正在录音/识别/输入，请等待当前听写完成后再保存此项设置":
            "Recording, recognition or insertion is in progress — wait for the current dictation to finish before saving this setting",
        "模型下载中 %d%%": "downloading model %d%%",
        "模型下载失败：%@": "model download failed: %@",
        "引擎已就绪": "engine ready",
        "引擎按需加载，下次录音自动就绪": "engine loads on demand, ready at your next recording",
        "引擎未加载": "engine not loaded",

        // MARK: - 识别引擎 / 下载 / LLM
        "文件 %@ 校验失败，可能是下载损坏，请重试。":
            "Checksum verification failed for %@. The download may be corrupted; please retry.",
        "下载 %@ 失败（HTTP %d）。": "Downloading %@ failed (HTTP %d).",
        "下载已取消。": "Download canceled.",
        "录音已达 %d 秒上限，自动结束本次听写": "Reached the %d-second limit; this dictation ended automatically",
        "识别超时": "Recognition timed out",
        "识别引擎尚未就绪": "The speech engine is not ready yet",

        // MARK: - 最近结果 / 失败兜底 / 校对回落 / 密码框
        "复制上一次结果": "Copy Last Result",
        "最近结果": "Recent Results",
        "清空最近结果": "Clear Recent Results",
        "（未输入）": "(not inserted)",
        "（已取消）": "(canceled)",
        "（部分）": "(partial)",
        "已复制到剪贴板": "Copied to clipboard",
        "识别超时，已把识别出的部分复制到剪贴板": "Recognition timed out. The recognized part was copied to the clipboard.",
        "可在菜单栏「最近结果」里找回已识别的部分":
            "You can recover the recognized part from Recent Results in the menu bar.",
        "%@。%@": "%@. %@",
        "识别中 · 正在加载模型…": "Recognizing · Loading model…",
        "录音中 · 模型加载中…": "Recording · Loading model…",
        "无法听写": "Can't dictate here",
        "当前是密码输入框，VoiceTyper 不会在这里听写": "This is a password field. VoiceTyper won't dictate here.",
        "目标是密码输入框，结果已复制到剪贴板": "The target is a password field. The result was copied to the clipboard.",
        "「%@」开启了安全输入，组合键热键暂时收不到":
            "“%@” has turned on Secure Input, so key-combination hotkeys can't be received right now",
        "%@。Fn 热键通常不受影响。":
            "%@. The Fn hotkey is usually not affected.",
        "某个应用": "An app",

        // MARK: - 下载详情 / 录音提示 / 重新授权 / 快捷切换
        "已下载 %@ / %@ · %d%%": "%@ of %@ downloaded · %d%%",
        "已下载 %@ / %@ · %d%% · %@/s，约剩 %@": "%@ of %@ downloaded · %d%% · %@/s, about %@ left",
        "%d 秒": "%d s",
        "%d 分 %d 秒": "%d min %d s",
        "结束": "Finish",
        "跳过": "Skip",
        "智能校对（在设置中配置）": "AI Proofreading (configure in Settings)",
        "语音模型已就绪 · 按住 %@ 说话": "Speech model ready · hold %@ to speak",
        "语音模型已就绪 · 按一下 %@ 开始说话": "Speech model ready · press %@ to start speaking",
        "语音模型下载失败，请到「设置 → 识别」查看并重试":
            "The speech model download failed. Check Settings → Recognition and retry.",
        "刚更新到 %@。本机签名的版本更新后，系统会把它当成新应用，需要重新授权：请在「系统设置 → 隐私与安全性」里先移除旧的 VoiceTyper 条目，再重新添加。":
            "Just updated to %@. After an update of a locally signed build, macOS treats it as a new app and needs the permissions granted again: in System Settings → Privacy & Security, first remove the old VoiceTyper entries, then add it again.",
        "已输入 · 未校对": "Inserted · Not proofread",
        "已跳过智能校对": "AI proofreading skipped",
        "还剩 %d 秒": "%d s left",
        "智能校对超时，已输入识别原文。": "AI proofreading timed out; the raw transcript was inserted.",
        "无法连接智能校对服务，已输入识别原文。":
            "Could not reach the proofreading service; the raw transcript was inserted.",
        "智能校对鉴权失败，请到「设置 → 识别」检查 API Key。已输入识别原文。":
            "The proofreading service rejected the API key. Check Settings → Recognition. The raw transcript was inserted.",
        "智能校对请求过于频繁，已输入识别原文。":
            "The proofreading service is rate-limiting requests; the raw transcript was inserted.",
        "智能校对服务出错，已输入识别原文。":
            "The proofreading service returned an error; the raw transcript was inserted.",
        "智能校对没有返回有效结果，已输入识别原文。":
            "Proofreading returned no usable result; the raw transcript was inserted.",
        "LLM 服务响应无效": "Invalid response from the LLM service",
        "LLM API 错误 (%d)": "LLM API error (%d)",
        "LLM 响应格式无法解析": "The LLM response could not be parsed",
        "Base URL 格式不合法，请检查协议头（http/https）与地址。":
            "The base URL is malformed; check the scheme (http/https) and the address.",
        "%@ 是公网地址，明文 HTTP 只允许本机或局域网地址，公网请使用 https://。":
            "%@ is a public address. Plain HTTP is only allowed for loopback or private networks; use https:// for public hosts.",
        "GitHub 返回 HTTP %d": "GitHub returned HTTP %d",
        "无法解析 GitHub 的响应": "Could not parse GitHub's response",
        "不支持的热键: %@": "Unsupported hotkey: %@",
        "输入监控权限缺失，无法启动热键监听":
            "Input Monitoring permission is missing, so hotkey listening cannot start",
        "热键监听启动超时": "Starting hotkey listening timed out",
        "无法创建热键事件源": "Could not create the hotkey event source",
        "没有可用的音频输入设备，请检查麦克风连接": "No audio input device is available; check your microphone connection",
        "无法创建音频格式转换器": "Could not create the audio format converter",

        // MARK: - 自定义词汇
        "词汇": "Vocabulary",
        "关": "Off",
        "轻": "Light",
        "标准": "Standard",
        "强": "Strong",
        "列出容易认错的人名、产品名和术语，识别时会优先往这些写法靠。全部在本机完成。":
            "List names, product names and terms that tend to be misrecognized; recognition will lean toward these spellings. Everything stays on this Mac.",
        "识别偏向": "Recognition bias",
        "越强越容易认出表里的词，也越可能把读音相近的普通词认成它。发音明显不同的词不会被改。觉得被误改时调低一档。":
            "Stronger settings recognize listed words more readily, but are also more likely to turn similar-sounding ordinary words into them. Words that sound clearly different are never changed. If you see unwanted changes, go down one level.",
        "写法": "Spelling",
        "正确写法": "Correct spelling",
        "听起来像（可选，逗号分隔）": "Sounds like (optional, comma-separated)",
        "听起来像": "Sounds like",
        "例如：克劳德": "e.g. klod",
        "状态": "Status",
        "已生效": "Active",
        "模型加载后检查": "Checked once the model is loaded",
        "保存后检查": "Checked once saved",
        "识别偏向已关闭，仍会做替换": "Recognition bias is off; replacements still apply",
        "只有一个字 / 一个词片，不参与识别偏向，仍会做替换":
            "Only one character or word piece, so it is not used for recognition bias; replacements still apply",
        "含无法识别的字符，不参与识别偏向，仍会做替换":
            "Contains characters the model cannot output, so it is not used for recognition bias; replacements still apply",
        "词汇过多，本条未参与识别偏向，仍会做替换":
            "Too many vocabulary entries; this one is not used for recognition bias, but replacements still apply",
        "添加词汇": "Add entry",
        "删除选中的词汇": "Remove selected entries",
        "%d / %d 条": "%d / %d entries",
        "最多 %d 条词汇。": "Up to %d vocabulary entries.",
        "从最近结果添加…": "Add from Recent Results…",
        "从最近结果添加词汇": "Add Vocabulary from Recent Results",
        "试一试替换": "Try replacement",
        "输入一句识别结果，例如：用克劳德写一个voice typer的插件":
            "Type a recognition result, e.g. write a voice typer plugin with klod",
        "这里只演示替换；识别偏向的效果请直接听写体验。":
            "This only previews replacements; to try recognition bias, just dictate.",
        "正在听写，结束后可以继续编辑词汇。": "Dictation in progress; you can edit the vocabulary when it finishes.",
        "词汇保存失败：%@": "Could not save the vocabulary: %@",
        "还没有最近结果。听写一次后再来；最近结果只保存在内存里，退出应用即清空。":
            "No recent results yet. Dictate something first; recent results are kept in memory only and are cleared when you quit.",
        "添加": "Add",
        "，": ", ",

        // MARK: - 校对效果诊断记录
        "记录校对日志（用于效果评估）": "Record proofreading log (for evaluation)",
        "日志路径": "Log path",
        "留空默认 /tmp/voice_typer/correction_trace.jsonl": "Leave empty for /tmp/voice_typer/correction_trace.jsonl",
        "开启后会将识别原文、声学备选与校对结果保存在本机，不会上传。":
            "When enabled, raw transcripts, acoustic hints, and proofreading outputs are saved locally and never uploaded.",
        "默认写到 /tmp/，重启后自动清空；如需长期保留可自定义路径。":
            "Saved under /tmp/ by default and cleared on reboot; set a custom path to keep logs longer.",
        "在访达中显示": "Reveal in Finder",
        "清空日志": "Clear Log",
        "清空校对日志": "Clear Proofreading Log",
        "确定删除本机保存的全部校对日志？此操作不可撤销。":
            "Delete all locally saved proofreading logs? This action cannot be undone.",
        "已清空本机校对日志。": "Local proofreading log cleared.",
        "智能校对（记录中）": "AI Proofreading (logging)",

        // MARK: - 体验与可靠性提示
        "窗口": "Window",
        "关闭窗口": "Close Window",
        "最小化": "Minimize",
        "「%@」开启了安全输入，单独修饰键易与快捷键冲突且 Esc 取消暂不可用":
            "“%@” has turned on Secure Input; single-modifier hotkeys may conflict with shortcuts and Esc cancel is temporarily unavailable",
        "GitHub 接口访问过于频繁（已触发速率限制），请稍后再试或直接访问发布页。":
            "GitHub API rate limit reached. Please try again later or open the Releases page directly.",
        "无法写入系统钥匙串（错误码 %d）。": "Could not save to macOS Keychain (OSStatus %d).",
        "钥匙串中旧版本保存的密钥权限冲突。请在「钥匙串访问」中删除 com.voicetyper.app 的旧条目后重新保存。":
            "Keychain permission conflict with an older entry. Delete the old com.voicetyper.app entry in Keychain Access and save again.",
        "无法读取已保存的智能校对 API Key（可能因签名变化），请在设置中重新输入并保存":
            "Could not read the saved proofreading API key (likely due to a signature change). Please re-enter and save it in Settings",
        "校对日志目录安全校验失败，无法打开": "Proofreading log directory failed security validation and cannot be opened",
        "请先将 VoiceTyper 拖入「应用程序」文件夹后重新打开，再开启开机自启。":
            "Move VoiceTyper to the Applications folder and reopen it before enabling Launch at Login.",
        "开机自启（需系统批准）": "Launch at Login (Approval Required)",
        "开机自启需在系统设置中批准后生效。": "Launch at Login requires approval in System Settings to take effect.",
        "需要在系统设置中允许开机自启": "Approval Required for Launch at Login",
        "系统要求你手动批准 VoiceTyper 的登录项权限，点击下方按钮即可直达设置页。":
            "macOS requires your approval to allow VoiceTyper in Login Items. Click below to open System Settings.",
        "打开登录项设置": "Open Login Items Settings",
        "稍后": "Later",
        "常用服务商预设": "Provider presets",
        "快速填充…": "Quick fill…",
        "通义千问（DashScope）": "Qwen (DashScope)",
        "硅基流动（SiliconFlow）": "SiliconFlow",
        "Ollama（本机）": "Ollama (Local)",
        "调整超时秒数": "Adjust timeout seconds",
        "建议 5–15 秒；较长口述会自动适当放宽上限，避免无谓超时。":
            "Recommended: 5–15 seconds. Longer dictations automatically receive a higher timeout ceiling.",
        "有未保存的更改": "Unsaved changes",
        "智能校对有未保存的更改": "Unsaved AI Proofreading Changes",
        "关闭窗口前是否保存当前修改？选择「不保存」将放弃尚未应用的更改。":
            "Save your changes before closing? Choosing “Don’t Save” will discard unapplied edits.",
        "保存并关闭": "Save and Close",
        "不保存": "Don’t Save",
        "立即重启": "Restart Now",
        "刷新麦克风设备列表": "Refresh microphone list",
        "测试麦克风": "Test Microphone",
        "停止测试": "Stop Test",
        "麦克风实时音量": "Live microphone level",
        "说话确认所选麦克风有音量响应。": "Speak to verify the selected microphone responds.",
        "正在听写中，请稍后再测试麦克风。": "Dictation is in progress; test the microphone after it finishes.",
        "无法启动麦克风测试：%@": "Could not start microphone test: %@",
        "听写热键录制器": "Dictation hotkey recorder",
        "改写与回复独立热键录制器": "Rewrite & Reply dedicated hotkey recorder",
        "麦克风就绪时播放轻提示音": "Play subtle sound when microphone is ready",
        "麦克风开始收音时播放一声 48ms 轻提示音（默认关闭）。": "Play a soft 48ms chime when the microphone starts capturing (off by default).",
        "就绪提示音保存失败：%@": "Failed to save ready sound setting: %@",
        "正在录制快捷键，按 Esc 取消": "Recording shortcut, press Esc to cancel",
        "识别偏向说明": "About recognition bias",
        "搜索词汇": "Search vocabulary",
        "搜索词汇…": "Search vocabulary…",
        "还没有自定义词汇": "No Custom Vocabulary Yet",
        "添加常用人名、项目名或专业术语，可同时提高识别准确度并自动替换错字。":
            "Add names, product names, and domain terms to improve recognition accuracy and auto-replace misrecognitions.",
        "添加第一条词汇": "Add First Entry",
        "导入": "Import",
        "导入…": "Import…",
        "导出": "Export",
        "导出…": "Export…",
        "导入失败：%@": "Import failed: %@",
        "导出失败：%@": "Export failed: %@",
        "已导入 %d 条新增、%d 条合并。": "Imported %d added, %d merged.",
        "未发现可导入的新词汇。": "No new vocabulary entries found to import.",
        "词汇表已导出。": "Vocabulary exported.",
        "未检查": "Not checked",
        "试一试替换输入": "Try replacement input",
        "正在加载语音模型…": "Loading speech model…",
        "离线识别引擎正在初始化，很快就好。": "The on-device recognition engine is initializing and will be ready shortly.",
        "前往更换热键…": "Change Hotkey…",

        // MARK: - 流式校对开关
        "流式显示校对进度": "Stream proofreading progress",
        "开启后通过流式接口在浮窗实时预览校对进度，待整段校验通过后再一次性上屏；默认关闭以兼容所有接口网关。":
            "Streams incremental proofreading progress in the overlay via SSE and inserts only after full validation. Off by default for broad gateway compatibility.",

        // MARK: - 改写与回复模式
        "模型输出未通过安全校验（%@）": "Model output failed safety validation (%@)",
        "改写": "Rewrite",
        "改写与回复": "Rewrite & Reply",
        "改写与回复（在设置中配置）": "Rewrite & Reply (configure in Settings)",
        "生成": "Generate",
        "识别指令中": "Recognizing instruction",
        "处理中…": "Working…",
        "改写中…": "Rewriting…",
        "回复中…": "Replying…",
        "生成中…": "Generating…",
        "已改写": "Rewritten",
        "已生成": "Generated",
        "已跳过": "Skipped",
        "选区无法确认，请重新选择文字": "Could not verify the selection. Select the text again.",
        "请先选中文字": "Select some text first",
        "当前剪贴板含受保护内容，已跳过": "Clipboard contains protected content; skipped",
        "选中的文字超过 %d 字，已跳过": "Selection exceeds %d characters; skipped",
        "请先在「改写与回复」设置中配置模型与 API Key": "Set up a model and API key in Rewrite & Reply settings first",
        "处理失败，原文未修改": "Couldn't complete; original text unchanged",
        "API Key 无效，原文未修改": "Invalid API key; original text unchanged",
        "请求超时，原文未修改": "Request timed out; original text unchanged",
        "输出不完整，原文未修改": "Incomplete output. Original text unchanged.",
        "请求过于频繁，原文未修改": "Too many requests; original text unchanged",
        "选区已变化，结果已复制到剪贴板": "Selection changed; result copied to clipboard",
        "无法读取已保存的独立 API Key（可能因签名变化），请在设置中重新输入并保存":
            "Could not read saved independent API key (possibly due to a signature change). Re-enter and save it in Settings.",
        "无法从 Keychain 读取已保存的独立 API Key，请重新填写并保存。":
            "Could not read the saved independent API key from Keychain. Please re-enter and save it.",
        "智能校对与改写与回复有未保存的更改": "Unsaved Changes in AI Proofreading and Rewrite & Reply",
        "改写与回复有未保存的更改": "Unsaved Rewrite & Reply Changes",
        "开关与触发": "Activation & Trigger",
        "启用改写与回复": "Enable Rewrite & Reply",
        "仅在按下热键瞬间按需读取当前选区，绝不在后台轮询或读屏；关闭本项时完全保持原听写行为。":
            "Reads the current selection only on hotkey press — never polls or inspects the screen in the background. When off, standard dictation is completely unchanged.",
        "复用主热键（有选区时改写或回复，无选区时听写）": "Share primary hotkey (rewrite or reply when text is selected, dictate otherwise)",
        "使用独立专属热键": "Use dedicated hotkey",
        "复用主热键时，无选区将直接开始常规听写。若常用应用无法自动识别选区，可切换为独立专属热键（支持安全剪贴板读取）。":
            "When sharing the primary hotkey, no selection starts normal dictation. If an app cannot expose its selection via Accessibility, switch to a dedicated hotkey (supports safe clipboard read).",
        "独立快捷键": "Dedicated Shortcut",
        "使用 ⌃⌥Space（推荐）": "Use ⌃⌥Space (Recommended)",
        "使用右 ⌥": "Use Right ⌥",
        "按键模式": "Key Mode",
        "无选区时按口述指令直接生成内容": "Generate text from spoken instruction when nothing is selected",
        "开启后在没有选中文本时按独立热键，将直接根据语音指令生成正文并插入光标；默认关闭以避免误触发。":
            "When enabled, pressing the dedicated hotkey with no selection generates text directly at the cursor. Off by default to prevent accidental triggers.",
        "模型来源": "Model Source",
        "沿用智能校对模型": "Reuse AI Proofreading model",
        "同服务商，仅换用更强模型": "Same provider, stronger model",
        "完全独立配置（独立地址、密钥与模型）": "Independent configuration (custom URL, key & model)",
        "当前复用": "Currently Reusing",
        "复用接口地址": "Reused Base URL",
        "前往「识别」页配置服务商": "Configure Provider in Recognition",
        "模型名称": "Model Name",
        "独立 API Key": "Independent API Key",
        "清除": "Clear",
        "高级参数": "Advanced Parameters",
        "最大输出 Token": "Max Output Tokens",
        "调整最大输出 Token": "Adjust max output tokens",
        "启用流式预览": "Enable streaming preview",
        "默认开启：通过流式接口在浮窗实时预览进度并即时区分改写/回复，待整段安全校验通过后再落盘。":
            "On by default: streams progress in the overlay via SSE and updates Rewrite/Reply status immediately; commits only after full validation succeeds.",
        "允许推理模型深度思考": "Allow thinking mode for reasoning models",
        "默认关闭以追求低延迟；仅在使用推理模型（如 o3/R1/Qwen3）做复杂重构时建议开启，会增加首字耗时。":
            "Off by default for lower latency. Enable only when using reasoning models (e.g., o3/R1/Qwen3) for complex rewrites; increases time-to-first-token.",
        "支持关闭日常「智能校对」仅单独启用改写与回复。独立密钥存储在系统钥匙串独立槽位中，与智能校对互不干扰。":
            "Works even when daily AI proofreading is off. Independent keys are stored in a separate Keychain slot.",
        "安全上限": "Safety Limit",
        "最大选中文本字数": "Max Selected Characters",
        "调整最大选中文本字数": "Adjust max selected characters",
        "选中字数超过上限时将直接跳过且不会覆盖原文，防止误全选整篇长文时意外发送给模型。":
            "Selections above this limit are skipped without touching the original text, preventing accidental full-document sends.",
        "测试": "Test",
        "正在测试…": "Testing…",
        "未标注": "Unspecified",
        "改写样例（模式：%@）：%@\n回复样例（模式：%@）：%@": "Rewrite sample (mode: %@): %@\nReply sample (mode: %@): %@",
        "该模型未标注处理模式。未标注的结果会显示在卡片中，原文保持不变。":
            "This model omitted the mode tag. Untagged results appear on a card and leave the original text unchanged.",
        "测试成功（耗时 %.2f 秒）。\n%@": "Test succeeded (%.2f s).\n%@",
        "测试失败：%@（耗时 %.2f 秒）。": "Test failed: %@ (%.2f s).",
        "正在保存并应用改写与回复设置…": "Saving and applying Rewrite & Reply settings…",
        "改写与回复设置已保存并生效。": "Rewrite & Reply settings saved and applied.",
        "正在录制独立热键：按下想要的快捷键（Esc 取消，Delete 恢复默认）。":
            "Recording dedicated shortcut: press the desired keys (Esc to cancel, Delete to reset).",
        "已捕获独立热键 %@，点击「保存并应用」生效。":
            "Captured dedicated shortcut %@. Click “Save & Apply” to take effect.",
        "独立热键不能与主听写热键（%@）冲突。":
            "Dedicated hotkey cannot conflict with the primary dictation hotkey (%@).",
        "独立热键不能与主听写热键（%@）冲突，设置未保存。":
            "Dedicated hotkey cannot conflict with the primary dictation hotkey (%@). Settings were not saved.",
        "主热键不能与独立热键（%@）冲突。":
            "Primary hotkey cannot conflict with the dedicated hotkey (%@).",
        "请填写独立服务的 Base URL。": "Enter the independent service Base URL.",
        "请先在「识别」页配置智能校对的 Base URL，或切换为「完全独立配置」。":
            "Configure the AI Proofreading Base URL in Recognition, or switch to Independent configuration.",
        "请先在「识别」页填写模型名称，或选择「同服务商，仅换用更强模型」。":
            "Enter a model name in Recognition, or choose “Same provider, stronger model”.",
        "请填写模型名称。": "Enter the model name.",
        "请填写独立 API Key（本机 localhost 服务可留空）。":
            "Enter the independent API key (may be blank for localhost).",
        "请先在「识别」页填写智能校对 API Key，或切换为「完全独立配置」。":
            "Enter the AI Proofreading API key in Recognition, or switch to Independent configuration.",

        // MARK: - 结果卡片
        "（结果卡片）": "(result card)",
        "（连接提前结束，内容不完整）": "(Connection ended early. Output incomplete.)",
        "处理结果 · 已复制": "Result · Copied",
        "处理结果 · 内容不完整": "Result · Incomplete",
        "内容不完整 · 未复制": "Incomplete · Not copied",
        "未复制": "Not copied",
        "可从最近结果复制": "Copy from Recent Results",
        "复制失败，可从最近结果找回": "Copy failed. Find it in Recent Results.",
        "复制失败，请重试": "Copy failed. Please try again.",
        "改写 · 已复制": "Rewrite · Copied",
        "回复 · 已复制": "Reply · Copied",
        "改写 · 内容不完整": "Rewrite · Incomplete",
        "回复 · 内容不完整": "Reply · Incomplete",
        "按 ⌘V 粘贴，按 Esc 关闭": "Press ⌘V to paste or Esc to close.",
        "正在读取选区…": "Reading selection…",
        "改写中 · 保留原文": "Rewriting · Keeping original",
        "关闭": "Close",

        // MARK: - 双端对齐新增文案
        "查看完整历史…": "View Full History…",
        "最近 %d 条，新到旧排列；仅保存在内存中，退出即清除。":
            "Last %d entries, newest first. Kept in memory only and cleared on quit.",
        "复制所选条目": "Copy Selected",
        "全部复制（旧到新）": "Copy All (Oldest First)",
        "暂无识别记录": "No recent results yet",
        "已复制": "Copied",
        "显示 API Key": "Show API Key",
        "隐藏 API Key": "Hide API Key",
        "最大 Token": "Max Tokens",
        "调整最大 Token": "Adjust Max Tokens",
        "限制单次校对响应的最大长度，较长口述会自动适当放宽。":
            "Limits the maximum length of a proofreading response; longer dictations relax automatically.",
        "能听到声音了，这支麦克风可以用。": "Sound detected — this microphone is working.",
        "3 秒内未检测到声音，请检查麦克风是否静音或在上方切换输入设备。":
            "No sound detected in 3 seconds. Check mute state or switch input device above.",
        "诊断与最近耗时": "Diagnostics & Recent Timings",
        "尚无本次运行的听写耗时记录。": "No dictation timing records in this session yet.",
        "复制诊断信息": "Copy Diagnostics",
        "仅包含系统版本、状态与最近 20 次毫秒级耗时，绝不含识别内容、词表或 API Key。":
            "Includes only OS version, status, and the last 20 millisecond timing lines — never transcripts, vocabulary, or API keys.",
        "注意：%@ 是系统或通用编辑的常用快捷键，设为听写热键后它在其他应用里将被拦截。建议换一个不常用的组合。":
            "Note: %@ is a common system or editing shortcut and will be intercepted in other apps. Consider choosing a less common combination.",

        // MARK: - 双语体验补齐（连接符 / 引擎错误 / 测试样例 / 引导切语言）
        "、": ", ",
        "还缺以下权限，暂时无法听写：%@":
            "The following permissions are still missing, so dictation is unavailable: %@",
        "%@：%@": "%@: %@",
        "切换界面语言并立即重启": "Switch interface language and restart now",
        "呃，这个功能和并之后应该可以用了吧":
            "Um, once this feature is, uh, merjed, it should work right",
        "不好意思，这个需求因为接口联调卡住了，估计得推迟两天才能上线。":
            "Sorry, this feature is blocked by API integration and will probably slip by two days before launch.",
        "翻译成自然地道的英文":
            "Rewrite this in a concise, polite tone for a status update",
        "周五下午三点你有空一起过一下上线清单吗？":
            "Are you free Friday at 3 PM to walk through the release checklist together?",
        "帮我回一下，周五下午没空，改周四上午可以":
            "Reply that I'm not free Friday afternoon, but Thursday morning works",
        "未知错误": "Unknown error",
        "ONNX Runtime [%@] 失败 (code=%d): %@": "ONNX Runtime [%@] failed (code=%d): %@",
        "ONNX Runtime [%@] 返回空指针": "ONNX Runtime [%@] returned a null pointer",
        "ONNX Runtime 推理未返回预期输出: %@": "ONNX Runtime inference did not return expected output: %@",
        "am.mvn 解析失败或均值/方差维度不一致: %@": "Failed to parse am.mvn or mismatched mean/variance dimensions: %@",
        "tokens.json 格式不是字符串数组: %@": "tokens.json is not a valid JSON string array: %@",
        "模型参数不自洽，请检查侧载模型的 config.yaml 与 am.mvn: %@":
            "Inconsistent model parameters; check config.yaml and am.mvn: %@",
        "fs=%d，但采集链路固定 %d": "fs=%d, but audio capture requires %d Hz",
        "模型 I/O 与 SenseVoice-Small 契约不符：期望输入 %@ 输出 %@，实际输入 %@ 输出 %@":
            "Model I/O does not match the SenseVoice-Small contract: expected inputs %@ and outputs %@, got inputs %@ and outputs %@",
        "lfr_m(%d) × n_mels(%d) = %d，但 am.mvn 维度为 means=%d vars=%d":
            "lfr_m(%d) × n_mels(%d) = %d, but am.mvn has means=%d and vars=%d",
        "tokens.json 词表为空或只有 1 个 token": "tokens.json vocabulary is empty or contains only 1 token",
        "推理输出缺失 ctc_logits/encoder_out_lens": "Inference output is missing ctc_logits or encoder_out_lens",
        "encoder_out_lens 张量类型非 int32": "encoder_out_lens tensor is not int32",
        "encoder_out_lens 输出为空": "encoder_out_lens output is empty",
        "ctc_logits 张量类型非 float32": "ctc_logits tensor is not float32",
        "模型输出 vocab 维度(%d) 与词表大小(%d) 不一致":
            "Model output vocab dimension (%d) does not match vocabulary size (%d)",
        // MARK: - 5 步引导、方案 A 与卡片/历史增强
        "AI 增强": "AI Enhancement",
        "AI 增强（改写 · 回复 · 智能校对）": "AI Enhancement (Rewrite · Reply · AI Proofreading)",
        "API Key 仅保存在本机系统钥匙串中": "Your API key is stored only in the local Keychain",
        "保存并下一步": "Save & Next",
        "可编辑的文字原地替换（可 ⌘Z 一步撤销）；只读或无法确认的文字、以及所有回复，显示在结果卡片中并暂存到剪贴板。引导中即可一键配置 AI 服务，开箱畅享「听写 · 改写 · 回复」完整体验。": "Editable text is replaced in place (single-step ⌘Z undo); read-only or unconfirmed text and all replies appear in a result card staged to the clipboard. Set up an AI provider right in this guide to enjoy the full Dictate · Rewrite · Reply experience out of the box.",
        "可选：在下面的文字里选中被认错的部分（留空也可直接填写正确写法）：": "Optional: highlight the misrecognized part below (or leave unselected and type the correct spelling directly):",
        "同时开启日常听写「智能校对」（自动修正同音别字与专有名词）": "Also enable daily “AI Proofreading” (auto-fix homophones and proper nouns)",
        "启用「改写与回复」（选中文字说怎么改 / 提问出回复）": "Enable “Rewrite & Reply” (select text to rewrite or ask for a reply)",
        "复制": "Copy",
        "复制结果全文": "Copy full result",
        "尚未配置主 AI 服务商": "Primary AI provider not configured yet",
        "已开启仍未生效？重启并继续引导": "Enabled but not active? Relaunch & Continue",
        "智能校对与 AI 服务商": "AI Proofreading & Provider",
        "暂时跳过（先用本地离线听写）": "Skip for Now (Offline Dictation Only)",
        "本地语音模型已就绪，离线识别随时可用。": "Local speech model is ready for offline dictation.",
        "本机服务可留空": "Optional for local services",
        "本机服务（localhost / 127.0.0.1）可留空 API Key。": "API key can be left blank for local services (localhost / 127.0.0.1).",
        "检测到本机服务地址（localhost / 127.0.0.1），无需填写 API Key。": "Local service detected (localhost / 127.0.0.1) — no API key required.",
        "正在保存 AI 配置…": "Saving AI configuration…",
        "正在后台下载语音模型 %d%%": "Downloading speech model in background %d%%",
        "正在测试连接…": "Testing connection…",
        "此处配置的主 AI 服务商同时可供「改写与回复」复用；即使不开启日常自动校对，也可直接保存服务商配置。": "The primary AI provider configured here can also be reused by Rewrite & Reply. You can save provider credentials even while daily AI Proofreading is off.",
        "测试连接": "Test Connection",
        "添加为词汇…": "Add to Vocabulary…",
        "请先填写 Base URL。": "Enter a Base URL first.",
        "请先选择预设或填写 Base URL。": "Select a preset or enter a Base URL first.",
        "请填写 API Key（本机 localhost 服务可留空）。": "Enter an API key (may be blank for localhost).",
        "趁语音模型在后台准备期间，可选配好一个 OpenAI 兼容服务商，走完引导即可畅享改写、回复与日常智能校对。暂时不配也可以直接跳过，先用离线听写。": "While the speech model prepares in the background, you can set up an OpenAI-compatible provider to unlock Rewrite, Reply, and daily AI Proofreading right away — or skip for now and use offline dictation.",
        "连接失败：%@（耗时 %.2f 秒）。": "Connection failed: %@ (%.2f s).",
        "连接成功（耗时 %.2f 秒）。返回结果：%@": "Connected (%.2f s). Response: %@",
        "选择常用服务商预设": "Choose a provider preset",
        "高级设置": "Advanced Settings",
        "（可选，在上面选中错词片段）": "(optional — select misrecognized text above)",

    ]

    /// 英文单复数文案表（供 `LP(...)` 使用）。
    static let englishPluralTable: [String: (singular: String, plural: String)] = [
        "%d 字": ("%d char", "%d chars"),
        "已选 %d 字": ("Selected %d char", "Selected %d chars"),
        "已选 %d 字 ·「%@」": ("Selected %d char · “%@”", "Selected %d chars · “%@”"),
        "已选 %d 字 · 只读": ("Selected %d char · Read-only", "Selected %d chars · Read-only"),
        "已选 %d 字 · 只读 ·「%@」": ("Selected %d char · Read-only · “%@”", "Selected %d chars · Read-only · “%@”"),
        "录音中 · 已选 %d 字 · 保留原文": ("Recording · %d char · Keep original", "Recording · %d chars · Keep original"),
        "%@已自动重试 %d 次仍未成功，请检查网络后手动重试。": (
            "%@ Automatic retry failed %d time. Check your network, then retry manually.",
            "%@ Automatic retries failed %d times. Check your network, then retry manually."
        ),
    ]
}
