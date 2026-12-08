import Foundation

/// 单次录音会话的音频累积与滑窗预览。
///
/// SenseVoice 本身非流式，预览靠"对未固化音频重跑"实现。为避免成本随录音时长平方增长、
/// 同时避免长窗口导致后半段越来越迟滞：
/// 1. 正常多句口述在句间自然停顿处由 `commitCachedPreview` 复用停口收尾预览的结果零推理固化进
///    `committedText`，下一句从 0 秒重新起算；
/// 2. 句前或句间的长段纯静音经 `trimSilenceRange` 安全跳过（仅当已固化游标不落后于静音起点）；
/// 3. 连续说话不停顿超过 `previewWindowSamples`（9s）时触发兜底硬滚切，在切点 ±500ms 找能量最低处
///    下刀并仅保留 `fallbackRetainSamples`（3s）尾段，滚切后立刻回到轻窗口。
///
/// 每次新建、用完即弃；非线程安全的部分（`committedText`/`committedN`/缓存预览）只应在
/// `ASRService.asrQueue` 上访问；`append` 允许从任意线程调用（内部用锁保护）。
final class RecognitionBuffer: @unchecked Sendable {
    /// 兜底预览窗口（采样点，16kHz）：连续不停顿说话超过 9s 时强制滚切。
    /// 正常带句间停顿的口述会提前固化，活跃窗口通常保持在 1~5s。
    static let previewWindowSamples = 9 * 16000
    /// 兜底滚切后保留在活跃窗口内的尾段长度（3s），避免滚切后窗口仍长时间维持在高位。
    static let fallbackRetainSamples = 3 * 16000
    /// 句间停顿固化所需的最小未固化音频长度（2s）：避免把极短的语气词碎片化固化。
    static let pauseCommitMinimumSamples = 2 * 16000
    /// 兜底窗口滚动时，在目标切点 ±500ms 内挑能量最低的 10ms 处下刀，尽量落在词间微停顿上。
    private static let seamSearchRadius = 8000
    private static let seamStep = 160

    /// 单次预览的输出与覆盖到的样本终点（供停顿确认后零推理固化）。
    struct PreviewOutcome: Equatable, Sendable {
        let text: String
        let coveredSampleCount: Int
    }

    private let engine: any SenseVoiceRecognizing
    private let lock = NSLock()
    /// 单条持续追加的扁平缓冲，`append` 是 O(chunk 大小) 的均摊操作（R3-08）。
    ///
    /// 预览期间不能持有它的整份快照：`append` 跑在主线程，只要快照还活着，下一次追加就会触发
    /// 写时复制，在主线程上把整段音频（120s 时 7.7MB）拷一遍。预览因此只在锁内拷贝尚未固化的
    /// 那一段（`unsettledSnapshot`），终稿时采集已停止、不会再追加，才整段共享。
    private var samples: [Float] = []

    /// 窗口左侧已固化的预览文本与样本游标；只在 asrQueue 上读写。
    private var committedText = ""
    private var committedN = 0
    /// 最近一次成功 `previewWithMetadata` 的完整结果与样本终点；只在 asrQueue 上读写。
    private var lastPreviewFullText = ""
    private var lastPreviewEndSample = 0

    /// - Parameter reservedSampleCapacity: 一次性预留的样本容量，通常传单段会话上限。
    ///   `reserveCapacity` 分配的是虚拟地址空间，物理页要等真正写入才提交，因此按上限
    ///   预留几乎不花内存，却能把整段录音期间的重新分配次数降到零。
    ///
    ///   为什么值得做：`append` 跑在主线程（`sendAudio` 由采集回调投递到主线程），
    ///   120 秒上限下数组最终 7.7MB，按倍增策略扩容时
    ///   最大的一次要在主线程上 memcpy 整个缓冲区——这发生在用户正在说话、
    ///   HUD 正在刷新预览的时候，是能被感知的卡顿来源。
    init(engine: any SenseVoiceRecognizing, reservedSampleCapacity: Int = 0) {
        self.engine = engine
        if reservedSampleCapacity > 0 {
            samples.reserveCapacity(reservedSampleCapacity)
        }
    }

