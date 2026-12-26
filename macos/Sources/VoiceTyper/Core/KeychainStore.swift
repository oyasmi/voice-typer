import Foundation
import LocalAuthentication
import Security

/// LLM API Key 的 Keychain 封装。不落配置文件——配置文件在 Application Support 下
/// 权限 0644，长期有效的密钥明文写进去不合适。
/// 支持日常校对（`.llmCorrection`）与改写与回复独立槽（`.llmAssist`）双密钥槽隔离，
/// 并在 `.llmAssist` 上提供旧槽 `rewrite_llm_api_key` 的幂等向前迁移。
enum KeychainStore {
    enum SecretSlot: String, Sendable {
        case llmCorrection = "llm_api_key"
        case llmAssist = "assist_llm_api_key"
    }

    private static let legacyAssistAccount = "rewrite_llm_api_key"
    private static let service = AppConstants.bundleIdentifier

    /// 进程内只读缓存：仅缓存 `.success` 结果（失败不缓存，便于 ACL 恢复后立即生效），
    /// 写入或删除成功时同步刷新，避免每次展开菜单栏或保存非 LLM 设置都在主线程同步 IPC 访问钥匙串。
    private final class MemoryCache: @unchecked Sendable {
        private let lock = NSLock()
        private var values: [SecretSlot: String] = [:]

        func get(_ slot: SecretSlot) -> String? {
            lock.lock()
            defer { lock.unlock() }
            return values[slot]
        }

        func set(_ value: String, for slot: SecretSlot) {
            lock.lock()
            values[slot] = value
            lock.unlock()
        }

        func remove(_ slot: SecretSlot) {
            lock.lock()
            values.removeValue(forKey: slot)
            lock.unlock()
        }
    }

    private static let cache = MemoryCache()

    /// 构造禁止交互弹窗的认证上下文（替代在 macOS 11 废弃的 `kSecUseAuthenticationUIFail`）。
    private static func nonInteractiveAuthContext() -> LAContext {
        let context = LAContext()
        context.interactionNotAllowed = true
        return context
    }

    enum KeychainReadError: Error, Equatable {
        case status(OSStatus)
        case malformedData
    }

    /// 纯逻辑幂等密钥槽迁移（可脱离真实 Keychain 单测）：
    /// 先读新槽；新槽不存在（返回空串）时读旧槽；读到非空值后写入新槽并回读逐字比对一致才删旧槽；
    /// 任一步失败保留旧槽不删、本次继续返回旧槽值，不弹窗、不清空。
    static func migrateSecret(
        readNew: () -> Result<String, KeychainReadError>,
        readLegacy: () -> Result<String, KeychainReadError>,
        writeNew: (String) -> Result<Void, KeychainSaveError>,
        deleteLegacy: () -> Void
    ) -> Result<String, KeychainReadError> {
        let newResult = readNew()
        switch newResult {
        case .success(let value) where !value.isEmpty:
            return .success(value)
        case .failure:
            return newResult
        case .success:
            break
        }

        let legacyResult = readLegacy()
        guard case .success(let rawLegacyKey) = legacyResult else {
            return legacyResult
        }
        let legacyKey = rawLegacyKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !legacyKey.isEmpty else {
            return legacyResult
        }

        switch writeNew(legacyKey) {
        case .failure:
            AppLog.app.warning("迁移独立密钥到 assist_llm_api_key 失败，保留旧槽并在本次运行继续使用旧密钥")
            return .success(legacyKey)
        case .success:
            break
        }

        if case .success(let verified) = readNew(),
           verified.trimmingCharacters(in: .whitespacesAndNewlines) == legacyKey {
            deleteLegacy()
            AppLog.app.info("已将独立密钥从旧槽位迁移到 assist_llm_api_key")
        } else {
            AppLog.app.warning("迁移独立密钥回读校验未通过，保留旧槽位不删除，本次继续使用旧密钥")
        }
        return .success(legacyKey)
    }

    private static func loadAccountResult(account: String) -> Result<String, KeychainReadError> {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
            kSecUseAuthenticationContext as String: nonInteractiveAuthContext(),
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound {
            return .success("")
        }
        guard status == errSecSuccess else {
            return .failure(.status(status))
        }
        guard let data = result as? Data, let key = String(data: data, encoding: .utf8) else {
            return .failure(.malformedData)
        }
        return .success(key)
    }

    static func loadAPIKeyResult(slot: SecretSlot) -> Result<String, KeychainReadError> {
        if let cached = cache.get(slot) {
            return .success(cached)
        }
        let result: Result<String, KeychainReadError>
        if slot == .llmAssist {
            result = migrateSecret(
                readNew: { loadAccountResult(account: SecretSlot.llmAssist.rawValue) },
                readLegacy: { loadAccountResult(account: legacyAssistAccount) },
                writeNew: { saveAccountResult($0, account: SecretSlot.llmAssist.rawValue) },
                deleteLegacy: { deleteAccountBestEffort(account: legacyAssistAccount) }
            )
        } else {
            result = loadAccountResult(account: slot.rawValue)
        }
        if case .success(let value) = result {
            cache.set(value, for: slot)
        }
        return result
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

    static func loadLLMAPIKey() -> String {
        loadAPIKey(slot: .llmCorrection)
    }

    enum KeychainSaveError: LocalizedError, Equatable {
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

    private static func deleteAccountBestEffort(account: String) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecUseAuthenticationContext as String: nonInteractiveAuthContext(),
        ]
        let status = SecItemDelete(query as CFDictionary)
        if status != errSecSuccess && status != errSecItemNotFound {
            AppLog.app.warning("清理旧 Keychain 槽位失败 (account=\(account, privacy: .public), OSStatus=\(status, privacy: .public))")
        }
    }

    private static func saveAccountResult(_ key: String, account: String) -> Result<Void, KeychainSaveError> {
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        let baseQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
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

    /// 传入空字符串会删除已保存的密钥；对于 `.llmAssist`，保存新密钥与清除密钥成功后均同步清理旧槽。
    static func saveAPIKeyResult(_ key: String, slot: SecretSlot) -> Result<Void, KeychainSaveError> {
        let result = saveAccountResult(key, account: slot.rawValue)
        if case .success = result {
            if slot == .llmAssist {
                deleteAccountBestEffort(account: legacyAssistAccount)
            }
            cache.set(key.trimmingCharacters(in: .whitespacesAndNewlines), for: slot)
        } else {
            cache.remove(slot)
        }
        return result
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

    @discardableResult
    static func saveLLMAPIKey(_ key: String) -> Bool {
        saveAPIKey(key, slot: .llmCorrection)
    }
}
