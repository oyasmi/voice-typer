import Darwin
import Foundation

/// SenseVoice-Small ONNX 推理封装：fbank → LFR/CMVN → ORT session → CTC 解码（无词汇时贪心，有词汇时带热词偏置的束搜索）。
/// 识别与状态变更方法（`recognize` / `recognizeWithHints` / `setLanguage` / `setVocabulary` / `resetAbort`）
/// 非线程安全，须在 `ASRService.asrQueue` 上串行调用（ONNX session 与前端状态均有可变缓冲）；
/// 仅 `abort()` 跨线程安全，用于在松键或取消时中止在飞推理。
///
/// 模型 I/O 契约：
/// ```
/// IN   speech           float32  [1, feats_length, 560]
/// IN   speech_lengths   int32    [1]
/// IN   language         int32    [1]   auto=0 zh=3 en=4 yue=7 ja=11 ko=12
/// IN   textnorm         int32    [1]   withitn=14  woitn=15
/// OUT  ctc_logits       float32  [1, logits_length, 25055]
/// OUT  encoder_out_lens int32    [1]
/// ```
/// 识别引擎的最小接口，供 `RecognitionBuffer` 依赖，便于用假实现测试滑窗逻辑
/// （见 RecognitionBufferTests）而不必加载真实 ONNX 模型。
protocol SenseVoiceRecognizing: AnyObject, Sendable {
    func recognize(_ samples: [Float]) throws -> String
    /// 终稿启用 LLM 校对时调用：除 1-best 文本外，同步提取局部声学低置信度备选。
    func recognizeWithHints(_ samples: [Float]) throws -> RecognitionResult
    func setLanguage(_ language: ASRLanguage)
    /// 只在 asrQueue 上调用。编译在调用线程同步完成，返回报告供设置页显示。
    func setVocabulary(_ vocabulary: VocabularyConfig) -> HotwordCompileReport?
    /// 跨线程中止正在执行的推理（松键或取消时用于打断在飞预览，缩短 `final_wait`）。
    /// 终止标志会保持到下一次 `resetAbort()`，因此每次新推理开始前须在 `asrQueue` 上先调用后者。
    func abort()
    /// 清除 `abort()` 置位的终止标志，只在 `asrQueue` 上新推理开始前调用。
    func resetAbort()
    /// 最近一次 `recognize` 的解码统计，只在 asrQueue 上读。
    var lastDecodeStats: DecodeStats { get }
}

extension SenseVoiceRecognizing {
    func recognizeWithHints(_ samples: [Float]) throws -> RecognitionResult {
        RecognitionResult(text: try recognize(samples), hints: [])
    }
    /// 默认空实现：并非所有假实现（测试用）都关心语言切换。
    func setLanguage(_ language: ASRLanguage) {}
    func setVocabulary(_ vocabulary: VocabularyConfig) -> HotwordCompileReport? { nil }
    func abort() {}
    func resetAbort() {}
    var lastDecodeStats: DecodeStats { .greedy }
}

/// `@unchecked Sendable`：实例只应在 `ASRService.asrQueue`（单一串行队列）上访问，
/// 由调用方保证串行化，编译器无法静态验证但语义上是安全的——与
/// `AudioCaptureService` 对可变缓冲的处理方式一致。
final class SenseVoiceEngine: SenseVoiceRecognizing, @unchecked Sendable {
    /// withitn：SenseVoice 自带 ITN（"六十四兆"→"64兆"），本项目不暴露 woitn 选项。
    private static let textNormWithITN: Int32 = 14

    private let env: ORTEnv
    private let session: ORTSession
    /// 常规推理复用的运行选项，用于在松键/取消时通过 `RunOptionsSetTerminate` 中止在飞预览。
    private let runOptions: ORTRunOptions
    /// 长音频（≥ 10 秒）推理后触发 CPU Arena 收缩的运行选项，避免 60–120s 录音将数百 MB 峰值内存
    /// 永久滞留在 BFCArena 中不归还系统。
    private let shrinkRunOptions: ORTRunOptions
    /// 触发 CPU Arena 收缩的音频长度阈值（10 秒 @ 16kHz）。
    private static let arenaShrinkThresholdSamples = 10 * 16_000
    private let frontend: FbankFrontend
    private let cmvn: CMVNStats
    private let tokens: [String]
    private let lfrM: Int
    private let lfrN: Int
    private var languageID: Int32

