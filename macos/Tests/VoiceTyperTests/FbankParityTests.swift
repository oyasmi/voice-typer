import XCTest
@testable import VoiceTyper

/// fbank / LFR+CMVN 逐帧比对服务端（Python `WavFrontend`）产出的金标准特征。
/// 夹具由 `macos/scripts/dump_reference_fixtures.py` 生成。fbank 本身不需要模型；
/// LFR/CMVN 需要本机 `am.mvn`，无模型时跳过，`VOICETYPER_REQUIRE_MODEL=1` 时失败。
final class FbankParityTests: XCTestCase {
    func testFbankMatchesPythonReference() throws {
        let bundle = Bundle(for: Self.self)
        let inputURL = try XCTUnwrap(
            bundle.url(forResource: "fbank_input", withExtension: "f32"),
            "缺少 fbank 金标准夹具，先运行 macos/scripts/dump_reference_fixtures.py"
        )
        let refURL = try XCTUnwrap(
            bundle.url(forResource: "fbank_reference", withExtension: "f32"),
            "缺少 fbank 金标准夹具，先运行 macos/scripts/dump_reference_fixtures.py"
        )
        let shapesURL = try XCTUnwrap(
            bundle.url(forResource: "fbank_parity_shapes", withExtension: "json"),
            "缺少 fbank 金标准夹具，先运行 macos/scripts/dump_reference_fixtures.py"
        )

        let waveform = try loadFloats(inputURL)
        let shapes = try JSONDecoder().decode(Shapes.self, from: Data(contentsOf: shapesURL))
        let reference = try loadFloats(refURL)
        XCTAssertEqual(reference.count, shapes.fbank_frames * shapes.fbank_dim)

        let frontend = FbankFrontend()
        let feats = frontend.compute(waveform)
        let flat = frontend.computeFlat(waveform)
        XCTAssertEqual(feats.count, shapes.fbank_frames, "帧数应完全相同")
        XCTAssertEqual(flat.frameCount, shapes.fbank_frames)
        XCTAssertEqual(flat.melDim, shapes.fbank_dim)
        XCTAssertEqual(flat.features, feats.flatMap { $0 }, "computeFlat 与二维包装输出必须逐 bit 一致")

        var maxDiff: Float = 0
        for (t, row) in feats.enumerated() {
            XCTAssertEqual(row.count, shapes.fbank_dim)
            for d in 0..<row.count {
                let diff = abs(row[d] - reference[t * shapes.fbank_dim + d])
                maxDiff = max(maxDiff, diff)
            }
        }
        XCTAssertLessThan(maxDiff, 1e-3, "fbank 最大逐点误差应 < 1e-3，实际 \(maxDiff)")
    }

    func testLFRCMVNMatchesPythonReference() throws {
        let bundle = Bundle(for: Self.self)
        let inputURL = try XCTUnwrap(
            bundle.url(forResource: "fbank_input", withExtension: "f32"),
            "缺少 LFR/CMVN 金标准夹具，先运行 dump_reference_fixtures.py"
        )
        let refURL = try XCTUnwrap(
            bundle.url(forResource: "lfrcmvn_reference", withExtension: "f32"),
            "缺少 LFR/CMVN 金标准夹具，先运行 dump_reference_fixtures.py"
        )
        let shapesURL = try XCTUnwrap(
            bundle.url(forResource: "fbank_parity_shapes", withExtension: "json"),
            "缺少 LFR/CMVN 金标准夹具，先运行 dump_reference_fixtures.py"
        )
        let cmvnURL = try TestRequirements.requireModel(
            ModelLocator.locate(explicitDir: ""),
            "本机未找到 SenseVoice 模型（am.mvn），无法比对 CMVN"
        ).cmvnURL

        let waveform = try loadFloats(inputURL)
        let shapes = try JSONDecoder().decode(Shapes.self, from: Data(contentsOf: shapesURL))
        let reference = try loadFloats(refURL)

        let frontend = FbankFrontend()
        let feats = frontend.compute(waveform)
        let lfr = applyLFR(feats, m: 7, n: 6)
        let stats = try CMVNStats.parse(contentsOf: cmvnURL)
        let normalized = applyCMVN(lfr, stats: stats)
        let flatFbank = frontend.computeFlat(waveform)
        let flatNormalized = applyLFRCMVNFlat(
            flatFbank.features,
            frameCount: flatFbank.frameCount,
            featureDim: flatFbank.melDim,
            m: 7,
            n: 6,
            stats: stats
        )

        XCTAssertEqual(normalized.count, shapes.lfr_frames)
        XCTAssertEqual(flatNormalized.frameCount, shapes.lfr_frames)
        XCTAssertEqual(flatNormalized.featureDim, shapes.lfr_dim)
        XCTAssertEqual(flatNormalized.features, normalized.flatMap { $0 }, "融合版 LFR+CMVN 必须逐 bit 对齐二维版本")

        var maxDiff: Float = 0
        for (t, row) in normalized.enumerated() {
            for d in 0..<row.count {
                let diff = abs(row[d] - reference[t * shapes.lfr_dim + d])
                maxDiff = max(maxDiff, diff)
            }
        }
        XCTAssertLessThan(maxDiff, 1e-3, "LFR+CMVN 最大逐点误差应 < 1e-3，实际 \(maxDiff)")
    }

    /// 全零输入是唯一会触发对数下限分支的输入：`dump_reference_fixtures.py` 的合成信号
    /// 是正弦+噪声，能量永远不为零，两条金标准测试都测不到这个分支。不依赖模型/Python，
    /// 直接用真实麦克风静音输入实测过的 Python 参考值做回归（R4-10）：全零输入的对数
    /// 能量恒为 `log(FLT_EPSILON) ≈ -15.942385`，不是 `log(FLT_MIN) ≈ -87.3`。
    func testAllZeroInputHitsDocumentedLogFloor() {
        let frontend = FbankFrontend()
        let silence = [Float](repeating: 0, count: 400) // 恰好一帧（25ms @ 16kHz）
        let feats = frontend.compute(silence)

        XCTAssertEqual(feats.count, 1)
        let expected: Float = -15.942385
        for value in feats[0] {
            XCTAssertEqual(value, expected, accuracy: 1e-4)
        }
    }

    private struct Shapes: Decodable {
        let n_samples: Int
        let fbank_frames: Int
        let fbank_dim: Int
        let lfr_frames: Int
        let lfr_dim: Int
    }

    private func loadFloats(_ url: URL) throws -> [Float] {
        let data = try Data(contentsOf: url)
        return data.withUnsafeBytes { Array($0.bindMemory(to: Float.self)) }
    }
}
