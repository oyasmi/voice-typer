import CryptoKit
import Foundation

/// 首次启动时从 ModelScope 拉取 SenseVoice-Small 权重。
///
/// 端点与 sha256 均已实测验证：
/// `https://www.modelscope.cn/api/v1/models/iic/SenseVoiceSmall-onnx/repo?Revision=master&FilePath=<file>`，
/// 大文件走 302 → OSS，`Range` 请求返回 206，断点续传可用。
@MainActor
final class ModelDownloader: NSObject {
    struct FileSpec {
        let name: String
        let sha256: String
        let sizeHint: Int64
    }

    enum DownloadError: LocalizedError {
        case checksumMismatch(String)
        case httpStatus(String, Int)
        case cancelled

        var errorDescription: String? {
            switch self {
            case .checksumMismatch(let name):
                return LF("文件 %@ 校验失败，可能是下载损坏，请重试。", name)
            case .httpStatus(let name, let code):
                return LF("下载 %@ 失败（HTTP %d）。", name, code)
            case .cancelled:
                return L("下载已取消。")
            }
        }

        var isRetryable: Bool {
            switch self {
            case .cancelled:
                return false
            case .httpStatus(_, let code):
                return !(400..<500).contains(code) || code == 408 || code == 429
            case .checksumMismatch:
                return true
            }
        }
    }

    /// 小文件先行：网络/端点问题能在花掉 230MB 流量之前就暴露。
    nonisolated static let files: [FileSpec] = [
        FileSpec(name: "config.yaml", sha256: "f71e239ba36705564b5bf2d2ffd07eece07b8e3f2bbf6d2c99d8df856339ac19", sizeHint: 1_855),
        FileSpec(name: "am.mvn", sha256: "29b3c740a2c0cfc6b308126d31d7f265fa2be74f3bb095cd2f143ea970896ae5", sizeHint: 11_203),
        FileSpec(name: "tokens.json", sha256: "a2594fc1474e78973149cba8cd1f603ebed8c39c7decb470631f66e70ce58e97", sizeHint: 352_000),
        FileSpec(name: "model_quant.onnx", sha256: "21dc965f689a78d1604717bf561e40d5a236087c85a95584567835750549e822", sizeHint: 241_216_270),
    ]

    nonisolated static let totalBytes: Int64 = files.reduce(0) { $0 + $1.sizeHint }

    nonisolated private static let endpointBase = "https://www.modelscope.cn/api/v1/models/iic/SenseVoiceSmall-onnx/repo"
    nonisolated private static let huggingFaceMirrors = [
        "https://huggingface.co/DennisHuang648/SenseVoiceSmall-onnx/resolve/main",
        "https://hf-mirror.com/DennisHuang648/SenseVoiceSmall-onnx/resolve/main",
    ]

    /// 启用分段并行下载的体积门槛。
    ///
    /// 只有 `model_quant.onnx`（241MB）够得上。另外三个文件加起来不到 400KB，
    /// 为它们多开连接，握手开销比省下的传输时间还多。
    static let segmentedDownloadMinimumBytes: Int64 = 32 * 1024 * 1024
    /// 分段数。4 是"能吃满常见带宽"与"不至于被 CDN 当成异常流量"之间的折中；
    /// 继续加分段对单机下载的边际收益很快趋近于零。
    static let segmentCount = 4
    /// 拼接分段文件时的搬运块大小。固定 1MB，让内存占用与文件大小无关。
    nonisolated private static let fileCopyChunkSize = 1 << 20
    /// 每个分段再按这个大小切成多次请求，每次请求完成就追加进分段文件：
    /// 中途断网最多丢一个块，续传从分段文件已有的长度接着要，而不是整段（约 60MB）重来。
    nonisolated static let segmentRequestBytes: Int64 = 8 << 20
    /// 单个块请求失败后的本地重试次数（不含第一次），用完才放弃分段、回落单连接。
    nonisolated static let segmentRequestRetries = 2

    private var session: URLSession!
    /// 分段并行下载专用的会话：**不设 delegate**，与上面那个 delegate 驱动的
    /// 单连接会话彻底隔离。分段路径用 per-task delegate 拿进度，两套机制混在同一个
    /// 会话上只会让 `activeContinuation` / resume data 那些既有状态莫名其妙地被触碰。
    private var segmentSession: URLSession!
    /// 分段下载一旦失败过就整体停用，本次运行余下部分老老实实走单连接。
    /// 分段是优化，单连接是那条经过实测与多轮修复的可靠路径——出问题时应该回落到它，
    /// 而不是反复用同一个可能不被服务端支持的方式撞墙。
    /// 按镜像 host 维度停用分段下载（避免单个镜像不支持 Range 时连坐所有备用镜像）。
    private var segmentedDownloadDisabledHosts: Set<String> = []
    /// 正在进行的分段下载任务（含 Range 探测），供 `cancel()` 中断。
    private var activeSegmentedTask: Task<Bool, Error>?

    /// 标记是否由用户主动 `cancel()` 触发取消：此时由 `cancel(byProducingResumeData:)` 唯一负责
    /// 写入/清理 `.resume`，`didCompleteWithError` 跳过重复落盘以消除跨线程写竞态。
    private let cancelStateLock = NSLock()
    private nonisolated(unsafe) var _userCancellingSingleTask = false

