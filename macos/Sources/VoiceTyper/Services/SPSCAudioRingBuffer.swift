import Foundation

/// 实时音频线程安全、零锁、零堆分配的单生产者/单消费者（SPSC）浮点环形缓冲区（P2-2）。
///
/// 并发契约：
/// - `write(from:count:)` 只能由单一生产者线程（CoreAudio 实时渲染回调）调用；
/// - `read(into:maxCount:)` 只能由单一消费者线程（重采样串行工作队列）调用；
/// - `reset()` 只能在生产与消费均已停止时调用。
///
/// 内存序：生产者写完数据后以 release 语义更新 `writeIndex`；消费者以 acquire 语义读取
/// `writeIndex`，读完数据后以 release 语义更新 `readIndex`。读写游标分别隔离在不同
/// 128 字节缓存行上（Apple Silicon cache line），避免伪共享（false sharing）。
final class SPSCAudioRingBuffer: @unchecked Sendable {
    let capacity: Int
    private let mask: UInt64
    private let storage: UnsafeMutablePointer<Float>
    /// 32 × UInt64 = 256 字节：前 128 字节放生产者游标，后 128 字节放消费者游标。
    private let indicesStorage: UnsafeMutablePointer<UInt64>
    private let writeIndexPtr: UnsafeMutablePointer<UInt64>
    private let droppedSamplesPtr: UnsafeMutablePointer<UInt64>
    private let readIndexPtr: UnsafeMutablePointer<UInt64>

    /// - Parameter minimumCapacity: 最小容量（样本数），自动向上取整为 2 的幂（至少 1024）。
    init(minimumCapacity: Int = 131_072) {
        let clamped = max(1024, minimumCapacity)
        var powerOfTwo = 1
        while powerOfTwo < clamped, powerOfTwo < (1 << 24) {
            powerOfTwo <<= 1
        }
        self.capacity = powerOfTwo
        self.mask = UInt64(powerOfTwo - 1)
        self.storage = UnsafeMutablePointer<Float>.allocate(capacity: powerOfTwo)
        self.storage.initialize(repeating: 0, count: powerOfTwo)

        // 独立分配游标块并按 128 字节缓存行错开，消除双核读写游标的缓存行乒乓。
        self.indicesStorage = UnsafeMutablePointer<UInt64>.allocate(capacity: 32)
        self.indicesStorage.initialize(repeating: 0, count: 32)
        self.writeIndexPtr = indicesStorage
        self.droppedSamplesPtr = indicesStorage.advanced(by: 1)
        self.readIndexPtr = indicesStorage.advanced(by: 16)
    }

    deinit {
        storage.deinitialize(count: capacity)
        storage.deallocate()
        indicesStorage.deinitialize(count: 32)
        indicesStorage.deallocate()
    }

    /// 当前可读样本数（近似快照，适用于诊断或消费者侧判断）。
    var availableToRead: Int {
        let w = vt_atomic_load_acquire_u64(writeIndexPtr)
        let r = vt_atomic_load_acquire_u64(readIndexPtr)
        return Int(w &- r)
    }

    /// 因消费端落后导致溢出丢弃的总样本数（仅用于诊断日志，不含音频内容）。
    var droppedSamples: UInt64 {
        vt_atomic_load_relaxed_u64(droppedSamplesPtr)
    }

    /// 复位游标与丢弃计数；仅在采集停止且无并发读写时调用。
    func reset() {
        vt_atomic_store_relaxed_u64(writeIndexPtr, 0)
        vt_atomic_store_relaxed_u64(droppedSamplesPtr, 0)
        vt_atomic_store_release_u64(readIndexPtr, 0)
    }

    /// 生产者写入：零锁、零堆分配、零 Objective-C/Swift ARC 调用。
    /// 若剩余空间不足，尽可能写入前缀并把溢出样本数计入 `droppedSamples`，绝不阻塞实时线程。
    /// - Returns: 实际写入的样本数。
    @discardableResult
    func write(from source: UnsafePointer<Float>, count: Int) -> Int {
        guard count > 0 else { return 0 }
        let writeIndex = vt_atomic_load_relaxed_u64(writeIndexPtr)
        let readIndex = vt_atomic_load_acquire_u64(readIndexPtr)
        let used = Int(writeIndex &- readIndex)
        let free = capacity - used
        let toWrite = min(count, free)
        if toWrite < count {
            let dropped = vt_atomic_load_relaxed_u64(droppedSamplesPtr)
            vt_atomic_store_relaxed_u64(droppedSamplesPtr, dropped &+ UInt64(count - toWrite))
        }
        guard toWrite > 0 else { return 0 }

        let startOffset = Int(writeIndex & mask)
        let firstPart = min(toWrite, capacity - startOffset)
        storage.advanced(by: startOffset).update(from: source, count: firstPart)
        let secondPart = toWrite - firstPart
        if secondPart > 0 {
            storage.update(from: source.advanced(by: firstPart), count: secondPart)
        }

        vt_atomic_store_release_u64(writeIndexPtr, writeIndex &+ UInt64(toWrite))
        return toWrite
    }

    /// 消费者读取：最多读出 `maxCount` 个样本到目标缓冲区。
    /// - Returns: 实际读出的样本数。
    @discardableResult
    func read(into destination: UnsafeMutablePointer<Float>, maxCount: Int) -> Int {
        guard maxCount > 0 else { return 0 }
        let readIndex = vt_atomic_load_relaxed_u64(readIndexPtr)
        let writeIndex = vt_atomic_load_acquire_u64(writeIndexPtr)
        let available = Int(writeIndex &- readIndex)
        let toRead = min(maxCount, available)
        guard toRead > 0 else { return 0 }

        let startOffset = Int(readIndex & mask)
        let firstPart = min(toRead, capacity - startOffset)
        destination.update(from: storage.advanced(by: startOffset), count: firstPart)
        let secondPart = toRead - firstPart
        if secondPart > 0 {
            destination.advanced(by: firstPart).update(from: storage, count: secondPart)
        }

        vt_atomic_store_release_u64(readIndexPtr, readIndex &+ UInt64(toRead))
        return toRead
    }
}