    /// 累计接收的样本数，供调用方做会话时长上限判断。可从任意线程调用。
    var sampleCount: Int {
        lock.lock()
        defer { lock.unlock() }
        return samples.count
    }

    /// 累积音频。必须足够便宜——可能跑在音频采集的回调路径上。
    func append(_ chunk: [Float]) {
        guard !chunk.isEmpty else { return }
        lock.lock()
        samples.append(contentsOf: chunk)
        lock.unlock()
    }

    /// 当前已固化的样本游标。只应在 asrQueue 上读取。
    var committedSampleCount: Int { committedN }

    /// 返回全量预览文本 = 已固化前缀 + 当前窗口的识别结果。只应在 asrQueue 上调用。
    func preview() throws -> String {
        try previewWithMetadata(trimSilenceRange: nil).text
    }

    /// 带覆盖终点与前导静音裁剪的预览入口。只应在 asrQueue 上调用。
    /// - Parameter trimSilenceRange: 调用方已证实全段静音的样本区间；仅当 `lowerBound <= committedN`
    ///   （说明 `committedN` 之前均已固化，且 `committedN..<upperBound` 严格位于纯静音段内）时才前移
    ///   `committedN`，绝不会跳过任何未固化的语音。
    func previewWithMetadata(trimSilenceRange: Range<Int>? = nil) throws -> PreviewOutcome {
        // 先失效缓存：本次推理若中途抛错或被中止，后续 commitCachedPreview 不会误用陈旧结果。
        lastPreviewFullText = ""
        lastPreviewEndSample = 0

        let (totalCount, initialPending) = unsettledSnapshot(trimSilenceRange: trimSilenceRange)
        var pending = initialPending

        // 用 while 而不是 if：静音跳过或慢机积压可能使两次预览之间超过一个窗口。
        // 切点落在 (previewWindowSamples - fallbackRetainSamples) ± seamSearchRadius
        // （即 6s ± 0.5s，严格大于 0 且远小于窗口），每轮都严格推进 `committedN` 并保留约 3s 尾段。
        let rollTarget = Self.previewWindowSamples - Self.fallbackRetainSamples
        while pending.count > Self.previewWindowSamples {
            let cut = Self.findSeam(pending, target: rollTarget)
            let chunkText = try engine.recognize(Array(pending[..<cut]))
            committedText = Self.joinSegmentTexts(committedText, chunkText)
            committedN += cut
            pending = Array(pending[cut...])
        }

        let tailText = try engine.recognize(pending)
        let fullText = Self.joinSegmentTexts(committedText, tailText)
        lastPreviewFullText = fullText
        lastPreviewEndSample = totalCount
        return PreviewOutcome(text: fullText, coveredSampleCount: totalCount)
    }

    /// 停顿持续达到句间固化阈值后调用：直接复用上一次停口收尾预览的结果，零推理成本把当前段
    /// 固化进 `committedText` 并将 `committedN` 推进到 `expectedEndSample`。只应在 asrQueue 上调用。
    @discardableResult
    func commitCachedPreview(expectedEndSample: Int) -> Bool {
        guard expectedEndSample > committedN,
              lastPreviewEndSample == expectedEndSample,
              expectedEndSample - committedN >= Self.pauseCommitMinimumSamples
        else { return false }
        committedText = lastPreviewFullText
        committedN = expectedEndSample
        lastPreviewFullText = ""
        lastPreviewEndSample = 0
        return true
    }

    /// 松手后调用：对完整音频重新整段识别。刻意不复用 preview 的拼接结果——
    /// 窗口边界处的固化文本可能有接缝瑕疵，finalize 产出的是要上屏的最终文本，
    /// 必须整段重跑。只应在 asrQueue 上调用，且调用时不再有新的 `append`。
    func finalize() throws -> String {
        try engine.recognize(audioSnapshot())
    }