    private nonisolated var isUserCancellingSingleTask: Bool {
        get {
            cancelStateLock.lock()
            defer { cancelStateLock.unlock() }
            return _userCancellingSingleTask
        }
        set {
            cancelStateLock.lock()
            _userCancellingSingleTask = newValue
            cancelStateLock.unlock()
        }
    }

    private var activeTask: URLSessionDownloadTask?
    private var activeContinuation: CheckedContinuation<URL, Error>?
    private var activeProgressHandler: ((Double) -> Void)?
    private var isCancelled = false
    /// 节流状态：241MB 的文件下载会产生几千次 `didWriteData` 回调，若每次都不加过滤地
    /// 跳到 MainActor 触发 `onProgress`，`AppCoordinator` 侧会跟着做几千次全量 UI 刷新
    /// （`updateStatusUI` + `syncAuxiliaryWindows`）。`nonisolated(unsafe)`：需要在
    /// `didWriteData`（nonisolated 的 delegate 回调）里同步判断是否要跳过本次回调，避免
    /// 为每一次回调都创建一个 `Task { @MainActor }`。只在 `URLSession` 的私有串行 delegate
    /// 队列（写）与 `performDownload` 在任务 resume 之前（重置）访问，二者有明确的先后关系，
    /// 不构成并发读写——与本类里 `activeTask`/`activeContinuation` 的既有约定一致。
    private nonisolated(unsafe) var lastReportedProgress: Double = -1
    private nonisolated(unsafe) var lastProgressReportTime: CFAbsoluteTime = 0

    private let fileSpecs: [FileSpec]
    /// `nonisolated`：需要在 `urlSession(_:task:didCompleteWithError:)`（nonisolated 的
    /// delegate 回调）里落盘 resume data 时使用注入的目录，而不是硬编码
    /// `ModelLocator.downloadDestination`——否则测试注入的临时目录会被绕过，
    /// `.resume` 碎片文件写进用户真实的模型目录。
    private nonisolated let downloadDestination: URL
    private var totalBytes: Int64 { fileSpecs.reduce(0) { $0 + $1.sizeHint } }

    /// - Parameters:
    ///   - sessionConfiguration: 仅供测试注入打桩的 URLProtocol，默认使用真实网络。
    ///   - fileSpecs: 仅供测试注入较小的假文件清单，默认使用真实的 4 个模型文件。
    ///   - downloadDestination: 仅供测试注入临时目录，默认使用 `ModelLocator.downloadDestination`。
    init(
        sessionConfiguration: URLSessionConfiguration = .default,
        fileSpecs: [FileSpec] = ModelDownloader.files,
        downloadDestination: URL = ModelLocator.downloadDestination
    ) {
        self.fileSpecs = fileSpecs
        self.downloadDestination = downloadDestination
        super.init()
        session = URLSession(configuration: sessionConfiguration, delegate: self, delegateQueue: nil)
        segmentSession = URLSession(configuration: sessionConfiguration)
    }

    /// 下载全部文件到 `downloadDestination`；已存在且校验通过的文件跳过。
    /// - Parameter onProgress: 总体进度回调（0…1），在 MainActor 上触发。
    func downloadAll(onProgress: @escaping (Double) -> Void) async throws {
        defer {
            session.finishTasksAndInvalidate()
            segmentSession.finishTasksAndInvalidate()
        }
        isCancelled = false
        let dir = downloadDestination
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)

