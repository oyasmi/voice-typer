import Foundation
import Yams

/// 一份可用的 SenseVoice 模型目录：onnx 权重 + 词表 + CMVN 统计 + 前端参数。
struct ModelBundle {
    let modelDir: URL
    let onnxFileURL: URL
    let tokensURL: URL
    let cmvnURL: URL
    let quantized: Bool
    /// 从 config.yaml 的 frontend_conf 解析，解析失败则用 FbankOptions 的默认值。
    let fbankOptions: FbankOptions
    let lfrM: Int
    let lfrN: Int
}

/// 按优先级定位模型目录，第一个通过校验的立即返回：
/// 1. 用户在设置里显式指定的 `asr.model_dir`（换 fp32 版本或手动放置）
/// 2. App 首启下载的落点 `~/Library/Application Support/VoiceTyper/models/sensevoice-small/`
/// 3. 本机已有的 ModelScope 缓存
///    `~/.cache/modelscope/hub/models/iic/SenseVoiceSmall-onnx/`（已有缓存可零下载复用）
///
/// 都没有命中时返回 nil，调用方据此进入 `.modelMissing` 状态触发首启下载引导。
enum ModelLocator {
    static let downloadDestination: URL = {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
            .appendingPathComponent(AppConstants.appSupportDirectoryName, isDirectory: true)
            .appendingPathComponent("models/sensevoice-small", isDirectory: true)
    }()

    private static let modelScopeCache: URL = {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".cache/modelscope/hub/models/iic/SenseVoiceSmall-onnx", isDirectory: true)
    }()

    static func locate(explicitDir: String) -> ModelBundle? {
        let trimmed = explicitDir.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty, let bundle = validate(URL(fileURLWithPath: trimmed)) {
            return bundle
        }
        if let bundle = validate(downloadDestination) {
            return bundle
        }
        if let bundle = validate(modelScopeCache) {
            return bundle
        }
        return nil
    }

    /// 合法模型权重的最低体积下限（1MB），过滤旧缓存中下载中断残留的 0 字节或半截文件。
    private static let minimumValidOnnxBytes: Int64 = 1 << 20

    private static func validate(_ dir: URL) -> ModelBundle? {
        let fm = FileManager.default
        let quantURL = dir.appendingPathComponent("model_quant.onnx")
        let fullURL = dir.appendingPathComponent("model.onnx")
        let onnxURL: URL
        let quantized: Bool
        if fm.fileExists(atPath: quantURL.path), fileSize(at: quantURL) >= minimumValidOnnxBytes {
            onnxURL = quantURL
            quantized = true
        } else if fm.fileExists(atPath: fullURL.path), fileSize(at: fullURL) >= minimumValidOnnxBytes {
            onnxURL = fullURL
            quantized = false
        } else {
            return nil
        }

        let cmvnURL = dir.appendingPathComponent("am.mvn")
        var tokensURL = dir.appendingPathComponent("tokens.json")
        if !fm.fileExists(atPath: tokensURL.path) || fileSize(at: tokensURL) <= 0 {
            tokensURL = dir.appendingPathComponent("tokens.txt")
        }
        guard fm.fileExists(atPath: cmvnURL.path), fileSize(at: cmvnURL) > 0,
              fm.fileExists(atPath: tokensURL.path), fileSize(at: tokensURL) > 0 else {
            return nil
        }

        let (fbankOptions, lfrM, lfrN) = parseFrontendConf(dir.appendingPathComponent("config.yaml"))
        return ModelBundle(
            modelDir: dir,
            onnxFileURL: onnxURL,
            tokensURL: tokensURL,
            cmvnURL: cmvnURL,
            quantized: quantized,
            fbankOptions: fbankOptions,
            lfrM: lfrM,
            lfrN: lfrN
        )
    }

    private static func fileSize(at url: URL) -> Int64 {
        // 跟随符号链接（例如 HuggingFace Hub snapshots/ 指向 blobs/ 的软链），避免 lstat 返回链路径长度误判缺失。
        let resolved = url.resolvingSymlinksInPath()
        if let values = try? resolved.resourceValues(forKeys: [.fileSizeKey]),
           let size = values.fileSize {
            return Int64(size)
        }
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: resolved.path),
              let num = attrs[.size] as? NSNumber else {
            return 0
        }
        return num.int64Value
    }

    /// 读 config.yaml 的 frontend_conf；缺失或解析失败时静默回落到验证过的默认值
    /// （fs=16000, n_mels=80, lfr_m=7, lfr_n=6, hamming window）。
    private static func parseFrontendConf(_ configURL: URL) -> (FbankOptions, Int, Int) {
        var opts = FbankOptions()
        var lfrM = 7
        var lfrN = 6

        guard FileManager.default.fileExists(atPath: configURL.path) else {
            return (opts, lfrM, lfrN)
        }
        guard let content = try? String(contentsOf: configURL, encoding: .utf8),
              let yaml = try? Yams.load(yaml: content) as? [String: Any],
              let frontendConf = yaml["frontend_conf"] as? [String: Any] else {
            // 文件存在但解析失败：与"文件缺失回落默认值"是不同性质的问题，记 warning
            // 而不是静默吞掉异常。
            AppLog.asr.warning("config.yaml 存在但 frontend_conf 解析失败，已回落默认 fbank 参数: \(configURL.path, privacy: .private)")
            return (opts, lfrM, lfrN)
        }

        if let fs = numericDouble(frontendConf["fs"]) { opts.sampleRate = fs }
        if let frameLength = numericDouble(frontendConf["frame_length"]) { opts.frameLengthMs = frameLength }
        if let frameShift = numericDouble(frontendConf["frame_shift"]) { opts.frameShiftMs = frameShift }
        if let nMels = numericInt(frontendConf["n_mels"]) { opts.numMelBins = nMels }
        if let m = numericInt(frontendConf["lfr_m"]) { lfrM = m }
        if let n = numericInt(frontendConf["lfr_n"]) { lfrN = n }
        return (opts, lfrM, lfrN)
    }

    private static func numericDouble(_ raw: Any?) -> Double? {
        if let value = raw as? Double, value.isFinite { return value }
        if let value = raw as? Int { return Double(value) }
        if let value = raw as? NSNumber { return value.doubleValue }
        return nil
    }

    private static func numericInt(_ raw: Any?) -> Int? {
        if let value = raw as? Int { return value }
        if let value = raw as? Double, value.isFinite, value.rounded() == value { return Int(value) }
        if let value = raw as? NSNumber {
            let d = value.doubleValue
            if d.isFinite, d.rounded() == d { return Int(d) }
        }
        return nil
    }

    static func loadTokens(from url: URL) throws -> [String] {
        if url.pathExtension == "json" {
            let data = try Data(contentsOf: url)
            guard let tokens = try JSONSerialization.jsonObject(with: data) as? [String] else {
                throw NSError(
                    domain: AppConstants.bundleIdentifier, code: 1102,
                    userInfo: [NSLocalizedDescriptionKey: LF("tokens.json 格式不是字符串数组: %@", url.path)]
                )
            }
            return tokens
        }
        // tokens.txt：每行 "piece\tscore"，piece 本身可能含空格，只从右侧切掉分数列。
        let text = try String(contentsOf: url, encoding: .utf8)
        return text.split(separator: "\n", omittingEmptySubsequences: true).map { line in
            if let tabRange = line.range(of: "\t", options: .backwards) {
                return String(line[line.startIndex..<tabRange.lowerBound])
            }
            return String(line)
        }
    }
}
