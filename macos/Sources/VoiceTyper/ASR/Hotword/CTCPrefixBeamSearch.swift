import Accelerate
import Foundation

/// 一次解码的统计，只含数字与枚举，可进入度量日志。
struct DecodeStats: Equatable, Sendable {
    enum Mode: String, Sendable {
        case greedy
        case beam
    }

    var mode: Mode
    /// 已采用的束搜索路径上完成热词匹配的次数；采用贪心结果时为 0。
    var hotwordHits: Int
    var decodeNanos: UInt64

    static let greedy = DecodeStats(mode: .greedy, hotwordHits: 0, decodeNanos: 0)
}

/// 带热词偏置的 CTC 前缀束搜索。
///
/// 不做 log-softmax：每个假设每帧恰好消费一个 token 或 blank，对整帧减同一个常数不改变任何假设之间的排名，
/// 因此只减去帧最大值（`ℓ_t[k] = x_t[k] − max_k x_t[k]`）。偏置 b 与门限 G 都是同一帧内的分差。
/// 累加器用 `Double`。
///
/// 迭代顺序（假设按排名、候选按 token id 升序、新前缀按首次出现）全部固定，不依赖哈希表的遍历顺序，
/// 同一输入在任何进程、任何平台上的结果都相同（Windows 移植须保持同一顺序）。
enum CTCPrefixBeamSearch {
    struct Parameters: Equatable, Sendable {
        /// 每 token 偏置 b。
        var perTokenBias: Double
        /// 声学门限 G：与该帧最高分差距超过 G 的 token 偏置再大也不考虑。
        var acousticGate: Double
        var beamWidth = 8
        var topK = 10
        var maxScoredDepth = 4

        /// 三档保守预设：降低累计奖励并收紧候选门限，保留近分纠错（待真实录音校准）。
        static func preset(_ bias: VocabularyBias) -> Parameters? {
            switch bias {
            case .off: return nil
            case .light: return Parameters(perTokenBias: 0.75, acousticGate: 2.0)
            case .standard: return Parameters(perTokenBias: 1.25, acousticGate: 2.0)
            case .strong: return Parameters(perTokenBias: 1.75, acousticGate: 4.0)
            }
        }
    }

    /// 词表里哪些 token 可以出现在候选里。与具体热词无关，一个引擎算一次。
    struct TokenClasses: Sendable {
        /// 普通 token：不是 blank / `<s>` / `</s>`，也不是 `<|…|>`。
        let isRegular: [Bool]
        /// `<|…|>` 特殊 token（开头的语言 / 情感 / 事件 / ITN 标签）。
        let isSpecial: [Bool]

        init(tokens: [String]) {
            isSpecial = tokens.map(TokenTrie.isSpecial)
            isRegular = tokens.indices.map { !TokenTrie.isExcluded(id: $0, token: tokens[$0]) }
        }
    }

    enum DecodeError: Error {
        /// 某一帧之后束为空（logits 含 NaN 等）。
        case beamExhausted
        /// 前缀回溯不到根。
        case brokenPrefixChain
    }

    struct Result: Equatable {
        /// 采用的 token 序列，含开头的标签 token，与贪心解码合并、去 blank 后的形态相同。
        var tokens: [Int]
        var hotwordHits: Int
    }

    struct DetailedResult: Equatable {
        var result: Result
        /// 未命中热词回退贪心时透传各帧非 blank 峰值，供上层对齐复用、避免重复全词表 argmax 扫描。
        var nonBlankMaxima: [Float]?
    }

    static let blank = 0

    /// - Parameter logits: 指向 `[numFrames * vocabSize]` 行主序展平数据的指针（与 `CTCDecoder` 相同的零拷贝入口）。
    static func decode(
        logits: UnsafePointer<Float>,
        numFrames: Int,
        vocabSize: Int,
        graph: ContextGraph,
        classes: TokenClasses,
        parameters: Parameters
    ) throws -> Result {
        try decodeDetailed(
            logits: logits,
            numFrames: numFrames,
            vocabSize: vocabSize,
            graph: graph,
            classes: classes,
            parameters: parameters
        ).result
    }

