using System;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 测试分层。夹具在仓库里，缺失永远是失败。模型不在仓库里：日常套件跳过，
/// <c>VOICETYPER_REQUIRE_MODEL=1</c>（发版模型任务）记为失败，避免跳过被当成通过。
/// </summary>
internal static class TestRequirements
{
    public const string ModelCategory = "Model";
    public const string OptInCategory = "OptIn";

    public static bool ModelRequired =>
        string.Equals(Environment.GetEnvironmentVariable("VOICETYPER_REQUIRE_MODEL"), "1", StringComparison.Ordinal);

    public static void RequireModel(bool present, string message)
    {
        if (present) return;
        if (ModelRequired) Assert.Fail(message);
        Skip.If(true, message);
    }
}
