import Accelerate
import AppKit
@preconcurrency import AVFoundation
import CoreAudio
import Foundation

/// 极轻的麦克风就绪提示音播放器（与 Windows `ReadyCuePlayer` 同源参数）：
/// 首次播放时在内存生成 48ms、汉宁包络 784Hz→1046.5Hz 柔和正弦 WAV（16kHz 16-bit 单声道，约 1.5KB），
/// 经 `NSSound(data:)` 异步播放，零临时文件、零外部依赖。
enum ReadyCuePlayer {
    private static let sampleRate = 16_000
    private static let durationMs = 48
    private static let amplitude = 0.16
    private static let cachedWavData: Data = buildCueWav()
    /// 复用已解析的 `NSSound` 实例，避免每次开麦在主线程重复解析 WAV 数据。
    @MainActor private static var cachedSound: NSSound?

    @MainActor
    static func play() {
        let sound: NSSound
        if let existing = cachedSound {
            sound = existing
        } else {
            guard let created = NSSound(data: cachedWavData) else { return }
            cachedSound = created
            sound = created
        }
        if sound.isPlaying {
            sound.stop()
        }
        sound.currentTime = 0
        sound.play()
    }

    static func buildCueWav(sampleRate: Int = sampleRate, durationMs: Int = durationMs) -> Data {
        let sampleCount = max(1, sampleRate * durationMs / 1000)
        let dataBytes = sampleCount * 2
        var wav = Data(capacity: 44 + dataBytes)

        func appendLE32(_ value: UInt32) {
            var le = value.littleEndian
            withUnsafeBytes(of: &le) { wav.append(contentsOf: $0) }
        }
        func appendLE16(_ value: UInt16) {
            var le = value.littleEndian
            withUnsafeBytes(of: &le) { wav.append(contentsOf: $0) }
        }

        wav.append(contentsOf: [0x52, 0x49, 0x46, 0x46]) // "RIFF"
        appendLE32(UInt32(36 + dataBytes))
        wav.append(contentsOf: [0x57, 0x41, 0x56, 0x45]) // "WAVE"
        wav.append(contentsOf: [0x66, 0x6D, 0x74, 0x20]) // "fmt "
        appendLE32(16)
        appendLE16(1) // PCM
        appendLE16(1) // Mono
        appendLE32(UInt32(sampleRate))
        appendLE32(UInt32(sampleRate * 2))
        appendLE16(2) // BlockAlign
        appendLE16(16) // BitsPerSample
        wav.append(contentsOf: [0x64, 0x61, 0x74, 0x61]) // "data"
        appendLE32(UInt32(dataBytes))

        let denom = Double(max(1, sampleCount - 1))
        for i in 0..<sampleCount {
            let t = Double(i) / Double(sampleRate)
            let progress = Double(i) / denom
            let sinEnv = sin(.pi * progress)
            let envelope = sinEnv * sinEnv
            let freq = 784.0 + 262.5 * progress
            let sample = sin(2.0 * .pi * freq * t) * amplitude * envelope
            let scaled = (sample * Double(Int16.max)).rounded()
            let clamped = max(Double(Int16.min), min(Double(Int16.max), scaled))
            appendLE16(UInt16(bitPattern: Int16(clamped)))
        }
        return wav
    }
}

private final class AudioConverterInputState: @unchecked Sendable {
    var hasProvidedInput = false
}

/// 纯逻辑自适应多声道（≥2）→ 单声道下混器（与 Windows `MultichannelToMonoSampleProvider` 算法与参数一致）：
/// - 专业多路 USB 声卡只在单通道（如 Input 1 或 Input 2）接麦时，自动只对活跃通道混音，避免等权平均衰减或写死 Ch0 导致无声；
/// - 立体声麦 / 笔记本多麦阵列同时拾音（各通道平滑能量在最强通道 -12 dB 以内）时等权平均保留阵列增益；
/// - 权重按块平滑并在块首 64 帧线性斜坡过渡，停顿期保持已识别的活跃通道掩码，消除切通道爆音。
struct AdaptiveMultichannelDownmixer {
    static let activeFloor: Float = 1e-3
    static let activeRelativeRatio: Float = 0.25 // -12 dB
    static let tauAttack: Double = 0.0144
    static let tauRelease: Double = 0.12
    static let tauWeight: Double = 0.0232
    static let rampFrames: Int = 64

    let channelCount: Int
    let sampleRate: Double
    private var emaRms: [Float]
    private var weights: [Float]
    private var targetWeights: [Float]
    private var prevWeights: [Float]
    private var hasDetectedActive = false

