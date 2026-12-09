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

/// <summary>双密钥槽隔离（RW-2）：日常校对主槽与改写独立槽分别落盘并使用独立 DPAPI Entropy。</summary>
internal enum SecretSlot
{
    LlmCorrection,
    LlmRewrite,
}

/// <summary>
/// LLM API Key 存储：DPAPI（<see cref="ProtectedData"/>），当前用户范围加密后落盘为
/// <c>%APPDATA%\VoiceTyper\llm_api_key.dat</c> 或 <c>rewrite_llm_api_key.dat</c>。
/// </summary>
internal static class SecretStore
{
    private static readonly byte[] CorrectionEntropy = Encoding.UTF8.GetBytes("com.voicetyper.app.llm_api_key");
    private static readonly byte[] RewriteEntropy = Encoding.UTF8.GetBytes("com.voicetyper.app.rewrite_llm_api_key");

    private static (string FilePath, byte[] Entropy, string Label) SlotInfo(SecretSlot slot) => slot switch
    {
        SecretSlot.LlmRewrite => (AppConstants.RewriteSecretFilePath, RewriteEntropy, "rewrite_llm_api_key"),
        _ => (AppConstants.SecretFilePath, CorrectionEntropy, "llm_api_key"),
    };

    /// <summary>传入空字符串会删除指定槽位已保存的密钥。</summary>
    public static bool SaveApiKey(string apiKey, SecretSlot slot)
    {
        var (filePath, entropy, label) = SlotInfo(slot);
        try
        {
            Directory.CreateDirectory(AppConstants.ConfigDirectory);
            var trimmed = (apiKey ?? "").Trim();
            if (trimmed.Length == 0)
            {
                if (File.Exists(filePath)) File.Delete(filePath);
                return true;
            }

            var plain = Encoding.UTF8.GetBytes(trimmed);
            var protectedBytes = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            // 原子替换：先写临时文件再 File.Replace/Move，避免写一半崩溃留下截断的密钥文件（R2-4）。
            var tmp = filePath + ".tmp";
            File.WriteAllBytes(tmp, protectedBytes);
            if (File.Exists(filePath))
            {
                File.Replace(tmp, filePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, filePath);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("secret", $"保存 API Key 失败（slot={label}）", ex);
            return false;
        }
    }

    public static (SecretReadStatus Status, string ApiKey) LoadApiKeyResult(SecretSlot slot)
    {
        var (filePath, entropy, label) = SlotInfo(slot);
        try
        {
            if (!File.Exists(filePath)) return (SecretReadStatus.NotSaved, "");
            var protectedBytes = File.ReadAllBytes(filePath);
            var plain = ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
            return (SecretReadStatus.Ok, Encoding.UTF8.GetString(plain));
        }
        catch (Exception ex)
        {
            AppLog.Warn("secret", $"读取 API Key 失败（slot={label}，可能是跨用户/跨机器搬运的文件损坏）: {ex.Message}");
            return (SecretReadStatus.Failed, "");
        }
    }

    public static string LoadApiKey(SecretSlot slot) => LoadApiKeyResult(slot).ApiKey;

    /// <summary>向后兼容主密钥槽便捷入口。</summary>
    public static bool SaveLlmApiKey(string apiKey) => SaveApiKey(apiKey, SecretSlot.LlmCorrection);

    public static (SecretReadStatus Status, string ApiKey) LoadLlmApiKeyResult() => LoadApiKeyResult(SecretSlot.LlmCorrection);

    public static string LoadLlmApiKey() => LoadApiKey(SecretSlot.LlmCorrection);
}
