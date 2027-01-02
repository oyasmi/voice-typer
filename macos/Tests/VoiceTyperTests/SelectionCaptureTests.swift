import AppKit
import XCTest
@testable import VoiceTyper

/// 验证 `SelectionCaptureService` 的纯安全边界：
/// - 超限选区直接返回 `.oversized`，绝不截断；
/// - 纯空白选区返回 `.whitespaceOnly`；
/// - `ConcealedType` / `TransientType` 敏感剪贴板拦截；
/// - 密码管理器 Bundle ID 拦截；
/// - Dvorak / QWERTY-⌘ 布局下的 `⌘C` 键位解析。
final class SelectionCaptureTests: XCTestCase {
    func testClassifyCapturedTextPreservesIndentAndNeverTruncatesOversized() {
        let code = "    func hello() {\n        print(\"hi\")\n    }"
        let ok = SelectionCaptureService.classifyCapturedText(
            code, maxChars: 100, source: .accessibility, frontmostPID: 42, rangeLocation: 10, rangeLength: code.count
        )
        guard case .captured(let ctx) = ok else {
            return XCTFail("期望 captured，实际：\(ok)")
        }
        XCTAssertEqual(ctx.text, code)
        XCTAssertEqual(ctx.charCount, code.count)
        XCTAssertEqual(ctx.source, .accessibility)
        XCTAssertEqual(ctx.frontmostPID, 42)
        XCTAssertEqual(ctx.expectedRangeLocation, 10)
        XCTAssertEqual(ctx.expectedRangeLength, code.count)
        XCTAssertEqual(ok.probeOutcome, .valid(charCount: code.count))

        // 超限选区：必须拒止并保留真实字符数，绝不截断
        let oversizedText = String(repeating: "a", count: 8001)
        let oversized = SelectionCaptureService.classifyCapturedText(oversizedText, maxChars: 8000, source: .accessibility)
        XCTAssertEqual(oversized, .oversized(charCount: 8001))
        XCTAssertEqual(oversized.probeOutcome, .oversized(charCount: 8001))

        // 纯空白与空串
        XCTAssertEqual(SelectionCaptureService.classifyCapturedText("   \n\t ", maxChars: 8000, source: .accessibility), .whitespaceOnly)
        XCTAssertEqual(SelectionCaptureService.classifyCapturedText("", maxChars: 8000, source: .accessibility), .none)
        XCTAssertEqual(SelectionCaptureService.classifyCapturedText(nil, maxChars: 8000, source: .accessibility), .none)
    }

    func testSensitivePasteboardTypesDetected() {
        XCTAssertTrue(SelectionCaptureService.hasSensitivePasteboardTypes(["public.utf8-plain-text", "org.nspasteboard.ConcealedType"]))
        XCTAssertTrue(SelectionCaptureService.hasSensitivePasteboardTypes(["org.nspasteboard.TransientType"]))
        XCTAssertFalse(SelectionCaptureService.hasSensitivePasteboardTypes(["public.utf8-plain-text", "public.rtf"]))
    }

    func testPasswordManagerBundleIDsBlockedCaseInsensitively() {
        XCTAssertTrue(SelectionCaptureService.isPasswordManagerBundleID("com.1password.1password"))
        XCTAssertTrue(SelectionCaptureService.isPasswordManagerBundleID("com.apple.Passwords"))
        XCTAssertTrue(SelectionCaptureService.isPasswordManagerBundleID("org.keepassxc.keepassxc"))
        XCTAssertTrue(SelectionCaptureService.isPasswordManagerBundleID("com.bitwarden.desktop"))
        XCTAssertFalse(SelectionCaptureService.isPasswordManagerBundleID("com.apple.Notes"))
        XCTAssertFalse(SelectionCaptureService.isPasswordManagerBundleID(nil))
    }

