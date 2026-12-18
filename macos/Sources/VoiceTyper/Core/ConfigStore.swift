import Foundation
import Yams

/// `config.yaml` 的读写。
///
/// **定位：这是应用的内部存储，不是面向用户的配置入口。** 所有配置项都由设置窗口提供
/// 界面，菜单里不再暴露「打开配置目录」，文档也不再引导用户手改 YAML——手改绕过了
/// `AppConfig.validated()` 之外的全部 UI 校验（例如热键必须搭配修饰键），且应用在运行期
/// 不监听该文件，改了也要重启才生效，是一条只会制造困惑的路径。
/// 保留容错解析（缺字段回落默认、越界夹逼）是为了历史配置与手工误改能自愈，
/// 不代表鼓励手改。整份文件读不出来时也不让应用停在错误态：另存一份备份、回落默认配置，
/// 由调用方告知用户。
final class ConfigStore {
    /// 读不出来的配置文件另存为这个名字（与 config.yaml 同目录，覆盖上一份）。
    static let brokenBackupFileName = AppConstants.configFileName + ".broken"

    /// 最近一次 `loadOrCreate()` 是否因为 config.yaml 读不出来而回落了默认配置。
    /// 原文件保持不动，直到用户在设置里保存一次。
    private(set) var lastLoadFellBackToDefaults = false

    private let fileManager: FileManager
    private let legacyConfigURLOverride: URL?
    private let defaultInterfaceLanguage: AppLanguage
    let configDirectoryURL: URL
    let configURL: URL

    /// - Parameters:
    ///   - baseDirectoryOverride: 仅供测试使用，跳过真实的 Application Support 目录。
    ///   - legacyConfigURLOverride: 仅供测试使用，跳过真实的 `~/.config/voice_typer/config.yaml`。
    ///   - defaultInterfaceLanguage: 全新创建配置文件时的初始界面语言（生产启动由 `L10n.bootstrap` 决定）。
    init(
        fileManager: FileManager = .default,
        baseDirectoryOverride: URL? = nil,
        legacyConfigURLOverride: URL? = nil,
        defaultInterfaceLanguage: AppLanguage = .zh
    ) {
        self.fileManager = fileManager
        self.legacyConfigURLOverride = legacyConfigURLOverride
        self.defaultInterfaceLanguage = defaultInterfaceLanguage
        let appSupport = baseDirectoryOverride
            ?? fileManager.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? fileManager.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support")
        self.configDirectoryURL = appSupport.appendingPathComponent(AppConstants.appSupportDirectoryName, isDirectory: true)
        self.configURL = configDirectoryURL.appendingPathComponent(AppConstants.configFileName)
    }

    func loadOrCreate() throws -> AppConfig {
        lastLoadFellBackToDefaults = false
        if !fileManager.fileExists(atPath: configURL.path) {
            try ensureDefaultFiles()
            if let migrated = ConfigMigrator.migrateFromLegacyClientConfig(
                fileManager: fileManager,
                legacyURLOverride: legacyConfigURLOverride
            ) {
                let validated = migrated.validated()
                try save(config: validated)
                return validated
            }
        }
        try ensureDefaultFiles()

        do {
            let content = try String(contentsOf: configURL, encoding: .utf8)
            let envelope = try YAMLDecoder().decode(AppConfig.MigrationEnvelope.self, from: content)
            let validated = envelope.config.validated()
            if envelope.needsMigrationRewrite {
                do {
                    try save(config: validated)
                    AppLog.app.info("已将旧 rewrite: 配置段迁移并写回为 assist:")
                } catch {
                    AppLog.app.warning("迁移后的 config.yaml 回写失败，本次继续使用内存迁移值（\(String(describing: type(of: error)), privacy: .public)）")
                }
            }
            return validated
        } catch {
            // 错误详情可能带出配置原文片段，日志里只记类型。
            AppLog.app.error("config.yaml 无法读取（\(String(describing: type(of: error)), privacy: .public)），已回落默认配置")
            backUpBrokenConfig()
            lastLoadFellBackToDefaults = true
            return AppConfig().validated()
        }
    }

