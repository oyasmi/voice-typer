using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using VoiceTyper.Support;

namespace VoiceTyper.Core;

/// <summary>
/// 读取 API Key 的结果分类。区分"从未保存过"（<see cref="NotSaved"/>，正常状态，不是错误）
/// 与真正的读取失败（<see cref="Failed"/>，例如 DPAPI 解密失败——常见于配置目录被跨用户/
/// 跨机器搬运）。
/// </summary>
internal enum SecretReadStatus { Ok, NotSaved, Failed }

/// <summary>双密钥槽隔离：日常校对主槽与改写与回复独立槽分别落盘并使用独立 DPAPI Entropy。</summary>
internal enum SecretSlot
{
    LlmCorrection,
    LlmAssist,
}

/// <summary>
/// LLM API Key 存储：DPAPI（<see cref="ProtectedData"/>），当前用户范围加密后落盘为
/// <c>%APPDATA%\VoiceTyper\llm_api_key.dat</c> 或 <c>assist_llm_api_key.dat</c>（并支持从旧槽
/// <c>rewrite_llm_api_key.dat</c> 幂等向前迁移）。
/// </summary>
internal static class SecretStore
{
    private static readonly byte[] CorrectionEntropy = Encoding.UTF8.GetBytes("com.voicetyper.app.llm_api_key");
    private static readonly byte[] AssistEntropy = Encoding.UTF8.GetBytes("com.voicetyper.app.assist_llm_api_key");
    private static readonly byte[] LegacyRewriteEntropy = Encoding.UTF8.GetBytes("com.voicetyper.app.rewrite_llm_api_key");

    private static (string FilePath, byte[] Entropy, string Label) SlotInfo(SecretSlot slot) => slot switch
    {
        SecretSlot.LlmAssist => (AppConstants.AssistSecretFilePath, AssistEntropy, "assist_llm_api_key"),
        _ => (AppConstants.SecretFilePath, CorrectionEntropy, "llm_api_key"),
    };

    /// <summary>
    /// 传入空字符串会删除指定槽位已保存的密钥。
    /// 对于 <see cref="SecretSlot.LlmAssist"/>，保存新密钥或清除密钥成功后均同步清理旧槽
    /// <c>rewrite_llm_api_key.dat</c>，防止日后清空新槽时旧密钥“复活”。
    /// </summary>
    public static bool SaveApiKey(string apiKey, SecretSlot slot)
    {
        var (filePath, entropy, label) = SlotInfo(slot);
        var ok = SaveToPath(apiKey, filePath, entropy, label);
        if (ok && slot == SecretSlot.LlmAssist)
        {
            TryDeleteLegacyFile(AppConstants.LegacyRewriteSecretFilePath);
        }
        return ok;
    }

    public static (SecretReadStatus Status, string ApiKey) LoadApiKeyResult(SecretSlot slot)
    {
        var (filePath, entropy, label) = SlotInfo(slot);
        if (slot != SecretSlot.LlmAssist)
        {
            return LoadFromPath(filePath, entropy, label);
        }
        return MigrateSecretCore(
            readNew: () => LoadFromPath(filePath, entropy, label),
            readLegacy: () => LoadFromPath(AppConstants.LegacyRewriteSecretFilePath, LegacyRewriteEntropy, "rewrite_llm_api_key"),
            writeNew: value => SaveToPath(value, filePath, entropy, label),
            deleteLegacy: () => TryDeleteLegacyFile(AppConstants.LegacyRewriteSecretFilePath));
    }

    /// <summary>
    /// 纯逻辑幂等密钥槽向前迁移（可脱离真实 DPAPI 单测）：
    /// 先读新槽；新槽未保存时读旧槽；读到非空值后写入新槽并回读逐字节比对一致才删旧槽；
    /// 任一步失败保留旧槽并直接返回旧槽密钥供本次运行，不弹窗、不丢数据。
    /// </summary>
    internal static (SecretReadStatus Status, string ApiKey) MigrateSecretCore(
        Func<(SecretReadStatus Status, string ApiKey)> readNew,
        Func<(SecretReadStatus Status, string ApiKey)> readLegacy,
        Func<string, bool> writeNew,
        Action deleteLegacy)
    {
        var newResult = readNew();
        if (newResult.Status != SecretReadStatus.NotSaved)
        {
            return newResult;
        }

        var legacyResult = readLegacy();
        var legacyKey = (legacyResult.ApiKey ?? "").Trim();
        if (legacyResult.Status != SecretReadStatus.Ok || legacyKey.Length == 0)
        {
            return legacyResult;
        }

        if (!writeNew(legacyKey))
        {
            AppLog.Warn("secret", "迁移独立密钥到新槽位失败，本次继续使用旧槽位密钥，下次启动重试");
            return (SecretReadStatus.Ok, legacyKey);
        }

        var verified = readNew();
        if (verified.Status != SecretReadStatus.Ok || !string.Equals((verified.ApiKey ?? "").Trim(), legacyKey, StringComparison.Ordinal))
        {
            AppLog.Warn("secret", "迁移独立密钥回读校验未通过，保留旧槽位不删除，本次继续使用旧槽位密钥");
            return (SecretReadStatus.Ok, legacyKey);
        }

        deleteLegacy();
        AppLog.Info("secret", "已将独立密钥从旧槽位迁移到 assist_llm_api_key");
        return (SecretReadStatus.Ok, legacyKey);
    }

    private static bool SaveToPath(string apiKey, string filePath, byte[] entropy, string label)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var trimmed = (apiKey ?? "").Trim();
            if (trimmed.Length == 0)
            {
                if (File.Exists(filePath)) File.Delete(filePath);
                return true;
            }

            var plain = Encoding.UTF8.GetBytes(trimmed);
            byte[] protectedBytes;
            try
            {
                protectedBytes = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
            // 原子替换：先写唯一临时文件再 File.Replace/Move，避免写一半崩溃留下截断的密钥文件。
            var tmp = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmp, protectedBytes);
                if (File.Exists(filePath))
                {
                    File.Replace(tmp, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, filePath);
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败忽略 */ }
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("secret", $"保存 API Key 失败（slot={label}）", ex);
            return false;
        }
    }

    private static (SecretReadStatus Status, string ApiKey) LoadFromPath(string filePath, byte[] entropy, string label)
    {
        try
        {
            if (!File.Exists(filePath)) return (SecretReadStatus.NotSaved, "");
            var protectedBytes = File.ReadAllBytes(filePath);
            var plain = ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
            try
            {
                return (SecretReadStatus.Ok, Encoding.UTF8.GetString(plain));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("secret", $"读取 API Key 失败（slot={label}，可能是跨用户/跨机器搬运的文件损坏）: {ex.Message}");
            return (SecretReadStatus.Failed, "");
        }
    }

    private static void TryDeleteLegacyFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn("secret", $"清理旧密钥槽文件失败，下次重试: {ex.Message}");
        }
    }

    public static string LoadApiKey(SecretSlot slot) => LoadApiKeyResult(slot).ApiKey;

    /// <summary>向后兼容主密钥槽便捷入口。</summary>
    public static bool SaveLlmApiKey(string apiKey) => SaveApiKey(apiKey, SecretSlot.LlmCorrection);

    public static (SecretReadStatus Status, string ApiKey) LoadLlmApiKeyResult() => LoadApiKeyResult(SecretSlot.LlmCorrection);

    public static string LoadLlmApiKey() => LoadApiKey(SecretSlot.LlmCorrection);
}
