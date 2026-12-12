import Foundation

enum AppConstants {
    static let appName = "VoiceTyper"
    static let bundleIdentifier = "com.voicetyper.app"
    // 兜底值故意不是一个看起来合理的版本号：读不到 Info.plist（测试宿主、非常规启动方式）
    // 这件事本身应该可见，而不是被伪装成"读到了 3.1.9"——一个逼真的兜底值只会让版本号漂移更难被发现。
    static let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.0.0-dev"
    static let repositoryURL = URL(string: "https://github.com/oyasmi/voice-typer")!
    static let targetSampleRate: Double = 16_000
    /// 低于此线性 RMS 视为"基本没有采到声音"（约 -48 dBFS）。
    ///
    /// 两处共用同一个基准下限，语义保持一致：
    /// - `LocalASRSession` 将其作为 `AdaptiveVoiceDetector` 的底噪基准下限（环境底噪较高时门限会自动抬升），
    ///   用于在静默段跳过预览重跑与驱动句间固化；
    /// - `VoiceTyperController` 用它判断"录了一会儿还是一片死寂"，提示用户检查输入设备。
    static let silenceRMSThreshold: Float = 0.004
    static let appSupportDirectoryName = "VoiceTyper"
    static let configFileName = "config.yaml"
    /// 校对效果诊断记录默认位置：写到 `/tmp`，重启自动清理；用户可在设置中自定义路径。
    static let defaultTraceLogDirectory = "/tmp/voice_typer"
    static let defaultTraceLogFileName = "correction_trace.jsonl"
}

enum SystemSettingsURL {
    static let microphone = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone")!
    static let accessibility = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!
    static let inputMonitoring = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent")!
    /// 「系统设置 → 键盘」。用于引导用户把「按下🌐键」改成"不执行任何操作"，
    /// 避免与默认的 Fn 热键冲突（见 `SystemKeyboardSettings`）。
    static let keyboard = URL(string: "x-apple.systempreferences:com.apple.Keyboard-Settings.extension")!
}