    /// 把读不出来的 config.yaml 原样另存一份，供用户找回之前的设置。失败只记日志。
    private func backUpBrokenConfig() {
        let backupURL = configDirectoryURL.appendingPathComponent(Self.brokenBackupFileName)
        do {
            if fileManager.fileExists(atPath: backupURL.path) {
                try fileManager.removeItem(at: backupURL)
            }
            try fileManager.copyItem(at: configURL, to: backupURL)
            try? fileManager.setAttributes([.posixPermissions: 0o600], ofItemAtPath: backupURL.path)
        } catch {
            AppLog.app.error("备份无法读取的配置文件失败: \(error.localizedDescription, privacy: .private)")
        }
    }

    func save(config: AppConfig) throws {
        try ensureDefaultFiles()
        let content = serializedYAML(for: config.validated())
        try writeAtomically(content: content, to: configURL)
    }

    func ensureDefaultFiles() throws {
        try fileManager.createDirectory(
            at: configDirectoryURL,
            withIntermediateDirectories: true,
            attributes: [.posixPermissions: 0o700]
        )
        try? fileManager.setAttributes([.posixPermissions: 0o700], ofItemAtPath: configDirectoryURL.path)

        if !fileManager.fileExists(atPath: configURL.path) {
            try writeAtomically(content: defaultConfigYAML(), to: configURL)
        }
    }

    private func defaultConfigYAML() -> String {
        var config = AppConfig()
        config.ui.interfaceLanguage = defaultInterfaceLanguage
        return serializedYAML(for: config)
    }

    private func serializedYAML(for config: AppConfig) -> String {
        let hotkeyModifiersBlock: String
        if config.hotkey.modifiers.isEmpty {
            hotkeyModifiersBlock = "  modifiers: []"
        } else {
            let modifiers = config.hotkey.modifiers
                .map { "    - \(yamlString($0))" }
                .joined(separator: "\n")
            hotkeyModifiersBlock = "  modifiers:\n\(modifiers)"
        }

        let assistHotkeyModifiersBlock: String
        if config.assist.hotkey.modifiers.isEmpty {
            assistHotkeyModifiersBlock = "    modifiers: []"
        } else {
            let modifiers = config.assist.hotkey.modifiers
                .map { "      - \(yamlString($0))" }
                .joined(separator: "\n")
            assistHotkeyModifiersBlock = "    modifiers:\n\(modifiers)"
        }

        let vocabularyEntriesBlock: String
        if config.vocabulary.entries.isEmpty {
            vocabularyEntriesBlock = "  entries: []"
        } else {
            let entries = config.vocabulary.entries.map { entry -> String in
                let aliases = entry.aliases.map(yamlString).joined(separator: ", ")
                return "    - term: \(yamlString(entry.term))\n      aliases: [\(aliases)]"
            }
            vocabularyEntriesBlock = "  entries:\n" + entries.joined(separator: "\n")
        }

        return """
        asr:
          language: \(yamlString(config.asr.language.rawValue))
          threads: \(config.asr.threads)
          model_dir: \(yamlString(config.asr.modelDir))
          idle_unload_minutes: \(config.asr.idleUnloadMinutes)
          preload_on_launch: \(config.asr.preloadOnLaunch ? "true" : "false")
        llm:
          enabled: \(config.llm.enabled ? "true" : "false")
          base_url: \(yamlString(config.llm.baseURL))
          model: \(yamlString(config.llm.model))
          temperature: \(yamlNumber(config.llm.temperature))
          max_tokens: \(config.llm.maxTokens)
          timeout: \(yamlNumber(config.llm.timeout))
          stream: \(config.llm.stream ? "true" : "false")
          trace_log: \(config.llm.traceLog ? "true" : "false")
          trace_log_path: \(yamlString(config.llm.traceLogPath))
        assist:
          enabled: \(config.assist.enabled ? "true" : "false")
          trigger: \(yamlString(config.assist.trigger.rawValue))
          generate_without_selection: \(config.assist.generateWithoutSelection ? "true" : "false")
          max_selection_chars: \(config.assist.maxSelectionChars)
          hotkey:
        \(assistHotkeyModifiersBlock)
            key: \(yamlString(config.assist.hotkey.key))
            mode: \(yamlString(config.assist.hotkey.mode.rawValue))
          llm_source: \(yamlString(config.assist.llmSource.rawValue))
          llm:
            base_url: \(yamlString(config.assist.llm.baseURL))
            model: \(yamlString(config.assist.llm.model))
            temperature: \(yamlNumber(config.assist.llm.temperature))
            max_tokens: \(config.assist.llm.maxTokens)
            timeout: \(yamlNumber(config.assist.llm.timeout))
            stream: \(config.assist.llm.stream ? "true" : "false")
            allow_thinking: \(config.assist.llm.allowThinking ? "true" : "false")
        hotkey:
        \(hotkeyModifiersBlock)
          key: \(yamlString(config.hotkey.key))
          mode: \(yamlString(config.hotkey.mode.rawValue))
        audio:
          input_device: \(yamlString(config.audio.inputDevice))
        ui:
          opacity: \(yamlNumber(config.ui.opacity))
          hud_position: \(yamlString(config.ui.hudPosition.rawValue))
          interface_language: \(yamlString(config.ui.interfaceLanguage.rawValue))
          ready_sound: \(config.ui.readySound ? "true" : "false")
        vocabulary:
          bias: \(yamlString(config.vocabulary.bias.rawValue))
        \(vocabularyEntriesBlock)
        """
    }