        var completedBytes: Int64 = 0
        for spec in fileSpecs {
            if isCancelled { throw DownloadError.cancelled }
            let destURL = dir.appendingPathComponent(spec.name)
            if FileManager.default.fileExists(atPath: destURL.path), await Self.sha256Matches(destURL, spec.sha256) {
                // 目标文件已完整就绪时顺带清掉可能遗留的临时碎片。
                try? FileManager.default.removeItem(at: dir.appendingPathComponent("\(spec.name).part"))
                try? FileManager.default.removeItem(at: dir.appendingPathComponent("\(spec.name).resume"))
                Self.removeSegmentFiles(for: spec, in: dir)
                completedBytes += spec.sizeHint
                onProgress(Double(completedBytes) / Double(totalBytes))
                continue
            }
            let base = completedBytes
            try await downloadOne(spec, into: dir) { fileProgress in
                let overall = Double(base) + Double(spec.sizeHint) * fileProgress
                onProgress(min(1.0, overall / Double(self.totalBytes)))
            }
            completedBytes += spec.sizeHint
            onProgress(min(1.0, Double(completedBytes) / Double(totalBytes)))
        }
    }

    /// 用 `cancel(byProducingResumeData:)` 而不是普通 `cancel()`：后者产生的
    /// `NSURLErrorCancelled` 不带 resume data，`didCompleteWithError` 里那段落盘逻辑
    /// 只对"系统触发的取消"（网络中断等）生效，用户主动点取消时永远走不到——
    /// 表现为"取消再重来"等价于从零开始，241MB 的模型文件每次取消都要重下。
    func cancel() {
        isCancelled = true
        activeSegmentedTask?.cancel()
        guard let task = activeTask else { return }
        isUserCancellingSingleTask = true
        let resumeDataURL: URL? = Self.fileName(for: task).map {
            downloadDestination.appendingPathComponent("\($0).resume")
        }
        task.cancel(byProducingResumeData: { data in
            guard let resumeDataURL else { return }
            if let data {
                // 原子写入，理由同 `didCompleteWithError` 里的同类写入（见其注释）。
                try? data.write(to: resumeDataURL, options: .atomic)
            } else {
                // 系统未能产出可用的续传数据：清掉可能残留的旧 .resume，避免下次
                // 用一份与本次进度无关的陈旧数据去续传。
                try? FileManager.default.removeItem(at: resumeDataURL)
            }
        })
    }

    private func downloadOne(_ spec: FileSpec, into dir: URL, onProgress: @escaping (Double) -> Void) async throws {
        let destURL = dir.appendingPathComponent(spec.name)
        let partURL = dir.appendingPathComponent("\(spec.name).part")
        let resumeDataURL = dir.appendingPathComponent("\(spec.name).resume")

        let candidateURLs = Self.remoteURLs(for: spec.name)

        // 逐个镜像尝试：大文件在该镜像未停用分段时先试分段并行，失败后先回落本镜像单连接，再切下一个镜像。
        var lastError: Error?
        var previousHost: String?
        for (mirrorIndex, url) in candidateURLs.enumerated() {
            let currentHost = url.host?.lowercased() ?? ""
            if let previousHost, previousHost != currentHost {
                // 切换下载源前清理上一镜像遗留的碎片，避免不同源的 Range 字节被错误拼接。
                try? FileManager.default.removeItem(at: partURL)
                try? FileManager.default.removeItem(at: resumeDataURL)
                Self.removeSegmentFiles(for: spec, in: dir)
            }
            previousHost = currentHost

            if !segmentedDownloadDisabledHosts.contains(currentHost),
               spec.sizeHint >= Self.segmentedDownloadMinimumBytes {
                if try await attemptSegmentedDownload(spec, remoteURL: url, into: dir, partURL: partURL, destURL: destURL, onProgress: onProgress) {
                    try? FileManager.default.removeItem(at: resumeDataURL)
                    return
                }
            }

            let maxAttempts = mirrorIndex == 0 ? 2 : 1
            for attempt in 0..<maxAttempts {
                if isCancelled { throw DownloadError.cancelled }
                do {
                    try await performDownload(
                        url: url,
                        partURL: partURL,
                        resumeDataURL: resumeDataURL,
                        // 仅主源首次尝试复用 .resume；重试或切镜像时丢弃旧 .resume 从零开始。
                        useResumeData: mirrorIndex == 0 && attempt == 0,
                        onProgress: onProgress
                    )
                    guard await Self.sha256Matches(partURL, spec.sha256) else {
                        try? FileManager.default.removeItem(at: partURL)
                        try? FileManager.default.removeItem(at: resumeDataURL)
                        lastError = DownloadError.checksumMismatch(spec.name)
                        continue
                    }
                    try Self.install(partURL, to: destURL)
                    try? FileManager.default.removeItem(at: resumeDataURL)
                    // 若分段下载半途失败后回落到单连接并成功安装，清理遗留的 .seg* / .segmeta 碎片。
                    Self.removeSegmentFiles(for: spec, in: dir)
                    return
                } catch {
                    if isCancelled { throw DownloadError.cancelled }
                    lastError = error
                    AppLog.model.warning("下载 \(spec.name, privacy: .public) 镜像 #\(mirrorIndex + 1) 第 \(attempt + 1) 次失败: \(String(describing: error), privacy: .public)")
                    if let dlErr = error as? DownloadError, !dlErr.isRetryable {
                        break // 不可重试 4xx 立即切下一镜像。
                    }
                }
            }
        }
        throw lastError ?? DownloadError.checksumMismatch(spec.name)
    }

    /// `replaceItemAt` 要求目标已存在；全新安装的首个文件并不存在，因此首次部署必须走
    /// 同目录 move（同样是原子的）。旧文件校验失败时才原子替换。
    private static func install(_ partURL: URL, to destURL: URL) throws {
        if FileManager.default.fileExists(atPath: destURL.path) {
            _ = try FileManager.default.replaceItemAt(destURL, withItemAt: partURL)
        } else {
            try FileManager.default.moveItem(at: partURL, to: destURL)
        }
    }

    private func performDownload(
        url: URL,
        partURL: URL,
        resumeDataURL: URL,
        useResumeData: Bool,
        onProgress: @escaping (Double) -> Void
    ) async throws {
        activeProgressHandler = onProgress
        lastReportedProgress = -1
        lastProgressReportTime = 0
        isUserCancellingSingleTask = false
        let resumeData: Data?
        if useResumeData {
            resumeData = try? Data(contentsOf: resumeDataURL)
        } else {
            resumeData = nil
            try? FileManager.default.removeItem(at: resumeDataURL)
        }

        // defer 必须在 try await 之前注册：抛错或取消时同样清空活跃任务与进度回调引用。
        defer {
            activeTask = nil
            activeContinuation = nil
            activeProgressHandler = nil
        }

        let tmpURL: URL = try await withCheckedThrowingContinuation { continuation in
            self.activeContinuation = continuation
            let task: URLSessionDownloadTask
            if let resumeData {
                task = session.downloadTask(withResumeData: resumeData)
            } else {
                var request = URLRequest(url: url)
                request.timeoutInterval = 30
                task = session.downloadTask(with: request)
            }
            self.activeTask = task
            task.resume()
        }

        // URLSessionDownloadDelegate 把文件放在系统临时目录，回调返回前必须原地移走。
        do {
            try? FileManager.default.removeItem(at: partURL)
            try FileManager.default.moveItem(at: tmpURL, to: partURL)
            try? FileManager.default.removeItem(at: resumeDataURL)
        } catch {
            try? FileManager.default.removeItem(at: tmpURL)
            throw error
        }
    }

    // MARK: - 分段并行下载

    /// 分段续传旁路元数据：记录切分时的总字节数与服务端 ETag，
    /// 避免远端文件更新或总长变化后把新老字节静默拼成损坏文件。
    private struct SegmentMetadata: Codable, Equatable {
        let totalBytes: Int64
        let etag: String?
    }

    /// 试一次分段并行下载。
    /// - Returns: true = 已下载、校验并安装完毕；false = 这条路走不通，调用方应回落单连接。
    /// - Throws: 仅在用户取消时抛出 `.cancelled`；其余失败一律吞掉并返回 false。
    private func attemptSegmentedDownload(
        _ spec: FileSpec,
        remoteURL: URL,
        into dir: URL,
        partURL: URL,
        destURL: URL,
        onProgress: @escaping (Double) -> Void
    ) async throws -> Bool {
        if isCancelled { throw DownloadError.cancelled }
        let host = remoteURL.host?.lowercased() ?? ""

        do {
            // 将 Range 探测也纳入 activeSegmentedTask：弱网/断网期间用户点击取消可立即打断探测，
            // 避免挂死至 URLSession 默认超时且误停用该镜像的分段下载。
            let task = Task<Bool, Error> { [weak self] in
                guard let self else { return false }
                guard let probe = await self.probeRangeSupport(remoteURL) else {
                    if self.isCancelled || Task.isCancelled { throw DownloadError.cancelled }
                    AppLog.model.info("服务端未确认支持 Range 请求，\(spec.name, privacy: .public) 走单连接下载")
                    self.segmentedDownloadDisabledHosts.insert(host)
                    return false
                }
                try await self.runSegments(
                    spec,
                    remoteURL: remoteURL,
                    totalBytes: probe.totalBytes,
                    etag: probe.etag,
                    into: dir,
                    partURL: partURL,
                    onProgress: onProgress
                )
                return true
            }
            activeSegmentedTask = task
            defer { activeSegmentedTask = nil }
            guard try await task.value else { return false }

            if isCancelled { throw DownloadError.cancelled }
            guard await Self.sha256Matches(partURL, spec.sha256) else {
                AppLog.model.warning("分段下载结果校验失败，回落单连接: \(spec.name, privacy: .public)")
                try? FileManager.default.removeItem(at: partURL)
                Self.removeSegmentFiles(for: spec, in: dir)
                segmentedDownloadDisabledHosts.insert(host)
                return false
            }
            try Self.install(partURL, to: destURL)
            return true
        } catch is CancellationError {
            throw DownloadError.cancelled
        } catch {
            if isCancelled { throw DownloadError.cancelled }
            AppLog.model.warning("分段下载失败，回落单连接: \(String(describing: error), privacy: .public)")
            // 分段文件暂留：若后续单连接也因断网失败，下次启动仍可从已落盘的分段续传；
            // 若单连接回落成功安装，则由 downloadOne 统一清理。
            segmentedDownloadDisabledHosts.insert(host)
            return false
        }
    }

    /// 用一个 1 字节的 Range 请求同时确认：服务端支持范围请求、文件总长度与可选 ETag。
    /// 使用 `bytes(for:)` 只读响应头立即返回，避免镜像忽略 Range 返回 200 OK 时把整个 241MB 读入内存。
    private func probeRangeSupport(_ url: URL) async -> (totalBytes: Int64, etag: String?)? {
        var request = URLRequest(url: url)
        request.timeoutInterval = 10
        request.setValue("bytes=0-0", forHTTPHeaderField: "Range")
        guard let (_, response) = try? await segmentSession.bytes(for: request),
              let http = response as? HTTPURLResponse,
              (http.statusCode == 206 || http.statusCode == 200),
              let contentRange = http.value(forHTTPHeaderField: "Content-Range"),
              Self.contentRangeMatches(contentRange, expectedStart: 0, expectedEnd: 0),
              let total = Self.totalBytes(fromContentRange: contentRange),
              total > 0
        else {
            return nil
        }
        let rawETag = http.value(forHTTPHeaderField: "ETag")?.trimmingCharacters(in: .whitespacesAndNewlines)
        let etag = (rawETag?.isEmpty == false) ? rawETag : nil
        return (totalBytes: total, etag: etag)
    }

    /// 校验 206 响应头 `Content-Range: bytes <start>-<end>/<total>` 的起始字节与请求一致。
    nonisolated static func contentRangeMatches(_ value: String, expectedStart: Int64, expectedEnd: Int64) -> Bool {
        let trimmed = value.trimmingCharacters(in: .whitespaces)
        guard trimmed.lowercased().hasPrefix("bytes "),
              let slashIndex = trimmed.lastIndex(of: "/") else {
            return false
        }
        let rangePart = trimmed[trimmed.index(trimmed.startIndex, offsetBy: 6)..<slashIndex]
            .trimmingCharacters(in: .whitespaces)
        let parts = rangePart.split(separator: "-", maxSplits: 1)
        guard parts.count == 2,
              let actualStart = Int64(parts[0]),
              let actualEnd = Int64(parts[1]) else {
            return false
        }
        return actualStart == expectedStart && actualEnd == expectedEnd
    }

    /// 解析 `Content-Range: bytes 0-0/241216270` 末尾的总长度。
    /// 总长未知（`*`）时返回 nil——那种情况下没法切分段。
    static func totalBytes(fromContentRange value: String) -> Int64? {
        guard let slashIndex = value.lastIndex(of: "/") else { return nil }
        let tail = value[value.index(after: slashIndex)...].trimmingCharacters(in: .whitespaces)
        guard tail != "*" else { return nil }
        return Int64(tail)
    }

    /// 把 `[0, totalBytes)` 均分成 `segmentCount` 段的闭区间列表。
    /// 余数摊给最后一段，保证覆盖完整且互不重叠。
    static func segmentRanges(totalBytes: Int64, segmentCount: Int) -> [ClosedRange<Int64>] {
        guard totalBytes > 0, segmentCount > 0 else { return [] }
        let count = Int64(segmentCount)
        guard totalBytes > count else { return [0...(totalBytes - 1)] }
        let chunk = totalBytes / count
        return (0..<segmentCount).map { index in
            let start = Int64(index) * chunk
            let end = index == segmentCount - 1 ? totalBytes - 1 : start + chunk - 1
            return start...end
        }
    }

    /// 文件字节数；不存在或读不到属性时返回 0。
    /// 单独抽出来是因为 `attributesOfItem` 返回 `[FileAttributeKey: Any]`，
    /// 内联写成 `try?` + 下标 + `as?` 三连很容易在可选层数上出错。
    nonisolated static func fileSize(at url: URL) -> Int64 {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attributes[.size] as? NSNumber else {
            return 0
        }
        return size.int64Value
    }

    private static func segmentURL(for spec: FileSpec, index: Int, in dir: URL) -> URL {
        dir.appendingPathComponent("\(spec.name).seg\(index)")
    }

    private static func segmentMetadataURL(for spec: FileSpec, in dir: URL) -> URL {
        dir.appendingPathComponent("\(spec.name).segmeta")
    }

    private static func removeSegmentFiles(for spec: FileSpec, in dir: URL) {
        for index in 0..<segmentCount {
            try? FileManager.default.removeItem(at: segmentURL(for: spec, index: index, in: dir))
        }
        try? FileManager.default.removeItem(at: segmentMetadataURL(for: spec, in: dir))
    }

    /// 并行下载所有分段，然后按序拼成 `.part`。
    ///
    /// 续传靠的是各分段文件已有的字节数，而不是 `URLSession` 的不透明 resume data——
    /// 后者的畸形数据会直接让 CFNetwork 把进程 abort（见 `didCompleteWithError` 的注释）。
    /// 每个分段按 `segmentRequestBytes` 分块请求、每块完成即落盘，磁盘上有多少就从多少继续要。
    private func runSegments(
        _ spec: FileSpec,
        remoteURL: URL,
        totalBytes: Int64,
        etag: String?,
        into dir: URL,
        partURL: URL,
        onProgress: @escaping (Double) -> Void
    ) async throws {
        let ranges = Self.segmentRanges(totalBytes: totalBytes, segmentCount: Self.segmentCount)
        guard !ranges.isEmpty else { throw DownloadError.checksumMismatch(spec.name) }

        let currentMetadata = SegmentMetadata(totalBytes: totalBytes, etag: etag)
        let metadataURL = Self.segmentMetadataURL(for: spec, in: dir)
        let previousMetadata = (try? Data(contentsOf: metadataURL)).flatMap {
            try? JSONDecoder().decode(SegmentMetadata.self, from: $0)
        }
        let hasExistingSegments = ranges.indices.contains { index in
            Self.fileSize(at: Self.segmentURL(for: spec, index: index, in: dir)) > 0
        }
        if hasExistingSegments, previousMetadata != currentMetadata {
            AppLog.model.info("分段续传元数据变化，清理旧分段后重新下载: \(spec.name, privacy: .public)")
            Self.removeSegmentFiles(for: spec, in: dir)
        }
        if let encodedMetadata = try? JSONEncoder().encode(currentMetadata) {
            try? encodedMetadata.write(to: metadataURL, options: .atomic)
        }

        var alreadyOnDisk: [Int64] = []
        for index in ranges.indices {
            let url = Self.segmentURL(for: spec, index: index, in: dir)
            let size = Self.fileSize(at: url)
            let expected = ranges[index].upperBound - ranges[index].lowerBound + 1
            // 磁盘上的分段比它应有的长度还大：说明是上一次用了不同切分留下的垃圾，丢掉重来。
            if size > expected {
                try? FileManager.default.removeItem(at: url)
                alreadyOnDisk.append(0)
            } else {
                alreadyOnDisk.append(size)
            }
        }

        // 复用既有的进度字段：上报闭包只捕获 self（MainActor 类，Sendable），
        // 不把调用方传进来的非 Sendable 闭包捎带跨越隔离边界。
        activeProgressHandler = onProgress
        defer { activeProgressHandler = nil }
        let progress = SegmentProgress(
            resumedBytes: alreadyOnDisk,
            totalBytes: totalBytes,
            report: { [weak self] fraction in
                Task { @MainActor in self?.activeProgressHandler?(fraction) }
            }
        )
        progress.reportNow()

        let session = segmentSession!

        try await withThrowingTaskGroup(of: Void.self) { group in
            for index in ranges.indices {
                let range = ranges[index]
                let resumed = alreadyOnDisk[index]
                let expected = range.upperBound - range.lowerBound + 1
                guard resumed < expected else { continue } // 这段上次已经下完了

                let segmentURL = Self.segmentURL(for: spec, index: index, in: dir)
                let fileName = spec.name
                group.addTask {
                    var onDisk = resumed
                    var failures = 0
                    while onDisk < expected {
                        try Task.checkCancellation()
                        let start = range.lowerBound + onDisk
                        let end = min(range.upperBound, start + Self.segmentRequestBytes - 1)
                        var request = URLRequest(url: remoteURL)
                        request.timeoutInterval = 30
                        request.setValue("bytes=\(start)-\(end)", forHTTPHeaderField: "Range")
                        if let etag {
                            request.setValue(etag, forHTTPHeaderField: "If-Range")
                        }
                        // 进度按"本次运行新收到的字节"上报（已在磁盘上的部分由 resumedBytes 计入）。
                        let receivedBeforeRequest = onDisk - resumed
                        let delegate = SegmentProgressDelegate { received in
                            progress.update(segment: index, received: receivedBeforeRequest + received)
                        }
                        do {
                            let (temporaryURL, response) = try await session.download(for: request, delegate: delegate)
                            guard let http = response as? HTTPURLResponse,
                                  (http.statusCode == 206 || http.statusCode == 200) else {
                                try? FileManager.default.removeItem(at: temporaryURL)
                                let code = (response as? HTTPURLResponse)?.statusCode ?? -1
                                throw DownloadError.httpStatus(fileName, code)
                            }
                            if http.statusCode == 200 {
                                guard let contentRange = http.value(forHTTPHeaderField: "Content-Range"),
                                      Self.contentRangeMatches(contentRange, expectedStart: start, expectedEnd: end) else {
                                    try? FileManager.default.removeItem(at: temporaryURL)
                                    throw DownloadError.httpStatus(fileName, http.statusCode)
                                }
                            } else if let contentRange = http.value(forHTTPHeaderField: "Content-Range"),
                                      !Self.contentRangeMatches(contentRange, expectedStart: start, expectedEnd: end) {
                                try? FileManager.default.removeItem(at: temporaryURL)
                                throw DownloadError.checksumMismatch(fileName)
                            }
                            // 服务端没按请求的区间回：拼进去只会得到一个校验不过的文件，直接放弃分段。
                            let size = Self.fileSize(at: temporaryURL)
                            guard size == end - start + 1 else {
                                try? FileManager.default.removeItem(at: temporaryURL)
                                throw DownloadError.checksumMismatch(fileName)
                            }
                            try Self.appendFile(at: temporaryURL, to: segmentURL)
                            onDisk += size
                            failures = 0
                        } catch let error as DownloadError {
                            // 状态码不对、区间不对：重试也不会变，交给调用方回落单连接。
                            throw error
                        } catch {
                            if Task.isCancelled { throw CancellationError() }
                            failures += 1
                            guard failures <= Self.segmentRequestRetries else { throw error }
                            try await Task.sleep(nanoseconds: UInt64(failures) * 1_000_000_000)
                        }
                    }
                }
            }
            try await group.waitForAll()
        }

        // 在后台线程拼接 241MB 分段文件（约 482MB 磁盘读写），严禁阻塞 @MainActor 导致 UI 99% 卡死。
        let segmentCount = Self.segmentCount
        try await Task.detached(priority: .utility) {
            try Self.assembleSegments(
                spec,
                ranges: ranges,
                segmentCount: segmentCount,
                in: dir,
                into: partURL,
                expectedTotal: totalBytes
            )
        }.value
        onProgress(1.0)
    }

    /// 把临时文件的内容追加到分段文件末尾。目标不存在时直接 move（零拷贝）。
    nonisolated private static func appendFile(at source: URL, to destination: URL) throws {
        let fileManager = FileManager.default
        guard fileManager.fileExists(atPath: destination.path) else {
            try fileManager.moveItem(at: source, to: destination)
            return
        }
        defer { try? fileManager.removeItem(at: source) }
        let reader = try FileHandle(forReadingFrom: source)
        defer { try? reader.close() }
        let writer = try FileHandle(forWritingTo: destination)
        defer { try? writer.close() }
        try writer.seekToEnd()
        // 分块搬运：内存占用与文件大小无关，不会因为一个 60MB 的分段就吃掉 60MB。
        while let chunk = try reader.read(upToCount: fileCopyChunkSize), !chunk.isEmpty {
            try writer.write(contentsOf: chunk)
        }
    }

    nonisolated private static func assembleSegments(
        _ spec: FileSpec,
        ranges: [ClosedRange<Int64>],
        segmentCount: Int,
        in dir: URL,
        into partURL: URL,
        expectedTotal: Int64
    ) throws {
        let fileManager = FileManager.default
        try? fileManager.removeItem(at: partURL)
        guard fileManager.createFile(atPath: partURL.path, contents: nil) else {
            throw DownloadError.checksumMismatch(spec.name)
        }
        let writer = try FileHandle(forWritingTo: partURL)
        defer { try? writer.close() }

        for index in ranges.indices {
            let segmentURL = dir.appendingPathComponent("\(spec.name).seg\(index)")
            let expected = ranges[index].upperBound - ranges[index].lowerBound + 1
            guard fileSize(at: segmentURL) == expected else {
                // 拼接前就把"长度对不上"拦下来：否则要等算完 241MB 的 sha256 才发现。
                throw DownloadError.checksumMismatch(spec.name)
            }
            let reader = try FileHandle(forReadingFrom: segmentURL)
            defer { try? reader.close() }
            while let chunk = try reader.read(upToCount: fileCopyChunkSize), !chunk.isEmpty {
                try writer.write(contentsOf: chunk)
            }
        }
        try writer.close()

        guard fileSize(at: partURL) == expectedTotal else {
            throw DownloadError.checksumMismatch(spec.name)
        }
        for index in 0..<segmentCount {
            try? fileManager.removeItem(at: dir.appendingPathComponent("\(spec.name).seg\(index)"))
        }
        try? fileManager.removeItem(at: dir.appendingPathComponent("\(spec.name).segmeta"))
    }

    private static func remoteURL(for fileName: String) -> URL {
        var components = URLComponents(string: endpointBase)!
        components.queryItems = [
            URLQueryItem(name: "Revision", value: "master"),
            URLQueryItem(name: "FilePath", value: fileName),
        ]
        return components.url!
    }

    /// 按 ModelScope → HuggingFace → hf-mirror 顺次返回候选下载地址（与 Windows 同步）。
    nonisolated static func remoteURLs(for fileName: String) -> [URL] {
        var urls: [URL] = []
        var components = URLComponents(string: endpointBase)!
        components.queryItems = [
            URLQueryItem(name: "Revision", value: "master"),
            URLQueryItem(name: "FilePath", value: fileName),
        ]
        if let primary = components.url { urls.append(primary) }
        let encoded = fileName.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? fileName
        for mirror in huggingFaceMirrors {
            if let mirrorURL = URL(string: "\(mirror)/\(encoded)?download=true") {
                urls.append(mirrorURL)
            }
        }
        return urls
    }

    /// 在 detached task 里用 1MB 流式分块计算 SHA-256：内存占用恒定 ~1MB，
    /// 且彻底消除 `.mappedIfSafe` 在外置盘/坏块 I/O 错误时触发不可捕获 `SIGBUS` 的崩溃风险。
    nonisolated static func sha256Matches(_ url: URL, _ expected: String) async -> Bool {
        await Task.detached(priority: .utility) {
            guard let reader = try? FileHandle(forReadingFrom: url) else { return false }
            defer { try? reader.close() }
            var hasher = SHA256()
            while let chunk = try? reader.read(upToCount: fileCopyChunkSize), !chunk.isEmpty {
                hasher.update(data: chunk)
            }
            let digest = hasher.finalize()
            let hex = digest.map { String(format: "%02x", $0) }.joined()
            return hex == expected
        }.value
    }

    nonisolated private static func fileName(for task: URLSessionTask) -> String? {
        guard let url = task.originalRequest?.url else { return nil }
        if let queryName = URLComponents(url: url, resolvingAgainstBaseURL: false)?
            .queryItems?.first(where: { $0.name == "FilePath" })?.value,
           !queryName.isEmpty {
            return queryName
        }
        let pathName = url.lastPathComponent
        guard !pathName.isEmpty, pathName != "/" else { return nil }
        return pathName
    }
}

