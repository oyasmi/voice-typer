using System;
using System.IO;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>首启引导的流程与试用状态（对应 macOS <c>OnboardingViewModelTests</c>）。</summary>
public class OnboardingModelTests
{
    /// <summary>OnFinish 会写完成记录；测试里不能碰用户真实的记录文件，所以先把 Model 走到「完成」前一步，
    /// 只在专门的用例里验证 Record（用临时路径）。</summary>
    private static OnboardingModel AtTrial()
    {
        var model = new OnboardingModel { Mic = MicProbeResult.Available, AsrState = AsrState.Ready };
        model.GoForward();
        model.GoForward();
        model.GoForward();
        model.GoForward();
        Assert.Equal(OnboardingStep.Trial, model.Step);
        return model;
    }

    [Fact]
    public void StepNavigation_GoesForwardAndBack_WithRefreshOnEachChange()
    {
        var model = new OnboardingModel();
        int refreshes = 0;
        model.OnRefreshStatus = () => refreshes++;

        Assert.False(model.CanGoBack);
        model.GoForward();
        Assert.Equal(OnboardingStep.Microphone, model.Step);
        Assert.True(model.CanGoBack);
        model.GoForward();
        Assert.Equal(OnboardingStep.Model, model.Step);
        model.GoForward();
        Assert.Equal(OnboardingStep.AiSetup, model.Step);
        Assert.False(model.HasValidAiConfigInput);
        Assert.True(model.AiEnableAssist);
        Assert.True(model.AiEnableCorrection);
        Assert.Equal(L10n.T("暂时跳过（先用本地离线听写）"), model.PrimaryActionTitle);

        model.GoForward();
        Assert.Equal(OnboardingStep.Trial, model.Step);
        model.GoBack();
        Assert.Equal(OnboardingStep.AiSetup, model.Step);
        Assert.Equal(5, refreshes);
    }

    [Fact]
    public void AiSetupStep_PresetsAndLoopbackEmptyKeyControlPrimaryAction()
    {
        var model = new OnboardingModel();
        model.GoForward(); // Microphone
        model.GoForward(); // Model
        model.GoForward(); // AiSetup
        Assert.Equal(OnboardingStep.AiSetup, model.Step);

        var deepSeek = VoiceTyper.Llm.LlmProviderPreset.All[1];
        model.ApplyAiPreset(deepSeek);
        Assert.Equal(deepSeek.BaseUrl, model.AiBaseUrl);
        Assert.Equal(deepSeek.RecommendedModel, model.AiModel);
        Assert.False(model.AiBaseUrlAllowsEmptyKey);
        Assert.False(model.HasValidAiConfigInput);

        model.AiApiKey = "sk-test";
        Assert.True(model.HasValidAiConfigInput);
        Assert.Equal(L10n.T("保存并下一步"), model.PrimaryActionTitle);

        // 本机 Ollama 回环允许留空 API Key
        model.AiApiKey = "";
        var ollama = VoiceTyper.Llm.LlmProviderPreset.All[4];
        model.ApplyAiPreset(ollama);
        Assert.True(model.AiBaseUrlAllowsEmptyKey);
        Assert.True(model.HasValidAiConfigInput);
        Assert.Equal(L10n.T("保存并下一步"), model.PrimaryActionTitle);

        var draft = model.BuildAiSetupDraft();
        Assert.Equal(ollama.BaseUrl, draft.BaseUrl);
        Assert.Equal(ollama.RecommendedModel, draft.Model);
        Assert.Equal("", draft.ApiKey);
        Assert.True(draft.EnableAssist);
        Assert.True(draft.EnableCorrection);
    }

    [Fact]
    public void CanRunTrial_RequiresMicAndModel()
    {
        var model = new OnboardingModel { Mic = MicProbeResult.Available, AsrState = AsrState.Ready };
        Assert.True(model.CanRunTrial);
        Assert.Null(model.TrialBlockingHint);

        model.Mic = MicProbeResult.AccessDenied;
        Assert.False(model.CanRunTrial);
        Assert.Contains("麦克风", model.TrialBlockingHint);

        model.Mic = MicProbeResult.Available;
        model.AsrState = AsrState.ModelMissing;
        Assert.Contains("模型", model.TrialBlockingHint);

        model.AsrState = AsrState.SuspendedForIdle; // 空闲卸载后仍算就绪
        Assert.True(model.CanRunTrial);
    }

    [Fact]
    public void Events_OutsideTrialStep_DoNotPolluteTrialState()
    {
        var model = new OnboardingModel();
        Assert.False(model.Handle(new OnboardingDictationEvent.RecordingStarted()));
        Assert.Equal(OnboardingTrialKind.Idle, model.Trial.Kind);
    }

    [Fact]
    public void HappyPath_RecordingRecognizingSucceeded()
    {
        var model = AtTrial();
        model.HotkeyMode = HotkeyMode.Hold;

        Assert.True(model.Handle(new OnboardingDictationEvent.RecordingStarted()));
        Assert.Equal(OnboardingTrialKind.Recording, model.Trial.Kind);
        Assert.Contains("松开热键", model.TrialSummary!.Value.Detail);

        Assert.True(model.Handle(new OnboardingDictationEvent.Recognizing()));
        Assert.True(model.Handle(new OnboardingDictationEvent.Inserted("你好世界")));
        Assert.Equal(OnboardingTrialKind.Succeeded, model.Trial.Kind);
        Assert.Contains("你好世界", model.TrialSummary!.Value.Detail);
    }

