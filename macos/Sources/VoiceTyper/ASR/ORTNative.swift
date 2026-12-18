import Darwin
import Foundation

/// ONNX Runtime C API 轻量错误类型。
enum ORTNativeError: LocalizedError {
    case runtime(context: String, code: Int32, message: String)
    case nullPointer(context: String)
    case missingOutput(name: String)

    var errorDescription: String? {
        switch self {
        case .runtime(let context, let code, let message):
            return LF("ONNX Runtime [%@] 失败 (code=%d): %@", context, code, message)
        case .nullPointer(let context):
            return LF("ONNX Runtime [%@] 返回空指针", context)
        case .missingOutput(let name):
            return LF("ONNX Runtime 推理未返回预期输出: %@", name)
        }
    }
}

enum ORTLoggingLevel {
    case verbose
    case info
    case warning
    case error
    case fatal

    fileprivate var cValue: OrtLoggingLevel {
        switch self {
        case .verbose: return ORT_LOGGING_LEVEL_VERBOSE
        case .info: return ORT_LOGGING_LEVEL_INFO
        case .warning: return ORT_LOGGING_LEVEL_WARNING
        case .error: return ORT_LOGGING_LEVEL_ERROR
        case .fatal: return ORT_LOGGING_LEVEL_FATAL
        }
    }
}

enum ORTGraphOptimizationLevel {
    case disableAll
    case basic
    case extended
    case all

    fileprivate var cValue: GraphOptimizationLevel {
        switch self {
        case .disableAll: return ORT_DISABLE_ALL
        case .basic: return ORT_ENABLE_BASIC
        case .extended: return ORT_ENABLE_EXTENDED
        case .all: return ORT_ENABLE_ALL
        }
    }
}

enum ORTTensorElementDataType: Equatable, Sendable {
    case float
    case int32
    case int64
    case other(UInt32)

    fileprivate init(cValue: ONNXTensorElementDataType) {
        switch cValue {
        case ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT: self = .float
        case ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32: self = .int32
        case ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64: self = .int64
        default: self = .other(cValue.rawValue)
        }
    }

    fileprivate var byteWidth: Int {
        switch self {
        case .float: return MemoryLayout<Float>.size
        case .int32: return MemoryLayout<Int32>.size
        case .int64: return MemoryLayout<Int64>.size
        case .other: return 0
        }
    }
}

struct ORTTensorTypeAndShapeInfo: Sendable {
    let elementType: ORTTensorElementDataType
    let shape: [Int64]
    let elementCount: Int
}

/// 进程级只读 ONNX Runtime C API 表入口。
private enum ORTRuntime {
    /// `OrtGetApiBase()->GetApi(ORT_API_VERSION)` 返回静态只读函数指针表，生命周期覆盖整个进程且线程安全。
    nonisolated(unsafe) static let api: UnsafePointer<OrtApi> = {
        guard let base = OrtGetApiBase(),
              let resolved = base.pointee.GetApi(UInt32(ORT_API_VERSION))
        else {
            preconditionFailure("无法获取 ONNX Runtime C API (version \(ORT_API_VERSION))")
        }
        return resolved
    }()

    static func check(_ status: OpaquePointer?, context: String) throws {
        guard let status else { return }
        defer { api.pointee.ReleaseStatus(status) }
        let code = api.pointee.GetErrorCode(status)
        let message: String
        if let cMsg = api.pointee.GetErrorMessage(status) {
            message = String(cString: cMsg)
        } else {
            message = L("未知错误")
        }
        throw ORTNativeError.runtime(context: context, code: Int32(code.rawValue), message: message)
    }
}

/// ONNX Runtime 环境句柄。`ORTSession` 会强引用它，确保 `OrtSession` 永远先于 `OrtEnv` 释放。
final class ORTEnv: @unchecked Sendable {
    fileprivate let pointer: OpaquePointer

    init(loggingLevel: ORTLoggingLevel) throws {
        var ptr: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.CreateEnv(loggingLevel.cValue, "VoiceTyper", &ptr),
            context: "CreateEnv"
        )
        guard let ptr else {
            throw ORTNativeError.nullPointer(context: "CreateEnv")
        }
        self.pointer = ptr
    }

    deinit {
        ORTRuntime.api.pointee.ReleaseEnv(pointer)
    }
}

/// ONNX Runtime 会话配置封装。
final class ORTSessionOptions {
    fileprivate let pointer: OpaquePointer