    /// 词表前缀树与 token 类别：第一次 `setVocabulary` 时懒构建，之后复用（与具体词汇无关）。
    private var tokenTrie: TokenTrie?
    private var tokenClasses: CTCPrefixBeamSearch.TokenClasses?
    /// `<asr_hints>` 静态 token 属性表：首次提取备选时懒构建，之后复用。
    private var hintMetadata: AcousticHintExtractor.TokenMetadata?
    /// 当前词汇的上下文图；nil = 走贪心解码，金标准与既有输出逐字节不变。
    private var contextGraph: ContextGraph?
    private var beamParameters: CTCPrefixBeamSearch.Parameters?
    private(set) var lastDecodeStats = DecodeStats.greedy

    /// 侧载模型（`asr.model_dir`）的 config.yaml 与 am.mvn 相互独立，加载期须校验维度一致性：
    /// 避免 `lfr_m × n_mels` 与 am.mvn 实际维度不匹配导致 `applyCMVN` 数组越界崩溃，
    /// 或 `lfr_n == 0` 导致 `applyLFR` 除零 trap。
    enum ConfigurationError: LocalizedError {
        case inconsistentDimensions(String)

        var errorDescription: String? {
            switch self {
            case .inconsistentDimensions(let detail):
                return LF("模型参数不自洽，请检查侧载模型的 config.yaml 与 am.mvn: %@", detail)
            }
        }
    }

    /// 模型契约的输入/输出名称（见类文档顶部的 I/O 表）。加载期一次性校验，
    /// 避免侧载模型 I/O 不齐时直到每次推理才失败。
    private static let expectedInputNames: Set<String> = ["speech", "speech_lengths", "language", "textnorm"]
    private static let expectedOutputNames: Set<String> = ["ctc_logits", "encoder_out_lens"]

