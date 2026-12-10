import XCTest
import Yams
@testable import VoiceTyper

final class ConfigStoreTests: XCTestCase {
    private var tempDir: URL!
    private var store: ConfigStore!

    override func setUpWithError() throws {
        tempDir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        // 指向一个必然不存在的路径，避免在装过旧客户端的开发机上读到真实的
        // ~/.config/voice_typer/config.yaml 导致断言随机失败（F-01b）。
        let nonexistentLegacyURL = tempDir.appendingPathComponent("legacy-not-present.yaml")
        store = ConfigStore(baseDirectoryOverride: tempDir, legacyConfigURLOverride: nonexistentLegacyURL)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: tempDir)
    }

    func testSaveThenLoadRoundTripsAllFields() throws {
        var config = AppConfig()
        config.asr.language = .zh
        config.asr.threads = 4
        config.asr.modelDir = "/tmp/custom-model"
        config.asr.idleUnloadMinutes = 30
        config.asr.preloadOnLaunch = true
        config.llm.enabled = true
        config.llm.baseURL = "https://api.example.com/v1"
        config.llm.model = "gpt-4o"
        config.llm.temperature = 0.3
        config.llm.maxTokens = 1200
        config.llm.timeout = 8
        config.llm.stream = true
        config.llm.traceLog = true
        config.llm.traceLogPath = "/tmp/voice_typer/custom_trace.jsonl"
        config.assist.enabled = true
        config.assist.trigger = .dedicatedHotkey
        config.assist.generateWithoutSelection = true
        config.assist.maxSelectionChars = 12_000
        config.assist.hotkey = HotkeyConfig(modifiers: ["cmd", "shift"], key: "r", mode: .toggle)
        config.assist.llmSource = .custom
        config.assist.llm.baseURL = "https://rewrite.example.com/v1"
        config.assist.llm.model = "gpt-4.1"
        config.assist.llm.temperature = 0.6
        config.assist.llm.maxTokens = 4096
        config.assist.llm.timeout = 35.5
        config.assist.llm.stream = true
        config.assist.llm.allowThinking = true
        config.hotkey = HotkeyConfig(modifiers: ["ctrl"], key: "f2", mode: .toggle)
        config.ui.opacity = 0.7
        config.ui.hudPosition = .nearCursor
        config.ui.interfaceLanguage = .en
        config.audio.inputDevice = "system"

        try store.save(config: config)
        let loaded = try store.loadOrCreate()

        XCTAssertEqual(loaded.asr.language, .zh)
        XCTAssertEqual(loaded.asr.threads, 4)
        XCTAssertEqual(loaded.asr.modelDir, "/tmp/custom-model")
        XCTAssertEqual(loaded.asr.idleUnloadMinutes, 30)
        XCTAssertEqual(loaded.asr.preloadOnLaunch, true)
        XCTAssertEqual(loaded.llm.enabled, true)
        XCTAssertEqual(loaded.llm.baseURL, "https://api.example.com/v1")
        XCTAssertEqual(loaded.llm.model, "gpt-4o")
        XCTAssertEqual(loaded.llm.temperature, 0.3, accuracy: 1e-9)
        XCTAssertEqual(loaded.llm.maxTokens, 1200)
        XCTAssertEqual(loaded.llm.timeout, 8, accuracy: 1e-9)
        XCTAssertEqual(loaded.llm.stream, true)
        XCTAssertEqual(loaded.llm.traceLog, true)
        XCTAssertEqual(loaded.llm.traceLogPath, "/tmp/voice_typer/custom_trace.jsonl")
        XCTAssertEqual(loaded.assist.enabled, true)
        XCTAssertEqual(loaded.assist.trigger, .dedicatedHotkey)
        XCTAssertEqual(loaded.assist.generateWithoutSelection, true)
        XCTAssertEqual(loaded.assist.maxSelectionChars, 12_000)
        XCTAssertEqual(loaded.assist.hotkey, HotkeyConfig(modifiers: ["cmd", "shift"], key: "r", mode: .toggle))
        XCTAssertEqual(loaded.assist.llmSource, .custom)
        XCTAssertEqual(loaded.assist.llm.baseURL, "https://rewrite.example.com/v1")
        XCTAssertEqual(loaded.assist.llm.model, "gpt-4.1")
        XCTAssertEqual(loaded.assist.llm.temperature, 0.6, accuracy: 1e-9)
        XCTAssertEqual(loaded.assist.llm.maxTokens, 4096)
        XCTAssertEqual(loaded.assist.llm.timeout, 35.5, accuracy: 1e-9)
        XCTAssertEqual(loaded.assist.llm.stream, true)
        XCTAssertEqual(loaded.assist.llm.allowThinking, true)
        XCTAssertEqual(loaded.hotkey.modifiers, ["ctrl"])
        XCTAssertEqual(loaded.hotkey.key, "f2")
        XCTAssertEqual(loaded.hotkey.mode, .toggle)
        XCTAssertEqual(loaded.ui.opacity, 0.7, accuracy: 1e-9)
        XCTAssertEqual(loaded.ui.hudPosition, .nearCursor)
        XCTAssertEqual(loaded.ui.interfaceLanguage, .en)
        XCTAssertEqual(loaded.audio.inputDevice, "system")
    }

    /// 回归：改写段在无修饰键热键（如右 Option）与不同模型来源下都能正确落盘并在重启后原样恢复。
    func testRewriteConfigPersistsAcrossRestartWithModifierOnlyHotkey() throws {
        var config = AppConfig()
        config.assist.enabled = true
        config.assist.trigger = .dedicatedHotkey
        config.assist.hotkey = HotkeyConfig(modifiers: [], key: ModifierHotkey.rightOption.rawValue, mode: .hold)
        config.assist.llmSource = .sameProviderModel
        config.assist.llm.model = "qwen-max"

        try store.save(config: config)

        // 模拟应用重启：新建 ConfigStore 实例从同一磁盘目录重新加载。
        let reopenedStore = ConfigStore(
            baseDirectoryOverride: tempDir,
            legacyConfigURLOverride: tempDir.appendingPathComponent("legacy-not-present.yaml")
        )
        let reloaded = try reopenedStore.loadOrCreate()

        XCTAssertFalse(reopenedStore.lastLoadFellBackToDefaults)
        XCTAssertEqual(reloaded.assist, config.assist)
    }

    func testLegacyRewriteSectionMigratesAtomicallyToAssistAndPreservesStream() throws {
        try FileManager.default.createDirectory(at: store.configDirectoryURL, withIntermediateDirectories: true)
        let legacyYAML = """
        rewrite:
          enabled: true
          trigger: dedicated_hotkey
          allow_without_selection: true
          max_selection_chars: 12000
          llm_source: custom
          llm:
            base_url: "https://legacy.example.com/v1"
            model: "gpt-4.1"
            stream: false
            allow_thinking: true
        """
        try legacyYAML.write(to: store.configURL, atomically: true, encoding: .utf8)

        let migrated = try store.loadOrCreate()
        XCTAssertTrue(migrated.assist.enabled)
        XCTAssertEqual(migrated.assist.trigger, .dedicatedHotkey)
        XCTAssertTrue(migrated.assist.generateWithoutSelection)
        XCTAssertEqual(migrated.assist.maxSelectionChars, 12_000)
        XCTAssertEqual(migrated.assist.llmSource, .custom)
        XCTAssertEqual(migrated.assist.llm.baseURL, "https://legacy.example.com/v1")
        XCTAssertEqual(migrated.assist.llm.model, "gpt-4.1")
        XCTAssertFalse(migrated.assist.llm.stream)
        XCTAssertTrue(migrated.assist.llm.allowThinking)

        let rewritten = try String(contentsOf: store.configURL, encoding: .utf8)
        XCTAssertTrue(rewritten.contains("assist:"))
        XCTAssertTrue(rewritten.contains("generate_without_selection: true"))
        XCTAssertFalse(rewritten.contains("\nrewrite:"))
        XCTAssertFalse(rewritten.hasPrefix("rewrite:"))

        // 两段共存时以 assist: 为准并清理 rewrite:
        let bothYAML = """
        assist:
          enabled: false
          max_selection_chars: 6000
        rewrite:
          enabled: true
          max_selection_chars: 15000
        """
        try bothYAML.write(to: store.configURL, atomically: true, encoding: .utf8)
        let merged = try store.loadOrCreate()
        XCTAssertFalse(merged.assist.enabled)
        XCTAssertEqual(merged.assist.maxSelectionChars, 6_000)
        XCTAssertTrue(merged.assist.llm.stream)
        let cleaned = try String(contentsOf: store.configURL, encoding: .utf8)
        XCTAssertFalse(cleaned.contains("rewrite:"))
    }

    func testKeychainMigrateSecretIsIdempotentAndSafeOnFailure() {
        var newSlot = ""
        var legacySlot = "sk-legacy-123"
        var deletedLegacy = false
        let res1 = KeychainStore.migrateSecret(
            readNew: { .success(newSlot) },
            readLegacy: { .success(legacySlot) },
            writeNew: { value in newSlot = value; return .success(()) },
            deleteLegacy: { deletedLegacy = true; legacySlot = "" }
        )
        XCTAssertEqual(try? res1.get(), "sk-legacy-123")
        XCTAssertEqual(newSlot, "sk-legacy-123")
        XCTAssertTrue(deletedLegacy)
        XCTAssertEqual(legacySlot, "")

        // 写入新槽失败时不删旧槽
        var deletedOnFail = false
        let res2 = KeychainStore.migrateSecret(
            readNew: { .success("") },
            readLegacy: { .success("sk-keep") },
            writeNew: { _ in .failure(.aclConflictDuplicate) },
            deleteLegacy: { deletedOnFail = true }
        )
        XCTAssertEqual(try? res2.get(), "sk-keep")
        XCTAssertFalse(deletedOnFail)

        // 回读不一致时不删旧槽
        var readCount = 0
        let res3 = KeychainStore.migrateSecret(
            readNew: { readCount += 1; return .success(readCount == 1 ? "" : "sk-wrong") },
            readLegacy: { .success("sk-keep") },
            writeNew: { _ in .success(()) },
            deleteLegacy: { deletedOnFail = true }
        )
        XCTAssertEqual(try? res3.get(), "sk-keep")
        XCTAssertFalse(deletedOnFail)
    }

    func testAudioInputDeviceDefaultsToAutoWhenSectionOrValueIsMissing() throws {
        XCTAssertEqual(AppConfig().audio.inputDevice, "auto")

        let noAudioSection = try YAMLDecoder().decode(AppConfig.self, from: "hotkey:\n  key: fn\n")
        XCTAssertEqual(noAudioSection.audio.inputDevice, "auto")

        let empty = try YAMLDecoder().decode(AppConfig.self, from: "audio:\n  input_device: \"\"\n")
        XCTAssertEqual(empty.audio.inputDevice, "auto", "空字符串按缺失处理")

        let uid = try YAMLDecoder().decode(AppConfig.self, from: "audio:\n  input_device: \"BuiltInMicrophoneDevice\"\n")
        XCTAssertEqual(uid.audio.inputDevice, "BuiltInMicrophoneDevice")
    }

    func testCreatesDefaultFileOnFirstLoad() throws {
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.configURL.path))
        let config = try store.loadOrCreate()
        XCTAssertTrue(FileManager.default.fileExists(atPath: store.configURL.path))
        XCTAssertEqual(config.hotkey.key, "fn") // 默认值
        XCTAssertEqual(config.hotkey.mode, .hold) // 默认值
        XCTAssertEqual(config.asr.idleUnloadMinutes, 0) // 默认值：从不卸载
    }

    func testMissingFieldsFallBackToDefaults() throws {
        // 只写 hotkey，其余字段全部缺失，应回落到各自默认值而不是解码失败。
        let partialYAML = "hotkey:\n  modifiers: []\n  key: \"f2\"\n"
        let config = try YAMLDecoder().decode(AppConfig.self, from: partialYAML)

        XCTAssertEqual(config.hotkey.key, "f2")
        // 老配置文件里没有 mode 字段：必须回落 hold，而不是解码失败。
        XCTAssertEqual(config.hotkey.mode, .hold)
        XCTAssertEqual(config.asr.language, .auto)
        XCTAssertEqual(config.asr.idleUnloadMinutes, 0)
        XCTAssertEqual(config.llm.enabled, false)
        XCTAssertEqual(config.ui.opacity, 0.85, accuracy: 1e-9)
        // 老配置文件里没有这两个新字段：必须回落默认值而不是解码失败。
        XCTAssertEqual(config.ui.hudPosition, .bottomCenter)
        XCTAssertEqual(config.asr.preloadOnLaunch, true)
    }

    func testUnknownEnumValuesFallBackToDefaults() throws {
        let yaml = """
        asr:
          preload_on_launch: true
        hotkey:
          key: "fn"
          mode: "flip-flop"
        ui:
          hud_position: "somewhere-else"
        """
        let config = try YAMLDecoder().decode(AppConfig.self, from: yaml)
        XCTAssertEqual(config.hotkey.mode, .hold, "无法识别的触发方式应回落，而不是让整份配置解码失败")
        XCTAssertEqual(config.ui.hudPosition, .bottomCenter)
        XCTAssertEqual(config.asr.preloadOnLaunch, true)
    }

    /// 读不出来的配置文件：另存一份备份、回落默认配置，而不是让应用停在错误态（与 Windows W5-04 一致）。
    /// 原文件保持不动，直到下一次保存。
    func testUnparsableConfigFallsBackToDefaultsAndKeepsBackup() throws {
        try store.ensureDefaultFiles()
        let broken = "asr: [\nthis is not yaml: : :\n"
        try broken.write(to: store.configURL, atomically: true, encoding: .utf8)

        let config = try store.loadOrCreate()

        XCTAssertTrue(store.lastLoadFellBackToDefaults)
        XCTAssertEqual(config.hotkey.key, "fn", "回落默认配置")
        let backupURL = store.configDirectoryURL.appendingPathComponent(ConfigStore.brokenBackupFileName)
        XCTAssertEqual(try String(contentsOf: backupURL, encoding: .utf8), broken, "备份与坏文件内容一致")
        XCTAssertEqual(try String(contentsOf: store.configURL, encoding: .utf8), broken, "保存之前不动原文件")

        // 用户保存一次之后，再读就正常了。
        try store.save(config: config)
        _ = try store.loadOrCreate()
        XCTAssertFalse(store.lastLoadFellBackToDefaults)
    }

    /// VOC-1：词汇表写回 YAML 后能原样读出，含需要转义的字符。
    func testVocabularyRoundTrips() throws {
        var config = AppConfig()
        config.vocabulary = VocabularyConfig(bias: .strong, entries: [
            VocabularyEntry(term: "Claude", aliases: ["克劳德", "可劳德"]),
            VocabularyEntry(term: "张三丰"),
            VocabularyEntry(term: "say \"hi\" \\ ok", aliases: ["x: y", "- z", "#tag"]),
        ])
        try store.save(config: config)
        let loaded = try store.loadOrCreate()
        XCTAssertEqual(loaded.vocabulary, config.vocabulary)

        var empty = AppConfig()
        empty.vocabulary.bias = .off
        try store.save(config: empty)
        XCTAssertEqual(try store.loadOrCreate().vocabulary, VocabularyConfig(bias: .off, entries: []))
    }

    /// M-19：字段含换行/制表符等控制字符时仍可安全写盘并原样读回，不损坏 config.yaml。
    func testControlCharactersInStringsRoundTripSafely() throws {
        var config = AppConfig()
        config.llm.model = "gpt-4o\nmini\t#v1"
        config.asr.modelDir = "/tmp/model\rdir"
        try store.save(config: config)
        let loaded = try store.loadOrCreate()
        XCTAssertFalse(store.lastLoadFellBackToDefaults)
        XCTAssertEqual(loaded.llm.model, config.llm.model)
        XCTAssertEqual(loaded.asr.modelDir, config.asr.modelDir)
    }
}