extension ModelDownloader: URLSessionDownloadDelegate {
    nonisolated func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didWriteData bytesWritten: Int64,
        totalBytesWritten: Int64,
        totalBytesExpectedToWrite: Int64
    ) {
        guard totalBytesExpectedToWrite > 0 else { return }
        let fraction = Double(totalBytesWritten) / Double(totalBytesExpectedToWrite)

        // 节流：变化 ≥0.5% 或距上次 ≥200ms 才转发一次；首尾两次（fraction 归零后的首次
        // 回调、以及下载完成的 fraction==1）不节流，保证 UI 立即看到开始与结束。
        let now = CFAbsoluteTimeGetCurrent()
        let isEdge = fraction >= 1.0 || lastReportedProgress < 0
        guard isEdge
            || fraction - lastReportedProgress >= 0.005
            || now - lastProgressReportTime >= 0.2
        else {
            return
        }
        lastReportedProgress = fraction
        lastProgressReportTime = now

        Task { @MainActor in
            self.activeProgressHandler?(fraction)
        }
    }

    nonisolated func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didFinishDownloadingTo location: URL
    ) {
        // 非 2xx（如 ModelScope 返回 404/HTML）不应把响应体当模型文件落盘。
        if let http = downloadTask.response as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            let name = Self.fileName(for: downloadTask) ?? "unknown"
            Task { @MainActor in
                self.activeContinuation?.resume(throwing: DownloadError.httpStatus(name, http.statusCode))
                self.activeContinuation = nil
            }
            return
        }

        // location 指向的文件在本回调返回后会被系统删除；直接搬到目标模型同目录下的临时文件，
        // 保证后续在 MainActor 上 moveItem 到 .part 永远是 O(1) 同卷原子重命名，不触发跨卷同步复制。
        try? FileManager.default.createDirectory(at: downloadDestination, withIntermediateDirectories: true)
        let stagedURL = downloadDestination
            .appendingPathComponent(".tmp.\(UUID().uuidString)")
        do {
            try FileManager.default.moveItem(at: location, to: stagedURL)
        } catch {
            Task { @MainActor in
                self.activeContinuation?.resume(throwing: error)
                self.activeContinuation = nil
            }
            return
        }
        Task { @MainActor in
            if let continuation = self.activeContinuation {
                self.activeContinuation = nil
                continuation.resume(returning: stagedURL)
            } else {
                // 取消或异常已先于本回调消费了 continuation，清理已搬出的临时文件避免泄漏。
                try? FileManager.default.removeItem(at: stagedURL)
            }
        }
    }

    nonisolated func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        didCompleteWithError error: Error?
    ) {
        guard let error else { return }
        let nsError = error as NSError
        // 系统触发的中断（断网等）把 resume data 落盘供下次续传；用户主动 cancel() 时由
        // `cancel(byProducingResumeData:)` 唯一负责写盘，避免并发竞争覆盖同一个 `.resume` 文件。
        if !isUserCancellingSingleTask,
           let resumeData = nsError.userInfo[NSURLSessionDownloadTaskResumeData] as? Data,
           let downloadTask = task as? URLSessionDownloadTask,
           let fileName = Self.fileName(for: downloadTask) {
            let resumeDataURL = downloadDestination.appendingPathComponent("\(fileName).resume")
            try? resumeData.write(to: resumeDataURL, options: .atomic)
        }
        Task { @MainActor in
            self.activeContinuation?.resume(throwing: error)
            self.activeContinuation = nil
        }
    }
}