    init(bundle: ModelBundle, language: ASRLanguage, threads: Int) throws {
        let fbankOptions = bundle.fbankOptions
        guard bundle.lfrM >= 1, bundle.lfrN >= 1,
              fbankOptions.numMelBins > 0,
              fbankOptions.frameLengthMs > 0, fbankOptions.frameShiftMs > 0
        else {
            throw ConfigurationError.inconsistentDimensions(
                "lfr_m=\(bundle.lfrM) lfr_n=\(bundle.lfrN) n_mels=\(fbankOptions.numMelBins) "
                    + "frame_length_ms=\(fbankOptions.frameLengthMs) frame_shift_ms=\(fbankOptions.frameShiftMs)"
            )
        }
        // 采集链路固定 16kHz（AGENTS.md）；别的采样率的模型在这套前端下本来就不可用，
        // 用等值判断比"大于 0"更强，同时挡掉 fs<=0 导致 FbankFrontend 里的非正
        // frameLength 触发的数组分配 trap。
        guard fbankOptions.sampleRate == AppConstants.targetSampleRate else {
            throw ConfigurationError.inconsistentDimensions(
                LF("fs=%d，但采集链路固定 %d", Int(fbankOptions.sampleRate), Int(AppConstants.targetSampleRate))
            )
        }

        env = try ORTEnv(loggingLevel: .warning)

        let options = try ORTSessionOptions()
        let resolvedThreads = Self.resolveThreadCount(configured: threads)
        try options.setIntraOpNumThreads(Int32(resolvedThreads))
        try options.setInterOpNumThreads(1)
        try options.disableMemPattern()
        try options.setGraphOptimizationLevel(.all)
        // 实测可把常驻内存从 ~800MB 降到 ~510MB，30s 音频推理耗时几乎不变（262ms vs 260ms）。
        try options.addConfigEntry(withKey: "session.disable_prepacking", value: "1")
        // 单次推理结束后立即停止线程池自旋，降低后台常驻菜单栏应用的间歇功耗。
        try options.addConfigEntry(withKey: "session.force_spinning_stop", value: "1")
        try options.setLogSeverityLevel(.warning)

        session = try ORTSession(env: env, modelPath: bundle.onnxFileURL.path, sessionOptions: options)
        runOptions = try ORTRunOptions()
        shrinkRunOptions = try ORTRunOptions()
        try shrinkRunOptions.addConfigEntry(withKey: "memory.enable_memory_arena_shrinkage", value: "cpu:0")

        let actualInputNames = Set(try session.inputNames())
        let actualOutputNames = Set(try session.outputNames())
        guard Self.expectedInputNames.isSubset(of: actualInputNames),
              Self.expectedOutputNames.isSubset(of: actualOutputNames)
        else {
            throw ConfigurationError.inconsistentDimensions(
                LF(
                    "模型 I/O 与 SenseVoice-Small 契约不符：期望输入 %@ 输出 %@，实际输入 %@ 输出 %@",
                    Self.expectedInputNames.sorted().description,
                    Self.expectedOutputNames.sorted().description,
                    actualInputNames.sorted().description,
                    actualOutputNames.sorted().description
                )
            )
        }

        frontend = FbankFrontend(opts: bundle.fbankOptions)
        let parsedCMVN = try CMVNStats.parse(contentsOf: bundle.cmvnURL)
        let parsedTokens = try ModelLocator.loadTokens(from: bundle.tokensURL)

        let expectedDim = bundle.lfrM * fbankOptions.numMelBins
        guard parsedCMVN.means.count == expectedDim, parsedCMVN.vars.count == expectedDim else {
            throw ConfigurationError.inconsistentDimensions(
                LF(
                    "lfr_m(%d) × n_mels(%d) = %d，但 am.mvn 维度为 means=%d vars=%d",
                    bundle.lfrM, fbankOptions.numMelBins, expectedDim,
                    parsedCMVN.means.count, parsedCMVN.vars.count
                )
            )
        }
        guard parsedTokens.count > 1 else {
            throw ConfigurationError.inconsistentDimensions(L("tokens.json 词表为空或只有 1 个 token"))
        }

        cmvn = parsedCMVN
        tokens = parsedTokens
        lfrM = bundle.lfrM
        lfrN = bundle.lfrN
        languageID = language.tokenID
    }

    func setLanguage(_ language: ASRLanguage) {
        languageID = language.tokenID
    }

    func abort() {
        runOptions.setTerminate()
        shrinkRunOptions.setTerminate()
    }

    func resetAbort() {
        runOptions.unsetTerminate()
        shrinkRunOptions.unsetTerminate()
    }

    /// 自动线程数按 Apple Silicon 性能核（P-core）数量确定，避免在多 P-core 机型被硬限为 4 或过度超配到 E-core。
    static func resolveThreadCount(
        configured: Int,
        performanceCores: Int? = nil,
        activeProcessors: Int = ProcessInfo.processInfo.activeProcessorCount
    ) -> Int {
        if configured > 0 { return configured }
        let pCores = performanceCores ?? Self.detectPerformanceCoreCount()
        let upper = max(1, activeProcessors)
        if let pCores, pCores > 0 {
            return min(upper, min(max(4, pCores), 6))
        }
        return min(4, upper)
    }

    private static func detectPerformanceCoreCount() -> Int? {
        var count: Int32 = 0
        var size = MemoryLayout<Int32>.size
        guard sysctlbyname("hw.perflevel0.physicalcpu", &count, &size, nil, 0) == 0, count > 0 else {
            return nil
        }
        return Int(count)
    }

