import XCTest
@testable import VoiceTyper

/// 验证 `SelectionCaptureService` 的纯安全边界（RW-5 / INV-3 / INV-5）：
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
}