/// 单个分段的进度回调。每个分段一个实例，省掉"这次回调属于哪一段"的映射。
private final class SegmentProgressDelegate: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    private let onReceived: @Sendable (Int64) -> Void

    init(onReceived: @escaping @Sendable (Int64) -> Void) {
        self.onReceived = onReceived
    }

    func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didWriteData bytesWritten: Int64,
        totalBytesWritten: Int64,
        totalBytesExpectedToWrite: Int64
    ) {
        onReceived(totalBytesWritten)
    }

    /// `download(for:delegate:)` 自己负责搬走临时文件，这里不需要做任何事；
    /// 但协议要求实现它。
    func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didFinishDownloadingTo location: URL
    ) {}
}

/// 汇总各分段进度并节流上报。
///
/// 节流阈值与单连接路径一致（变化 ≥0.5% 或距上次 ≥200ms）：241MB 分四段会产生上万次
/// 回调，不加过滤地全部跳到 MainActor，`AppCoordinator` 那边会跟着做上万次全量 UI 刷新。
private final class SegmentProgress: @unchecked Sendable {
    private let lock = NSLock()
    private let resumedBytes: [Int64]
    private var receivedBytes: [Int64]
    private let totalBytes: Int64
    private let report: @Sendable (Double) -> Void
    private var lastReportedFraction: Double = -1
    private var lastReportTime: CFAbsoluteTime = 0

