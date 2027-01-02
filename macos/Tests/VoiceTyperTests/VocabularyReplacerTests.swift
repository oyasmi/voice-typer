import XCTest
@testable import VoiceTyper

/// 确定性词汇替换。规则用例来自与 Windows 共享的 `vocabulary_cases.json`。
final class VocabularyReplacerTests: XCTestCase {
    private struct Case: Decodable {
        let input: String
        let expected: String
        let formatted: String?
        let note: String
    }

    private struct Group: Decodable {
        let name: String
        let vocabulary: [VocabularyEntry]
        let cases: [Case]
    }

    private struct CaseFile: Decodable {
        let version: Int
        let groups: [Group]
    }

    private func loadGroups() throws -> [Group] {
        let bundle = Bundle(for: VocabularyReplacerTests.self)
        let url = try XCTUnwrap(bundle.url(forResource: "vocabulary_cases", withExtension: "json"))
        let file = try JSONDecoder().decode(CaseFile.self, from: Data(contentsOf: url))
        XCTAssertEqual(file.version, 1)
        return file.groups
    }

    private func replacer(_ entries: [VocabularyEntry]) -> VocabularyReplacer {
        VocabularyReplacer(VocabularyConfig(entries: entries).validated())
    }

    func testSharedFixtureCases() throws {
        let groups = try loadGroups()
        XCTAssertGreaterThanOrEqual(groups.flatMap(\.cases).count, 27, "规格要求的初始用例不得减少")
        for group in groups {
            let replacer = replacer(group.vocabulary)
            for item in group.cases {
                XCTAssertEqual(replacer.apply(item.input), item.expected, "\(group.name)：\(item.note)")
                if let formatted = item.formatted {
                    XCTAssertEqual(
                        OutputFormatter.formatForOutput(item.input, vocabulary: replacer), formatted,
                        "\(group.name)（formatForOutput）：\(item.note)"
                    )
                }
            }
        }
    }

    /// 幂等是硬性要求：处理链里替换会跑两次（LLM 之前、上屏之前）。
    func testApplyIsIdempotentOnFixtures() throws {
        for group in try loadGroups() {
            let replacer = replacer(group.vocabulary)
            for item in group.cases {
                let once = replacer.apply(item.input)
                XCTAssertEqual(replacer.apply(once), once, "\(group.name)：\(item.note)")
            }
        }
    }

    /// 性质测试：term、alias、它们的小写形式与常见填充片段随机拼接，`apply` 都幂等。
    func testApplyIsIdempotentOnRandomConcatenations() throws {
        var state: UInt64 = 7
        func next() -> Int {
            state = state &* 6_364_136_223_846_793_005 &+ 1_442_695_040_888_963_407
            return Int(state >> 33)
        }
        for group in try loadGroups() {
            let replacer = replacer(group.vocabulary)
            var pieces = ["的", "用", " ", "-", "a", "x1", "，", "code", "Code", "voice", "typer", "4o", "gpt"]
            for entry in group.vocabulary {
                pieces.append(entry.term)
                pieces.append(entry.term.lowercased())
                pieces.append(contentsOf: entry.aliases)
            }
            for _ in 0..<2000 {
                let text = (0..<(1 + next() % 8)).map { _ in pieces[next() % pieces.count] }.joined()
                let once = replacer.apply(text)
                XCTAssertEqual(replacer.apply(once), once, "\(group.name)：「\(text)」")
            }
        }
    }

    func testEmptyVocabularyIsNoOp() {
        XCTAssertTrue(VocabularyReplacer.empty.isEmpty)
        XCTAssertEqual(VocabularyReplacer.empty.apply("用克劳德写 voice typer"), "用克劳德写 voice typer")
        XCTAssertTrue(VocabularyReplacer.empty.terms.isEmpty)
    }

    /// LLM 词表只放 term，按词汇表顺序。
    func testTermsKeepVocabularyOrder() {
        let replacer = replacer([
            VocabularyEntry(term: "Claude", aliases: ["克劳德"]),
            VocabularyEntry(term: "张三丰"),
        ])
        XCTAssertEqual(replacer.terms, ["Claude", "张三丰"])
    }

