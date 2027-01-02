import XCTest
import Yams
@testable import VoiceTyper

/// `clamp` 的 `value < lower || value > upper` 对 NaN 两边都是 false，
/// 会让 NaN 原样穿透而不是被夹逼，必须为浮点字段单独处理非有限数值。
final class AppConfigTests: XCTestCase {
    func testValidatedResetsNonFiniteValuesToDefaults() {
        var config = AppConfig()
        config.llm.temperature = .nan
        config.llm.timeout = -.infinity
        let validated = config.validated()
        XCTAssertEqual(validated.llm.temperature, 0)
        XCTAssertEqual(validated.llm.timeout, 5)
    }

    func testValidatedClampsFiniteOutOfRangeValuesAsBefore() {
        var config = AppConfig()
        config.ui.opacity = 5.0
        config.asr.threads = 9_999
        let validated = config.validated()
        XCTAssertEqual(validated.ui.opacity, 1.0)
        XCTAssertEqual(validated.asr.threads, 32)
    }

    /// 设置窗口的 UI 校验（`SettingsViewModel.applyHotkey`）不是改配置的唯一入口，
    /// 手改 `config.yaml` 可以绕过它写出一个不带修饰键的普通字母键，导致在任何 App 里
    /// 正常打字都会触发录音。`validated()` 必须是这条规则的最后一道防线。
    func testValidatedFallsBackToFnWhenNonFnKeyHasNoModifier() {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: [], key: "d", mode: .toggle)
        let validated = config.validated()
        XCTAssertEqual(validated.hotkey.key, "fn")
        XCTAssertTrue(validated.hotkey.modifiers.isEmpty)
        // 回落只针对"按哪个键"；触发方式是独立且合法的用户选择，不该被连坐重置。
        XCTAssertEqual(validated.hotkey.mode, .toggle)
    }

    func testValidatedFallsBackToFnForUnsupportedKeyName() {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["cmd"], key: "not-a-real-key")
        let validated = config.validated()
        XCTAssertEqual(validated.hotkey.key, "fn")
    }

    func testValidatedKeepsNonFnKeyWithModifier() {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["cmd", "shift"], key: "d")
        let validated = config.validated()
        XCTAssertEqual(validated.hotkey.key, "d")
        XCTAssertEqual(validated.hotkey.modifiers, ["cmd", "shift"])
    }

    // MARK: - 单独修饰键热键

    func testValidatedAcceptsEachModifierOnlyHotkey() {
        for hotkey in ModifierHotkey.allCases {
            var config = AppConfig()
            config.hotkey = HotkeyConfig(modifiers: [], key: hotkey.rawValue, mode: .toggle)
            let validated = config.validated()
            XCTAssertEqual(validated.hotkey.key, hotkey.rawValue)
            XCTAssertTrue(validated.hotkey.isModifierOnly)
            XCTAssertEqual(validated.hotkey.mode, .toggle)
        }
    }

    func testValidatedClearsExtraModifiersOnModifierOnlyHotkey() {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["shift", "cmd"], key: "right_command")
        let validated = config.validated()
        XCTAssertEqual(validated.hotkey.key, "right_command")
        XCTAssertEqual(validated.hotkey.modifiers, [])
    }

    /// 刻意不支持左 ⌘ / Shift / 左 ⌃：参与的快捷键太多，或与输入法切换冲突。
    func testValidatedFallsBackToFnForUnsupportedModifierNames() {
        for key in ["left_command", "shift", "left_control", "left_shift", "right_shift"] {
            var config = AppConfig()
            config.hotkey = HotkeyConfig(modifiers: [], key: key)
            XCTAssertEqual(config.validated().hotkey.key, "fn", "\(key) 不应被接受")
        }
    }

    func testConfigDecodesNaNAndInfFromYAMLWithoutCrashing() throws {
        let yaml = """
        llm:
          temperature: .nan
        ui:
          opacity: .inf
        """
        let decoded = try YAMLDecoder().decode(AppConfig.self, from: yaml)
        XCTAssertTrue(decoded.llm.temperature.isNaN)
        XCTAssertTrue(decoded.ui.opacity.isInfinite)

        let validated = decoded.validated()
        XCTAssertEqual(validated.llm.temperature, 0)
        XCTAssertEqual(validated.ui.opacity, 0.85)
    }

    // MARK: - 自定义词汇

    func testVocabularyDefaultsWhenSectionMissing() throws {
        let decoded = try YAMLDecoder().decode(AppConfig.self, from: "hotkey:\n  key: fn\n")
        XCTAssertEqual(decoded.vocabulary, VocabularyConfig())
        XCTAssertEqual(decoded.vocabulary.bias, .standard)
        XCTAssertTrue(decoded.vocabulary.entries.isEmpty)
    }

    func testVocabularyDecodingIsTolerant() throws {
        let yaml = """
        vocabulary:
          bias: extreme
          entries:
            - 张三丰
            - term: "Claude"
              aliases: "克劳德"
            - term: "VoiceTyper"
            - aliases: ["没有 term"]
        """
        let vocabulary = try YAMLDecoder().decode(AppConfig.self, from: yaml).validated().vocabulary
        XCTAssertEqual(vocabulary.bias, .standard, "未知强度回落 standard")
        XCTAssertEqual(vocabulary.entries, [
            VocabularyEntry(term: "张三丰"),
            VocabularyEntry(term: "Claude", aliases: ["克劳德"]),
            VocabularyEntry(term: "VoiceTyper"),
        ], "简写、单个字符串 alias 都能读；没有 term 的条目丢弃")
    }

    func testVocabularyValidationNormalizesEntries() {
        let vocabulary = VocabularyConfig(bias: .light, entries: [
            VocabularyEntry(term: "  Claude  ", aliases: ["克劳德", " claude ", "", "克劳德", "KLD"]),
            VocabularyEntry(term: "   "),
            VocabularyEntry(term: "claude", aliases: ["kld", "可劳德"]),
            VocabularyEntry(term: "a\nb\tc"),
        ]).validated()
        XCTAssertEqual(vocabulary.bias, .light)
        XCTAssertEqual(vocabulary.entries, [
            // 与 term 相同、重复（不区分大小写）的 alias 丢弃；同名 term 合并 aliases、保留首次写法。
            VocabularyEntry(term: "Claude", aliases: ["克劳德", "KLD", "可劳德"]),
            VocabularyEntry(term: "a b c"),
        ])
    }

    func testVocabularyValidationTruncatesOverflow() {
        let long = String(repeating: "长", count: 60)
        let vocabulary = VocabularyConfig(entries: [
            VocabularyEntry(term: long, aliases: (0..<15).map { "别名\($0)" }),
        ] + (0..<250).map { VocabularyEntry(term: "词\($0)") }).validated()
        XCTAssertEqual(vocabulary.entries.count, VocabularyConfig.maxEntries)
        XCTAssertEqual(vocabulary.entries[0].term.count, VocabularyConfig.maxSurfaceLength)
        XCTAssertEqual(vocabulary.entries[0].aliases.count, VocabularyConfig.maxAliasesPerEntry)
        XCTAssertEqual(vocabulary.entries.last?.term, "词198")
    }

    func testVocabularyBiasesRecognitionOnlyWithEntriesAndBias() {
        XCTAssertFalse(VocabularyConfig().biasesRecognition)
        XCTAssertFalse(VocabularyConfig(bias: .off, entries: [VocabularyEntry(term: "Claude")]).biasesRecognition)
        XCTAssertTrue(VocabularyConfig(bias: .light, entries: [VocabularyEntry(term: "Claude")]).biasesRecognition)
    }

    /// 非法修饰键名必须被过滤；若过滤后无有效修饰键则回落 fn，防止单字母劫持；fn 忽略多余 modifiers。
    func testValidatedHotkeyFiltersUnsupportedModifiersAndStripsFnModifiers() {
        var unsupported = AppConfig()
        unsupported.hotkey = HotkeyConfig(modifiers: ["super", "meta"], key: "d", mode: .toggle)
        let validatedUnsupported = unsupported.validated()
        XCTAssertEqual(validatedUnsupported.hotkey, HotkeyConfig(modifiers: [], key: "fn", mode: .toggle))

        var mixed = AppConfig()
        mixed.hotkey = HotkeyConfig(modifiers: ["Option", "super", "option"], key: "D", mode: .hold)
        let validatedMixed = mixed.validated()
        XCTAssertEqual(validatedMixed.hotkey, HotkeyConfig(modifiers: ["option"], key: "d", mode: .hold))

        var fnWithMods = AppConfig()
        fnWithMods.hotkey = HotkeyConfig(modifiers: ["command"], key: "fn", mode: .toggle)
        XCTAssertEqual(fnWithMods.validated().hotkey, HotkeyConfig(modifiers: [], key: "fn", mode: .toggle))
    }

    // MARK: - 改写与回复配置向后兼容、边界夹逼与双热键冲突兜底

    func testLegacyYAMLWithoutRewriteSectionUsesDefaults() throws {
        let yaml = """
        asr:
          language: zh
        llm:
          enabled: false
          base_url: https://api.example.com/v1
          model: gpt-4o-mini
        """
        let decoded = try YAMLDecoder().decode(AppConfig.self, from: yaml)
        XCTAssertTrue(decoded.assist.enabled)
        XCTAssertEqual(decoded.assist.trigger, .sharedHotkey)
        XCTAssertFalse(decoded.assist.generateWithoutSelection)
        XCTAssertEqual(decoded.assist.maxSelectionChars, 8000)
        XCTAssertEqual(decoded.assist.hotkey, AssistConfig.defaultHotkey)
        XCTAssertEqual(decoded.assist.llmSource, .reuseCorrection)
        XCTAssertEqual(decoded.assist.llm.temperature, 0.3, accuracy: 0.0001)
        XCTAssertEqual(decoded.assist.llm.maxTokens, 2048)
        XCTAssertEqual(decoded.assist.llm.timeout, 20.0, accuracy: 0.0001)
        XCTAssertTrue(decoded.assist.llm.stream)
        XCTAssertFalse(decoded.assist.llm.allowThinking)

        let explicitDisabled = try YAMLDecoder().decode(AppConfig.self, from: "assist:\n  enabled: false\n")
        XCTAssertFalse(explicitDisabled.assist.enabled)
    }

    func testRewriteConfigClampsOutOfRangeValuesAndResolvesHotkeyConflict() {
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["cmd", "shift"], key: "d", mode: .hold)
        config.assist.enabled = true
        config.assist.trigger = .dedicatedHotkey
        config.assist.maxSelectionChars = 50
        config.assist.llm.temperature = Double.nan
        config.assist.llm.maxTokens = 99_999
        config.assist.llm.timeout = 0.5
        // 与主热键物理冲突（修饰键使用别名）
        config.assist.hotkey = HotkeyConfig(modifiers: ["command", "shift"], key: "D", mode: .toggle)

        let validated = config.validated()
        XCTAssertEqual(validated.assist.maxSelectionChars, 500)
        XCTAssertEqual(validated.assist.llm.temperature, 0.3, accuracy: 0.0001)
        XCTAssertEqual(validated.assist.llm.maxTokens, 16_384)
        XCTAssertEqual(validated.assist.llm.timeout, 3.0, accuracy: 0.0001)
        // 回落到默认专属热键 ⌃⌥Space，并保留用户选定的 toggle 模式
        XCTAssertEqual(validated.assist.hotkey, HotkeyConfig(modifiers: ["ctrl", "alt"], key: "space", mode: .toggle))
        XCTAssertEqual(validated.assist.trigger, .dedicatedHotkey)

        // 若主热键本身就是默认专属热键 ⌃⌥Space，再冲突则退回 shared_hotkey
        var doubleConflict = AppConfig()
        doubleConflict.hotkey = HotkeyConfig(modifiers: ["control", "option"], key: "space", mode: .hold)
        doubleConflict.assist.enabled = true
        doubleConflict.assist.trigger = .dedicatedHotkey
        doubleConflict.assist.hotkey = HotkeyConfig(modifiers: ["ctrl", "alt"], key: "space", mode: .hold)
        let validatedDouble = doubleConflict.validated()
        XCTAssertEqual(validatedDouble.assist.trigger, .sharedHotkey)
    }
}