    [Fact]
    public void EmptyResult_DistinguishesSilenceFromUnrecognizable()
    {
        var silent = AtTrial();
        silent.Handle(new OnboardingDictationEvent.RecordingStarted());
        silent.Handle(new OnboardingDictationEvent.Level(0.0005f));
        silent.Handle(new OnboardingDictationEvent.EmptyResult());
        Assert.Equal(OnboardingTrialKind.NoSpeech, silent.Trial.Kind);

        var loud = AtTrial();
        loud.Handle(new OnboardingDictationEvent.RecordingStarted());
        loud.Handle(new OnboardingDictationEvent.Level(0.05f));
        loud.Handle(new OnboardingDictationEvent.EmptyResult());
        Assert.Equal(OnboardingTrialKind.Failed, loud.Trial.Kind);
    }

    [Fact]
    public void LevelsOutsideRecording_AreIgnored()
    {
        var model = AtTrial();
        Assert.False(model.Handle(new OnboardingDictationEvent.Level(0.5f)));
        model.Handle(new OnboardingDictationEvent.RecordingStarted());
        Assert.False(model.Handle(new OnboardingDictationEvent.Level(0.5f))); // 电平不改变可见状态，只累计峰值
    }

    [Fact]
    public void CancelledFailedAndBlocked_AreReflected()
    {
        var model = AtTrial();
        model.Handle(new OnboardingDictationEvent.Cancelled());
        Assert.Equal(OnboardingTrialKind.Cancelled, model.Trial.Kind);
        model.Handle(new OnboardingDictationEvent.Failed("boom"));
        Assert.Equal("boom", model.TrialSummary!.Value.Detail);
        model.Handle(new OnboardingDictationEvent.Blocked("模型下载中"));
        Assert.Equal(OnboardingTrialKind.Blocked, model.Trial.Kind);
    }

    [Fact]
    public void ChangingStep_ResetsTrial()
    {
        var model = AtTrial();
        model.Handle(new OnboardingDictationEvent.Inserted("好"));
        model.GoBack();
        model.GoForward();
        Assert.Equal(OnboardingTrialKind.Idle, model.Trial.Kind);
    }

    [Fact]
    public void Record_PersistsCompletion_ToTheGivenPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"voicetyper-onb-{Guid.NewGuid():N}", "onboarding.txt");
        try
        {
            Assert.False(OnboardingRecord.IsCompleted(path));
            OnboardingRecord.MarkCompleted(path);
            Assert.True(OnboardingRecord.IsCompleted(path));

            // 将来流程版本升级：旧记录不再算完成。
            File.WriteAllText(path, (OnboardingRecord.CurrentFlowVersion - 1).ToString());
            Assert.False(OnboardingRecord.IsCompleted(path));
            File.WriteAllText(path, "garbage");
            Assert.False(OnboardingRecord.IsCompleted(path));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    // ─── × 关闭计数：连续关掉三次视为"别再弹" ────────────────────

    [Fact]
    public void Dismissal_CountsRoundTrips_AndResets()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"voicetyper-onb-{Guid.NewGuid():N}");
        var dismissalPath = Path.Combine(dir, "onboarding-dismissed.txt");
        try
        {
            Assert.Equal(0, OnboardingRecord.CountDismissals(dismissalPath));

            Assert.Equal(1, OnboardingRecord.MarkDismissed(dismissalPath));
            Assert.Equal(2, OnboardingRecord.MarkDismissed(dismissalPath));
            Assert.Equal(2, OnboardingRecord.CountDismissals(dismissalPath));
            Assert.True(OnboardingRecord.MarkDismissed(dismissalPath) >= OnboardingRecord.AutoCompleteAfterDismissals);

            OnboardingRecord.ResetDismissals(dismissalPath);
            Assert.Equal(0, OnboardingRecord.CountDismissals(dismissalPath));

            // 损坏 / 垃圾内容按 0 计，不抛异常。
            Directory.CreateDirectory(dir);
            File.WriteAllText(dismissalPath, "garbage");
            Assert.Equal(0, OnboardingRecord.CountDismissals(dismissalPath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}

public class MicPermissionProbeTests
{
    [Fact]
    public void DigitalSilence_IsReportedAsSilent()
    {
        // Windows 在「让桌面应用访问你的麦克风」关闭时不让打开失败，而是悄悄送零。
        Assert.Equal(MicProbeResult.Silent, MicPermissionProbe.Classify(callbackCount: 20, peakLevel: 0f));
    }

    [Fact]
    public void AnyNoise_MeansTheMicrophoneWorks()
    {
        Assert.Equal(MicProbeResult.Available, MicPermissionProbe.Classify(20, 0.0002f));
    }

    [Fact]
    public void TooFewCallbacks_IsNotEnoughEvidence()
    {
        Assert.Equal(MicProbeResult.Available, MicPermissionProbe.Classify(0, 0f));
        Assert.Equal(MicProbeResult.Available, MicPermissionProbe.Classify(MicPermissionProbe.MinimumCallbacks - 1, 0f));
    }

    [Fact]
    public void Silent_DoesNotBlockTheTrialStep()
    {
        // 少数带降噪门的虚拟 / USB 麦克风空闲时也输出全零，不能因此把用户挡在「试一试」之外。
        var model = new OnboardingModel { Mic = MicProbeResult.Silent, AsrState = VoiceTyper.Asr.AsrState.Ready };
        Assert.True(model.CanRunTrial);
    }
}