    private func yamlString(_ value: String) -> String {
        var escaped = ""
        escaped.reserveCapacity(value.count)
        for scalar in value.unicodeScalars {
            switch scalar {
            case "\\": escaped += "\\\\"
            case "\"": escaped += "\\\""
            case "\n": escaped += "\\n"
            case "\r": escaped += "\\r"
            case "\t": escaped += "\\t"
            default:
                if scalar.value < 0x20
                    || scalar.value == 0x7F
                    || scalar.value == 0x85
                    || scalar.value == 0x2028
                    || scalar.value == 0x2029 {
                    escaped += String(format: "\\u%04X", scalar.value)
                } else {
                    escaped.unicodeScalars.append(scalar)
                }
            }
        }
        return "\"\(escaped)\""
    }

    private func yamlNumber(_ value: Double) -> String {
        let roundedValue = value.rounded()
        if abs(value - roundedValue) < 0.000_000_1 {
            return String(Int(roundedValue))
        }

        let formatter = NumberFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.numberStyle = .decimal
        formatter.usesGroupingSeparator = false
        formatter.minimumFractionDigits = 0
        formatter.maximumFractionDigits = 16
        return formatter.string(from: NSNumber(value: value)) ?? String(value)
    }

    private func writeAtomically(content: String, to url: URL) throws {
        let temporaryURL = url.deletingLastPathComponent()
            .appendingPathComponent(".\(url.lastPathComponent).\(UUID().uuidString).tmp")
        try content.write(to: temporaryURL, atomically: true, encoding: .utf8)
        // 收紧配置文件权限为仅属主读写（0600），保护私有 LLM 地址与多达 200 条自定义词汇。
        try? fileManager.setAttributes([.posixPermissions: 0o600], ofItemAtPath: temporaryURL.path)

        defer {
            try? fileManager.removeItem(at: temporaryURL)
        }

        if fileManager.fileExists(atPath: url.path) {
            _ = try fileManager.replaceItemAt(url, withItemAt: temporaryURL)
        } else {
            try fileManager.moveItem(at: temporaryURL, to: url)
        }
        try? fileManager.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }
}
