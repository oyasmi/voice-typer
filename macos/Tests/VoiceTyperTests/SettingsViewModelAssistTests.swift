import XCTest
@testable import VoiceTyper

@MainActor
final class SettingsViewModelAssistTests: XCTestCase {
    private final class InMemoryKeySlots {
        var values: [KeychainStore.SecretSlot: String] = [
            .llmCorrection: "sk-correction",
            .llmAssist: "sk-rewrite",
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
        config.assist.enabled = false
        config.llm.baseURL = "https://api.openai.com/v1"
        config.llm.model = "gpt-4o-mini"
        vm.load(config: config, launchAtLogin: false)

        XCTAssertFalse(vm.isAssistDraftDirty)

        vm.assistEnabled = true
        vm.assistTrigger = .dedicatedHotkey
        vm.assistGenerateWithoutSelection = true
        vm.assistMaxSelectionChars = 5000
        vm.assistLLMSource = .sameProviderModel
        vm.assistLLMModel = "gpt-4.1"
        XCTAssertTrue(vm.isAssistDraftDirty)

        vm.discardAssistDraft()
        XCTAssertFalse(vm.isAssistDraftDirty)
        XCTAssertFalse(vm.assistEnabled)
        XCTAssertEqual(vm.assistTrigger, .sharedHotkey)
        XCTAssertFalse(vm.assistGenerateWithoutSelection)
        XCTAssertEqual(vm.assistMaxSelectionChars, AssistConfig.defaultMaxSelectionChars)
        XCTAssertEqual(vm.assistLLMSource, .reuseCorrection)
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

        vm.assistEnabled = true
        vm.assistTrigger = .dedicatedHotkey
        vm.assistHotkeyConfig = HotkeyConfig(modifiers: ["alt", "ctrl"], key: "space", mode: .hold)
        vm.saveAssistSettings()

        XCTAssertFalse(saveCalled, "与主热键冲突的改写专属热键必须拦截保存")
        XCTAssertEqual(vm.assistMessageKind, .error)
        XCTAssertTrue(vm.assistMessage.contains("冲突"))
    }

    func testSaveCustomRewriteKeyUsesIndependentSlotAndRollsBackOnYAMLFailure() async {
        struct DiskFailure: LocalizedError {
            var errorDescription: String? { "disk full" }
        }

        let slots = InMemoryKeySlots()
        slots.values[.llmCorrection] = "sk-corr-original"
        slots.values[.llmAssist] = "sk-rw-original"

        let vm = makeViewModel(slots: slots)
        vm.load(config: AppConfig(), launchAtLogin: false)

        vm.onSaveConfig = { _ in throw DiskFailure() }

        vm.assistEnabled = true
        vm.assistLLMSource = .custom
        vm.assistLLMBaseURL = "https://api.anthropic.com/v1"
        vm.assistLLMModel = "claude-sonnet-4"
        vm.assistLLMAPIKey = "sk-rw-new"

        vm.saveAssistSettings()
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(slots.values[.llmCorrection], "sk-corr-original", "绝不能覆盖校对密钥槽")
        XCTAssertEqual(slots.values[.llmAssist], "sk-rw-original", "YAML 写盘失败必须回滚改写独立密钥槽")
        XCTAssertEqual(vm.assistMessageKind, .error)
    }

    func testSaveRewriteSettingsSucceedsAndUpdatesLoadedBaseline() async {
        let slots = InMemoryKeySlots()
        let vm = makeViewModel(slots: slots)
        var base = AppConfig()
        base.llm.enabled = false // 刻意关闭日常校对，验证改写与回复独立运行
        base.llm.baseURL = "https://api.openai.com/v1"
        base.llm.model = "gpt-4o-mini"
        vm.load(config: base, launchAtLogin: false)

        var savedConfig: AppConfig?
        vm.onSaveConfig = { updated in savedConfig = updated }

        vm.assistEnabled = true
        vm.assistLLMSource = .sameProviderModel
        vm.assistLLMModel = "gpt-4.1"
        vm.assistLLMTemperature = 0.4
        vm.assistMaxSelectionChars = 6000

        var didCallOnSuccess = false
        vm.saveAssistSettings { didCallOnSuccess = true }
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertTrue(didCallOnSuccess)
        XCTAssertFalse(vm.isAssistDraftDirty)
        XCTAssertEqual(savedConfig?.assist.enabled, true)
        XCTAssertEqual(savedConfig?.assist.llmSource, .sameProviderModel)
        XCTAssertEqual(savedConfig?.assist.llm.model, "gpt-4.1")
        XCTAssertEqual(savedConfig?.assist.maxSelectionChars, 6000)
        XCTAssertEqual(vm.assistMessageKind, .success)
    }

    func testTestLLMRewriteReportsMissingConfigWithoutCallingNetwork() {
        let slots = InMemoryKeySlots()
        slots.values[.llmCorrection] = ""
        let vm = makeViewModel(slots: slots)
        vm.load(config: AppConfig(), launchAtLogin: false)

        var networkCalled = false
        vm.onTestLLMAssist = { _ in
            networkCalled = true
            return .success("ok")
        }

        vm.assistEnabled = true
        vm.assistLLMSource = .reuseCorrection
        vm.testLLMAssist()

        XCTAssertFalse(networkCalled)
        XCTAssertEqual(vm.assistMessageKind, .error)
    }

    func testCrossTabSharedProviderDraftIsResolvedAndSavedWithAssist() async {
        let slots = InMemoryKeySlots()
        slots.values[.llmCorrection] = ""
        let vm = makeViewModel(slots: slots)
        var initial = AppConfig()
        initial.llm.enabled = false
        initial.llm.baseURL = ""
        initial.llm.model = ""
        vm.load(config: initial, launchAtLogin: false)

        XCTAssertFalse(vm.hasSharedCorrectionProvider)

        // 在「识别」页填写主服务商草稿但未点识别页保存，切到「改写与回复」页应实时感知草稿。
        vm.llmBaseURL = "https://api.deepseek.com/v1"
        vm.llmModel = "deepseek-chat"
        vm.llmAPIKey = "sk-shared-draft"

        XCTAssertTrue(vm.hasSharedCorrectionProvider)
        XCTAssertEqual(vm.sharedCorrectionSummary, "https://api.deepseek.com/v1 · deepseek-chat")
        XCTAssertTrue(vm.hasPendingAssistSave)

        vm.assistEnabled = true
        vm.assistLLMSource = .reuseCorrection
        if case .success(let resolved) = vm.resolveDraftAssistLLM() {
            XCTAssertEqual(resolved.baseURL, "https://api.deepseek.com/v1")
            XCTAssertEqual(resolved.model, "deepseek-chat")
            XCTAssertEqual(resolved.apiKey, "sk-shared-draft")
        } else {
            return XCTFail("复用主服务商草稿应立即解析成功")
        }

        var savedConfig: AppConfig?
        vm.onSaveConfig = { updated in savedConfig = updated }
        vm.saveAssistSettings()
        try? await Task.sleep(nanoseconds: 50_000_000)

        XCTAssertEqual(savedConfig?.llm.baseURL, "https://api.deepseek.com/v1")
        XCTAssertEqual(savedConfig?.llm.model, "deepseek-chat")
        XCTAssertEqual(savedConfig?.llm.enabled, false, "保存改写页不应擅自打开未勾选的日常自动校对开关")
        XCTAssertEqual(slots.values[.llmCorrection], "sk-shared-draft")
        XCTAssertFalse(vm.isSharedProviderDraftDirty)
        XCTAssertFalse(vm.hasPendingAssistSave)
    }
}
