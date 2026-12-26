import Accelerate
import AudioToolbox
@preconcurrency import AVFoundation
import CoreAudio
import Foundation

/// 实时音频渲染上下文：通过 `Unmanaged.passRetained` 绑定到 AUHAL 输入回调。
/// 回调期间严禁执行任何堆分配、锁操作、Swift ARC 或 Objective-C 消息发送。
private final class AUHALRenderContext: @unchecked Sendable {
    let audioUnit: AudioUnit
    let ringBuffer: SPSCAudioRingBuffer
    let wakeSource: DispatchSourceUserDataAdd
    let channelCount: Int
    let maxFrames: Int
    let sampleRate: Double
    let channelBuffers: [UnsafeMutablePointer<Float>]
    let channel0Ptr: UnsafeMutablePointer<Float>
    /// 多声道自适应下混输出与状态缓冲（全部在启动时预分配，实时回调零堆分配、零锁、零 ARC）。
    let monoMixPtr: UnsafeMutablePointer<Float>
    private let emaRmsPtr: UnsafeMutablePointer<Float>
    private let weightsPtr: UnsafeMutablePointer<Float>
    private let targetWeightsPtr: UnsafeMutablePointer<Float>
    private let prevWeightsPtr: UnsafeMutablePointer<Float>
    private var hasDetectedActive = false
    private let rawBufferListMemory: UnsafeMutableRawPointer
    let bufferListPtr: UnsafeMutablePointer<AudioBufferList>
    /// 渲染帧数超过预分配上限或 `AudioUnitRender` 失败的计数（无锁写入，供停止后诊断）。
    private let renderErrorCountPtr: UnsafeMutablePointer<UInt64>

    var renderErrorCount: UInt64 {
        vt_atomic_load_relaxed_u64(renderErrorCountPtr)
    }

    init(
        audioUnit: AudioUnit,
        ringBuffer: SPSCAudioRingBuffer,
        wakeSource: DispatchSourceUserDataAdd,
        channelCount: Int,
        maxFrames: Int,
        sampleRate: Double
    ) {
        self.audioUnit = audioUnit
        self.ringBuffer = ringBuffer
        self.wakeSource = wakeSource
        self.channelCount = max(1, channelCount)
        self.maxFrames = max(512, maxFrames)
        self.sampleRate = max(1.0, sampleRate)

        var buffers: [UnsafeMutablePointer<Float>] = []
        buffers.reserveCapacity(self.channelCount)
        for _ in 0..<self.channelCount {
            let ptr = UnsafeMutablePointer<Float>.allocate(capacity: self.maxFrames)
            ptr.initialize(repeating: 0, count: self.maxFrames)
            buffers.append(ptr)
        }
        self.channelBuffers = buffers
        self.channel0Ptr = buffers[0]

        let mixPtr = UnsafeMutablePointer<Float>.allocate(capacity: self.maxFrames)
        mixPtr.initialize(repeating: 0, count: self.maxFrames)
        self.monoMixPtr = mixPtr

        let uniform = 1.0 / Float(self.channelCount)
        let emaPtr = UnsafeMutablePointer<Float>.allocate(capacity: self.channelCount)
        emaPtr.initialize(repeating: 0, count: self.channelCount)
        self.emaRmsPtr = emaPtr

        let wPtr = UnsafeMutablePointer<Float>.allocate(capacity: self.channelCount)
        wPtr.initialize(repeating: uniform, count: self.channelCount)
        self.weightsPtr = wPtr

        let twPtr = UnsafeMutablePointer<Float>.allocate(capacity: self.channelCount)
        twPtr.initialize(repeating: uniform, count: self.channelCount)
        self.targetWeightsPtr = twPtr

        let pwPtr = UnsafeMutablePointer<Float>.allocate(capacity: self.channelCount)
        pwPtr.initialize(repeating: uniform, count: self.channelCount)
        self.prevWeightsPtr = pwPtr

        let headerOffset = MemoryLayout<AudioBufferList>.offset(of: \.mBuffers) ?? MemoryLayout<UInt32>.stride
        let byteCount = headerOffset + self.channelCount * MemoryLayout<AudioBuffer>.stride
        let alignment = MemoryLayout<AudioBufferList>.alignment
        let rawMem = UnsafeMutableRawPointer.allocate(byteCount: byteCount, alignment: alignment)
        rawMem.initializeMemory(as: UInt8.self, repeating: 0, count: byteCount)
        self.rawBufferListMemory = rawMem

        let ablPtr = rawMem.bindMemory(to: AudioBufferList.self, capacity: 1)
        ablPtr.pointee.mNumberBuffers = UInt32(self.channelCount)
        let abl = UnsafeMutableAudioBufferListPointer(ablPtr)
        let maxByteSize = UInt32(self.maxFrames * MemoryLayout<Float>.stride)
        for index in 0..<self.channelCount {
            abl[index] = AudioBuffer(
                mNumberChannels: 1,
                mDataByteSize: maxByteSize,
                mData: UnsafeMutableRawPointer(buffers[index])
            )
        }
        self.bufferListPtr = ablPtr

        self.renderErrorCountPtr = UnsafeMutablePointer<UInt64>.allocate(capacity: 1)
        self.renderErrorCountPtr.initialize(to: 0)
    }