    func testCopyKeyResolverRespectsKeyboardLayout() {
        // Dvorak: 假设键码 23 产出 "c"
        let dvorakCode = PasteKeyResolver.characterKeyCode(
            "c", fallback: 8, layoutID: "com.apple.keylayout.Dvorak", layoutName: "Dvorak"
        ) { code in code == 23 ? "c" : nil }
        XCTAssertEqual(dvorakCode, 23)

        // Dvorak - QWERTY ⌘：按住 ⌘ 时保持 QWERTY 键位
        let qwertyCmdCode = PasteKeyResolver.characterKeyCode(
            "c", fallback: 8, layoutID: "com.apple.keylayout.DVORAK-QWERTYCMD", layoutName: "Dvorak - QWERTY ⌘"
        ) { code in code == 23 ? "c" : nil }
        XCTAssertEqual(qwertyCmdCode, 8)
    }

    func testClassifyReadOnlyIsConservativeAndDetectsExplicitReadOnlyElements() {
        // 明确可编辑信号优先判可编辑
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: "AXWebArea", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: true
        ))
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: "AXTextArea", isValueSettable: true, isSelectedTextSettable: false, isEditableAttribute: nil
        ))
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: "AXTextField", isValueSettable: false, isSelectedTextSettable: true, isEditableAttribute: nil
        ))

        // 明确只读信号：AXEditable == false / AXStaticText / 不可写 AXWebArea / 不可写 AXTextArea
        XCTAssertTrue(SelectionCaptureService.classifyReadOnly(
            role: "AXWebArea", isValueSettable: nil, isSelectedTextSettable: nil, isEditableAttribute: false
        ))
        XCTAssertTrue(SelectionCaptureService.classifyReadOnly(
            role: "AXStaticText", isValueSettable: nil, isSelectedTextSettable: nil, isEditableAttribute: nil
        ))
        XCTAssertTrue(SelectionCaptureService.classifyReadOnly(
            role: "AXWebArea", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: nil
        ))
        XCTAssertTrue(SelectionCaptureService.classifyReadOnly(
            role: "AXTextArea", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: nil
        ))

        // 属性缺失或未知角色时保守回落可编辑，绝不误拦输入框
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: "AXTextArea", isValueSettable: nil, isSelectedTextSettable: false, isEditableAttribute: nil
        ))
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: "AXUnknown", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: nil
        ))
        XCTAssertFalse(SelectionCaptureService.classifyReadOnly(
            role: nil, isValueSettable: nil, isSelectedTextSettable: nil, isEditableAttribute: nil
        ))
    }

    func testAccessibilityActivationAttributeMatchesChromiumAndElectronCaseInsensitively() {
        XCTAssertEqual(
            SelectionCaptureService.accessibilityActivationAttribute(for: "com.microsoft.edgemac"),
            "AXEnhancedUserInterface"
        )
        XCTAssertEqual(
            SelectionCaptureService.accessibilityActivationAttribute(for: "COM.GOOGLE.CHROME"),
            "AXEnhancedUserInterface"
        )
        XCTAssertEqual(
            SelectionCaptureService.accessibilityActivationAttribute(for: "company.thebrowser.Browser"),
            "AXEnhancedUserInterface"
        )
        XCTAssertEqual(
            SelectionCaptureService.accessibilityActivationAttribute(for: "com.microsoft.VSCode"),
            "AXManualAccessibility"
        )
        XCTAssertEqual(
            SelectionCaptureService.accessibilityActivationAttribute(for: "com.tinyspeck.slackmacgap"),
            "AXManualAccessibility"
        )
        XCTAssertNil(SelectionCaptureService.accessibilityActivationAttribute(for: "com.apple.Safari"))
        XCTAssertNil(SelectionCaptureService.accessibilityActivationAttribute(for: "com.tencent.xinWeChat"))
        XCTAssertNil(SelectionCaptureService.accessibilityActivationAttribute(for: "com.mitchellh.ghostty"))
        XCTAssertNil(SelectionCaptureService.accessibilityActivationAttribute(for: nil))
    }

    func testMultiSourceReadOnlyResolutionHandlesWebContentEditableAndMenuBarSignals() {
        // 网页 contenteditable 内的 AXStaticText 叶子节点：祖先可编辑必须压倒节点只读信号
        let staticTextSignal = SelectionCaptureService.classifyElementReadOnlySignal(
            role: "AXStaticText", isValueSettable: nil, isSelectedTextSettable: nil, isEditableAttribute: nil
        )
        XCTAssertEqual(staticTextSignal, .readOnly)
        XCTAssertTrue(SelectionCaptureService.resolveReadOnly(
            elementSignal: staticTextSignal, ancestorHasEditable: false
        ))
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: staticTextSignal, ancestorHasEditable: true
        ))

        // 聊天列表/单元格角色在无任何可编辑信号时判只读
        XCTAssertEqual(
            SelectionCaptureService.classifyElementReadOnlySignal(
                role: "AXCell", isValueSettable: nil, isSelectedTextSettable: nil, isEditableAttribute: nil
            ),
            .readOnly
        )

        // L1 不确定（如微信 4.x / 自绘应用走 L2 捕获选区）：以菜单栏 Cut (⌘X) 状态裁决
        let readOnlyMenu = SelectionCaptureService.MenuBarEditState(
            copyEnabled: true, cutEnabled: false, pasteEnabled: true
        )
        let editableMenu = SelectionCaptureService.MenuBarEditState(
            copyEnabled: true, cutEnabled: true, pasteEnabled: false
        )
        let pasteOnlyDisabledMenu = SelectionCaptureService.MenuBarEditState(
            copyEnabled: true, cutEnabled: nil, pasteEnabled: false
        )

        XCTAssertTrue(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate, menuState: readOnlyMenu, hasCapturedSelection: true
        ))
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate, menuState: readOnlyMenu, hasCapturedSelection: false
        ))
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate, menuState: editableMenu, hasCapturedSelection: true
        ))
        // 剪贴板为空时 Paste 也可能禁用，Cut 缺失时绝不能仅凭 Paste==false 误判只读
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate, menuState: pasteOnlyDisabledMenu, hasCapturedSelection: true
        ))
        // 明确可编辑的元素不被菜单栏覆盖
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .editable, menuState: readOnlyMenu, hasCapturedSelection: true
        ))

        // Edge / Chromium 无焦点控件（如网页只读正文拖选）：即使菜单栏 Cut 常亮（true），仍精准判只读
        XCTAssertTrue(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate,
            menuState: editableMenu,
            hasCapturedSelection: true,
            bundleID: "com.microsoft.edgemac",
            hasFocusedElement: false
        ))
        // 非 Chromium 应用或有焦点控件时，仍尊重 Cut == true 判可编辑
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate,
            menuState: editableMenu,
            hasCapturedSelection: true,
            bundleID: "com.microsoft.edgemac",
            hasFocusedElement: true
        ))
        XCTAssertFalse(SelectionCaptureService.resolveReadOnly(
            elementSignal: .indeterminate,
            menuState: editableMenu,
            hasCapturedSelection: true,
            bundleID: "com.tencent.xinWeChat",
            hasFocusedElement: false
        ))

        // 起点本身已是 AXWebArea / AXWindow / AXApplication 时，严禁向上越界爬入浏览器外壳容器
        XCTAssertFalse(SelectionCaptureService.shouldTraverseAncestorsForEditable(
            startingRole: "AXWebArea", stopAtWebArea: true
        ))
        XCTAssertFalse(SelectionCaptureService.shouldTraverseAncestorsForEditable(
            startingRole: "AXWindow", stopAtWebArea: true
        ))
        XCTAssertFalse(SelectionCaptureService.shouldTraverseAncestorsForEditable(
            startingRole: "AXApplication", stopAtWebArea: true
        ))
        // 网页内部叶子节点仍需向上检查（直到 AXWebArea 为止）以识别 contenteditable
        XCTAssertTrue(SelectionCaptureService.shouldTraverseAncestorsForEditable(
            startingRole: "AXStaticText", stopAtWebArea: true
        ))
        XCTAssertTrue(SelectionCaptureService.shouldTraverseAncestorsForEditable(
            startingRole: "AXGroup", stopAtWebArea: true
        ))
    }

    func testSharedModeClipboardFallbackRespectsSafetyGatesAndMenuBarCopy() {
        let copyOn = SelectionCaptureService.MenuBarEditState(copyEnabled: true, cutEnabled: false, pasteEnabled: nil)
        let copyOff = SelectionCaptureService.MenuBarEditState(copyEnabled: false, cutEnabled: false, pasteEnabled: nil)

        // L1 已有明确结果：绝不二次走剪贴板
        let captured = SelectionCaptureResult.captured(SelectionContext(text: "hello", source: .accessibility))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: captured, menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: .oversized(charCount: 9000), menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: .secureField, menuState: copyOn
        ))

        // 密码管理器与终端模拟器：即使 Copy 亮着也绝不在 shared_hotkey 下发 ⌘C
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.1password.1password", l1Result: .none, menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.mitchellh.ghostty", l1Result: .none, menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.googlecode.iterm2", l1Result: .unavailable, menuState: copyOn
        ))

        // 浏览器/普通应用：Copy 可用放行，Copy 不可用 0 副作用跳过，Copy 未知默认跳过
        XCTAssertTrue(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.microsoft.edgemac", l1Result: .none, menuState: copyOn
        ))
        // 若可编辑控件的 AX 已明确返回空选区（""），即使 IDE/Electron 菜单栏 Copy 常亮也绝不发 ⌘C
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.microsoft.VSCode", l1Result: .none, menuState: copyOn, confirmedEmptyByAX: true
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.microsoft.edgemac", l1Result: .none, menuState: copyOff
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.apple.Notes", l1Result: .none, menuState: nil
        ))

        // 微信 4.x 等无 AX 自绘白名单：Copy 明确禁用时仍 0 副作用跳过；Copy 未知或可用时放行安全 L2
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: .unavailable, menuState: copyOff
        ))
        XCTAssertTrue(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: .unavailable, menuState: nil
        ))
        XCTAssertTrue(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.tencent.xinWeChat", l1Result: .unavailable, menuState: copyOn
        ))

        // 整行复制编辑器（JetBrains / Sublime / Zed / VS Code）：即使 Copy 菜单常亮也禁止共享热键 L2
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.jetbrains.intellij", l1Result: .none, menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "com.sublimetext.4", l1Result: .none, menuState: copyOn
        ))
        XCTAssertFalse(SelectionCaptureService.shouldAttemptSharedModeClipboardFallback(
            bundleID: "dev.zed.Zed", l1Result: .none, menuState: copyOn
        ))
    }

    func testThreeTierEditabilityAndWeakReadOnlySplit() {
        let bothMenu = SelectionCaptureService.MenuBarEditState(copyEnabled: true, cutEnabled: true, pasteEnabled: true)
        let cutOnlyMenu = SelectionCaptureService.MenuBarEditState(copyEnabled: true, cutEnabled: true, pasteEnabled: false)

        // 文本输入类角色属性不可写 → 弱只读；非浏览器非终端且 Cut && Paste 均可用 → 翻为 editable
        let textAreaSignal = SelectionCaptureService.classifyElementReadOnlySignal(
            role: "AXTextArea", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: nil
        )
        XCTAssertEqual(textAreaSignal, .weakReadOnly)
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: textAreaSignal,
                menuState: bothMenu,
                bundleID: "com.jetbrains.intellij"
            ).confidence,
            .editable
        )
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: textAreaSignal,
                menuState: cutOnlyMenu,
                bundleID: "com.jetbrains.intellij"
            ).confidence,
            .readOnly
        )
        // 终端（Ghostty）与 Chromium 即使菜单常亮也绝不被弱只读翻盘
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: textAreaSignal,
                menuState: bothMenu,
                bundleID: "com.mitchellh.ghostty"
            ).confidence,
            .readOnly
        )
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: textAreaSignal,
                menuState: bothMenu,
                bundleID: "com.microsoft.edgemac"
            ).confidence,
            .readOnly
        )

        // AXWebArea 属强只读，即使 Edge 菜单 Cut && Paste 均亮着也绝不翻盘
        let webAreaSignal = SelectionCaptureService.classifyElementReadOnlySignal(
            role: "AXWebArea", isValueSettable: false, isSelectedTextSettable: false, isEditableAttribute: nil
        )
        XCTAssertEqual(webAreaSignal, .readOnly)
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: webAreaSignal,
                menuState: bothMenu,
                bundleID: "com.microsoft.edgemac"
            ).confidence,
            .readOnly
        )

        // 无正向可编辑信号也无只读信号 → uncertain（走安全结果卡片而非盲目粘贴）
        XCTAssertEqual(
            SelectionCaptureService.resolveEditabilityConfidence(
                elementSignal: .indeterminate,
                menuState: nil,
                bundleID: "com.tencent.xinWeChat"
            ).confidence,
            .uncertain
        )
    }

    func testSelectionVerificationAndHudSnippet() {
        // Range 与正文均一致 → 通过
        XCTAssertTrue(SelectionCaptureService.isVerifiedSelectionMatch(
            expectedText: "hello",
            expectedRangeLocation: 10,
            expectedRangeLength: 5,
            currentRangeLocation: 10,
            currentRangeLength: 5,
            currentText: "hello"
        ))
        // 选区被取消（length == 0）或移动到别处 → 拦截
        XCTAssertFalse(SelectionCaptureService.isVerifiedSelectionMatch(
            expectedText: "hello",
            expectedRangeLocation: 10,
            expectedRangeLength: 5,
            currentRangeLocation: 10,
            currentRangeLength: 0,
            currentText: ""
        ))
        XCTAssertFalse(SelectionCaptureService.isVerifiedSelectionMatch(
            expectedText: "hello",
            expectedRangeLocation: 10,
            expectedRangeLength: 5,
            currentRangeLocation: 20,
            currentRangeLength: 5,
            currentText: "hello"
        ))
        // 同位置但正文已切换（例如切换标签页/会话）→ 拦截
        XCTAssertFalse(SelectionCaptureService.isVerifiedSelectionMatch(
            expectedText: "hello",
            expectedRangeLocation: nil,
            expectedRangeLength: nil,
            currentRangeLocation: nil,
            currentRangeLength: nil,
            currentText: "world"
        ))
        // AX 读不到（nil）→ 保守放行
        XCTAssertTrue(SelectionCaptureService.isVerifiedSelectionMatch(
            expectedText: "hello",
            expectedRangeLocation: 10,
            expectedRangeLength: 5,
            currentRangeLocation: nil,
            currentRangeLength: nil,
            currentText: nil
        ))

        // HUD 选区摘要折叠空白并截断
        XCTAssertEqual(SelectionContext.hudSnippet(for: "  你好，\n  世界  "), "你好， 世界")
        XCTAssertEqual(SelectionContext.hudSnippet(for: "不好意思，这个需求因为接口联调卡住了"), "不好意思，这个需求因为接…")
        XCTAssertNil(SelectionContext.hudSnippet(for: "   \n\t  "))
    }

    @MainActor
    func testClipboardFallbackRestoresReusableSnapshotAndPreservesLaterCopy() {
        let board = NSPasteboard.withUniqueName()
        defer { board.releaseGlobally() }
        let service = TextInsertionService(pasteboard: board)
        func write(_ text: String) {
            board.clearContents()
            XCTAssertTrue(board.setString(text, forType: .string))
        }
        write("原内容")
        for _ in 0..<2 {
            let snapshot = service.takePasteboardSnapshot()
            XCTAssertFalse(snapshot.skipRestore)
            write("选区")
            XCTAssertTrue(service.restorePasteboardSnapshotImmediately(snapshot, expectedCount: board.changeCount))
            let types = (board.pasteboardItems ?? []).flatMap { $0.types.map { $0.rawValue } }
            XCTAssertFalse(SelectionCaptureService.hasSensitivePasteboardTypes(types))
            XCTAssertTrue(service.copyTemporarilyToClipboard(text: "结果", restoreAfter: 30, deferRestoreUntilDismiss: true))
            service.flushPendingRestoreImmediately()
            XCTAssertEqual(board.string(forType: .string), "原内容")
        }
        let snapshot = service.takePasteboardSnapshot()
        write("选区")
        let observed = board.changeCount
        write("用户新复制")
        XCTAssertFalse(service.restorePasteboardSnapshotImmediately(snapshot, expectedCount: observed))
        XCTAssertEqual(board.string(forType: .string), "用户新复制")
    }

    func testMissingTextIsNotAnEmptyInsertionPoint() {
        XCTAssertEqual(SelectionCaptureService.emptyProbe(rangeLength: 5, confirmedEmpty: true), .conflict)
        XCTAssertEqual(SelectionCaptureService.emptyProbe(rangeLength: 0, confirmedEmpty: true), .none)
        XCTAssertEqual(SelectionCaptureService.emptyProbe(rangeLength: nil, confirmedEmpty: false), .unavailable)
    }

    func testExpandedActivationListsDedicatedIdeSkipAndLateCopyGuard() {
        XCTAssertEqual(SelectionCaptureService.accessibilityActivationAttribute(for: "org.mozilla.firefox"), "AXEnhancedUserInterface")
        XCTAssertEqual(SelectionCaptureService.accessibilityActivationAttribute(for: "app.zen-browser.zen"), "AXEnhancedUserInterface")
        XCTAssertEqual(SelectionCaptureService.accessibilityActivationAttribute(for: "com.bytedance.lark"), "AXManualAccessibility")

        // 独立热键在 IDE 空光标确认无选区时不发 L2 ⌘C，避免误复制整行，保证可触发无选区生成
        XCTAssertTrue(SelectionCaptureService.shouldSkipDedicatedClipboardFallback(bundleID: "com.microsoft.vscode", confirmedEmptyByAX: true))
        XCTAssertTrue(SelectionCaptureService.shouldSkipDedicatedClipboardFallback(bundleID: "com.jetbrains.intellij", confirmedEmptyByAX: true))
        XCTAssertFalse(SelectionCaptureService.shouldSkipDedicatedClipboardFallback(bundleID: "com.microsoft.vscode", confirmedEmptyByAX: false))
        XCTAssertFalse(SelectionCaptureService.shouldSkipDedicatedClipboardFallback(bundleID: "com.tencent.xinwechat", confirmedEmptyByAX: true))

        // L2 模拟复制退出后短窗内迟到写入守卫
        XCTAssertTrue(SelectionCaptureService.shouldRestoreLateCopy(baselineChangeCount: 10, currentChangeCount: 11, sameTarget: true, hasSensitiveTypes: false))
        XCTAssertFalse(SelectionCaptureService.shouldRestoreLateCopy(baselineChangeCount: 10, currentChangeCount: 10, sameTarget: true, hasSensitiveTypes: false))
        XCTAssertFalse(SelectionCaptureService.shouldRestoreLateCopy(baselineChangeCount: 10, currentChangeCount: 11, sameTarget: false, hasSensitiveTypes: false))
        XCTAssertFalse(SelectionCaptureService.shouldRestoreLateCopy(baselineChangeCount: 10, currentChangeCount: 11, sameTarget: true, hasSensitiveTypes: true))
    }
}
