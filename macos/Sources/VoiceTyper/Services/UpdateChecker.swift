import Foundation

/// 手动触发的版本检查：读 GitHub Releases 的 latest 接口，与本地
/// `CFBundleShortVersionString` 比较。
///
/// **刻意不做后台自动检查**，也不引入 Sparkle：
/// - 自动检查意味着这个"音频只在本机处理"的工具会在用户不知情时定期联网，与产品定位相悖；
/// - Sparkle 需要 appcast 托管 + 更新签名密钥管理这整套发布基础设施（超出当前范围）。
///   而"用户根本不知道有新版本"这个问题，一个菜单项就能解决掉大半。
///
/// 因此这里只在用户主动点「检查更新…」时发一次请求，不落盘任何状态、不上报任何信息。
enum UpdateChecker {
    struct Release: Equatable {
        let version: String
        let pageURL: URL
    }

    enum Outcome: Equatable {
        case upToDate(current: String)
        case updateAvailable(Release)
        /// 拿到了发布信息但无法解析出版本号：不猜测，直接把发布页给用户自己判断。
        case indeterminate(pageURL: URL)
    }

    enum CheckError: LocalizedError {
        case httpStatus(Int)
        case rateLimited
        case malformedResponse

        var errorDescription: String? {
            switch self {
            case .httpStatus(let code):
                return LF("GitHub 返回 HTTP %d", code)
            case .rateLimited:
                return L("GitHub 接口访问过于频繁（已触发速率限制），请稍后再试或直接访问发布页。")
            case .malformedResponse:
                return L("无法解析 GitHub 的响应")
            }
        }
    }

    private static let latestReleaseURL = URL(
        string: "https://api.github.com/repos/oyasmi/voice-typer/releases/latest"
    )!

