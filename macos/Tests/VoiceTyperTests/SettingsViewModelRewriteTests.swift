import XCTest
@testable import VoiceTyper

@MainActor
final class SettingsViewModelRewriteTests: XCTestCase {
    private final class InMemoryKeySlots {
        var values: [KeychainStore.SecretSlot: String] = [
            .llmCorrection: "sk-correction",
            .llmRewrite: "sk-rewrite",
        ]
        var saveHistory: [(slot: KeychainStore.SecretSlot, value: String)] = []

        func load(_ slot: KeychainStore.SecretSlot) -> Result<String, KeychainStore.KeychainReadError> {
            .success(values[slot] ?? "")
        }

        func save(_ value: String, _ slot: KeychainStore.SecretSlot) -> Result<Void, KeychainStore.KeychainSaveError> {
            values[slot] = value
            saveHistory.append((slot, value))
            return .success(())
        }
    }

    private func makeViewModel(slots: InMemoryKeySlots = InMemoryKeySlots()) -> SettingsViewModel {
        let vm = SettingsViewModel()
        vm.loadAPIKeySlot = { slots.load($0) }
        vm.saveAPIKeySlot = { slots.save($0, $1) }
        return vm
    }

    func testDirtyTrackingAndDiscardDraft() {
        let vm = makeViewModel()
        var config = AppConfig()
        config.llm.baseURL = "https://api.openai.com/v1"
        config.llm.model = "gpt-4o-mini"
        vm.load(config: config, launchAtLogin: false)

        XCTAssertFalse(vm.isRewriteDraftDirty)

        vm.rewriteEnabled = true
        vm.rewriteTrigger = .dedicatedHotkey
        vm.rewriteAllowWithoutSelection = true
        vm.rewriteMaxSelectionChars = 5000
        vm.rewriteLLMSource = .sameProviderModel
        vm.rewriteLLMModel = "gpt-4.1"
        XCTAssertTrue(vm.isRewriteDraftDirty)

        vm.discardRewriteDraft()
        XCTAssertFalse(vm.isRewriteDraftDirty)
        XCTAssertFalse(vm.rewriteEnabled)
        XCTAssertEqual(vm.rewriteTrigger, .sharedHotkey)
        XCTAssertFalse(vm.rewriteAllowWithoutSelection)
        XCTAssertEqual(vm.rewriteMaxSelectionChars, RewriteConfig.defaultMaxSelectionChars)
        XCTAssertEqual(vm.rewriteLLMSource, .reuseCorrection)
    }

    func testRejectsConflictingDedicatedHotkeyOnSave() {
        let vm = makeViewModel()
        var config = AppConfig()
        config.hotkey = HotkeyConfig(modifiers: ["ctrl", "alt"], key: "space", mode: .hold)
        config.llm.baseURL = "https://api.openai.com/v1"
        config.llm.model = "gpt-4o-mini"
        vm.load(config: config, launchAtLogin: false)

        var saveCalled = false
        vm.onSaveConfig = { _ in saveCalled = true }

        vm.rewriteEnabled = true
        vm.rewriteTrigger = .dedicatedHotkey
        vm.rewriteHotkeyConfig = HotkeyConfig(modifiers: ["alt", "ctrl"], key: "space", mode: .hold)
        vm.saveRewriteSettings()

        XCTAssertFalse(saveCalled, "与主热键冲突的改写专属热键必须拦截保存")
        XCTAssertEqual(vm.rewriteMessageKind, .error)
        XCTAssertTrue(vm.rewriteMessage.contains("冲突"))
    }

    func testSaveCustomRewriteKeyUsesIndependentSlotAndRollsBackOnYAMLFailure() async {
        struct DiskFailure: LocalizedError {
            var errorDescription: String? { "disk full" }
        }

        let slots = InMemoryKeySlots()
        slots.values[.llmCorrection] = "sk-corr-original"
        slots.values[.llmRewrite] = "sk-rw-original"

        let vm = makeViewModel(slots: slots)
        vm.load(config: AppConfig(), launchAtLogin: false)

        vm.onSaveConfig = { _ in throw DiskFailure() }

        vm.rewriteEnabled = true
        vm.rewriteLLMSource = .custom
        vm.rewriteLLMBaseURL = "https://api.anthropic.com/v1"
        vm.rewriteLLMModel = "claude-sonnet-4"
        vm.rewriteLLMAPIKey = "sk-rw-new"

        vm.saveRewriteSettings()
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(slots.values[.llmCorrection], "sk-corr-original", "绝不能覆盖校对密钥槽")
        XCTAssertEqual(slots.values[.llmRewrite], "sk-rw-original", "YAML 写盘失败必须回滚改写独立密钥槽")
        XCTAssertEqual(vm.rewriteMessageKind, .error)
    }

    func testSaveRewriteSettingsSucceedsAndUpdatesLoadedBaseline() async {
        let slots = InMemoryKeySlots()
        let vm = makeViewModel(slots: slots)
        var base = AppConfig()
        base.llm.enabled = false // 刻意关闭日常校对，验证 RW-D5 独立运行
        base.llm.baseURL = "https://api.openai.com/v1"
        base.llm.model = "gpt-4o-mini"
        vm.load(config: base, launchAtLogin: false)

        var savedConfig: AppConfig?
        vm.onSaveConfig = { updated in savedConfig = updated }

        vm.rewriteEnabled = true
        vm.rewriteLLMSource = .sameProviderModel
        vm.rewriteLLMModel = "gpt-4.1"
        vm.rewriteLLMTemperature = 0.4
        vm.rewriteMaxSelectionChars = 6000

        var didCallOnSuccess = false
        vm.saveRewriteSettings { didCallOnSuccess = true }
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertTrue(didCallOnSuccess)
        XCTAssertFalse(vm.isRewriteDraftDirty)
        XCTAssertEqual(savedConfig?.rewrite.enabled, true)
        XCTAssertEqual(savedConfig?.rewrite.llmSource, .sameProviderModel)
        XCTAssertEqual(savedConfig?.rewrite.llm.model, "gpt-4.1")
        XCTAssertEqual(savedConfig?.rewrite.maxSelectionChars, 6000)
        XCTAssertEqual(vm.rewriteMessageKind, .success)
    }

    func testTestLLMRewriteReportsMissingConfigWithoutCallingNetwork() {
        let slots = InMemoryKeySlots()
        slots.values[.llmCorrection] = ""
        let vm = makeViewModel(slots: slots)
        vm.load(config: AppConfig(), launchAtLogin: false)

        var networkCalled = false
        vm.onTestLLMRewrite = { _ in
            networkCalled = true
            return .success("ok")
        }

        vm.rewriteEnabled = true
        vm.rewriteLLMSource = .reuseCorrection
        vm.testLLMRewrite()

        XCTAssertFalse(networkCalled)
        XCTAssertEqual(vm.rewriteMessageKind, .error)
    }
}