    func setVocabulary(_ vocabulary: VocabularyConfig) -> HotwordCompileReport? {
        guard !vocabulary.entries.isEmpty else {
            contextGraph = nil
            beamParameters = nil
            return HotwordCompileReport(entries: [], sequenceCount: 0, compileNanos: 0)
        }
        let trie: TokenTrie
        if let tokenTrie {
            trie = tokenTrie
        } else {
            trie = TokenTrie(tokens: tokens)
            tokenTrie = trie
            tokenClasses = CTCPrefixBeamSearch.TokenClasses(tokens: tokens)
        }
        // 强度为「关」时也编译：报告照样告诉用户哪些词条能参与偏置，只是不建图。
        let compiled = HotwordCompiler.compile(vocabulary, trie: trie)
        let report = compiled.report
        if let parameters = CTCPrefixBeamSearch.Parameters.preset(vocabulary.bias), !compiled.sequences.isEmpty {
            contextGraph = ContextGraph(
                sequences: compiled.sequences,
                perTokenBias: parameters.perTokenBias,
                maxScoredDepth: parameters.maxScoredDepth
            )
            beamParameters = parameters
        } else {
            contextGraph = nil
            beamParameters = nil
        }
        AppLog.asr.info(
            "词汇已编译：entries=\(report.entries.count, privacy: .public) sequences=\(report.sequenceCount, privacy: .public) biased=\(report.count(of: .biased), privacy: .public) too_short=\(report.count(of: .tooShort), privacy: .public) unsupported=\(report.count(of: .unsupportedCharacters), privacy: .public) truncated=\(report.count(of: .truncated), privacy: .public) bias=\(vocabulary.bias.rawValue, privacy: .public) 耗时=\(report.compileNanos / 1_000_000, privacy: .public)ms"
        )
        return report
    }

    /// - Parameter samples: 16kHz / mono / float32，范围 [-1, 1]。
    /// - Returns: 识别文本；样本不足一帧或识别为纯静音/纯标点时返回空字符串。
    func recognize(_ samples: [Float]) throws -> String {
        try runInference(samples, emptyValue: "") { logits, numFrames, vocabSize in
            decode(logits: logits, numFrames: numFrames, vocabSize: vocabSize)
        }
    }

    /// 终稿且启用 LLM 校对时调用：与 `recognize(_:)` 共用同一推理主干，仅末步解码同步提取 `<asr_hints>`。
    func recognizeWithHints(_ samples: [Float]) throws -> RecognitionResult {
        try runInference(samples, emptyValue: RecognitionResult(text: "", hints: [])) { logits, numFrames, vocabSize in
            decodeWithHints(logits: logits, numFrames: numFrames, vocabSize: vocabSize)
        }
    }

