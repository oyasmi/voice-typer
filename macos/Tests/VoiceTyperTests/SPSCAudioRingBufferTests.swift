import CoreAudio
import XCTest
@testable import VoiceTyper

/// 验证 P2-2 无锁 SPSC 音频环形缓冲的环绕边界、溢出计数与双线程并发数据完整性，
/// 以及 `AUHALCaptureEngine` 的流格式与低延迟缓冲计算逻辑。
final class SPSCAudioRingBufferTests: XCTestCase {
    func testCapacityRoundsUpToPowerOfTwoWithMinimum1024() {
        XCTAssertEqual(SPSCAudioRingBuffer(minimumCapacity: 100).capacity, 1024)
        XCTAssertEqual(SPSCAudioRingBuffer(minimumCapacity: 1024).capacity, 1024)
        XCTAssertEqual(SPSCAudioRingBuffer(minimumCapacity: 1025).capacity, 2048)
    }

    func testWrapAroundWriteAndReadPreserveExactOrder() {
        let ring = SPSCAudioRingBuffer(minimumCapacity: 1024)

        // 先写 700 再读 700，把读写游标推进到缓冲区后半段以强制跨边界环绕。
        let first = (0..<700).map { Float($0) }
        let written1 = first.withUnsafeBufferPointer { ring.write(from: $0.baseAddress!, count: $0.count) }
        XCTAssertEqual(written1, 700)
        XCTAssertEqual(ring.availableToRead, 700)

        var out1 = [Float](repeating: -1, count: 700)
        let read1 = out1.withUnsafeMutableBufferPointer { ring.read(into: $0.baseAddress!, maxCount: $0.count) }
        XCTAssertEqual(read1, 700)
        XCTAssertEqual(out1, first)
        XCTAssertEqual(ring.availableToRead, 0)

        // 写入 900 个样本（700 + 900 > 1024，跨越数组末尾绕回开头）。
        let second = (1000..<1900).map { Float($0) }
        let written2 = second.withUnsafeBufferPointer { ring.write(from: $0.baseAddress!, count: $0.count) }
        XCTAssertEqual(written2, 900)
        XCTAssertEqual(ring.availableToRead, 900)

        var out2 = [Float](repeating: -1, count: 900)
        let read2 = out2.withUnsafeMutableBufferPointer { ring.read(into: $0.baseAddress!, maxCount: $0.count) }
        XCTAssertEqual(read2, 900)
        XCTAssertEqual(out2, second)
        XCTAssertEqual(ring.droppedSamples, 0)
    }

    func testOverflowWritesAvailablePrefixAndCountsDroppedSamples() {
        let ring = SPSCAudioRingBuffer(minimumCapacity: 1024)
        let data = (0..<1200).map { Float($0) }
        let written = data.withUnsafeBufferPointer { ring.write(from: $0.baseAddress!, count: $0.count) }

        XCTAssertEqual(written, 1024)
        XCTAssertEqual(ring.droppedSamples, 176)
        XCTAssertEqual(ring.availableToRead, 1024)

        var readBack = [Float](repeating: -1, count: 1024)
        let readCount = readBack.withUnsafeMutableBufferPointer { ring.read(into: $0.baseAddress!, maxCount: $0.count) }
        XCTAssertEqual(readCount, 1024)
        XCTAssertEqual(readBack, Array(data.prefix(1024)))

        ring.reset()
        XCTAssertEqual(ring.availableToRead, 0)
        XCTAssertEqual(ring.droppedSamples, 0)
    }

    func testConcurrentSingleProducerSingleConsumerIntegrity() {
        let ring = SPSCAudioRingBuffer(minimumCapacity: 4096)
        let totalSamples = 200_000
        let producerQueue = DispatchQueue(label: "test.spsc.producer", qos: .userInteractive)
        let consumerQueue = DispatchQueue(label: "test.spsc.consumer", qos: .userInteractive)

        let done = expectation(description: "SPSC concurrent transfer completed")
        final class ResultBox: @unchecked Sendable {
            var mismatchIndex: Int?
            var totalRead = 0
        }
        let box = ResultBox()

        producerQueue.async {
            var produced = 0
            var chunk = [Float](repeating: 0, count: 257) // 故意用非 2 的幂块大小制造大量环绕边界
            while produced < totalSamples {
                let count = min(chunk.count, totalSamples - produced)
                for i in 0..<count {
                    chunk[i] = Float(produced + i)
                }
                var offset = 0
                while offset < count {
                    let written = chunk.withUnsafeBufferPointer { buf in
                        ring.write(from: buf.baseAddress!.advanced(by: offset), count: count - offset)
                    }
                    offset += written
                    if written == 0 {
                        sched_yield()
                    }
                }
                produced += count
            }
        }

        consumerQueue.async {
            var expected = 0
            var readBuf = [Float](repeating: 0, count: 193)
            while expected < totalSamples {
                let n = readBuf.withUnsafeMutableBufferPointer { buf in
                    ring.read(into: buf.baseAddress!, maxCount: buf.count)
                }
                if n == 0 {
                    sched_yield()
                    continue
                }
                for i in 0..<n {
                    if readBuf[i] != Float(expected + i) {
                        box.mismatchIndex = expected + i
                        break
                    }
                }
                if box.mismatchIndex != nil { break }
                expected += n
            }
            box.totalRead = expected
            done.fulfill()
        }

        wait(for: [done], timeout: 10)
        XCTAssertNil(box.mismatchIndex, "双线程并发传输出现数据错位或撕裂")
        XCTAssertEqual(box.totalRead, totalSamples)
        XCTAssertEqual(ring.availableToRead, 0)
    }

    func testAUHALClientStreamFormatAndLowLatencyBufferSizeHelpers() {
        let format = AUHALCaptureEngine.makeClientStreamFormat(sampleRate: 48_000, channelCount: 2)
        XCTAssertEqual(format.mSampleRate, 48_000)
        XCTAssertEqual(format.mChannelsPerFrame, 2)
        XCTAssertEqual(format.mFormatID, kAudioFormatLinearPCM)
        XCTAssertNotEqual(format.mFormatFlags & kAudioFormatFlagIsFloat, 0)
        XCTAssertNotEqual(format.mFormatFlags & kAudioFormatFlagIsNonInterleaved, 0)
        XCTAssertEqual(format.mBytesPerFrame, 4)
        XCTAssertEqual(format.mBitsPerChannel, 32)

        // 48kHz * 20ms = 960 帧；当前缓冲 2048 帧 → 建议下调为 960。
        XCTAssertEqual(
            AUHALCaptureEngine.preferredIOBufferFrameSize(sampleRate: 48_000, minFrames: 128, maxFrames: 4096, currentFrames: 2048),
            960
        )
        // 当前已经是更低延迟（512 帧）时不反向放大。
        XCTAssertNil(
            AUHALCaptureEngine.preferredIOBufferFrameSize(sampleRate: 48_000, minFrames: 128, maxFrames: 4096, currentFrames: 512)
        )
        // 硬件下限高于 20ms 时夹逼到 minFrames（仍小于 currentFrames）。
        XCTAssertEqual(
            AUHALCaptureEngine.preferredIOBufferFrameSize(sampleRate: 48_000, minFrames: 1024, maxFrames: 4096, currentFrames: 2048),
            1024
        )
    }
}