    deinit {
        for ptr in channelBuffers {
            ptr.deinitialize(count: maxFrames)
            ptr.deallocate()
        }
        monoMixPtr.deinitialize(count: maxFrames)
        monoMixPtr.deallocate()
        emaRmsPtr.deinitialize(count: channelCount)
        emaRmsPtr.deallocate()
        weightsPtr.deinitialize(count: channelCount)
        weightsPtr.deallocate()
        targetWeightsPtr.deinitialize(count: channelCount)
        targetWeightsPtr.deallocate()
        prevWeightsPtr.deinitialize(count: channelCount)
        prevWeightsPtr.deallocate()
        rawBufferListMemory.deallocate()
        renderErrorCountPtr.deinitialize(count: 1)
        renderErrorCountPtr.deallocate()
    }

    func incrementRenderError() {
        let current = vt_atomic_load_relaxed_u64(renderErrorCountPtr)
        vt_atomic_store_relaxed_u64(renderErrorCountPtr, current &+ 1)
    }

    /// 实时安全的多声道自适应下混（零分配、零锁、零 ARC）：
    /// 与 Windows `MultichannelToMonoSampleProvider` / macOS `AdaptiveMultichannelDownmixer` 保持相同算法与参数。
    func mixToMono(frameCount: Int) -> UnsafePointer<Float> {
        guard channelCount >= 2, frameCount > 0 else {
            return UnsafePointer(channel0Ptr)
        }
        let activeFloor: Float = AdaptiveMultichannelDownmixer.activeFloor
        let activeRatio: Float = AdaptiveMultichannelDownmixer.activeRelativeRatio
        let dt = max(Double(frameCount) / sampleRate, 1e-4)
        let emaAttack = Float(1.0 - exp(-dt / AdaptiveMultichannelDownmixer.tauAttack))
        let emaRelease = Float(1.0 - exp(-dt / AdaptiveMultichannelDownmixer.tauRelease))
        let smoothAlpha = Float(1.0 - exp(-dt / AdaptiveMultichannelDownmixer.tauWeight))
        let rampLimit = min(frameCount, AdaptiveMultichannelDownmixer.rampFrames)

        var peakEma: Float = 0
        for c in 0..<channelCount {
            var blockRms: Float = 0
            vDSP_rmsqv(channelBuffers[c], 1, &blockRms, vDSP_Length(frameCount))
            let prev = emaRmsPtr[c]
            let alpha = blockRms >= prev ? emaAttack : emaRelease
            let next = prev + alpha * (blockRms - prev)
            emaRmsPtr[c] = next
            if next > peakEma { peakEma = next }
        }

        if peakEma >= activeFloor {
            let cutoff = peakEma * activeRatio
            var activeCount = 0
            for c in 0..<channelCount where emaRmsPtr[c] >= cutoff {
                activeCount += 1
            }
            if activeCount > 0 {
                let w = 1.0 / Float(activeCount)
                for c in 0..<channelCount {
                    targetWeightsPtr[c] = emaRmsPtr[c] >= cutoff ? w : 0
                }
                hasDetectedActive = true
            }
        } else if !hasDetectedActive {
            let uniform = 1.0 / Float(channelCount)
            for c in 0..<channelCount {
                targetWeightsPtr[c] = uniform
            }
        }

        var weightSum: Float = 0
        for c in 0..<channelCount {
            prevWeightsPtr[c] = weightsPtr[c]
            let updated = weightsPtr[c] + smoothAlpha * (targetWeightsPtr[c] - weightsPtr[c])
            weightsPtr[c] = updated
            weightSum += updated
        }
        if weightSum > 1e-6 {
            let inv = 1.0 / weightSum
            for c in 0..<channelCount {
                weightsPtr[c] *= inv
            }
        }

        for f in 0..<rampLimit {
            let t = Float(f + 1) / Float(rampLimit)
            let invT = 1.0 - t
            var acc: Float = 0
            for c in 0..<channelCount {
                let w = prevWeightsPtr[c] * invT + weightsPtr[c] * t
                acc += channelBuffers[c][f] * w
            }
            monoMixPtr[f] = acc
        }
        for f in rampLimit..<frameCount {
            var acc: Float = 0
            for c in 0..<channelCount {
                acc += channelBuffers[c][f] * weightsPtr[c]
            }
            monoMixPtr[f] = acc
        }
        return UnsafePointer(monoMixPtr)
    }
}

