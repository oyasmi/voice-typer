import XCTest
@testable import VoiceTyper

/// `AudioChunker` 是从 `AudioCaptureService` 拆出的纯逻辑分帧器，
/// 脱离 AVAudioEngine 即可验证"凑满即吐出 chunk、尾音靠 drain() 取走"这条确定性规则。
/// 丢一个样本就会让整段识别错位，所以这条规则值得钉死。
final class AudioChunkerTests: XCTestCase {
    func testAccumulatesAcrossAppendsAndEmitsEveryFullChunk() {
        var chunker = AudioChunker(chunkSamples: 3)
        XCTAssertEqual(chunker.append([1, 2]), [])
        XCTAssertEqual(chunker.append([3, 4, 5, 6, 7]), [[1, 2, 3], [4, 5, 6]])
        XCTAssertEqual(chunker.drain(), [7], "不足一个 chunk 的尾音靠 drain() 取走")
    }

    func testDrainClearsTheBuffer() {
        var chunker = AudioChunker(chunkSamples: 100)
        XCTAssertEqual(chunker.drain(), [])
        _ = chunker.append([1, 2, 3])
        XCTAssertEqual(chunker.drain(), [1, 2, 3])
        XCTAssertEqual(chunker.drain(), [], "重复调用不能吐出同一批样本")
    }

    func testAdaptiveDownmixerPreservesSingleActiveInput2WithoutAttenuation() {
        var downmixer = AdaptiveMultichannelDownmixer(channelCount: 4)
        let frames = 480
        var ch0 = [Float](repeating: 0, count: frames)
        var ch1 = [Float](repeating: 0, count: frames)
        var ch2 = [Float](repeating: 0, count: frames)
        var ch3 = [Float](repeating: 0, count: frames)
        var out = [Float](repeating: 0, count: frames)

        for block in 0..<12 {
            for f in 0..<frames {
                ch1[f] = 0.5 * sin(2 * .pi * 440 * Float(block * frames + f) / 48_000)
            }
            ch0.withUnsafeMutableBufferPointer { p0 in
                ch1.withUnsafeMutableBufferPointer { p1 in
                    ch2.withUnsafeMutableBufferPointer { p2 in
                        ch3.withUnsafeMutableBufferPointer { p3 in
                            var ptrs = [p0.baseAddress!, p1.baseAddress!, p2.baseAddress!, p3.baseAddress!]
                            ptrs.withUnsafeMutableBufferPointer { arr in
                                out.withUnsafeMutableBufferPointer { dst in
                                    downmixer.mixNonInterleaved(channels: arr.baseAddress!, frameCount: frames, into: dst.baseAddress!)
                                }
                            }
                        }
                    }
                }
            }
        }
        let rms = sqrt(out.reduce(0.0) { $0 + Double($1 * $1) } / Double(frames))
        let expected = 0.5 / sqrt(2.0)
        XCTAssertEqual(rms, expected, accuracy: expected * 0.05)
    }

    func testAdaptiveDownmixerAveragesAllActiveChannelsInMicArray() {
        var downmixer = AdaptiveMultichannelDownmixer(channelCount: 4)
        let frames = 480
        var ch0 = [Float](repeating: 0, count: frames)
        var ch1 = [Float](repeating: 0, count: frames)
        var ch2 = [Float](repeating: 0, count: frames)
        var ch3 = [Float](repeating: 0, count: frames)
        var out = [Float](repeating: 0, count: frames)

        for block in 0..<10 {
            for f in 0..<frames {
                let v = 0.4 * sin(2 * .pi * 300 * Float(block * frames + f) / 48_000)
                ch0[f] = v; ch1[f] = v; ch2[f] = v; ch3[f] = v
            }
            ch0.withUnsafeMutableBufferPointer { p0 in
                ch1.withUnsafeMutableBufferPointer { p1 in
                    ch2.withUnsafeMutableBufferPointer { p2 in
                        ch3.withUnsafeMutableBufferPointer { p3 in
                            var ptrs = [p0.baseAddress!, p1.baseAddress!, p2.baseAddress!, p3.baseAddress!]
                            ptrs.withUnsafeMutableBufferPointer { arr in
                                out.withUnsafeMutableBufferPointer { dst in
                                    downmixer.mixNonInterleaved(channels: arr.baseAddress!, frameCount: frames, into: dst.baseAddress!)
                                }
                            }
                        }
                    }
                }
            }
        }
        let rms = sqrt(out.reduce(0.0) { $0 + Double($1 * $1) } / Double(frames))
        let expected = 0.4 / sqrt(2.0)
        XCTAssertEqual(rms, expected, accuracy: expected * 0.02)
    }

    func testAdaptiveDownmixerRejectsNoiseBelowFloorAndNormalizesBlockDuration() {
        // 1. 低于 1e-3 底噪门限的信号不应触发单通道收敛（保持 4 路均匀权重 0.25）。
        var floorMixer = AdaptiveMultichannelDownmixer(channelCount: 4, sampleRate: 48_000)
        let frames = 480
        var c0 = [Float](repeating: 0, count: frames)
        var c1 = [Float](repeating: 5e-4, count: frames)
        var c2 = [Float](repeating: 0, count: frames)
        var c3 = [Float](repeating: 0, count: frames)
        var out = [Float](repeating: 0, count: frames)
        for _ in 0..<10 {
            c0.withUnsafeMutableBufferPointer { p0 in
                c1.withUnsafeMutableBufferPointer { p1 in
                    c2.withUnsafeMutableBufferPointer { p2 in
                        c3.withUnsafeMutableBufferPointer { p3 in
                            var ptrs = [p0.baseAddress!, p1.baseAddress!, p2.baseAddress!, p3.baseAddress!]
                            ptrs.withUnsafeMutableBufferPointer { arr in
                                out.withUnsafeMutableBufferPointer { dst in
                                    floorMixer.mixNonInterleaved(channels: arr.baseAddress!, frameCount: frames, into: dst.baseAddress!)
                                }
                            }
                        }
                    }
                }
            }
        }
        XCTAssertEqual(out[frames - 1], 5e-4 * 0.25, accuracy: 1e-5)

        // 2. 10ms×2 与 20ms×1 经过相同物理时长后 EMA 权重收敛应接近一致。
        let alpha10 = AdaptiveMultichannelDownmixer.blockAlpha(frameCount: 480, sampleRate: 48_000, tau: AdaptiveMultichannelDownmixer.tauAttack)
        let alpha20 = AdaptiveMultichannelDownmixer.blockAlpha(frameCount: 960, sampleRate: 48_000, tau: AdaptiveMultichannelDownmixer.tauAttack)
        let twoStep = 1.0 - (1.0 - alpha10) * (1.0 - alpha10)
        XCTAssertEqual(twoStep, alpha20, accuracy: 1e-4)
    }
}