    /// 带非 blank 峰值的扩展入口：供 `SenseVoiceEngine.decodeWithHints` 在零命中时复用已扫描结果。
    static func decodeDetailed(
        logits: UnsafePointer<Float>,
        numFrames: Int,
        vocabSize: Int,
        graph: ContextGraph,
        classes: TokenClasses,
        parameters: Parameters
    ) throws -> DetailedResult {
        var search = Search(vocabSize: vocabSize, graph: graph, classes: classes, parameters: parameters)
        var frame = 0

        // 开头的标签帧：只要 argmax 是 `<|…|>` 就按贪心取值、不展开，标签 token 作为初始前缀。
        var prefix = 0
        var lastTag = -1
        while frame < numFrames {
            let argmax = rowArgmax(logits + frame * vocabSize, count: vocabSize)
            guard classes.isSpecial[argmax] else { break }
            if argmax != lastTag {
                prefix = search.child(of: prefix, token: argmax)
                lastTag = argmax
            }
            frame += 1
        }
        search.currentBeam.append(
            Hypothesis(prefix: prefix, pb: lastTag >= 0 ? -.infinity : 0, pnb: lastTag >= 0 ? 0 : -.infinity)
        )

        // 开头标签帧未求非 blank 峰值。用 +∞ 标记，回退时照常走完整 argmax。
        var nonBlankMaxima = [Float](repeating: .infinity, count: numFrames)
        while frame < numFrames {
            let row = logits + frame * vocabSize
            let maxNonBlank = search.scanNonBlankBlocks(row: row)
            nonBlankMaxima[frame] = maxNonBlank
            try search.advance(row: row, maxNonBlank: maxNonBlank)
            frame += 1
        }
        if search.hasRegularPeak {
            let result = try search.best()
            if result.hotwordHits > 0 {
                return DetailedResult(result: result, nonBlankMaxima: nil)
            }
        }
        // 部分热词的暂存分可能已改变束里的路径。未采用完整热词时，保留原始贪心结果。
        let fallback = Result(tokens: CTCDecoder.greedyTokens(
            logits: logits, numFrames: numFrames, vocabSize: vocabSize, nonBlankMaxima: nonBlankMaxima
        ), hotwordHits: 0)
        return DetailedResult(result: fallback, nonBlankMaxima: nonBlankMaxima)
    }

    // MARK: - 实现

    struct Hypothesis {
        var prefix: Int
        /// 以 blank 结尾的对数概率。
        var pb: Double
        /// 以非 blank 结尾的对数概率。
        var pnb: Double

        var total: Double { logAddExp(pb, pnb) }
    }

    /// 前缀以「节点表 + (父节点, token) → 子节点」表示，扩展时不复制 token 数组。
    private struct Search {
        static let scanBlock = 256

        let vocabSize: Int
        let graph: ContextGraph
        let classes: TokenClasses
        let parameters: Parameters

        var parent: [Int32] = [-1]
        var token: [Int32] = [-1]
        var state: [ContextGraph.State] = [ContextGraph.State()]
        var childIndex: [Int: Int32] = [:]
        /// 至少一帧的普通 token 达到帧最高分并超过 blank。
        var hasRegularPeak = false

        // 每帧复用的缓冲（双缓冲束与排序区，消除热路径逐帧堆分配）。
        var currentBeam: [Hypothesis] = []
        var nextBeam: [Hypothesis] = []
        var rankedBuffer: [(rank: Double, hypothesis: Hypothesis)] = []
        var slotByPrefix: [Int: Int] = [:]
        var slots: [Hypothesis] = []
        var frameCandidates: [Int] = []
        var hypothesisCandidates: [Int] = []
        var topCandidates: [(token: Int, score: Float)] = []
        /// 本帧按 `scanBlock` 分块预计算的各块非 blank 最大值，供帧入口与候选收集单遍复用。
        var blockMaxima: [Float]

        init(vocabSize: Int, graph: ContextGraph, classes: TokenClasses, parameters: Parameters) {
            self.vocabSize = vocabSize
            self.graph = graph
            self.classes = classes
            self.parameters = parameters
            let blockCount = vocabSize > 1 ? (vocabSize - 1 + Self.scanBlock - 1) / Self.scanBlock : 0
            self.blockMaxima = [Float](repeating: -.infinity, count: blockCount)
            parent.reserveCapacity(256)
            token.reserveCapacity(256)
            state.reserveCapacity(256)
            childIndex.reserveCapacity(256)
            currentBeam.reserveCapacity(parameters.beamWidth)
            nextBeam.reserveCapacity(parameters.beamWidth)
            rankedBuffer.reserveCapacity(64)
            slots.reserveCapacity(64)
            slotByPrefix.reserveCapacity(64)
            frameCandidates.reserveCapacity(parameters.topK + 16)
            hypothesisCandidates.reserveCapacity(parameters.topK + 24)
            topCandidates.reserveCapacity(parameters.topK)
        }

        mutating func child(of prefix: Int, token k: Int) -> Int {
            let key = prefix &* vocabSize &+ k
            if let existing = childIndex[key] { return Int(existing) }
            let index = parent.count
            parent.append(Int32(prefix))
            token.append(Int32(k))
            state.append(graph.step(state[prefix], token: k))
            childIndex[key] = Int32(index)
            return index
        }

        func lastToken(of prefix: Int) -> Int { Int(token[prefix]) }

        func rank(_ hypothesis: Hypothesis) -> Double {
            hypothesis.total + graph.bias(state[hypothesis.prefix])
        }

