import XCTest
@testable import VoiceTyper

/// 中英双语的覆盖率与文案质量闸门。
///
/// 文案表用中文原文做键，好处是漏翻不会让界面出现键名，坏处是漏翻会"静默地"退回中文——
/// 英文用户看到半个中文界面，而代码本身照常编译通过。这组测试把这件事变成可见的失败：
/// 1. 扫描全部源码里的 `L("…")` / `LF("…")` / `LP("…")`，要求每条都能在对应英文表里查到、无冗余旧键且占位符一致；
/// 2. 守住英文表的标点、拼写与核心术语一致性（禁止全角标点、ASCII `...`、`cancelled`、`deep thinking`、`HUD` 等）；
/// 3. 扫描 `UI/` 目录，防止新增未包裹 `L()` / `LF()` / `LP()` 的裸中文界面文案。
final class LocalizationTests: XCTestCase {
    /// 源码根目录。测试宿主里拿不到仓库路径，用本文件的编译期路径回溯。
    private static func sourcesDirectory() -> URL {
        URL(fileURLWithPath: #filePath)            // …/macos/Tests/VoiceTyperTests/LocalizationTests.swift
            .deletingLastPathComponent()           // …/macos/Tests/VoiceTyperTests
            .deletingLastPathComponent()           // …/macos/Tests
            .deletingLastPathComponent()           // …/macos
            .appendingPathComponent("Sources/VoiceTyper", isDirectory: true)
    }

    /// 从源码里抓出所有匹配正则的本地化中文键。
    private func collectKeysFromSources(pattern regexPattern: String) throws -> Set<String> {
        let root = Self.sourcesDirectory()
        let enumerator = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil)
        var keys = Set<String>()
        let pattern = try NSRegularExpression(pattern: regexPattern)

        while let url = enumerator?.nextObject() as? URL {
            guard url.pathExtension == "swift" else { continue }
            guard url.lastPathComponent != "Strings+en.swift" else { continue }
            let content = try String(contentsOf: url, encoding: .utf8)
            let range = NSRange(content.startIndex..<content.endIndex, in: content)
            for match in pattern.matches(in: content, range: range) {
                guard let keyRange = Range(match.range(at: 1), in: content) else { continue }
                keys.insert(String(content[keyRange]))
            }
        }
        return keys
    }

    /// 把源码字面量里的转义还原成运行期真正的字符串（键在运行期就是还原后的形态）。
    private func unescape(_ literal: String) -> String {
        literal
            .replacingOccurrences(of: "\\n", with: "\n")
            .replacingOccurrences(of: "\\t", with: "\t")
            .replacingOccurrences(of: "\\\"", with: "\"")
            .replacingOccurrences(of: "\\\\", with: "\\")
    }

    /// 提取格式占位符（支持顺序 `%@`/`%d`/`%.2f`/`%%` 与位置重排 `%1$@`/`%2$d`），返回按规范化签名排序的集合。
    private func normalizedPlaceholders(in text: String) throws -> [String] {
        let pattern = try NSRegularExpression(pattern: "%(?:(\\d+)\\$)?([0-9.]*[@dfs%])")
        let range = NSRange(text.startIndex..<text.endIndex, in: text)
        var result: [String] = []
        for match in pattern.matches(in: text, range: range) {
            guard let specRange = Range(match.range(at: 2), in: text) else { continue }
            let spec = String(text[specRange])
            if spec == "%" { continue } // 转义百分号 `%%` 不占参数
            result.append("%" + spec)
        }
        return result.sorted()
    }