    private func runInference<T>(
        _ samples: [Float],
        emptyValue: T,
        decode decodeFn: (UnsafePointer<Float>, Int, Int) -> T
    ) throws -> T {
        // 提前返回（样本不足、静音）时不能留着上一次的统计。
        lastDecodeStats = DecodeStats(mode: contextGraph == nil ? .greedy : .beam, hotwordHits: 0, decodeNanos: 0)
        guard samples.count >= fbankMinimumSamples else { return emptyValue }

        let fbank = frontend.computeFlat(samples)
        guard fbank.frameCount > 0 else { return emptyValue }
        let normalized = applyLFRCMVNFlat(
            fbank.features,
            frameCount: fbank.frameCount,
            featureDim: fbank.melDim,
            m: lfrM,
            n: lfrN,
            stats: cmvn
        )
        guard normalized.frameCount > 0 else { return emptyValue }

        let featsLen = normalized.frameCount
        let dim = normalized.featureDim

        let speechValue = try ORTValue.floatTensor(
            normalized.features,
            shape: [1, Int64(featsLen), Int64(dim)]
        )
        let lengthValue = try ORTValue.int32Tensor([Int32(featsLen)], shape: [1])
        let languageValue = try ORTValue.int32Tensor([languageID], shape: [1])
        let textnormValue = try ORTValue.int32Tensor([Self.textNormWithITN], shape: [1])

        let activeRunOptions = samples.count >= Self.arenaShrinkThresholdSamples ? shrinkRunOptions : runOptions
        let outputs = try session.run(
            inputs: [
                ("speech", speechValue),
                ("speech_lengths", lengthValue),
                ("language", languageValue),
                ("textnorm", textnormValue),
            ],
            outputNames: ["ctc_logits", "encoder_out_lens"],
            runOptions: activeRunOptions
        )

        // 输出缺失是模型契约错误，不是合法静音——用 throw 让两者可区分。
        guard let logitsValue = outputs["ctc_logits"], let lensValue = outputs["encoder_out_lens"] else {
            throw ConfigurationError.inconsistentDimensions(L("推理输出缺失 ctc_logits/encoder_out_lens"))
        }

        let lensInfo = try lensValue.tensorTypeAndShapeInfo()
        guard lensInfo.elementType == .int32 else {
            throw ConfigurationError.inconsistentDimensions(L("encoder_out_lens 张量类型非 int32"))
        }
        let validFrames: Int32 = try lensValue.withTensorBytes { bytes in
            guard bytes.count >= MemoryLayout<Int32>.size, let base = bytes.baseAddress else {
                throw ConfigurationError.inconsistentDimensions(L("encoder_out_lens 输出为空"))
            }
            return base.loadUnaligned(as: Int32.self)
        }
        guard validFrames > 0 else { return emptyValue }

        let shapeInfo = try logitsValue.tensorTypeAndShapeInfo()
        guard shapeInfo.elementType == .float else {
            throw ConfigurationError.inconsistentDimensions(L("ctc_logits 张量类型非 float32"))
        }
        guard let rawVocabSize = shapeInfo.shape.last, rawVocabSize > 0 else { return emptyValue }
        let vocabSize = Int(rawVocabSize)
        // 仅在拿到推理输出的实际 shape 后才能校验 vocabSize；若不匹配则直接报错，
        // 避免 CTCDecoder 静默跳过越界 id 而表现为"识别成功但缺字"。
        guard vocabSize == tokens.count else {
            throw ConfigurationError.inconsistentDimensions(
                LF("模型输出 vocab 维度(%d) 与词表大小(%d) 不一致", vocabSize, tokens.count)
            )
        }

        // 通过 withTensorBytes 零拷贝直读 ORT 底层内存（120s 约 200MB / 300s 约 500MB）。
        let numFrames = Int(validFrames)
        let neededFloats = numFrames * vocabSize
        return try logitsValue.withTensorBytes { bytes in
            guard bytes.count >= neededFloats * MemoryLayout<Float>.size, let rawBase = bytes.baseAddress else {
                return emptyValue
            }
            let base = rawBase.assumingMemoryBound(to: Float.self)
            return decodeFn(base, numFrames, vocabSize)
        }
    }

    private func resolvedHintMetadata() -> AcousticHintExtractor.TokenMetadata {
        if let hintMetadata { return hintMetadata }
        let created = AcousticHintExtractor.TokenMetadata(tokens: tokens)
        hintMetadata = created
        return created
    }