    init() throws {
        var ptr: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.CreateSessionOptions(&ptr),
            context: "CreateSessionOptions"
        )
        guard let ptr else {
            throw ORTNativeError.nullPointer(context: "CreateSessionOptions")
        }
        self.pointer = ptr
    }

    deinit {
        ORTRuntime.api.pointee.ReleaseSessionOptions(pointer)
    }

    func setIntraOpNumThreads(_ threads: Int32) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SetIntraOpNumThreads(pointer, threads),
            context: "SetIntraOpNumThreads"
        )
    }

    func setInterOpNumThreads(_ threads: Int32) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SetInterOpNumThreads(pointer, threads),
            context: "SetInterOpNumThreads"
        )
    }

    /// 变长音频输入场景下关闭 memory pattern，避免为动态 shape 缓存无效内存布局。
    func disableMemPattern() throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.DisableMemPattern(pointer),
            context: "DisableMemPattern"
        )
    }

    func setGraphOptimizationLevel(_ level: ORTGraphOptimizationLevel) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SetSessionGraphOptimizationLevel(pointer, level.cValue),
            context: "SetSessionGraphOptimizationLevel"
        )
    }

    func addConfigEntry(withKey key: String, value: String) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.AddSessionConfigEntry(pointer, key, value),
            context: "AddSessionConfigEntry(\(key))"
        )
    }

    func setLogSeverityLevel(_ level: ORTLoggingLevel) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SetSessionLogSeverityLevel(pointer, Int32(level.cValue.rawValue)),
            context: "SetSessionLogSeverityLevel"
        )
    }
}

/// ONNX Runtime 单次推理选项封装，支持跨线程设置 / 清除终止标志（用于松键时中止在飞预览）。
final class ORTRunOptions: @unchecked Sendable {
    fileprivate let pointer: OpaquePointer

    init() throws {
        var ptr: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.CreateRunOptions(&ptr),
            context: "CreateRunOptions"
        )
        guard let ptr else {
            throw ORTNativeError.nullPointer(context: "CreateRunOptions")
        }
        self.pointer = ptr
    }

    deinit {
        ORTRuntime.api.pointee.ReleaseRunOptions(pointer)
    }

    /// 跨线程安全：置位终止标志，迫使正在该选项上运行的 `ORTSession.run` 尽快返回错误。
    func setTerminate() {
        if let status = ORTRuntime.api.pointee.RunOptionsSetTerminate(pointer) {
            ORTRuntime.api.pointee.ReleaseStatus(status)
        }
    }

    /// 清除终止标志；应在 `asrQueue` 上新一轮推理开始前调用。
    func unsetTerminate() {
        if let status = ORTRuntime.api.pointee.RunOptionsUnsetTerminate(pointer) {
            ORTRuntime.api.pointee.ReleaseStatus(status)
        }
    }

    /// 附加单次推理级配置项（例如长音频终稿启用 `memory.enable_memory_arena_shrinkage = "cpu:0"` 归还膨胀内存）。
    func addConfigEntry(withKey key: String, value: String) throws {
        try ORTRuntime.check(
            ORTRuntime.api.pointee.AddRunConfigEntry(pointer, key, value),
            context: "AddRunConfigEntry(\(key))"
        )
    }
}

/// ONNX Runtime 张量值封装：输入张量独占底层对齐内存，输出张量持有 ORT 分配的内存并支持零拷贝访问。
final class ORTValue {
    fileprivate let pointer: OpaquePointer
    /// 仅输入张量持有：`CreateTensorWithDataAsOrtValue` 不拷贝数据，必须在 `ReleaseValue` 之后才释放。
    private let ownedBuffer: UnsafeMutableRawBufferPointer?

    private init(pointer: OpaquePointer, ownedBuffer: UnsafeMutableRawBufferPointer?) {
        self.pointer = pointer
        self.ownedBuffer = ownedBuffer
    }

    fileprivate convenience init(ownedPointer: OpaquePointer) {
        self.init(pointer: ownedPointer, ownedBuffer: nil)
    }

    deinit {
        // 顺序关键：先释放 OrtValue 解除对 backing buffer 的引用，再释放底层内存。
        ORTRuntime.api.pointee.ReleaseValue(pointer)
        ownedBuffer?.deallocate()
    }

    static func floatTensor(_ values: [Float], shape: [Int64]) throws -> ORTValue {
        try makeTensor(values: values, elementType: ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, shape: shape)
    }