    func testEveryLocalizedKeyHasEnglishTranslation() throws {
        let keys = try collectKeysFromSources(pattern: #"\bLF?\(\s*"((?:[^"\\]|\\.)*)""#)
        XCTAssertGreaterThan(keys.count, 100, "没有扫描到足够的文案调用，正则或路径可能失效")

        let missing = keys
            .map(unescape)
            .filter { L10n.englishTable[$0] == nil }
            .sorted()
        XCTAssertTrue(missing.isEmpty, "以下文案缺少英文翻译：\n" + missing.joined(separator: "\n"))
    }

    func testEveryPluralLocalizedKeyHasEnglishTranslation() throws {
        let keys = try collectKeysFromSources(pattern: #"\bLP\(\s*"((?:[^"\\]|\\.)*)""#)
        XCTAssertFalse(keys.isEmpty, "没有扫描到任何 LP(...) 单复数文案调用")

        let unescaped = Set(keys.map(unescape))
        let missing = unescaped.filter { L10n.englishPluralTable[$0] == nil }.sorted()
        XCTAssertTrue(missing.isEmpty, "以下单复数文案缺少英文翻译：\n" + missing.joined(separator: "\n"))

        let stale = L10n.englishPluralTable.keys.filter { !unescaped.contains($0) }.sorted()
        XCTAssertTrue(stale.isEmpty, "英文单复数表里有源码已不再使用的条目：\n" + stale.joined(separator: "\n"))
    }

    func testPlaceholdersMatchBetweenLanguages() throws {
        for (zh, en) in L10n.englishTable {
            let zhPlaceholders = try normalizedPlaceholders(in: zh)
            let enPlaceholders = try normalizedPlaceholders(in: en)
            XCTAssertEqual(zhPlaceholders, enPlaceholders, "占位符不一致：\(zh)")
        }
        for (zh, pair) in L10n.englishPluralTable {
            let zhPlaceholders = try normalizedPlaceholders(in: zh)
            XCTAssertEqual(zhPlaceholders, try normalizedPlaceholders(in: pair.singular), "单数占位符不一致：\(zh)")
            XCTAssertEqual(zhPlaceholders, try normalizedPlaceholders(in: pair.plural), "复数占位符不一致：\(zh)")
        }
    }

    func testEnglishTableHasNoStaleEntries() throws {
        let keys = Set(try collectKeysFromSources(pattern: #"\bLF?\(\s*"((?:[^"\\]|\\.)*)""#).map(unescape))
        let stale = L10n.englishTable.keys.filter { !keys.contains($0) }.sorted()
        XCTAssertTrue(stale.isEmpty, "英文表里有源码已不再使用的条目：\n" + stale.joined(separator: "\n"))
    }

    func testEnglishCopyStyleAndTerminologyLint() throws {
        let fullWidthPunct = CharacterSet(charactersIn: "（）「」：、，。！？【】《》")
        let forbiddenPatterns: [(String, NSRegularExpression)] = try [
            ("ASCII 省略号 '...'", NSRegularExpression(pattern: #"\.\.\."#)),
            ("英式拼写 'cancelled'", NSRegularExpression(pattern: #"\bcancelled\b"#, options: .caseInsensitive)),
            ("直译词 'deep thinking'", NSRegularExpression(pattern: #"deep thinking"#, options: .caseInsensitive)),
            ("旧术语 'raw recognition'", NSRegularExpression(pattern: #"raw recognition"#, options: .caseInsensitive)),
            ("旧术语 'AI correction'", NSRegularExpression(pattern: #"\bAI correction\b"#, options: .caseInsensitive)),
            ("旧术语 'Text correction'", NSRegularExpression(pattern: #"\bText correction\b"#, options: .caseInsensitive)),
            ("按钮名不一致 'Save and Apply'", NSRegularExpression(pattern: #"Save and Apply"#)),
            ("内部术语 'HUD'", NSRegularExpression(pattern: #"\bHUD\b"#)),
        ]

        var allEnglish: [(String, String)] = L10n.englishTable.map { ($0.key, $0.value) }
        for (zh, pair) in L10n.englishPluralTable {
            allEnglish.append((zh + " [singular]", pair.singular))
            allEnglish.append((zh + " [plural]", pair.plural))
        }

        var violations: [String] = []
        for (key, en) in allEnglish {
            if en.unicodeScalars.contains(where: { fullWidthPunct.contains($0) }) {
                violations.append("含全角标点: \(key) -> \(en)")
            }
            if en.contains("\"") {
                violations.append("含直引号 '\"'（请改用弯引号 “”）: \(key) -> \(en)")
            }
            let range = NSRange(en.startIndex..<en.endIndex, in: en)
            for (label, regex) in forbiddenPatterns where regex.firstMatch(in: en, range: range) != nil {
                violations.append("命中禁用写法 [\(label)]: \(key) -> \(en)")
            }
        }
        XCTAssertTrue(violations.isEmpty, "英文文案规范检查未通过：\n" + violations.joined(separator: "\n"))
    }

    func testUiSourcesHaveNoUnlocalizedChinese() throws {
        let uiRoot = Self.sourcesDirectory().appendingPathComponent("UI", isDirectory: true)
        let enumerator = FileManager.default.enumerator(at: uiRoot, includingPropertiesForKeys: nil)
        let cjk = try NSRegularExpression(pattern: #"[\u4e00-\u9fff]"#)
        let l10nPrefix = try NSRegularExpression(pattern: #"\bL[FP]?\(\s*$"#)
        let allowedLiterals: Set<String> = ["中文", "字"]

        var violations: [String] = []
        while let url = enumerator?.nextObject() as? URL {
            guard url.pathExtension == "swift" else { continue }
            let lines = try String(contentsOf: url, encoding: .utf8).components(separatedBy: .newlines)
            for (index, line) in lines.enumerated() {
                let trimmed = line.trimmingCharacters(in: .whitespaces)
                if trimmed.hasPrefix("//") || trimmed.hasPrefix("/*") || trimmed.hasPrefix("*") { continue }
                if line.contains("AppLog.") || line.contains("Logger(") || line.contains("fatalError") { continue }

                var inString = false
                var escaped = false
                var startIdx = line.startIndex
                var i = line.startIndex
                while i < line.endIndex {
                    let ch = line[i]
                    if !inString {
                        let next = line.index(after: i)
                        if ch == "/", next < line.endIndex, line[next] == "/" { break }
                        if ch == "\"" {
                            inString = true
                            startIdx = i
                        }
                    } else if escaped {
                        escaped = false
                    } else if ch == "\\" {
                        escaped = true
                    } else if ch == "\"" {
                        let contentStart = line.index(after: startIdx)
                        let literal = String(line[contentStart..<i])
                        inString = false
                        let litRange = NSRange(literal.startIndex..<literal.endIndex, in: literal)
                        if !allowedLiterals.contains(literal), cjk.firstMatch(in: literal, range: litRange) != nil {
                            let before = String(line[..<startIdx]).trimmingCharacters(in: .whitespaces)
                            let prev = index > 0 ? lines[index - 1].trimmingCharacters(in: .whitespaces) : ""
                            let context = before.isEmpty ? prev : before
                            let ctxRange = NSRange(context.startIndex..<context.endIndex, in: context)
                            if l10nPrefix.firstMatch(in: context, range: ctxRange) == nil {
                                violations.append("\(url.lastPathComponent):\(index + 1): \"\(literal)\"")
                            }
                        }
                    }
                    i = line.index(after: i)
                }
            }
        }
        XCTAssertTrue(violations.isEmpty, "UI 层存在未接入本地化的裸中文文案：\n" + violations.joined(separator: "\n"))
    }

    func testLookupFallsBackToChineseWhenUntranslated() {
        L10n.setLanguage(.en)
        defer { L10n.setLanguage(.zh) }
        XCTAssertEqual(L10n.string("这条文案不存在于英文表"), "这条文案不存在于英文表")
        XCTAssertEqual(L10n.string("就绪"), "Ready")
    }

    func testFormattingAndPluralsUseActiveLanguage() {
        L10n.setLanguage(.en)
        defer { L10n.setLanguage(.zh) }
        XCTAssertEqual(LF("下载模型 %d%%", 42), "Downloading model 42%")
        XCTAssertEqual(LP("%d 字", count: 1, 1), "1 char")
        XCTAssertEqual(LP("%d 字", count: 5, 5), "5 chars")
        XCTAssertEqual(LP("已选 %d 字", count: 1, 1), "Selected 1 char")
        XCTAssertEqual(LP("已选 %d 字", count: 12, 12), "Selected 12 chars")
    }

    func testPreferredSystemLanguageSeedsFreshInstallOnly() {
        XCTAssertEqual(L10n.preferredSystemLanguage(preferredLanguages: ["en-US", "zh-Hans"]), .en)
        XCTAssertEqual(L10n.preferredSystemLanguage(preferredLanguages: ["zh-Hans-CN", "en-US"]), .zh)
        XCTAssertEqual(L10n.preferredSystemLanguage(preferredLanguages: []), .zh)

        let suiteName = "com.voicetyper.tests.l10n.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        defer {
            defaults.removePersistentDomain(forName: suiteName)
            L10n.setLanguage(.zh)
        }

        // 全新安装（无镜像且无 config.yaml）按系统语言定种
        L10n.setLanguage(.zh)
        L10n.bootstrap(defaults: defaults, configExists: false, preferredLanguages: ["en-US"])
        XCTAssertEqual(L10n.current, .en)

        // 已有 config.yaml 但无镜像时保持中文以兼容旧配置
        L10n.setLanguage(.zh)
        L10n.bootstrap(defaults: defaults, configExists: true, preferredLanguages: ["en-US"])
        XCTAssertEqual(L10n.current, .zh)

        // persistMirror 只写镜像，不突变当前运行期语言
        L10n.persistMirror(.en, defaults: defaults)
        XCTAssertEqual(L10n.current, .zh)
        XCTAssertEqual(defaults.string(forKey: L10n.defaultsKey), "en")
    }
}