    /// 终稿启用 LLM 校对时的解码与局部声学备选提取。
    private func decodeWithHints(logits: UnsafePointer<Float>, numFrames: Int, vocabSize: Int) -> RecognitionResult {
        let startedAt = DispatchTime.now().uptimeNanoseconds
        let meta = resolvedHintMetadata()

        func finishGreedy() -> RecognitionResult {
            let (ids, aligned) = CTCDecoder.greedyAlignedTokens(
                logits: logits, numFrames: numFrames, vocabSize: vocabSize, tokens: tokens
            )
            var raw = ""
            raw.reserveCapacity(ids.count * 2)
            for id in ids where id >= 0 && id < tokens.count {
                raw += tokens[id]
            }
            let text = TextPostprocessor.process(raw)
            let hints = text.isEmpty ? [] : AcousticHintExtractor.extract(
                logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                aligned: aligned, fullText: text, metadata: meta
            )
            lastDecodeStats = DecodeStats(
                mode: .greedy, hotwordHits: 0, decodeNanos: DispatchTime.now().uptimeNanoseconds &- startedAt
            )
            return RecognitionResult(text: text, hints: hints)
        }

        guard let contextGraph, let beamParameters, let tokenClasses else {
            return finishGreedy()
        }
        do {
            let detailed = try CTCPrefixBeamSearch.decodeDetailed(
                logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                graph: contextGraph, classes: tokenClasses, parameters: beamParameters
            )
            let result = detailed.result
            var raw = ""
            raw.reserveCapacity(result.tokens.count * 2)
            for id in result.tokens where id >= 0 && id < tokens.count {
                raw += tokens[id]
            }
            let text = TextPostprocessor.process(raw)
            let hints: [AcousticHint]
            if text.isEmpty {
                hints = []
            } else if result.hotwordHits > 0 {
                if let aligned = AcousticHintExtractor.forcedAlign(
                    logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                    tokens: result.tokens, tokenStrings: tokens, graph: contextGraph
                ) {
                    hints = AcousticHintExtractor.extract(
                        logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                        aligned: aligned, fullText: text, metadata: meta
                    )
                } else {
                    AppLog.asr.warning("热词路径强制对齐异常，放弃本次声学备选提取")
                    hints = []
                }
            } else {
                // 零命中时复用束搜索已扫描的非 blank 峰值，跳过全部 blank 帧的重复全词表 argmax。
                let (_, aligned) = CTCDecoder.greedyAlignedTokens(
                    logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                    tokens: tokens, nonBlankMaxima: detailed.nonBlankMaxima
                )
                hints = AcousticHintExtractor.extract(
                    logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                    aligned: aligned, fullText: text, metadata: meta
                )
            }
            lastDecodeStats = DecodeStats(
                mode: .beam, hotwordHits: result.hotwordHits,
                decodeNanos: DispatchTime.now().uptimeNanoseconds &- startedAt
            )
            return RecognitionResult(text: text, hints: hints)
        } catch {
            AppLog.asr.error("热词束搜索失败，回退贪心解码: \(String(describing: error), privacy: .public)")
            return finishGreedy()
        }
    }

    /// 有可用热词时先运行束搜索，未采用热词时由解码器返回贪心 token。两条路径共用文本后处理。
    private func decode(logits: UnsafePointer<Float>, numFrames: Int, vocabSize: Int) -> String {
        let startedAt = DispatchTime.now().uptimeNanoseconds
        guard let contextGraph, let beamParameters, let tokenClasses else {
            let text = CTCDecoder.decode(logits: logits, numFrames: numFrames, vocabSize: vocabSize, tokens: tokens)
            lastDecodeStats = DecodeStats(
                mode: .greedy, hotwordHits: 0, decodeNanos: DispatchTime.now().uptimeNanoseconds &- startedAt
            )
            return text
        }
        do {
            let result = try CTCPrefixBeamSearch.decode(
                logits: logits, numFrames: numFrames, vocabSize: vocabSize,
                graph: contextGraph, classes: tokenClasses, parameters: beamParameters
            )
            var raw = ""
            for id in result.tokens where id >= 0 && id < tokens.count {
                raw += tokens[id]
            }
            lastDecodeStats = DecodeStats(
                mode: .beam, hotwordHits: result.hotwordHits,
                decodeNanos: DispatchTime.now().uptimeNanoseconds &- startedAt
            )
            return TextPostprocessor.process(raw)
        } catch {
            // 束搜索的内部不一致不应让本次听写失败：记录后回退贪心结果。
            AppLog.asr.error("热词束搜索失败，回退贪心解码: \(String(describing: error), privacy: .public)")
            let text = CTCDecoder.decode(logits: logits, numFrames: numFrames, vocabSize: vocabSize, tokens: tokens)
            lastDecodeStats = DecodeStats(
                mode: .greedy, hotwordHits: 0, decodeNanos: DispatchTime.now().uptimeNanoseconds &- startedAt
            )
            return text
        }
    }
}