/// CoreAudio AUHAL 实时输入回调（运行在高优先级实时 I/O 线程）：
/// 只做预分配内存内的 `AudioUnitRender` → Ch0 写入无锁 SPSC 环形缓冲 → 无锁 `DispatchSourceUserDataAdd` 唤醒。
private let auhalInputRenderCallback: AURenderCallback = {
    inRefCon, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, _ in
    let ctx = Unmanaged<AUHALRenderContext>.fromOpaque(inRefCon).takeUnretainedValue()
    let frameCount = Int(inNumberFrames)
    guard frameCount > 0, frameCount <= ctx.maxFrames else {
        ctx.incrementRenderError()
        return noErr
    }

    let byteSize = UInt32(frameCount * MemoryLayout<Float>.stride)
    let abl = UnsafeMutableAudioBufferListPointer(ctx.bufferListPtr)
    for index in 0..<ctx.channelCount {
        abl[index].mDataByteSize = byteSize
    }

    let status = AudioUnitRender(
        ctx.audioUnit,
        ioActionFlags,
        inTimeStamp,
        inBusNumber,
        inNumberFrames,
        ctx.bufferListPtr
    )
    guard status == noErr else {
        ctx.incrementRenderError()
        return status
    }

    let monoSource = ctx.mixToMono(frameCount: frameCount)
    ctx.ringBuffer.write(from: monoSource, count: frameCount)
    ctx.wakeSource.add(data: 1)
    return noErr
}

private final class AUHALConverterInputState: @unchecked Sendable {
    var hasProvidedInput = false
}

/// 原生 CoreAudio `AUHAL`（`kAudioUnitSubType_HALOutput`）输入专用低延迟采集引擎。
///
/// 核心优势：
/// 1. 显式开启 Bus 1 输入并关闭 Bus 0 输出，彻底摆脱 `AVAudioEngine` 默认聚合设备，
///    佩戴蓝牙耳机（AirPods 等）使用内置麦时不会触发 A2DP → HFP 音质降级；
/// 2. 实时音频线程零锁、零堆分配，通过无锁 `SPSCAudioRingBuffer` + `DispatchSourceUserDataAdd`
///    把 PCM 样本解耦到 `.userInteractive` 消费队列完成重采样与 RMS 计算；
/// 3. 严格遵守零 Pre-roll 隐私红线：仅在 `start(...)` 时创建并打开硬件输入，
///    `stop(...)` 时立即停机并释放 `AudioUnit`，空闲期间绝不常驻采集。
final class AUHALCaptureEngine: @unchecked Sendable {
    enum EngineError: LocalizedError {
        case componentNotFound
        case noInputDevice
        case osStatus(String, OSStatus)
        case invalidStreamFormat
        case converterCreationFailed