    init(channelCount: Int, sampleRate: Double = 48_000) {
        let count = max(1, channelCount)
        self.channelCount = count
        self.sampleRate = max(1.0, sampleRate)
        let uniform = 1.0 / Float(count)
        self.emaRms = [Float](repeating: 0, count: count)
        self.weights = [Float](repeating: uniform, count: count)
        self.targetWeights = [Float](repeating: uniform, count: count)
        self.prevWeights = [Float](repeating: uniform, count: count)
    }

    static func blockAlpha(frameCount: Int, sampleRate: Double, tau: Double) -> Float {
        let dt = max(Double(frameCount) / max(1.0, sampleRate), 1e-4)
        return Float(1.0 - exp(-dt / tau))
    }

    /// 对非交错多声道指针进行自适应下混，结果写入 `destination`。
    mutating func mixNonInterleaved(
        channels: UnsafePointer<UnsafeMutablePointer<Float>>,
        frameCount: Int,
        into destination: UnsafeMutablePointer<Float>
    ) {
        guard frameCount > 0 else { return }
        guard channelCount >= 2 else {
            destination.update(from: channels[0], count: frameCount)
            return
        }

        let emaAttack = Self.blockAlpha(frameCount: frameCount, sampleRate: sampleRate, tau: Self.tauAttack)
        let emaRelease = Self.blockAlpha(frameCount: frameCount, sampleRate: sampleRate, tau: Self.tauRelease)
        let weightSmoothAlpha = Self.blockAlpha(frameCount: frameCount, sampleRate: sampleRate, tau: Self.tauWeight)

        var peakEma: Float = 0
        for c in 0..<channelCount {
            var blockRms: Float = 0
            vDSP_rmsqv(channels[c], 1, &blockRms, vDSP_Length(frameCount))
            let alpha = blockRms >= emaRms[c] ? emaAttack : emaRelease
            emaRms[c] += alpha * (blockRms - emaRms[c])
            if emaRms[c] > peakEma { peakEma = emaRms[c] }
        }

        if peakEma >= Self.activeFloor {
            let cutoff = peakEma * Self.activeRelativeRatio
            var activeCount = 0
            for c in 0..<channelCount where emaRms[c] >= cutoff {
                activeCount += 1
            }
            if activeCount > 0 {
                let w = 1.0 / Float(activeCount)
                for c in 0..<channelCount {
                    targetWeights[c] = emaRms[c] >= cutoff ? w : 0
                }
                hasDetectedActive = true
            }
        } else if !hasDetectedActive {
            let uniform = 1.0 / Float(channelCount)
            for c in 0..<channelCount {
                targetWeights[c] = uniform
            }
        }

        var weightSum: Float = 0
        for c in 0..<channelCount {
            prevWeights[c] = weights[c]
            weights[c] += weightSmoothAlpha * (targetWeights[c] - weights[c])
            weightSum += weights[c]
        }
        if weightSum > 1e-6 {
            let inv = 1.0 / weightSum
            for c in 0..<channelCount {
                weights[c] *= inv
            }
        }

        let ramp = min(frameCount, Self.rampFrames)
        for f in 0..<ramp {
            let t = Float(f + 1) / Float(ramp)
            let invT = 1.0 - t
            var acc: Float = 0
            for c in 0..<channelCount {
                let w = prevWeights[c] * invT + weights[c] * t
                acc += channels[c][f] * w
            }
            destination[f] = acc
        }
        for f in ramp..<frameCount {
            var acc: Float = 0
            for c in 0..<channelCount {
                acc += channels[c][f] * weights[c]
            }
            destination[f] = acc
        }
    }
}

/// 纯逻辑分帧器：累积样本 → 吐出定长 chunk，`drain()` 吐出剩余尾音。
/// 采用游标消费 + 延迟压缩，均摊 O(1)，消除每次 `removeFirst(chunkSamples)` 的 O(N) 搬移。
struct AudioChunker {
    let chunkSamples: Int
    private var buffer: [Float] = []
    private var readIndex = 0

    init(chunkSamples: Int) {
        self.chunkSamples = chunkSamples
        if chunkSamples > 0 {
            buffer.reserveCapacity(chunkSamples * 4)
        }
    }

    /// 累积新样本，返回本次凑满的完整 chunk（可能为空、一个或多个）。
    mutating func append(_ samples: [Float]) -> [[Float]] {
        guard !samples.isEmpty else { return [] }
        buffer.append(contentsOf: samples)
        var chunks: [[Float]] = []
        while buffer.count - readIndex >= chunkSamples {
            let end = readIndex + chunkSamples
            chunks.append(Array(buffer[readIndex..<end]))
            readIndex = end
        }
        compactIfNeeded()
        return chunks
    }

    /// 取走并清空当前缓冲区（不足一个完整 chunk 的尾音）。
    mutating func drain() -> [Float] {
        defer {
            buffer.removeAll(keepingCapacity: true)
            readIndex = 0
        }
        guard readIndex < buffer.count else { return [] }
        return Array(buffer[readIndex...])
    }