    /// 空格与连字符交错的写法（长度 ≤ 50 字符，合法通过 `validated()`）编译后会形成交替的
    /// `.optionalSeparator(allowsHyphen: true)` 与 `.literal("-")`；面对连续连字符但末尾失配的输入时，
    /// 旧递归回溯会退化为 O(2^k)（此处 20 × 2^23 ≈ 1.67 亿次分支），线性 NFA 则在数毫秒内完成。
    func testPathologicalAlternatingHyphenPatternRunsInLinearTime() {
        // 长度 = 2 + 45 + 2 = 49 ≤ 50，不触发过长截断。
        let pathologicalAlias = "a " + Array(repeating: "-", count: 23).joined(separator: " ") + " b"
        let replacer = replacer([
            VocabularyEntry(term: "TargetTerm", aliases: [pathologicalAlias]),
        ])

        let mismatchInput = String(repeating: "a", count: 20) + String(repeating: "-", count: 46) + "x"
        let start = CFAbsoluteTimeGetCurrent()
        XCTAssertEqual(replacer.apply(mismatchInput), mismatchInput)
        let elapsedMs = (CFAbsoluteTimeGetCurrent() - start) * 1000
        XCTAssertLessThan(elapsedMs, 100, "线性 NFA 匹配应在数毫秒内完成，实际耗时 \(elapsedMs)ms")

        // 同时验证可匹配时仍严格取最长消费区间（23 组可选+字面连字符 + b 前 1 个可选连字符 = 47 个连字符）。
        let matchInput = "a" + String(repeating: "-", count: 47) + "b--"
        XCTAssertEqual(replacer.apply(matchInput), "TargetTerm--")
    }

    /// 单汉字低置信度备选吸收了右侧/左侧 alias 首尾字作上下文锚点时，alias 被替换为 term 后仍应重锚定保留，
    /// 同时完整 alias 本身仍被丢弃且结果满足幂等。
    func testReconcileHintsPreservesSingleCharHintsAnchoredToReplacedAliasNeighbor() {
        let replacer = replacer([
            VocabularyEntry(term: "Claude", aliases: ["克劳德"]),
            VocabularyEntry(term: "VoiceTyper", aliases: ["语音打字"]),
        ])

        // 1. 右侧上下文锚点为 alias 首字（"在克" 备选 "再克"，正文 "在克劳德里" → "在Claude里"）
        let rightHints = [
            AcousticHint(surface: "在克", alternatives: ["再克"], bestMargin: 0.4),
            AcousticHint(surface: "克劳德", alternatives: ["可劳德"], bestMargin: 0.3),
        ]
        let (rightActive, rightDropped) = replacer.reconcileHints(rightHints, inReplacedText: "在Claude里")
        XCTAssertEqual(rightDropped, 1)
        XCTAssertEqual(rightActive.count, 1)
        XCTAssertEqual(rightActive[0].surface, "在Claude")
        XCTAssertEqual(rightActive[0].alternatives, ["再Claude"])

        // 幂等性校验
        let (againActive, againDropped) = replacer.reconcileHints(rightActive, inReplacedText: "在Claude里")
        XCTAssertEqual(againDropped, 0)
        XCTAssertEqual(againActive, rightActive)

        // 2. 左侧上下文锚点为 alias 尾字（"德在" 备选 "德再"，正文 "克劳德在写" → "Claude在写"）
        let leftHints = [
            AcousticHint(surface: "德在", alternatives: ["德再"], bestMargin: 0.4),
        ]
        let (leftActive, leftDropped) = replacer.reconcileHints(leftHints, inReplacedText: "Claude在写")
        XCTAssertEqual(leftDropped, 0)
        XCTAssertEqual(leftActive.count, 1)
        XCTAssertEqual(leftActive[0].surface, "Claude在")
        XCTAssertEqual(leftActive[0].alternatives, ["Claude再"])
    }
}