        var errorDescription: String? {
            switch self {
            case .componentNotFound:
                return "CoreAudio HALOutput component unavailable"
            case .noInputDevice:
                return L("没有可用的音频输入设备，请检查麦克风连接")
            case .osStatus(let step, let status):
                return "AUHAL \(step) failed (OSStatus \(status))"
            case .invalidStreamFormat:
                return "Invalid hardware audio stream format"
            case .converterCreationFailed:
                return L("无法创建音频格式转换器")
            }
        }
    }

    private static let inputBus: AudioUnitElement = 1
    private static let outputBus: AudioUnitElement = 0
    private static let readBatchFrames = 2048

    private let targetFormat: AVAudioFormat
    private let consumerQueue = DispatchQueue(label: "com.voicetyper.app.auhal.consumer", qos: .userInteractive)

    private var audioUnit: AudioUnit?
    private var renderContextRef: Unmanaged<AUHALRenderContext>?
    private var ringBuffer: SPSCAudioRingBuffer?
    private var wakeSource: DispatchSourceUserDataAdd?
    private var converter: AVAudioConverter?
    private var sourcePCMBuffer: AVAudioPCMBuffer?
    private var convertedPCMBuffer: AVAudioPCMBuffer?

    private var boundDeviceID: AudioDeviceID?
    private var deviceAliveListener: AudioObjectPropertyListenerBlock?
    private var sampleRateListener: AudioObjectPropertyListenerBlock?
    private var isStopped = true

    /// 消费者产出 16kHz 单声道 float32 样本与对应 RMS 电平的回调（在 `consumerQueue` 串行调用）。
    var onSamples: ((_ samples: [Float], _ rms: Float) -> Void)?
    /// 录音期间当前绑定的输入设备离线（`kAudioDevicePropertyDeviceIsAlive == 0`）时在主线程触发一次。
    var onDeviceLost: (() -> Void)?

    init(targetFormat: AVAudioFormat) {
        self.targetFormat = targetFormat
    }

    deinit {
        _ = stop(drain: false)
    }

    // MARK: - 纯逻辑辅助（可供单测覆盖）

    /// 构造与硬件采样率、声道数匹配的 float32 非交错客户端格式。
    static func makeClientStreamFormat(sampleRate: Double, channelCount: UInt32) -> AudioStreamBasicDescription {
        let bytesPerSample = UInt32(MemoryLayout<Float>.stride)
        return AudioStreamBasicDescription(
            mSampleRate: sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked | kAudioFormatFlagIsNonInterleaved,
            mBytesPerPacket: bytesPerSample,
            mFramesPerPacket: 1,
            mBytesPerFrame: bytesPerSample,
            mChannelsPerFrame: max(1, channelCount),
            mBitsPerChannel: bytesPerSample * 8,
            mReserved: 0
        )
    }

    /// 计算约 20ms 的低延迟 I/O 缓冲帧数（夹逼在硬件允许范围且不大于当前缓冲大小）；
    /// 若硬件范围无效或无需调小则返回 nil。
    static func preferredIOBufferFrameSize(
        sampleRate: Double,
        minFrames: UInt32,
        maxFrames: UInt32,
        currentFrames: UInt32
    ) -> UInt32? {
        guard sampleRate.isFinite, sampleRate > 0, minFrames > 0, maxFrames >= minFrames else { return nil }
        let rawTarget = UInt32((sampleRate * 0.02).rounded())
        let clamped = min(maxFrames, max(minFrames, rawTarget))
        // 只在能降低延迟时主动下调，避免放大已处于超低延迟设置的专业声卡缓冲。
        if currentFrames > 0, clamped >= currentFrames {
            return nil
        }
        return clamped
    }

    // MARK: - 生命周期

    func start(deviceID: AudioDeviceID) throws {
        guard isStopped else { return }
        guard deviceID != AudioDeviceID(kAudioObjectUnknown), deviceID != 0 else {
            throw EngineError.noInputDevice
        }

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )
        guard let component = AudioComponentFindNext(nil, &desc) else {
            throw EngineError.componentNotFound
        }