        /// 单遍按 `scanBlock` 向量化计算所有非 blank 分块最大值并返回全局 `maxNonBlank`，
        /// 若本帧未跳过，`collectFrameCandidates` 直接复用 `blockMaxima`，免去二次全词表扫描。
        mutating func scanNonBlankBlocks(row: UnsafePointer<Float>) -> Float {
            var maxNonBlank: Float = -.infinity
            var blockIndex = 0
            var blockStart = 1
            while blockStart < vocabSize {
                let blockEnd = min(blockStart + Self.scanBlock, vocabSize)
                var blockMax: Float = -.infinity
                vDSP_maxv(row + blockStart, 1, &blockMax, vDSP_Length(blockEnd - blockStart))
                blockMaxima[blockIndex] = blockMax
                if blockMax > maxNonBlank {
                    maxNonBlank = blockMax
                }
                blockIndex += 1
                blockStart = blockEnd
            }
            return maxNonBlank
        }

        mutating func advance(row: UnsafePointer<Float>, maxNonBlank: Float) throws {
            let gate = parameters.acousticGate
            let blankScore = row[0]
            let frameMax = max(blankScore, maxNonBlank)

            // 跳帧：没有任何非 blank token 落在门限内，所有假设就地做 blank 扩展（零堆分配）。
            if Double(blankScore) - Double(maxNonBlank) > gate {
                for index in currentBeam.indices {
                    currentBeam[index] = Hypothesis(
                        prefix: currentBeam[index].prefix,
                        pb: currentBeam[index].total,
                        pnb: -.infinity
                    )
                }
                return
            }

            let peak = Double(frameMax)
            // 门限统一按 ℓ = x − max 计算：ℓ ≥ −G。
            let admits = { [isRegular = classes.isRegular] (k: Int) -> Bool in
                isRegular[k] && Double(row[k]) - peak >= -gate
            }
            collectFrameCandidates(row: row, peak: peak, admits: admits)
            if !hasRegularPeak, maxNonBlank > blankScore, topCandidates.first?.score == maxNonBlank {
                hasRegularPeak = true
            }

            slotByPrefix.removeAll(keepingCapacity: true)
            slots.removeAll(keepingCapacity: true)
            let blankDelta = Double(blankScore) - peak

            for hypothesis in currentBeam {
                let total = hypothesis.total
                accumulate(hypothesis.prefix, pb: total + blankDelta, pnb: -.infinity)

                // 候选 = 本帧公共候选 ∪ 正在匹配的热词的下一个 token ∪ 前缀末 token（停留），都受门限约束。
                hypothesisCandidates.removeAll(keepingCapacity: true)
                hypothesisCandidates.append(contentsOf: frameCandidates)
                let graphState = state[hypothesis.prefix]
                // 停在根上的假设，「下一个 token」就是全部热词首 token，本帧公共候选里已经有了。
                if graphState.node != ContextGraph.root {
                    for next in graph.children(of: graphState) where admits(Int(next)) {
                        hypothesisCandidates.append(Int(next))
                    }
                }
                let last = lastToken(of: hypothesis.prefix)
                if last >= 0, admits(last) {
                    hypothesisCandidates.append(last)
                }
                hypothesisCandidates.sort()

                var previous = -1
                for k in hypothesisCandidates where k != previous {
                    previous = k
                    let delta = Double(row[k]) - peak
                    if k == last {
                        // 停留在同一个 token；重复 token 之间必须隔 blank 才算新发射。
                        if hypothesis.pnb > -.infinity {
                            accumulate(hypothesis.prefix, pb: -.infinity, pnb: hypothesis.pnb + delta)
                        }
                        if hypothesis.pb > -.infinity {
                            accumulate(child(of: hypothesis.prefix, token: k), pb: -.infinity, pnb: hypothesis.pb + delta)
                        }
                    } else {
                        accumulate(child(of: hypothesis.prefix, token: k), pb: -.infinity, pnb: total + delta)
                    }
                }
            }

            rankedBuffer.removeAll(keepingCapacity: true)
            for slot in slots where slot.total > -.infinity {
                rankedBuffer.append((rank(slot), slot))
            }
            guard !rankedBuffer.isEmpty else { throw DecodeError.beamExhausted }
            // 通过 swap 将缓冲借出到局部变量再排序，既满足 Swift 独占访问检查又保持零堆分配复用 capacity。
            var localRanked: [(rank: Double, hypothesis: Hypothesis)] = []
            swap(&localRanked, &rankedBuffer)
            localRanked.sort { a, b in
                if a.rank != b.rank { return a.rank > b.rank }
                return lexicographicallyPrecedes(a.hypothesis.prefix, b.hypothesis.prefix)
            }
            nextBeam.removeAll(keepingCapacity: true)
            let keep = min(parameters.beamWidth, localRanked.count)
            for index in 0..<keep {
                nextBeam.append(localRanked[index].hypothesis)
            }
            swap(&localRanked, &rankedBuffer)
            swap(&currentBeam, &nextBeam)
        }