    static func int32Tensor(_ values: [Int32], shape: [Int64]) throws -> ORTValue {
        try makeTensor(values: values, elementType: ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32, shape: shape)
    }

    private static func makeTensor<T>(
        values: [T],
        elementType: ONNXTensorElementDataType,
        shape: [Int64]
    ) throws -> ORTValue {
        let byteCount = values.count * MemoryLayout<T>.stride
        let buffer = UnsafeMutableRawBufferPointer.allocate(
            byteCount: max(byteCount, 1),
            alignment: MemoryLayout<T>.alignment
        )
        var transferSucceeded = false
        defer {
            if !transferSucceeded {
                buffer.deallocate()
            }
        }
        if byteCount > 0 {
            values.withUnsafeBytes { src in
                buffer.copyMemory(from: src)
            }
        }

        var memInfo: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &memInfo),
            context: "CreateCpuMemoryInfo"
        )
        guard let memInfo else {
            throw ORTNativeError.nullPointer(context: "CreateCpuMemoryInfo")
        }
        defer { ORTRuntime.api.pointee.ReleaseMemoryInfo(memInfo) }

        var valuePtr: OpaquePointer?
        try shape.withUnsafeBufferPointer { shapeBuf in
            try ORTRuntime.check(
                ORTRuntime.api.pointee.CreateTensorWithDataAsOrtValue(
                    memInfo,
                    buffer.baseAddress,
                    byteCount,
                    shapeBuf.baseAddress,
                    shapeBuf.count,
                    elementType,
                    &valuePtr
                ),
                context: "CreateTensorWithDataAsOrtValue"
            )
        }
        guard let valuePtr else {
            throw ORTNativeError.nullPointer(context: "CreateTensorWithDataAsOrtValue")
        }
        transferSucceeded = true
        return ORTValue(pointer: valuePtr, ownedBuffer: buffer)
    }

    func tensorTypeAndShapeInfo() throws -> ORTTensorTypeAndShapeInfo {
        var infoPtr: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetTensorTypeAndShape(pointer, &infoPtr),
            context: "GetTensorTypeAndShape"
        )
        guard let infoPtr else {
            throw ORTNativeError.nullPointer(context: "GetTensorTypeAndShape")
        }
        defer { ORTRuntime.api.pointee.ReleaseTensorTypeAndShapeInfo(infoPtr) }

        var rawType = ONNX_TENSOR_ELEMENT_DATA_TYPE_UNDEFINED
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetTensorElementType(infoPtr, &rawType),
            context: "GetTensorElementType"
        )

        var dimCount = 0
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetDimensionsCount(infoPtr, &dimCount),
            context: "GetDimensionsCount"
        )

        var dims = Array<Int64>(repeating: 0, count: dimCount)
        if dimCount > 0 {
            try ORTRuntime.check(
                ORTRuntime.api.pointee.GetDimensions(infoPtr, &dims, dimCount),
                context: "GetDimensions"
            )
        }

        var elemCount = 0
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetTensorShapeElementCount(infoPtr, &elemCount),
            context: "GetTensorShapeElementCount"
        )

        return ORTTensorTypeAndShapeInfo(
            elementType: ORTTensorElementDataType(cValue: rawType),
            shape: dims,
            elementCount: elemCount
        )
    }

    /// 零拷贝访问底层张量字节；闭包执行期间通过 `withExtendedLifetime(self)` 保证底层 ORT 内存存活。
    func withTensorBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) throws -> R {
        let info = try tensorTypeAndShapeInfo()
        let byteCount = info.elementCount * info.elementType.byteWidth
        var rawPtr: UnsafeMutableRawPointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetTensorMutableData(pointer, &rawPtr),
            context: "GetTensorMutableData"
        )
        return try withExtendedLifetime(self) {
            if byteCount == 0 {
                return try body(UnsafeRawBufferPointer(start: nil, count: 0))
            }
            guard let rawPtr else {
                throw ORTNativeError.nullPointer(context: "GetTensorMutableData")
            }
            return try body(UnsafeRawBufferPointer(start: rawPtr, count: byteCount))
        }
    }
}

/// ONNX Runtime 推理会话封装。强引用 `ORTEnv` 以保证析构顺序安全。
final class ORTSession: @unchecked Sendable {
    private let env: ORTEnv
    private let pointer: OpaquePointer

