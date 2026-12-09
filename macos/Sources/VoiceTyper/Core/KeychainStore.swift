import Foundation
import LocalAuthentication
import Security

/// LLM API Key 的 Keychain 封装。不落配置文件——配置文件在 Application Support 下
/// 权限 0644，长期有效的密钥明文写进去不合适。
/// 支持日常校对（`.llmCorrection`）与改写独立槽（`.llmRewrite`）双密钥槽隔离（RW-2）。
enum KeychainStore {
    enum SecretSlot: String, Sendable {
        case llmCorrection = "llm_api_key"
        case llmRewrite = "rewrite_llm_api_key"
    }

    private static let service = AppConstants.bundleIdentifier

    /// 构造禁止交互弹窗的认证上下文（替代在 macOS 11 废弃的 `kSecUseAuthenticationUIFail`）。
    private static func nonInteractiveAuthContext() -> LAContext {
        let context = LAContext()
        context.interactionNotAllowed = true
        return context
    }

    /// 读 Keychain 失败的原因。区分"从未保存过"（`.itemNotFound`，正常状态，不是错误）
    /// 与真正的读取失败（`.status`/`.malformedData`）——此前 `loadLLMAPIKey()` 把两者
    /// 都压成同一个空字符串返回值，导致"智能校对开着但从未生效"（ad-hoc 签名每次构建
    /// cdhash 都变，可能让已保存条目的 ACL 校验失败）在界面上完全不可见，用户只会看到
    /// 校对请求持续 401，却没有任何信号指向"读密钥本身就失败了"（R4-06）。
    enum KeychainReadError: Error {
        case status(OSStatus)
        case malformedData
    }

    static func loadAPIKeyResult(slot: SecretSlot) -> Result<String, KeychainReadError> {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: slot.rawValue,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
            // ad-hoc 签名每次构建的 cdhash 都会变化，可能与已保存条目的 ACL 信任记录不匹配；
            // 若不显式禁止，SecItemCopyMatching 会在主线程同步弹出系统级 Keychain 授权对话框
            // 阻塞 UI（这正是本项目此前排查到的"读 Keychain 卡住测试宿主"现象的产品态版本，
            // R2-02）。显式禁止 UI 后查询会直接失败返回空字符串，而不是阻塞（R3-06）。
            kSecUseAuthenticationContext as String: nonInteractiveAuthContext(),
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound {
            return .success("") // 从未保存过：合法状态，不是错误。
        }
        guard status == errSecSuccess else {
            return .failure(.status(status))
        }
        guard let data = result as? Data, let key = String(data: data, encoding: .utf8) else {
            return .failure(.malformedData)
        }
        return .success(key)
    }

    static func loadLLMAPIKeyResult() -> Result<String, KeychainReadError> {
        loadAPIKeyResult(slot: .llmCorrection)
    }

    static func loadAPIKey(slot: SecretSlot) -> String {
        switch loadAPIKeyResult(slot: slot) {
        case .success(let key):
            return key
        case .failure(let error):
            AppLog.app.error("读取 Keychain 中的 API Key 失败（slot=\(slot.rawValue, privacy: .public)）: \(String(describing: error), privacy: .public)")
            return ""
        }
    }

    /// 便利入口：不区分"从未保存"与"读取失败"，两者都返回空字符串。
    /// 需要区分二者的调用方（设置页展示、保存前的回滚判断）应改用 `loadLLMAPIKeyResult()`。
    static func loadLLMAPIKey() -> String {
        loadAPIKey(slot: .llmCorrection)
    }

    enum KeychainSaveError: LocalizedError {
        /// 旧条目 ACL 拒绝无交互删除/更新，导致重建时报重复条目（常见于 ad-hoc 重签升级）。
        case aclConflictDuplicate
        case status(OSStatus)

        var errorDescription: String? {
            switch self {
            case .aclConflictDuplicate:
                return L("钥匙串中旧版本保存的密钥权限冲突。请在「钥匙串访问」中删除 com.voicetyper.app 的旧条目后重新保存。")
            case .status(let code):
                return LF("无法写入系统钥匙串（错误码 %d）。", Int(code))
            }
        }
    }

    /// 传入空字符串会删除已保存的密钥；返回结构化结果以便 UI 对 ACL 冲突给出可操作指引。
    static func saveAPIKeyResult(_ key: String, slot: SecretSlot) -> Result<Void, KeychainSaveError> {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        let baseQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: slot.rawValue,
            // 禁止阻塞式系统授权弹窗（与 loadAPIKeyResult 保持一致，避免 ad-hoc 重签后卡住主线程）。
            kSecUseAuthenticationContext as String: nonInteractiveAuthContext(),
        ]

        guard !trimmed.isEmpty else {
            let status = SecItemDelete(baseQuery as CFDictionary)
            if status == errSecSuccess || status == errSecItemNotFound {
                return .success(())
            }
            AppLog.app.error("删除 Keychain 密钥失败 (OSStatus=\(status, privacy: .public))")
            return .failure(.status(status))
        }

        let data = Data(trimmed.utf8)
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlock,
        ]

        let updateStatus = SecItemUpdate(baseQuery as CFDictionary, attributes as CFDictionary)
        if updateStatus == errSecSuccess {
            return .success(())
        }
        // 条目不存在，或因 ad-hoc 重签导致旧条目 ACL 拒绝更新时，删除旧条目后重建。
        if updateStatus == errSecItemNotFound
            || updateStatus == errSecAuthFailed
            || updateStatus == errSecInteractionNotAllowed {
            if updateStatus != errSecItemNotFound {
                let deleteStatus = SecItemDelete(baseQuery as CFDictionary)
                if deleteStatus != errSecSuccess && deleteStatus != errSecItemNotFound {
                    AppLog.app.warning("重建 Keychain 密钥前删除旧条目失败 (OSStatus=\(deleteStatus, privacy: .public))")
                }
            }
            var addQuery = baseQuery
            attributes.forEach { addQuery[$0.key] = $0.value }
            let addStatus = SecItemAdd(addQuery as CFDictionary, nil)
            if addStatus == errSecSuccess {
                return .success(())
            }
            if addStatus == errSecDuplicateItem {
                AppLog.app.error("写入 Keychain 密钥遭遇旧条目 ACL 冲突 (errSecDuplicateItem)")
                return .failure(.aclConflictDuplicate)
            }
            AppLog.app.error("写入 Keychain 密钥失败 (OSStatus=\(addStatus, privacy: .public))")
            return .failure(.status(addStatus))
        }
        AppLog.app.error("更新 Keychain 密钥失败 (OSStatus=\(updateStatus, privacy: .public))")
        return .failure(.status(updateStatus))
    }

    static func saveLLMAPIKeyResult(_ key: String) -> Result<Void, KeychainSaveError> {
        saveAPIKeyResult(key, slot: .llmCorrection)
    }

    @discardableResult
    static func saveAPIKey(_ key: String, slot: SecretSlot) -> Bool {
        if case .success = saveAPIKeyResult(key, slot: slot) {
            return true
        }
        return false
    }

    /// 传入空字符串会删除已保存的密钥。
    @discardableResult
    static func saveLLMAPIKey(_ key: String) -> Bool {
        saveAPIKey(key, slot: .llmCorrection)
    }
}