    private mutating func compactIfNeeded() {
        if readIndex == buffer.count {
            buffer.removeAll(keepingCapacity: true)
            readIndex = 0
        } else if readIndex >= chunkSamples * 2 {
            buffer.removeFirst(readIndex)
            readIndex = 0
        }
    }
}

/// 流式录音服务。
///
/// 录音期间每凑满 `chunkSamples` 个 float32 样本就通过 `onChunk` 发出一帧；
/// 停止时将剩余不足一帧的尾音通过 `onTailChunk` 发出。
final class AudioCaptureService: @unchecked Sendable {
    /// 每凑满 `chunkSamples` 个 float32 样本（默认 3200 = 200ms）触发一次
    var onChunk: (@Sendable ([Float]) -> Void)? {
        get { lock.lock(); defer { lock.unlock() }; return _onChunk }
        set { lock.lock(); _onChunk = newValue; lock.unlock() }
    }
    /// 停止录音时触发一次，传入剩余不足一帧的尾音（可能为空数组）
    var onTailChunk: (@Sendable ([Float]) -> Void)? {
        get { lock.lock(); defer { lock.unlock() }; return _onTailChunk }
        set { lock.lock(); _onTailChunk = newValue; lock.unlock() }
    }
    /// 每次音频输入回调触发一次（约 20–60ms），传入该缓冲区的线性 RMS 电平（0…1 量级，
    /// 未做分贝归一化）。在音频线程调用，消费方负责切换线程与平滑。
    var onLevel: ((Float) -> Void)? {
        get { lock.lock(); defer { lock.unlock() }; return _onLevel }
        set { lock.lock(); _onLevel = newValue; lock.unlock() }
    }
    /// 录音期间输入设备变化（拔麦克风、切换音频设备等）导致本次录音被迫结束时触发一次。
    /// 已采到的音频仍会通过 `onTailChunk`（本回调触发前已同步调用）正常交给当前会话
    /// 完成识别；这里只做"可见告知"，不做自动重建 converter 或自动恢复。
    /// 例外：还没收到任何样本时的配置变更（启动阶段）会在内部透明重启，不触发本回调。
    /// 在主线程触发。
    var onDeviceChanged: (() -> Void)?

    let chunkSamples: Int

    /// 本次录音实际使用的输入设备；`start` 成功后才有值，只在主线程读写。
    private(set) var activeInputDevice: ActiveInputDevice?

    /// AVAudioEngine 回退路径每轮 tap 独占的缓冲与下混状态，由 tap 闭包单独持有，消除主线程与音频线程数据竞争。
    private final class FallbackTapState: @unchecked Sendable {
        let converter: AVAudioConverter
        let useAdaptiveDownmix: Bool
        var downmixer: AdaptiveMultichannelDownmixer?
        var reusableMonoBuffer: AVAudioPCMBuffer?
        var reusableConvertedBuffer: AVAudioPCMBuffer?

        init(converter: AVAudioConverter, useAdaptiveDownmix: Bool, channelCount: Int, sampleRate: Double) {
            self.converter = converter
            self.useAdaptiveDownmix = useAdaptiveDownmix
            self.downmixer = useAdaptiveDownmix ? AdaptiveMultichannelDownmixer(channelCount: channelCount, sampleRate: sampleRate) : nil
        }

        func obtainMonoBuffer(minCapacity: AVAudioFrameCount) -> AVAudioPCMBuffer? {
            if let existing = reusableMonoBuffer, existing.frameCapacity >= minCapacity {
                existing.frameLength = 0
                return existing
            }
            let created = AVAudioPCMBuffer(pcmFormat: converter.inputFormat, frameCapacity: max(minCapacity, 512))
            reusableMonoBuffer = created
            return created
        }