    init(env: ORTEnv, modelPath: String, sessionOptions: ORTSessionOptions) throws {
        var ptr: OpaquePointer?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.CreateSession(env.pointer, modelPath, sessionOptions.pointer, &ptr),
            context: "CreateSession"
        )
        guard let ptr else {
            throw ORTNativeError.nullPointer(context: "CreateSession")
        }
        self.env = env
        self.pointer = ptr
    }

    deinit {
        ORTRuntime.api.pointee.ReleaseSession(pointer)
    }

    func inputNames() throws -> [String] {
        var count = 0
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SessionGetInputCount(pointer, &count),
            context: "SessionGetInputCount"
        )
        return try readNames(count: count, context: "SessionGetInputName") { index, allocator, out in
            ORTRuntime.api.pointee.SessionGetInputName(pointer, index, allocator, out)
        }
    }

    func outputNames() throws -> [String] {
        var count = 0
        try ORTRuntime.check(
            ORTRuntime.api.pointee.SessionGetOutputCount(pointer, &count),
            context: "SessionGetOutputCount"
        )
        return try readNames(count: count, context: "SessionGetOutputName") { index, allocator, out in
            ORTRuntime.api.pointee.SessionGetOutputName(pointer, index, allocator, out)
        }
    }

    func run(
        inputs: [(String, ORTValue)],
        outputNames: [String],
        runOptions: ORTRunOptions? = nil
    ) throws -> [String: ORTValue] {
        let cInputNames: [UnsafeMutablePointer<CChar>?] = inputs.map { strdup($0.0) }
        defer { cInputNames.forEach { free($0) } }
        let cOutputNames: [UnsafeMutablePointer<CChar>?] = outputNames.map { strdup($0) }
        defer { cOutputNames.forEach { free($0) } }

        let inputNamePtrs: [UnsafePointer<CChar>?] = cInputNames.map { UnsafePointer($0) }
        let outputNamePtrs: [UnsafePointer<CChar>?] = cOutputNames.map { UnsafePointer($0) }
        let inputValues = inputs.map(\.1)
        let inputValuePtrs: [OpaquePointer?] = inputValues.map { Optional($0.pointer) }
        var outputValuePtrs: [OpaquePointer?] = Array(repeating: nil, count: outputNames.count)

        let status: OpaquePointer? = withExtendedLifetime((inputValues, runOptions)) {
            ORTRuntime.api.pointee.Run(
                pointer,
                runOptions?.pointer,
                inputNamePtrs,
                inputValuePtrs,
                inputValues.count,
                outputNamePtrs,
                outputNames.count,
                &outputValuePtrs
            )
        }

        if let status {
            for ptr in outputValuePtrs {
                if let ptr { ORTRuntime.api.pointee.ReleaseValue(ptr) }
            }
            try ORTRuntime.check(status, context: "Run")
        }

        var result: [String: ORTValue] = [:]
        result.reserveCapacity(outputNames.count)
        for (index, name) in outputNames.enumerated() {
            guard let ptr = outputValuePtrs[index] else {
                // 释放尚未装入 result 的其余输出指针（已装入的由 result 析构自动释放）。
                for rest in (index + 1)..<outputValuePtrs.count {
                    if let restPtr = outputValuePtrs[rest] {
                        ORTRuntime.api.pointee.ReleaseValue(restPtr)
                    }
                }
                throw ORTNativeError.missingOutput(name: name)
            }
            result[name] = ORTValue(ownedPointer: ptr)
        }
        return result
    }

    private func readNames(
        count: Int,
        context: String,
        getter: (Int, UnsafeMutablePointer<OrtAllocator>, UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>) -> OpaquePointer?
    ) throws -> [String] {
        var allocator: UnsafeMutablePointer<OrtAllocator>?
        try ORTRuntime.check(
            ORTRuntime.api.pointee.GetAllocatorWithDefaultOptions(&allocator),
            context: "GetAllocatorWithDefaultOptions"
        )
        guard let allocator else {
            throw ORTNativeError.nullPointer(context: "GetAllocatorWithDefaultOptions")
        }

        var names: [String] = []
        names.reserveCapacity(count)
        for index in 0..<count {
            var namePtr: UnsafeMutablePointer<CChar>?
            try ORTRuntime.check(getter(index, allocator, &namePtr), context: context)
            guard let namePtr else {
                throw ORTNativeError.nullPointer(context: context)
            }
            defer { _ = ORTRuntime.api.pointee.AllocatorFree(allocator, namePtr) }
            names.append(String(cString: namePtr))
        }
        return names
    }
}