        /// 本帧与假设无关的候选：门限内分数最高的 K 个普通 token ∪ 门限内的热词首 token。升序、去重。
        mutating func collectFrameCandidates(row: UnsafePointer<Float>, peak: Double, admits: (Int) -> Bool) {
            let limit = parameters.topK
            // 先用单精度粗筛（向下取整保证不漏），再交给 `admits` 按双精度精确判定。
            let floor = Float(peak - parameters.acousticGate).nextDown
            topCandidates.removeAll(keepingCapacity: true)
            // 复用帧入口已算好的各块最大值：整块都在门限外时直接跳过，避免对全词表二次 SIMD 扫描。
            var blockIndex = 0
            var blockStart = 1
            while blockStart < vocabSize {
                let blockEnd = min(blockStart + Self.scanBlock, vocabSize)
                if blockMaxima[blockIndex] >= floor {
                    for k in blockStart..<blockEnd {
                        let score = row[k]
                        guard score >= floor, admits(k) else { continue }
                        if topCandidates.count == limit {
                            // 同分时保留 id 较小者，与「按分数降序、稳定」的选取一致。
                            guard score > topCandidates[limit - 1].score else { continue }
                            topCandidates.removeLast()
                        }
                        var position = topCandidates.count
                        while position > 0, topCandidates[position - 1].score < score { position -= 1 }
                        topCandidates.insert((k, score), at: position)
                    }
                }
                blockIndex += 1
                blockStart = blockEnd
            }

            frameCandidates.removeAll(keepingCapacity: true)
            for candidate in topCandidates {
                frameCandidates.append(candidate.token)
            }
            for first in graph.rootTokens where admits(Int(first)) {
                frameCandidates.append(Int(first))
            }
            frameCandidates.sort()
            var unique = 0
            for index in frameCandidates.indices where index == 0 || frameCandidates[index] != frameCandidates[index - 1] {
                frameCandidates[unique] = frameCandidates[index]
                unique += 1
            }
            frameCandidates.removeLast(frameCandidates.count - unique)
        }

        mutating func accumulate(_ prefix: Int, pb: Double, pnb: Double) {
            if let slot = slotByPrefix[prefix] {
                slots[slot].pb = logAddExp(slots[slot].pb, pb)
                slots[slot].pnb = logAddExp(slots[slot].pnb, pnb)
            } else {
                slotByPrefix[prefix] = slots.count
                slots.append(Hypothesis(prefix: prefix, pb: pb, pnb: pnb))
            }
        }

        func tokens(of prefix: Int) throws -> [Int] {
            var result: [Int] = []
            var node = prefix
            while node > 0 {
                guard result.count < parent.count else { throw DecodeError.brokenPrefixChain }
                result.append(Int(token[node]))
                node = Int(parent[node])
            }
            guard node == 0 else { throw DecodeError.brokenPrefixChain }
            return result.reversed()
        }

        /// 同分时按前缀 token id 字典序（短前缀在前），保证可复现。只在分数完全相等时调用。
        func lexicographicallyPrecedes(_ a: Int, _ b: Int) -> Bool {
            guard a != b, let lhs = try? tokens(of: a), let rhs = try? tokens(of: b) else { return false }
            return lhs.lexicographicallyPrecedes(rhs)
        }

        /// 结束时撤回暂存分：`final = 声学分 + committed`。
        func best() throws -> Result {
            var bestHypothesis: Hypothesis?
            var bestScore = -Double.infinity
            for hypothesis in currentBeam {
                let score = hypothesis.total + state[hypothesis.prefix].committed
                if bestHypothesis == nil || score > bestScore
                    || (score == bestScore && lexicographicallyPrecedes(hypothesis.prefix, bestHypothesis!.prefix)) {
                    bestHypothesis = hypothesis
                    bestScore = score
                }
            }
            guard let bestHypothesis else { throw DecodeError.beamExhausted }
            return Result(
                tokens: try tokens(of: bestHypothesis.prefix),
                hotwordHits: Int(state[bestHypothesis.prefix].hits)
            )
        }
    }

    private static func rowArgmax(_ row: UnsafePointer<Float>, count: Int) -> Int {
        var maxValue: Float = 0
        var maxIndex: vDSP_Length = 0
        vDSP_maxvi(row, 1, &maxValue, &maxIndex, vDSP_Length(count))
        return Int(maxIndex)
    }

    static func logAddExp(_ a: Double, _ b: Double) -> Double {
        if a == -.infinity { return b }
        if b == -.infinity { return a }
        return max(a, b) + log1p(exp(-abs(a - b)))
    }
}