        func obtainConvertedBuffer(targetFormat: AVAudioFormat, minCapacity: AVAudioFrameCount) -> AVAudioPCMBuffer? {
            if let existing = reusableConvertedBuffer, existing.frameCapacity >= minCapacity {
                existing.frameLength = 0
                return existing
            }
            let created = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: max(minCapacity, 512))
            reusableConvertedBuffer = created
            return created
        }
    }

    /// 是否优先使用原生 CoreAudio AUHAL 低延迟无锁采集后端；失败时自动回退到 AVAudioEngine。
    private let preferAUHAL: Bool
    /// 当前活跃的 AUHAL 采集后端；仅在录音期间存在（严格无 Pre-roll），`stop` 时立即释放。
    private var auhalEngine: AUHALCaptureEngine?

    /// 跨会话复用（仅作为 AUHAL 回退路径）；只在"上次钉过设备、这次要回到跟随系统默认"时整体重建（见 `bindInputDevice`）。
    /// 只在主线程替换，且只在未录音时替换。
    private var engine = AVAudioEngine()
    /// 上一次显式钉到引擎上的输入设备；nil 表示引擎处于跟随系统默认的状态。只在主线程读写。
    private var pinnedDeviceID: AudioDeviceID?
    private let targetFormat = AVAudioFormat(
        commonFormat: .pcmFormatFloat32,
        sampleRate: AppConstants.targetSampleRate,
        channels: 1,
        interleaved: false
    )!

    /// `lock` 同时保护 `isRunning` 与 `chunker`：`append()`（音频线程）与 `stop()`（主线程）
    /// 若不在同一把锁下原子地"判断 isRunning + 处理缓冲区"，会出现两类竞态：
    /// (a) `stop()` 取走尾音之后，一个仍在途的 `append()` 才把新样本写进已被清空、此后
    ///     再也不会被读取的缓冲区——那部分音频（通常是松键前最后几十毫秒）静默丢失；
    /// (b) `onChunk`/`onTailChunk` 分别从音频线程与主线程独立发起，两者各自创建的
    ///     `Task { @MainActor in ... }` 之间没有强制的先后关系，可能乱序执行。
    /// 让 `deliveryQueue.async` 的入队动作也发生在同一把锁内，即可让"入队顺序"严格
    /// 遵循锁定义的临界区顺序，从根上同时解决两个问题，见下方 `append`/`stop` 实现。
    private let lock = NSLock()
    private var _onChunk: (@Sendable ([Float]) -> Void)?
    private var _onTailChunk: (@Sendable ([Float]) -> Void)?
    private var _onLevel: ((Float) -> Void)?
    private var chunker: AudioChunker
    private var isRunning = false
    /// 当前活跃的转换器，供 `stop()` 刷出 `.endOfStream` 尾帧；只在引擎停机后使用或按会话替换。
    private var activeConverter: AVAudioConverter?
    /// 当前会话对应的设备 ID（用于配置变更时核验输入设备是否仍然存活）。
    private var activeDeviceID: AudioDeviceID?
    private var configurationChangeObserver: (any NSObjectProtocol)?
    /// 每次（重新）启动引擎递增；配置变更通知经 `main.async` 转发，可能在 stop / 重启之后
    /// 才到达，用它丢弃上一轮引擎的过期通知。只在主线程读写。
    private var engineGeneration = 0
    /// 本次录音是否已因"启动阶段配置变更"重启过一次引擎，防止反复重启。只在主线程读写。
    private var hasRestartedForConfigurationChange = false
    /// 本次录音是否已收到过有效样本（受 `lock` 保护）：区分"启动阶段的配置变更"
    /// （可安全重启，用户无感）与"录音中途的设备变化"（结束本次录音）。
    private var hasReceivedAudio = false
    /// 转换失败丢帧计数：只用于诊断，日志里只记数量，不记音频内容。
    private var droppedConversionFailedCount = 0
    /// `stop()` 与音频线程竞态导致的"迟到"丢帧计数：这是上述场景 (a) 的正常代价
    /// （tap 回调与 `isRunning` 置位之间存在窗口），不代表转换出错，日志措辞与
    /// 严重级别都应与转换失败区分。
    private var droppedNotRunningCount = 0
    /// 电平回调节流（≥30ms）并在跳过帧之间保留峰值，对齐 Windows 侧降低主线程唤醒频率同时保留波形动态。
    private static let levelMinIntervalNanos: UInt64 = 30_000_000
    private var lastLevelDispatchNanos: UInt64 = 0
    private var pendingPeakLevel: Float = 0

    /// 串行投递队列：`onChunk`/`onTailChunk` 统一从这里触发，而不是分别直接从音频线程
    /// 和主线程调用，从而保证两者之间的相对顺序与 `lock` 临界区顺序一致（见上方注释）。
    private let deliveryQueue = DispatchQueue(label: "com.voicetyper.app.audiocapture.delivery")

    init(chunkSamples: Int = 3200, preferAUHAL: Bool = true) {
        self.chunkSamples = chunkSamples
        self.preferAUHAL = preferAUHAL
        self.chunker = AudioChunker(chunkSamples: chunkSamples)
    }

    deinit {
        removeConfigurationChangeObserver()
    }

    private func readIsRunning() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return isRunning
    }

    /// - Parameter inputPolicy: 输入设备策略。设备在录音开始前解析一次，录音中不切换。
    func start(inputPolicy: AudioInputPolicy) throws {
        guard !readIsRunning() else { return }

        // isRunning 必须在硬件回调可能触发之前、且在锁内置位。
        lock.lock()
        chunker = AudioChunker(chunkSamples: chunkSamples)
        droppedConversionFailedCount = 0
        droppedNotRunningCount = 0
        hasReceivedAudio = false
        lastLevelDispatchNanos = 0
        pendingPeakLevel = 0
        isRunning = true
        lock.unlock()
        hasRestartedForConfigurationChange = false

        // 优先走原生 CoreAudio AUHAL 低延迟无锁采集路径（脱离输出聚合设备，保护蓝牙 A2DP 音质）；
        // 若当前设备为特殊虚拟声卡或格式协商失败，无缝回退到既有 AVAudioEngine 路径。
        if preferAUHAL, tryStartAUHAL(inputPolicy: inputPolicy) {
            return
        }

        // 回退路径：必须在读取 inputFormat / installTap 之前完成设备绑定。
        let bound = bindInputDevice(inputPolicy)
        activeInputDevice = bound.active
        activeDeviceID = bound.deviceID

        do {
            try startEngine()
        } catch {
            // 启动失败时回滚 isRunning，避免残留一个不会再被 stop() 正常清理的挂起状态。
            lock.lock()
            isRunning = false
            activeConverter = nil
            lock.unlock()
            throw error
        }
    }

    private func tryStartAUHAL(inputPolicy: AudioInputPolicy) -> Bool {
        let resolved = AudioInputDevice.resolveCurrent(policy: inputPolicy)
        guard let deviceID = resolved.deviceID ?? resolved.defaultInputID else {
            return false
        }
        let auhal = AUHALCaptureEngine(targetFormat: targetFormat)
        auhal.onSamples = { [weak self] samples, rms in
            self?.enqueueConvertedSamples(samples, rms: rms)
        }
        auhal.onDeviceLost = { [weak self, weak auhal] in
            guard let self, let auhal, self.auhalEngine === auhal, self.readIsRunning() else { return }
            AppLog.audio.warning("AUHAL 当前输入设备离线，结束本次录音")
            self.stop()
            self.onDeviceChanged?()
        }
        do {
            try auhal.start(deviceID: deviceID)
            auhalEngine = auhal
            activeDeviceID = deviceID
            activeInputDevice = AudioInputDevice.activeDevice(id: deviceID, switchedByAuto: resolved.switchedByAuto)
            AppLog.audio.info("已通过 CoreAudio AUHAL 启动低延迟采集")
            return true
        } catch {
            AppLog.audio.warning("AUHAL 启动失败（\(error.localizedDescription, privacy: .public)），自动回退到 AVAudioEngine")
            _ = auhal.stop(drain: false)
            auhalEngine = nil
            return false
        }
    }

    /// 按当前输入格式建 converter、装 tap、启动引擎并开始监听配置变更。
    /// 失败时撤掉 tap 与 converter 后抛出，`isRunning` 由调用方负责回滚。
    private func startEngine() throws {
        let inputNode = engine.inputNode
        let inputFormat = inputNode.inputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0 else {
            throw NSError(
                domain: AppConstants.bundleIdentifier,
                code: 1003,
                userInfo: [NSLocalizedDescriptionKey: L("没有可用的音频输入设备，请检查麦克风连接")]
            )
        }
        // 仅在非交错 float32 多声道（≥2 通道）时进入 `AdaptiveMultichannelDownmixer` 自适应选活下混，
        // 避免对交错布局越界读取通道指针或对 Int16/Int32 格式因 floatChannelData 为空导致全程静音。
        let tapFormat: AVAudioFormat
        let converter: AVAudioConverter
        let useAdaptiveDownmix: Bool
        if inputFormat.channelCount >= 2,
           !inputFormat.isInterleaved,
           inputFormat.commonFormat == .pcmFormatFloat32,
           let monoSourceFormat = AVAudioFormat(
               commonFormat: .pcmFormatFloat32,
               sampleRate: inputFormat.sampleRate,
               channels: 1,
               interleaved: false
           ),
           let monoConverter = AVAudioConverter(from: monoSourceFormat, to: targetFormat) {
            tapFormat = inputFormat
            converter = monoConverter
            useAdaptiveDownmix = true
        } else if let directConverter = AVAudioConverter(from: inputFormat, to: targetFormat) {
            if inputFormat.channelCount > 1 {
                directConverter.channelMap = [0]
            }
            tapFormat = inputFormat
            converter = directConverter
            useAdaptiveDownmix = false
        } else {
            throw NSError(
                domain: AppConstants.bundleIdentifier,
                code: 1001,
                userInfo: [NSLocalizedDescriptionKey: L("无法创建音频格式转换器")]
            )
        }
        activeConverter = converter
        let tapState = FallbackTapState(
            converter: converter,
            useAdaptiveDownmix: useAdaptiveDownmix,
            channelCount: Int(inputFormat.channelCount),
            sampleRate: inputFormat.sampleRate
        )

        // 先注册配置变更监听再启动引擎：钉住非默认设备时，AUHAL 可能在 prepare()/start() 期间就发出
        // 配置变更并自动停机；若晚于 start() 注册会漏接通知导致录音全程静音。
        removeConfigurationChangeObserver()
        engineGeneration &+= 1
        let generation = engineGeneration
        configurationChangeObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange,
            object: engine,
            queue: nil
        ) { [weak self] _ in
            AudioInputDevice.invalidateCache()
            AppLog.audio.warning("音频引擎配置变更（设备切换），正在核验当前录音输入")
            DispatchQueue.main.async {
                self?.handleConfigurationChangeDuringRecording(generation: generation)
            }
        }

        inputNode.removeTap(onBus: 0)
        // 每轮 tap 状态对象由闭包独占捕获，避免重启引擎时主线程写 / 音频线程读的竞态。
        inputNode.installTap(onBus: 0, bufferSize: 1024, format: tapFormat) { [weak self] buffer, _ in
            self?.append(buffer: buffer, state: tapState)
        }

        engine.prepare()
        do {
            try engine.start()
        } catch {
            inputNode.removeTap(onBus: 0)
            removeConfigurationChangeObserver()
            activeConverter = nil
            throw error
        }
    }

    /// 按策略解析输入设备并绑定到引擎，返回实际使用的设备。
    ///
    /// - 目标就是系统默认输入（`auto` 的绝大多数情况、`system`）：**不设置设备**，让引擎跟随
    ///   系统默认。显式设置会让 AUHAL 从引擎自己的默认聚合设备切到麦克风本身，引擎启动后
    ///   随即发出配置变更并停机（原因见 `AudioInputDevice.deviceToPin`）。引擎空闲期间系统
    ///   默认设备变化（睡眠唤醒、插拔设备、合盖）时，引擎会自行重建聚合设备，所以这条路径
    ///   在"隔夜后第一次按热键"时同样稳定。
    /// - 上一次钉过别的设备、这次要回到系统默认：引擎不能"取消钉住"，直接换一个新引擎。
    /// - 需要钉到非默认设备（蓝牙场景改用内置麦克风、指定 UID）：显式设置。此时仍可能在启动
    ///   阶段收到一次配置变更，由 `handleConfigurationChangeDuringRecording` 透明重启兜底。
    ///
    /// 设置失败只记 warning、沿用引擎当前设备，不中断录音。
    private func bindInputDevice(_ policy: AudioInputPolicy) -> (active: ActiveInputDevice?, deviceID: AudioDeviceID?) {
        let resolved = AudioInputDevice.resolveCurrent(policy: policy)

        guard let pinID = AudioInputDevice.deviceToPin(
            resolvedID: resolved.deviceID, defaultInputID: resolved.defaultInputID
        ) else {
            if pinnedDeviceID != nil {
                engine = AVAudioEngine()
                pinnedDeviceID = nil
            }
            // 跟随默认时 AUHAL 读回的是聚合设备，展示名称与耗时日志以系统默认输入为准。
            let active = resolved.deviceID.map {
                AudioInputDevice.activeDevice(id: $0, switchedByAuto: resolved.switchedByAuto)
            }
            return (active, resolved.deviceID)
        }

        guard let audioUnit = engine.inputNode.audioUnit else { return (nil, nil) }
        var deviceID = pinID
        let status = AudioUnitSetProperty(
            audioUnit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
            &deviceID, UInt32(MemoryLayout<AudioDeviceID>.size)
        )
        if status != noErr {
            AppLog.audio.warning("设置输入设备失败（OSStatus \(status, privacy: .public)），沿用引擎当前设备")
        }
        // 即使设置失败也记为"钉过"：引擎状态已不可知，下次回到默认时宁可重建。
        pinnedDeviceID = pinID

        // 读回实际使用的设备：显示名称与耗时日志都以它为准，而不是以"想设置的"为准。
        var actualID = AudioDeviceID(0)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioUnitGetProperty(
            audioUnit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &actualID, &size
        ) == noErr, actualID != 0 else { return (nil, nil) }
        let active = AudioInputDevice.activeDevice(
            id: actualID, switchedByAuto: resolved.switchedByAuto && actualID == pinID
        )
        return (active, actualID)
    }

    /// 配置变更的两种处理：
    /// - 还没收到任何样本（启动阶段，设备切换尚未"落定"）：按新格式重建 converter 与 tap、
    ///   重启引擎，录音继续，用户无感；每次录音至多重启一次。
    /// - 已经在收音：先核验当前输入设备是否仍在线且引擎仍在运行（过滤插拔显示器/切换输出设备的无关变更）；
    ///   若输入设备确已失效，保留已采到的音频交给当前会话完成识别，并告知用户本次录音已结束。
    private func handleConfigurationChangeDuringRecording(generation: Int) {
        guard readIsRunning(), generation == engineGeneration else { return }

        lock.lock()
        let receivedAudio = hasReceivedAudio
        lock.unlock()

        if !receivedAudio, !hasRestartedForConfigurationChange {
            hasRestartedForConfigurationChange = true
            removeConfigurationChangeObserver()
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()
            do {
                try startEngine()
                AppLog.audio.info("录音启动阶段音频引擎配置变更，已重启采集")
                return
            } catch {
                AppLog.audio.error("配置变更后重启采集失败: \(error.localizedDescription, privacy: .public)")
            }
        }

        if receivedAudio, engine.isRunning,
           let deviceID = activeDeviceID, AudioInputDevice.isDeviceAlive(deviceID) {
            AppLog.audio.info("配置变更未影响当前在线输入设备，继续录音")
            return
        }

        stop()
        onDeviceChanged?()
    }

    /// 停止录音，刷出重采样器残留尾样本并将剩余尾音通过 `onTailChunk` 发出。
    func stop() {
        guard readIsRunning() else { return }

        let flushedSamples: [Float]
        if let auhal = auhalEngine {
            auhalEngine = nil
            flushedSamples = auhal.stop(drain: true)
        } else {
            // 先停止硬件输入与移除 tap，确保已抵达引擎的末帧先被排空后再置位 isRunning = false，
            // 避免丢弃最后 50–100ms 尾音。
            removeConfigurationChangeObserver()
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()

            let converter = activeConverter
            activeConverter = nil
            flushedSamples = converter.map(flushConverterTail(_:)) ?? []
        }

        lock.lock()
        guard isRunning else { lock.unlock(); return }
        isRunning = false
        var chunks: [[Float]] = []
        if !flushedSamples.isEmpty {
            chunks = chunker.append(flushedSamples)
        }
        let tail = chunker.drain()
        let chunkHandler = _onChunk
        let tailHandler = _onTailChunk
        for chunk in chunks {
            deliveryQueue.async { chunkHandler?(chunk) }
        }
        deliveryQueue.async { tailHandler?(tail) }
        lock.unlock()

        logDroppedBuffersIfAny()
    }

    func stopWithoutResult() {
        guard readIsRunning() else { return }
        if let auhal = auhalEngine {
            auhalEngine = nil
            _ = auhal.stop(drain: false)
        } else {
            removeConfigurationChangeObserver()
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()
            activeConverter = nil
        }

        lock.lock()
        guard isRunning else { lock.unlock(); return }
        isRunning = false
        _ = chunker.drain()
        lock.unlock()

        logDroppedBuffersIfAny()
    }

    // MARK: - Private

    /// 只记计数与错误码，不含音频内容（AGENTS.md 日志约束）。分开报告两类丢帧：
    /// 转换失败是真实异常，值得 warning；"迟到"丢帧是 stop() 与音频线程竞态下的
    /// 正常代价，不代表出错，用 info 即可。
    private func logDroppedBuffersIfAny() {
        lock.lock()
        let conversionFailed = droppedConversionFailedCount
        let notRunning = droppedNotRunningCount
        droppedConversionFailedCount = 0
        droppedNotRunningCount = 0
        lock.unlock()
        if conversionFailed > 0 {
            AppLog.audio.warning("录音期间丢弃了 \(conversionFailed, privacy: .public) 个音频缓冲区（格式转换失败）")
        }
        if notRunning > 0 {
            AppLog.audio.info("录音期间丢弃了 \(notRunning, privacy: .public) 个音频缓冲区（stop() 之后的迟到样本，属预期行为）")
        }
    }

    /// 使用 `.endOfStream` 刷出 `AVAudioConverter` 内部 FIR 重采样滤波器残余的尾样本。
    private func flushConverterTail(_ converter: AVAudioConverter) -> [Float] {
        guard let outBuf = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: 1024) else {
            return []
        }
        var flushed: [Float] = []
        var iterations = 0
        while iterations < 8 {
            iterations += 1
            outBuf.frameLength = 0
            var error: NSError?
            let status = converter.convert(to: outBuf, error: &error) { _, outStatus in
                outStatus.pointee = .endOfStream
                return nil
            }
            guard error == nil, status != .error else { break }
            let produced = Int(outBuf.frameLength)
            if produced > 0, let channel = outBuf.floatChannelData?.pointee {
                flushed.append(contentsOf: UnsafeBufferPointer(start: channel, count: produced))
            }
            if status == .endOfStream || produced == 0 {
                break
            }
        }
        return flushed
    }

    private func append(buffer: AVAudioPCMBuffer, state: FallbackTapState) {
        guard buffer.frameLength > 0, buffer.format.sampleRate > 0 else { return }

        let sourceBuffer: AVAudioPCMBuffer
        if state.useAdaptiveDownmix {
            guard let channels = buffer.floatChannelData,
                  let monoBuf = state.obtainMonoBuffer(minCapacity: buffer.frameLength),
                  let dst = monoBuf.floatChannelData?.pointee else {
                lock.lock(); droppedConversionFailedCount += 1; lock.unlock()
                return
            }
            monoBuf.frameLength = buffer.frameLength
            if state.downmixer != nil {
                state.downmixer?.mixNonInterleaved(
                    channels: channels,
                    frameCount: Int(buffer.frameLength),
                    into: dst
                )
            } else {
                dst.update(from: channels[0], count: Int(buffer.frameLength))
            }
            sourceBuffer = monoBuf
        } else {
            sourceBuffer = buffer
        }

        let ratio = targetFormat.sampleRate / sourceBuffer.format.sampleRate
        guard ratio.isFinite, ratio > 0 else {
            lock.lock(); droppedConversionFailedCount += 1; lock.unlock()
            return
        }
        let targetFrameCapacity = AVAudioFrameCount(Double(sourceBuffer.frameLength) * ratio) + 64

        guard let convertedBuffer = state.obtainConvertedBuffer(targetFormat: targetFormat, minCapacity: max(targetFrameCapacity, 1)) else {
            lock.lock(); droppedConversionFailedCount += 1; lock.unlock()
            return
        }

        let converter = state.converter

        let inputState = AudioConverterInputState()
        var newSamples: [Float] = []
        newSamples.reserveCapacity(Int(targetFrameCapacity))

        // 循环消费直到 `.inputRanDry` 或无新帧产出，避免非整数倍采样率（如 44.1kHz → 16kHz）截断尾样本。
        var iterations = 0
        while iterations < 8 {
            iterations += 1
            convertedBuffer.frameLength = 0
            var error: NSError?
            let status = converter.convert(to: convertedBuffer, error: &error) { _, outStatus in
                if inputState.hasProvidedInput {
                    outStatus.pointee = .noDataNow
                    return nil
                }
                inputState.hasProvidedInput = true
                outStatus.pointee = .haveData
                return sourceBuffer
            }

            guard error == nil, status != .error,
                  let channel = convertedBuffer.floatChannelData?.pointee else {
                lock.lock(); droppedConversionFailedCount += 1; lock.unlock()
                return
            }

            let produced = Int(convertedBuffer.frameLength)
            if produced > 0 {
                newSamples.append(contentsOf: UnsafeBufferPointer(start: channel, count: produced))
            }
            if status == .inputRanDry || status == .endOfStream || produced == 0 {
                break
            }
        }

        guard !newSamples.isEmpty else { return }

        var rms: Float = 0
        vDSP_rmsqv(newSamples, 1, &rms, vDSP_Length(newSamples.count))
        enqueueConvertedSamples(newSamples, rms: rms)
    }

    /// 统一将已重采样到 16kHz 单声道的样本送入分帧器与串行投递队列（AUHAL 与 AVAudioEngine 共用）。
    private func enqueueConvertedSamples(_ samples: [Float], rms: Float) {
        lock.lock()
        let levelHandler = _onLevel
        guard isRunning else {
            // stop() 已经把 isRunning 置 false 并取走尾音：这批样本必然是"迟到"的，
            // 若仍写进 chunker 会成为永远不会被 flush 的孤儿数据。
            droppedNotRunningCount += 1
            lock.unlock()
            return
        }
        hasReceivedAudio = true
        let chunks = chunker.append(samples)
        if !chunks.isEmpty {
            let handler = _onChunk
            // 入队动作必须在锁内完成，才能保证与 stop() 那侧的入队顺序一致（见类注释）。
            for chunk in chunks {
                deliveryQueue.async { handler?(chunk) }
            }
        }
        var levelToEmit: Float?
        if levelHandler != nil {
            let peak = max(pendingPeakLevel, rms)
            let nowNanos = DispatchTime.now().uptimeNanoseconds
            if lastLevelDispatchNanos == 0 || nowNanos &- lastLevelDispatchNanos >= Self.levelMinIntervalNanos {
                lastLevelDispatchNanos = nowNanos
                pendingPeakLevel = 0
                levelToEmit = peak
            } else {
                pendingPeakLevel = peak
            }
        }
        lock.unlock()

        // 电平回调在锁外触发，避免持有音频锁期间执行外部闭包。
        if let levelToEmit {
            levelHandler?(levelToEmit)
        }
    }

    private func removeConfigurationChangeObserver() {
        if let observer = configurationChangeObserver {
            NotificationCenter.default.removeObserver(observer)
            configurationChangeObserver = nil
        }
    }
}