    init(resumedBytes: [Int64], totalBytes: Int64, report: @escaping @Sendable (Double) -> Void) {
        self.resumedBytes = resumedBytes
        self.receivedBytes = Array(repeating: 0, count: resumedBytes.count)
        self.totalBytes = max(totalBytes, 1)
        self.report = report
    }

    /// 立刻上报一次当前进度（用于续传时让界面马上显示已完成的部分，而不是从 0 跳起）。
    func reportNow() {
        let fraction = currentFraction()
        lock.lock()
        lastReportedFraction = fraction
        lastReportTime = CFAbsoluteTimeGetCurrent()
        lock.unlock()
        emit(fraction)
    }

    func update(segment: Int, received: Int64) {
        lock.lock()
        guard segment >= 0, segment < receivedBytes.count else { lock.unlock(); return }
        receivedBytes[segment] = received
        let done = zip(resumedBytes, receivedBytes).reduce(Int64(0)) { $0 + $1.0 + $1.1 }
        let fraction = min(1.0, Double(done) / Double(totalBytes))
        let now = CFAbsoluteTimeGetCurrent()
        let shouldReport = fraction >= 1.0
            || lastReportedFraction < 0
            || fraction - lastReportedFraction >= 0.005
            || now - lastReportTime >= 0.2
        if shouldReport {
            lastReportedFraction = fraction
            lastReportTime = now
        }
        lock.unlock()
        guard shouldReport else { return }
        emit(fraction)
    }

    private func currentFraction() -> Double {
        lock.lock()
        let done = zip(resumedBytes, receivedBytes).reduce(Int64(0)) { $0 + $1.0 + $1.1 }
        lock.unlock()
        return min(1.0, Double(done) / Double(totalBytes))
    }

    /// 上报闭包自己负责跳到 MainActor（见 `runSegments` 里的构造点）。
    private func emit(_ fraction: Double) {
        report(fraction)
    }
}