    static func checkForUpdate(currentVersion: String = AppConstants.version) async throws -> Outcome {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 10
        configuration.timeoutIntervalForResource = 15
        let session = URLSession(configuration: configuration)
        defer { session.finishTasksAndInvalidate() }

        var request = URLRequest(url: latestReleaseURL)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        // GitHub API 要求带 User-Agent，缺失时可能直接 403。
        request.setValue("VoiceTyper/\(currentVersion)", forHTTPHeaderField: "User-Agent")

        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw CheckError.malformedResponse
        }
        guard (200..<300).contains(http.statusCode) else {
            if http.statusCode == 429
                || (http.statusCode == 403 && http.value(forHTTPHeaderField: "X-RateLimit-Remaining") == "0") {
                throw CheckError.rateLimited
            }
            throw CheckError.httpStatus(http.statusCode)
        }
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw CheckError.malformedResponse
        }

        let parsedURL = (json["html_url"] as? String).flatMap(URL.init(string:))
        let pageURL = Self.validatedReleaseURL(parsedURL)
            ?? AppConstants.repositoryURL.appendingPathComponent("releases")

        guard let tag = json["tag_name"] as? String,
              let comparison = compareVersionStrings(tag, currentVersion) else {
            return .indeterminate(pageURL: pageURL)
        }

        if comparison == .orderedDescending {
            return .updateAvailable(Release(version: tag, pageURL: pageURL))
        }
        return .upToDate(current: currentVersion)
    }

    /// 校验发布页链接仅指向 https://github.com/oyasmi/voice-typer/（无 userinfo，防止响应被篡改导向非官方仓库）。
    static func validatedReleaseURL(_ url: URL?) -> URL? {
        guard let url,
              url.scheme?.lowercased() == "https",
              url.user == nil,
              url.password == nil,
              let host = url.host?.lowercased(),
              host == "github.com" || host == "www.github.com",
              url.path.lowercased().hasPrefix("/oyasmi/voice-typer/") else {
            return nil
        }
        return url
    }

    /// 完整版本字符串比较（遵循 SemVer 2.0）：先比点分主版本号；主版本相同时，
    /// 正式版 > 预发布版（`3.6.7 > 3.6.7-beta.1`），两个预发布版按点分标识逐段比较（`rc.1 > beta.2`）。
    static func compareVersionStrings(_ lhs: String, _ rhs: String) -> ComparisonResult? {
        guard let leftParts = versionComponents(from: lhs),
              let rightParts = versionComponents(from: rhs) else {
            return nil
        }
        let numeric = compare(leftParts, rightParts)
        if numeric != .orderedSame { return numeric }
        let leftPre = prereleaseComponents(from: lhs)
        let rightPre = prereleaseComponents(from: rhs)
        switch (leftPre, rightPre) {
        case (nil, nil): return .orderedSame
        case (nil, .some): return .orderedDescending
        case (.some, nil): return .orderedAscending
        case (.some(let l), .some(let r)):
            for i in 0..<max(l.count, r.count) {
                if i >= l.count { return .orderedAscending }
                if i >= r.count { return .orderedDescending }
                let a = l[i]
                let b = r[i]
                if let ai = Int(a), let bi = Int(b) {
                    if ai != bi { return ai < bi ? .orderedAscending : .orderedDescending }
                } else {
                    let cmp = a.compare(b, options: [.caseInsensitive, .numeric])
                    if cmp != .orderedSame { return cmp }
                }
            }
            return .orderedSame
        }
    }

    private static func prereleaseComponents(from raw: String) -> [String]? {
        // 查找主版本号之后是否紧跟 `-alpha` / `-beta.1` / `-rc.1` 等预发布标识（忽略 `+build` 元数据）。
        guard let digitStart = raw.firstIndex(where: { $0.isASCII && $0.isNumber }) else { return nil }
        var cursor = digitStart
        while cursor < raw.endIndex {
            let ch = raw[cursor]
            if (ch.isASCII && ch.isNumber) || ch == "." {
                cursor = raw.index(after: cursor)
            } else {
                break
            }
        }
        guard cursor < raw.endIndex, raw[cursor] == "-" else { return nil }
        let start = raw.index(after: cursor)
        guard start < raw.endIndex else { return nil }
        let suffix = raw[start...].split(separator: "+", maxSplits: 1).first ?? ""
        let parts = suffix.split(separator: ".").map(String.init)
        return parts.isEmpty ? nil : parts
    }

    // MARK: - 版本号解析

    /// 从任意 tag 文本里取出第一串点分十进制数（`v3.2.1` / `3.2.1` / `macos-3.2.1-beta`
    /// 都能命中）。取不到就返回 nil，由调用方回落到"直接给发布页链接"，不做猜测性比较。
    static func versionComponents(from raw: String) -> [Int]? {
        var components: [Int] = []
        var current: Int?
        var started = false

        for character in raw {
            if character.isASCII, character.isNumber, let value = character.wholeNumberValue {
                let (mul, overflow1) = (current ?? 0).multipliedReportingOverflow(by: 10)
                let (sum, overflow2) = mul.addingReportingOverflow(value)
                guard !overflow1, !overflow2 else { return nil }
                current = sum
                started = true
            } else if character == "." {
                if let value = current {
                    components.append(value)
                    current = nil
                } else if started {
                    // "3.." 这类：数字段已经结束，不再往后找。
                    break
                }
                // 还没开始收集数字时（如 "v." 前缀里的点）忽略。
            } else if started {
                break
            }
        }
        if let value = current {
            components.append(value)
        }
        return components.isEmpty ? nil : components
    }

    /// 逐段比较，缺失的段按 0 处理（`3.2` 与 `3.2.0` 等价）。
    static func compare(_ lhs: [Int], _ rhs: [Int]) -> ComparisonResult {
        let count = max(lhs.count, rhs.count)
        for index in 0..<count {
            let left = index < lhs.count ? lhs[index] : 0
            let right = index < rhs.count ? rhs[index] : 0
            if left > right { return .orderedDescending }
            if left < right { return .orderedAscending }
        }
        return .orderedSame
    }
}