    /// 终稿且启用 LLM 校对时调用：返回 1-best 文本与局部声学备选（HINT-5）。
    func finalizeWithHints() throws -> RecognitionResult {
        try engine.recognizeWithHints(audioSnapshot())
    }

    /// 最近一次识别的解码统计（VOC-10）。只应在 asrQueue 上、紧跟 `finalize()` 之后读取。
    var lastDecodeStats: DecodeStats { engine.lastDecodeStats }

    /// 拼接跨滚切或句间停顿固化的两段预览文本：
    /// `TextPostprocessor` 会裁剪首尾空白，若前段末尾与后段开头均为 ASCII 词元（或英文句末标点后接 ASCII 词元），
    /// 自动补一个半角空格避免英文单词粘连成 `helloworld`；中文段落保持紧邻拼接。
    static func joinSegmentTexts(_ lhs: String, _ rhs: String) -> String {
        guard !lhs.isEmpty else { return rhs }
        guard !rhs.isEmpty else { return lhs }
        guard let lastScalar = lhs.unicodeScalars.last,
              let firstScalar = rhs.unicodeScalars.first else {
            return lhs + rhs
        }
        let needsSpace = (isASCIIWordScalar(lastScalar) && isASCIIWordScalar(firstScalar))
            || (isASCIIPunctuationNeedingTrailingSpace(lastScalar) && isASCIIWordScalar(firstScalar))
        return needsSpace ? "\(lhs) \(rhs)" : (lhs + rhs)
    }

    private static func isASCIIWordScalar(_ scalar: Unicode.Scalar) -> Bool {
        let v = scalar.value
        return (v >= 0x30 && v <= 0x39)
            || (v >= 0x41 && v <= 0x5A)
            || (v >= 0x61 && v <= 0x7A)
    }

    private static func isASCIIPunctuationNeedingTrailingSpace(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0x2C, 0x2E, 0x3B, 0x3A, 0x21, 0x3F: // , . ; : ! ?
            return true
        default:
            return false
        }
    }

    /// 在 target 附近找能量（RMS）最低的一小段作为切点，尽量避免把一个字切在正中间。
    private static func findSeam(_ audio: [Float], target: Int) -> Int {
        let lo = max(0, target - seamSearchRadius)
        let hi = min(audio.count, target + seamSearchRadius)
        let span = ((hi - lo) / seamStep) * seamStep
        guard span > 0 else { return target }

        var bestEnergy = Float.greatestFiniteMagnitude
        var bestOffset = 0
        var offset = 0
        while offset < span {
            var sum: Float = 0
            for i in 0..<seamStep {
                let sample = audio[lo + offset + i]
                sum += sample * sample
            }
            let energy = sum / Float(seamStep)
            if energy < bestEnergy {
                bestEnergy = energy
                bestOffset = offset
            }
            offset += seamStep
        }
        return lo + bestOffset
    }

    /// 尚未固化进 `committedText` 的音频拷贝及当前样本总数。在锁内拷贝，不与主线程的 `append` 共享存储。
    private func unsettledSnapshot(trimSilenceRange: Range<Int>?) -> (totalCount: Int, pending: [Float]) {
        lock.lock()
        defer { lock.unlock() }
        let total = samples.count
        if let range = trimSilenceRange,
           range.lowerBound <= committedN,
           range.upperBound > committedN {
            committedN = min(range.upperBound, total)
        }
        guard committedN < total else { return (total, []) }
        return (total, Array(samples[committedN...]))
    }

    /// 全部已累积音频，与缓冲共享存储（写时复制）。只在不会再有 `append` 时使用（终稿）。
    private func audioSnapshot() -> [Float] {
        lock.lock()
        defer { lock.unlock() }
        return samples
    }
}