        var unitOpt: AudioUnit?
        let newStatus = AudioComponentInstanceNew(component, &unitOpt)
        guard newStatus == noErr, let unit = unitOpt else {
            throw EngineError.osStatus("AudioComponentInstanceNew", newStatus)
        }

        // 若后续任一步失败，彻底销毁临时 AudioUnit 并安全释放同步对象，避免泄露句柄或释放挂起态 DispatchSource。
        var startedSuccessfully = false
        var pendingWakeSource: DispatchSourceUserDataAdd?
        var wakeSourceResumed = false
        defer {
            if !startedSuccessfully {
                if let source = pendingWakeSource {
                    source.cancel()
                    if !wakeSourceResumed {
                        source.resume()
                    }
                }
                removeDeviceAliveListener()
                AudioUnitUninitialize(unit)
                AudioComponentInstanceDispose(unit)
                if let ref = renderContextRef {
                    ref.release()
                    renderContextRef = nil
                }
                audioUnit = nil
                wakeSource = nil
                ringBuffer = nil
                converter = nil
                sourcePCMBuffer = nil
                convertedPCMBuffer = nil
                boundDeviceID = nil
            }
        }

        // 1. 必须在绑定设备之前：启用 Bus 1 输入、关闭 Bus 0 输出（脱离输出设备与聚合设备）。
        var enableInput: UInt32 = 1
        var status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Input,
            Self.inputBus,
            &enableInput,
            UInt32(MemoryLayout<UInt32>.size)
        )
        guard status == noErr else { throw EngineError.osStatus("EnableIO(Input)", status) }

        var disableOutput: UInt32 = 0
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Output,
            Self.outputBus,
            &disableOutput,
            UInt32(MemoryLayout<UInt32>.size)
        )
        guard status == noErr else { throw EngineError.osStatus("EnableIO(Output=0)", status) }

        // 2. 显式绑定目标输入设备。
        var targetDevice = deviceID
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            Self.outputBus,
            &targetDevice,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )
        guard status == noErr else { throw EngineError.osStatus("CurrentDevice", status) }

        // 3. 查询硬件输入流格式，并在 Bus 1 Output 端配置匹配采样率与声道数的 float32 非交错格式。
        var hardwareFormat = AudioStreamBasicDescription()
        var formatSize = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        status = AudioUnitGetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Input,
            Self.inputBus,
            &hardwareFormat,
            &formatSize
        )
        guard status == noErr else { throw EngineError.osStatus("GetHardwareStreamFormat", status) }
        guard hardwareFormat.mSampleRate.isFinite, hardwareFormat.mSampleRate > 0,
              hardwareFormat.mChannelsPerFrame > 0 else {
            throw EngineError.invalidStreamFormat
        }

        // 限制最大分配声道数，防御极端 64ch 虚拟聚合设备消耗过大预分配内存（超出 32ch 时交由 AVAudioEngine 回退）。
        guard hardwareFormat.mChannelsPerFrame <= 32 else {
            throw EngineError.invalidStreamFormat
        }

        var clientFormat = Self.makeClientStreamFormat(
            sampleRate: hardwareFormat.mSampleRate,
            channelCount: hardwareFormat.mChannelsPerFrame
        )
        status = AudioUnitSetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Output,
            Self.inputBus,
            &clientFormat,
            UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        )
        guard status == noErr else { throw EngineError.osStatus("SetClientStreamFormat", status) }

        // 4. 尝试请求低延迟 I/O 缓冲帧数（~20ms）；不支持或受限设备静默忽略，绝不影响启动。
        requestLowLatencyBufferSizeIfSupported(deviceID: deviceID, sampleRate: hardwareFormat.mSampleRate)

        // 5. 读取最大帧数，预分配渲染缓冲区与无锁环形缓冲区。
        var maxFramesPerSlice: UInt32 = 4096
        var maxFramesSize = UInt32(MemoryLayout<UInt32>.size)
        _ = AudioUnitGetProperty(
            unit,
            kAudioUnitProperty_MaximumFramesPerSlice,
            kAudioUnitScope_Global,
            Self.outputBus,
            &maxFramesPerSlice,
            &maxFramesSize
        )
        let allocatedMaxFrames = max(Int(maxFramesPerSlice), 4096)

        // 构造单声道缓冲；硬件已是原生 16kHz 时旁路 AVAudioConverter 零额外重采样开销。
        let bypassConverter = abs(hardwareFormat.mSampleRate - targetFormat.sampleRate) < 0.5
        guard let monoHardwareFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: hardwareFormat.mSampleRate,
            channels: 1,
            interleaved: false
        ),
              let srcPCM = AVAudioPCMBuffer(
                  pcmFormat: monoHardwareFormat,
                  frameCapacity: AVAudioFrameCount(Self.readBatchFrames)
              ) else {
            throw EngineError.converterCreationFailed
        }
        let audioConverter: AVAudioConverter?
        let dstPCM: AVAudioPCMBuffer?
        if bypassConverter {
            audioConverter = nil
            dstPCM = nil
        } else {
            guard let createdConverter = AVAudioConverter(from: monoHardwareFormat, to: targetFormat) else {
                throw EngineError.converterCreationFailed
            }
            let ratio = targetFormat.sampleRate / hardwareFormat.mSampleRate
            let outCap = AVAudioFrameCount(max(512.0, Double(Self.readBatchFrames) * ratio + 128.0))
            guard let createdDst = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: outCap) else {
                throw EngineError.converterCreationFailed
            }
            audioConverter = createdConverter
            dstPCM = createdDst
        }

        // 环形缓冲覆盖 ≥ 2 秒硬件输入（即使消费线程偶发抖动也不丢帧）。
        let ringCapacity = max(131_072, Int(hardwareFormat.mSampleRate * 2.5))
        let ring = SPSCAudioRingBuffer(minimumCapacity: ringCapacity)
        let source = DispatchSource.makeUserDataAddSource(queue: consumerQueue)
        pendingWakeSource = source
        source.setEventHandler { [weak self] in
            self?.drainRingBufferOnConsumerQueue()
        }

        let renderContext = AUHALRenderContext(
            audioUnit: unit,
            ringBuffer: ring,
            wakeSource: source,
            channelCount: Int(hardwareFormat.mChannelsPerFrame),
            maxFrames: allocatedMaxFrames,
            sampleRate: hardwareFormat.mSampleRate
        )
        let retainedContext = Unmanaged.passRetained(renderContext)
        renderContextRef = retainedContext

        var callbackStruct = AURenderCallbackStruct(
            inputProc: auhalInputRenderCallback,
            inputProcRefCon: retainedContext.toOpaque()
        )
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_SetInputCallback,
            kAudioUnitScope_Global,
            Self.outputBus,
            &callbackStruct,
            UInt32(MemoryLayout<AURenderCallbackStruct>.size)
        )
        guard status == noErr else { throw EngineError.osStatus("SetInputCallback", status) }

        status = AudioUnitInitialize(unit)
        guard status == noErr else { throw EngineError.osStatus("AudioUnitInitialize", status) }

        self.audioUnit = unit
        self.ringBuffer = ring
        self.wakeSource = source
        self.converter = audioConverter
        self.sourcePCMBuffer = srcPCM
        self.convertedPCMBuffer = dstPCM
        self.boundDeviceID = deviceID
        self.isStopped = false

        installDeviceAliveListener(for: deviceID)
        source.resume()
        wakeSourceResumed = true

        status = AudioOutputUnitStart(unit)
        guard status == noErr else {
            self.isStopped = true
            throw EngineError.osStatus("AudioOutputUnitStart", status)
        }

        startedSuccessfully = true
    }

    /// 停止硬件采集并立即释放 AudioUnit（严格无 Pre-roll）。
    /// - Parameter drain: true 时同步排空环形缓冲中的全部剩余样本并刷出重采样器 `.endOfStream` 尾帧；
    ///   false 时直接丢弃缓冲（用于取消/短录音丢弃）。
    /// - Returns: 当 `drain == true` 时返回重采样器最后刷出的尾样本（已按序在消费队列结束后返回）。
    func stop(drain: Bool) -> [Float] {
        guard !isStopped else { return [] }
        isStopped = true

        removeDeviceAliveListener()

        if let unit = audioUnit {
            // AudioOutputUnitStop 同步等待当前在飞的实时渲染回调返回，之后绝不会再写入 ringBuffer。
            AudioOutputUnitStop(unit)
        }

        var flushedTail: [Float] = []
        if drain {
            consumerQueue.sync {
                self.drainRingBufferOnConsumerQueue()
                if let activeConverter = self.converter {
                    flushedTail = self.flushConverterTail(activeConverter)
                }
            }
        } else {
            consumerQueue.sync {
                self.ringBuffer?.reset()
            }
        }

        wakeSource?.cancel()
        wakeSource = nil

        let droppedSamples = ringBuffer?.droppedSamples ?? 0
        let renderErrors = renderContextRef?.takeUnretainedValue().renderErrorCount ?? 0

        if let unit = audioUnit {
            AudioUnitUninitialize(unit)
            AudioComponentInstanceDispose(unit)
            audioUnit = nil
        }
        if let ref = renderContextRef {
            ref.release()
            renderContextRef = nil
        }

        ringBuffer = nil
        converter = nil
        sourcePCMBuffer = nil
        convertedPCMBuffer = nil
        boundDeviceID = nil

        if droppedSamples > 0 {
            AppLog.audio.warning("AUHAL 环形缓冲溢出丢弃样本数: \(droppedSamples, privacy: .public)")
        }
        if renderErrors > 0 {
            AppLog.audio.warning("AUHAL 实时渲染回调异常次数: \(renderErrors, privacy: .public)")
        }

        return flushedTail
    }

    // MARK: - 消费者队列处理

    private func drainRingBufferOnConsumerQueue() {
        guard let ringBuffer, let srcBuf = sourcePCMBuffer,
              let srcPtr = srcBuf.floatChannelData?.pointee else { return }

        guard let converter, let dstBuf = convertedPCMBuffer else {
            // 原生 16kHz 旁路路径：直接从环形缓冲输出单声道样本。
            while true {
                let readCount = ringBuffer.read(into: srcPtr, maxCount: Self.readBatchFrames)
                guard readCount > 0 else { break }
                let outputSamples = Array(UnsafeBufferPointer(start: srcPtr, count: readCount))
                var rms: Float = 0
                vDSP_rmsqv(outputSamples, 1, &rms, vDSP_Length(outputSamples.count))
                onSamples?(outputSamples, rms)
            }
            return
        }

        while true {
            let readCount = ringBuffer.read(into: srcPtr, maxCount: Self.readBatchFrames)
            guard readCount > 0 else { break }
            srcBuf.frameLength = AVAudioFrameCount(readCount)

            let inputState = AUHALConverterInputState()
            var outputSamples: [Float] = []
            outputSamples.reserveCapacity(Int(dstBuf.frameCapacity))

            var iterations = 0
            while iterations < 8 {
                iterations += 1
                dstBuf.frameLength = 0
                var error: NSError?
                let status = converter.convert(to: dstBuf, error: &error) { _, outStatus in
                    if inputState.hasProvidedInput {
                        outStatus.pointee = .noDataNow
                        return nil
                    }
                    inputState.hasProvidedInput = true
                    outStatus.pointee = .haveData
                    return srcBuf
                }
                guard error == nil, status != .error,
                      let channel = dstBuf.floatChannelData?.pointee else {
                    break
                }
                let produced = Int(dstBuf.frameLength)
                if produced > 0 {
                    outputSamples.append(contentsOf: UnsafeBufferPointer(start: channel, count: produced))
                }
                if status == .inputRanDry || status == .endOfStream || produced == 0 {
                    break
                }
            }

            if !outputSamples.isEmpty {
                var rms: Float = 0
                vDSP_rmsqv(outputSamples, 1, &rms, vDSP_Length(outputSamples.count))
                onSamples?(outputSamples, rms)
            }
        }
    }

    private func flushConverterTail(_ activeConverter: AVAudioConverter) -> [Float] {
        guard let outBuf = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: 1024) else {
            return []
        }
        var flushed: [Float] = []
        var iterations = 0
        while iterations < 8 {
            iterations += 1
            outBuf.frameLength = 0
            var error: NSError?
            let status = activeConverter.convert(to: outBuf, error: &error) { _, outStatus in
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

    // MARK: - 硬件低延迟缓冲与离线监听

    private func requestLowLatencyBufferSizeIfSupported(deviceID: AudioDeviceID, sampleRate: Double) {
        var rangeAddress = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyBufferFrameSizeRange,
            mScope: kAudioObjectPropertyScopeInput,
            mElement: kAudioObjectPropertyElementMain
        )
        var range = AudioValueRange()
        var rangeSize = UInt32(MemoryLayout<AudioValueRange>.size)
        guard AudioObjectGetPropertyData(deviceID, &rangeAddress, 0, nil, &rangeSize, &range) == noErr else {
            return
        }

        var sizeAddress = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyBufferFrameSize,
            mScope: kAudioObjectPropertyScopeInput,
            mElement: kAudioObjectPropertyElementMain
        )
        var currentFrames: UInt32 = 0
        var sizeOfCurrent = UInt32(MemoryLayout<UInt32>.size)
        _ = AudioObjectGetPropertyData(deviceID, &sizeAddress, 0, nil, &sizeOfCurrent, &currentFrames)

        guard let targetFrames = Self.preferredIOBufferFrameSize(
            sampleRate: sampleRate,
            minFrames: UInt32(max(1.0, range.mMinimum.rounded(.up))),
            maxFrames: UInt32(max(1.0, range.mMaximum.rounded(.down))),
            currentFrames: currentFrames
        ) else {
            return
        }

        var mutableFrames = targetFrames
        _ = AudioObjectSetPropertyData(
            deviceID,
            &sizeAddress,
            0,
            nil,
            UInt32(MemoryLayout<UInt32>.size),
            &mutableFrames
        )
    }

    private func installDeviceAliveListener(for deviceID: AudioDeviceID) {
        removeDeviceAliveListener()
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsAlive,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let block: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard !AudioInputDevice.isDeviceAlive(deviceID) else { return }
            AudioInputDevice.invalidateCache()
            self?.onDeviceLost?()
        }
        if AudioObjectAddPropertyListenerBlock(deviceID, &address, DispatchQueue.main, block) == noErr {
            deviceAliveListener = block
        }

        // 录音期间硬件采样率突跳（如蓝牙 HFP 切换 16kHz ↔ 8kHz）会令转换器输出失真或持续失败，
        // 复用设备变更回调中止当前异常流，避免静默产出乱码或干等断流看门狗。
        var rateAddress = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyNominalSampleRate,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let initialRate = sourcePCMBuffer?.format.sampleRate ?? 0
        let rateBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self, !self.isStopped, initialRate > 0 else { return }
            var currentRate: Float64 = 0
            var size = UInt32(MemoryLayout<Float64>.size)
            var readAddr = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyNominalSampleRate,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            guard AudioObjectGetPropertyData(deviceID, &readAddr, 0, nil, &size, &currentRate) == noErr,
                  abs(currentRate - initialRate) > 1.0 else { return }
            AudioInputDevice.invalidateCache()
            self.onDeviceLost?()
        }
        if AudioObjectAddPropertyListenerBlock(deviceID, &rateAddress, DispatchQueue.main, rateBlock) == noErr {
            sampleRateListener = rateBlock
        }
    }

    private func removeDeviceAliveListener() {
        guard let deviceID = boundDeviceID else { return }
        if let block = deviceAliveListener {
            var address = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyDeviceIsAlive,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            _ = AudioObjectRemovePropertyListenerBlock(deviceID, &address, DispatchQueue.main, block)
            deviceAliveListener = nil
        }
        if let rateBlock = sampleRateListener {
            var rateAddress = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyNominalSampleRate,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            _ = AudioObjectRemovePropertyListenerBlock(deviceID, &rateAddress, DispatchQueue.main, rateBlock)
            sampleRateListener = nil
        }
    }
}
