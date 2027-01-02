using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using VoiceTyper.Asr;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Services;
using VoiceTyper.Support;
using VoiceTyper.UI;

namespace VoiceTyper.App;

/// <summary>
/// 中央调度器。负责装配、生命周期、配置变更处理、模型下载编排。
/// C# 对应 <c>macos/Sources/VoiceTyper/App/AppCoordinator.swift</c>，并结合 Windows 托盘/HUD 装配骨架。
///
/// 与两者的关键差异：Windows 没有 macOS TCC 式的强制权限门（无法阻止热键监听），
/// 也没有 Windows 原生的"申请麦克风权限"API——麦克风可用性只能靠实际尝试打开设备判断
/// （见 <see cref="MicPermissionProbe"/>），且探测结果不阻塞 Idle：热键监听不需要麦克风，
/// 只有实际录音时才会暴露权限问题（<see cref="VoiceTyperController"/> 已处理该失败路径）。
/// 唯一的硬门槛是本地识别模型是否就绪，由 <see cref="AsrService.State"/> 驱动。
///
/// 所有公共方法必须在 UI 线程调用。
/// </summary>
internal sealed class AppCoordinator : IDisposable
{
    private readonly ConfigStore _configStore = new(defaultInterfaceLanguage: L10n.Current);
    private readonly bool _openOnboardingOnStart;
    private bool _restartingForLanguage;
    private readonly TrayController _tray = new();
    private readonly AsrService _asrService = new();
    /// <summary>应用级唯一的剪贴板插入服务：控制器重建时只是借用它，剪贴板恢复状态不随控制器丢失。</summary>
    private readonly TextInsertionService _textInsertion = new();
    /// <summary>独立本机校对效果诊断记录器；默认关闭，不创建文件。</summary>
    private readonly CorrectionTraceLogger _traceLogger = new();

    /// <summary>设置页 / 引导页的「测试麦克风」。懒创建；听写开始、锁屏 / 睡眠、退出时都会停掉。</summary>
    private MicLevelTest? _micTest;
    private RecordingHud? _hud;
    private ResultCardForm? _resultCard;
    private SetupForm? _setupForm;
    private OnboardingForm? _onboardingForm;
    private RecognitionHistoryForm? _recognitionHistoryForm;
    private OnboardingModel? _onboarding;
    private VoiceTyperController? _controller;
    /// <summary>是否有一次听写正在进行。破坏性操作的门禁依据：显示状态（<see cref="_currentState"/>）
    /// 会被错误提示等覆盖，不能当作事实源。</summary>
    private bool IsDictating => _controller?.HasActiveDictation == true;
    /// <summary>最近的最终识别文本，供托盘复制与历史窗口使用。不落盘、不进日志。</summary>
    private readonly RecognitionHistory _recognitionHistory = new();
    /// <summary>最近 20 次听写的精简耗时，供设置页诊断。只在内存里，只含数字与枚举。</summary>
    private readonly DictationHistory _history = new();
    /// <summary>本次听写成功插入时附带的 HUD 副标题（纠错回落说明）；在 Idle 分支消费一次。</summary>
    private string? _pendingSuccessNote;
    /// <summary>当前活跃会话的意图，用于 HUD 紫光主题与收尾文案匹配。</summary>
    private VoiceTyperController.SessionIntent _activeIntent = new VoiceTyperController.SessionIntent.Dictate();

    private AppConfig _config = new();
    /// <summary>配置或密钥变化时递增；二次打开设置窗口若版本号一致则跳过全量 LoadEditableContent。</summary>
    private int _configGeneration;
    private int _setupFormLoadedGeneration = -1;
    /// <summary>两个 DPAPI 密钥槽的进程内缓存，避免每次打开设置窗或右键托盘菜单在 UI 线程重复读盘解密。</summary>
    private (SecretReadStatus Status, string ApiKey)? _cachedCorrApiKey;
    private (SecretReadStatus Status, string ApiKey)? _cachedAssistApiKey;
    /// <summary>托盘菜单「改写与回复」快捷开关所需的配置就绪态缓存，避免每次右键菜单同步读磁盘与 DPAPI。</summary>
    private bool _assistConfiguredCache;
    private AppStateInfo _currentState = AppStateInfo.Booting;
    private MicProbeResult _micProbe = MicProbeResult.Unknown;
    /// <summary>最近一次探测失败的详情（真实异常消息与 HRESULT），来自 <see cref="MicPermissionProbe"/>。</summary>
    private string? _micProbeDetail;
    private bool _userOpenedSetup;
    /// <summary>用户是否已从托盘菜单主动暂停听写。暂停时不监听热键。</summary>
    private bool _isPaused;
    /// <summary>听写进行中点了「暂停听写」：等这一段收尾（<see cref="VoiceTyperController.MetricsReported"/>）再暂停，
    /// 不打断用户正在说、正在识别或纠错的内容。</summary>
    private bool _pauseRequested;

    /// <summary>已经"强制弹窗"过的理由。每个理由在一次未就绪期内只抢一次焦点，
    /// 避免状态重评估（例如取消下载后）反复把设置窗口推到最前面。恢复就绪时清空
    /// （见 <see cref="ActivateReadyState"/>），这样"就绪 → 又不就绪"仍会再次提醒。</summary>
    private readonly HashSet<ForcedPresentation> _forcedPresentations = new();
    private enum ForcedPresentation { Permissions, Model }

    /// <summary>模型下载与失败后的自动重试；下载态与说明文案以它为准。</summary>
    private readonly ModelDownloadOrchestrator _download;
    /// <summary>未就绪时按热键会把设置窗口摆到面前；连按只在窗口期内做一次，避免反复抢焦点。</summary>
    private long _lastBlockedGuidanceTicks;
    private static readonly TimeSpan BlockedGuidanceThrottle = TimeSpan.FromSeconds(5);
    /// <summary>单独修饰键热键下浮窗延迟出现，避免 Ctrl+点击这类组合用法让浮窗一闪。</summary>
    private System.Windows.Forms.Timer? _hudShowTimer;
    /// <summary>本次听写的麦克风是否已经出声（<see cref="VoiceTyperController.MicrophoneReady"/>）。
    /// 防闪烁延迟到点时据此决定显示"麦克风启动中"还是直接"录音中"。</summary>
    private bool _microphoneReady;
    /// <summary>每个进程对缺失模型至少自动尝试一次，同一进程内失败后不无限重试。
    /// 下次启动会再自动尝试，并复用 <see cref="ModelDownloader"/> 已保存的断点数据。</summary>
    private bool _hasAttemptedAutomaticModelDownload;
    /// <summary>听写流程内的一次性错误（识别失败/插入失败/焦点变化）超时自愈到 Idle，
    /// 使托盘状态与 HUD（2.5s 自动隐藏）同步回落，避免一直停留在红色错误态直到下一次听写。</summary>
    private System.Windows.Forms.Timer? _dictationErrorRecoveryTimer;
    private bool _needsResumeReinstallAfterDictation;
    private System.Windows.Forms.Timer? _resumeReinstallDebounce;
    private bool _isCheckingForUpdates;
    private bool _pendingSuccessShowsWhenHidden;
    private int _holdEscHintRemaining = 5;
    private IReadOnlyList<(string Id, string Name)> _cachedInputDevices = Array.Empty<(string, string)>();
    private long _lastTrayDeviceRefreshTicks;

    public AppCoordinator(bool openOnboardingOnStart = false)
    {
        _openOnboardingOnStart = openOnboardingOnStart;
        _tray.OnOpenSetup = () => OpenSetup();
        _tray.OnQuit = RequestQuit;
        _tray.OnTogglePause = TogglePause;
        _tray.OnCopyLastResult = CopyLastResult;
        _tray.OnOpenRecognitionHistory = OpenRecognitionHistory;
        _tray.OnOpenOnboarding = PresentOnboarding;
        _tray.OnCheckForUpdates = () => _ = CheckForUpdatesAsync();
        _tray.CurrentSettings = () => _config;
        _tray.CanChangeSettings = () => !IsDictating && _setupForm?.HasUnsavedChanges != true;
        _tray.OnChangeLanguage = language => ApplyQuickSetting(draft => draft.Asr.LanguageValue = language);
        _tray.OnChangeInput = policy => ApplyQuickSetting(draft => draft.Audio.InputDevice = policy);
        _tray.GetCachedInputDevices = () => _cachedInputDevices;
        _tray.OnRefreshInputDevices = RefreshTrayInputDevicesAsync;
        _tray.IsLlmConfigured = IsLlmConfiguredForQuickToggle;
        _tray.OnChangeCorrection = enabled =>
        {
            if (enabled && !IsLlmConfiguredForQuickToggle())
            {
                OpenSetup(SetupTab.Correction);
                return;
            }
            ApplyQuickSetting(draft => draft.Llm.Enabled = enabled);
        };
        _tray.IsAssistConfigured = IsAssistConfiguredForQuickToggle;
        _tray.OnChangeAssist = enabled =>
        {
            if (enabled && !IsAssistConfiguredForQuickToggle())
            {
                OpenSetup(SetupTab.Assist);
                return;
            }
            ApplyQuickSetting(draft => draft.Assist.Enabled = enabled);
        };

        _asrService.OnStateChange = OnAsrStateChanged;
        _asrService.OnVocabularyReport = report => _setupForm?.UpdateVocabularyReport(report);

        _download = new ModelDownloadOrchestrator(shouldRetry: () => _asrService.State == AsrState.ModelMissing)
        {
            Changed = OnDownloadChanged,
            Completed = () => _ = FinishModelDownloadAsync(),
            // 用户主动取消：回到「需要下载」原地重试，而不是显示为红色失败态。
            Cancelled = ReevaluateReadiness,
            Failed = OnDownloadFailed,
        };
    }

    // ─── 锁屏 / 睡眠 / 会话切换 ───────────────────────────────

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case Microsoft.Win32.SessionSwitchReason.SessionLock:
            case Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect:
            case Microsoft.Win32.SessionSwitchReason.RemoteDisconnect:
                UiDispatcher.PostAsync(HandleSystemInterruption);
                break;
            case Microsoft.Win32.SessionSwitchReason.SessionUnlock:
            case Microsoft.Win32.SessionSwitchReason.ConsoleConnect:
            case Microsoft.Win32.SessionSwitchReason.RemoteConnect:
                UiDispatcher.PostAsync(HandleSystemResumed);
                break;
        }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend) UiDispatcher.PostAsync(HandleSystemInterruption);
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume) UiDispatcher.PostAsync(HandleSystemResumed);
    }

    private void HandleSystemInterruption()
    {
        _isSystemInterrupted = true;
        _needsResumeReinstallAfterDictation = false;
        CancelResumeDebounce();
        CancelInFlightMicProbe();
        _setupForm?.SetSystemInterrupted(true);
        StopMicTest();
        _controller?.HandleSystemInterruption();
    }

    private void HandleSystemResumed()
    {
        _isSystemInterrupted = false;
        _setupForm?.SetSystemInterrupted(false);
        // 唤醒/解锁往往在数十毫秒内连续触发 SessionUnlock + ConsoleConnect + PowerResume；
        // 350ms 尾沿防抖合并为单次低级钩子重建与设备缓存作废，避免短时抖动。
        CancelResumeDebounce();
        var timer = new System.Windows.Forms.Timer { Interval = 350 };
        timer.Tick += (_, _) =>
        {
            CancelResumeDebounce();
            if (_isSystemInterrupted) return;
            if (IsDictating)
            {
                _needsResumeReinstallAfterDictation = true;
                return;
            }
            _needsResumeReinstallAfterDictation = false;
            _controller?.HandleSystemResumed();
            SyncResultCardKeyState();
        };
        _resumeReinstallDebounce = timer;
        timer.Start();
    }

    private void SyncResultCardKeyState()
    {
        if (_controller is null) return;
        if (_resultCard is { IsCardVisible: true } card)
        {
            _controller.SetResultCardKeyState(true, card.IsEnterArmed, card.IsCopied);
        }
        else
        {
            _controller.SetResultCardKeyState(false, false);
        }
    }

    private void CancelResumeDebounce()
    {
        if (_resumeReinstallDebounce is not { } timer) return;
        _resumeReinstallDebounce = null;
        timer.Stop();
        timer.Dispose();
    }

    /// <summary>
    /// ASR 状态变化的统一入口。<see cref="AsrService"/> 在自己的方法中途同步触发状态变化，而重评估本身又会调用
    /// <see cref="AsrService"/>（预加载 / 确认模型文件）——同步处理会让重评估重入，外层随后用过期的判定覆盖内层结果；
    /// 重评估抛出的异常也会被算到引擎头上。所以一律投递到 UI 线程稍后执行，异常由 <see cref="UiDispatcher"/> 记录。
    /// </summary>
    private void OnAsrStateChanged(AsrState state) => UiDispatcher.PostAsync(ReevaluateReadiness);

    public void Start()
    {
        try
        {
            ReloadConfigurationFromDisk();
        }
        catch (Exception ex)
        {
            AppLog.Error("coordinator", "加载配置失败", ex);
            _currentState = AppStateInfo.ErrorWith(L10n.T("配置加载失败"));
            UpdateTray();
            return;
        }

        UpdateTray();
        _asrService.UpdateConfig(_config.Asr);
        _asrService.UpdateVocabulary(_config.Vocabulary);

        // 订阅在 Start 里、退订在 Dispose 里；这两个事件由系统在专用线程上触发，处理一律转回 UI 线程。
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // 首启引导：没走完就先带用户走完，否则热键第一次"按了没反应"时用户无从判断缺了什么。
        var onboardingCompleted = OnboardingRecord.IsCompleted();
        if (!onboardingCompleted || _openOnboardingOnStart) PresentOnboarding();

        // 权限与模型是两条互不依赖的准备线：麦克风探测要听半秒钟，模型准备不必等它。
        PrepareEngineForLaunch();
        // 投递而不是直接调用：启动阶段的重评估失败只记录，不让整个应用起不来。
        UiDispatcher.PostAsync(ReevaluateReadiness);
        // 探测要真的打开一次麦克风：系统托盘的"麦克风使用中"指示会闪一下，"隐私 → 麦克风"里也会留下记录。
        // 引导已走完的用户开机不重复探测（真正听写时的失败有明确提示），仅在打开设置页
        // 或引导页时按需探测（见 ProbeMicrophoneIfUnknown）。
        if (!onboardingCompleted) ProbeMicrophone(isFirstProbe: true);
    }

    public void Dispose()
    {
        _dictationErrorRecoveryTimer?.Stop();
        _dictationErrorRecoveryTimer?.Dispose();
        CancelResumeDebounce();
        CancelInFlightMicProbe();
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _micTest?.Dispose();
        _hudShowTimer?.Stop();
        _hudShowTimer?.Dispose();
        _download.Dispose();
        _controller?.Dispose();
        _textInsertion.FlushPendingRestore();
        _hud?.Dispose();
        _resultCard?.Dispose();
        _setupForm?.Dispose();
        _onboardingForm?.Dispose();
        _recognitionHistoryForm?.Dispose();
        _tray.Dispose();
        _asrService.Dispose();
    }

    // ─── 配置 ──────────────────────────────────────────────────

    private void ReloadConfigurationFromDisk(bool applyLanguage = true)
    {
        _config = _configStore.LoadOrCreate(out var brokenConfigBackup);
        _traceLogger.UpdatePath(_config.Llm.TraceLogPath);
        // 仅在进程启动时更新 L10n.Current，运行期重载保持重启后生效，避免窗口中英混排。
        if (applyLanguage)
        {
            L10n.Apply(_config.UI.InterfaceLanguageValue);
        }
        if (brokenConfigBackup is not null)
        {
            // 用户手改出错的配置被默认值顶替了：必须让他知道，否则下次在设置页保存就会覆盖掉原来的设置。
            _tray.ShowBalloonTip(L10n.T("配置文件无法解析"),
                L10n.F("已暂时改用默认设置，原文件已另存为 {0}。", System.IO.Path.GetFileName(brokenConfigBackup)),
                ToolTipIcon.Warning);
        }
        // HUD 是长生命周期组件：配置变更就地生效、不重建实例，避免保存非 UI 配置
        // （例如改热键）时丢弃窗口句柄与几何状态。界面语言文案在每次 Show*() 调用时
        // 通过 L10n.T 现取，不需要重建实例就能反映语言变化。
        if (_hud is null)
        {
            _hud = new RecordingHud(_config.UI);
            // 浮窗真正画到屏幕上的时刻并入本次听写的耗时摘要（控制器可能被重建，按当前实例转发）。
            _hud.ProgressPainted = (ready, timestamp) => _controller?.NoteHudPainted(ready, timestamp);
            _resultCard = new ResultCardForm(_config.UI);
            _resultCard.OnDismissRequested = _ => _controller?.NotifyResultCardDismissed();
            _resultCard.OnCopyRequested = text => _textInsertion.CopyToClipboard(text);
            _resultCard.OnCopiedStateChanged = copied =>
            {
                if (_resultCard is { IsCardVisible: true } card)
                {
                    _controller?.SetResultCardKeyState(true, card.IsEnterArmed, copied);
                }
            };
        }
        else
        {
            _hud.ApplyConfig(_config.UI);
            _resultCard?.ApplyConfig(_config.UI);
        }
        RefreshAssistConfiguredCache();
        _configGeneration++;
    }

    private (SecretReadStatus Status, string ApiKey) LoadCachedApiKey(SecretSlot slot)
    {
        if (slot == SecretSlot.LlmCorrection)
        {
            return _cachedCorrApiKey ??= SecretStore.LoadApiKeyResult(SecretSlot.LlmCorrection);
        }
        return _cachedAssistApiKey ??= SecretStore.LoadApiKeyResult(SecretSlot.LlmAssist);
    }

    private void RefreshAssistConfiguredCache()
    {
        var (corrStatus, corrKey) = LoadCachedApiKey(SecretSlot.LlmCorrection);
        var (rwStatus, rwKey) = LoadCachedApiKey(SecretSlot.LlmAssist);
        var resolved = AssistLlmResolver.Resolve(
            _config.Llm,
            corrStatus == SecretReadStatus.Ok ? corrKey : "",
            _config.Assist,
            rwStatus == SecretReadStatus.Ok ? rwKey : "");
        _assistConfiguredCache = resolved.IsOk;
    }

    private bool IsAssistConfiguredForQuickToggle() => _assistConfiguredCache;

    /// <summary>
    /// 设置窗口统一保存的单一事务：先做全部校验、先判断当前是否允许应用，<b>通过之后</b>再
    /// 依次写密钥和配置。任一步失败给出准确的分状态提示（密钥写失败 / 配置写失败 / 活跃听写拒绝），
    /// 不出现"密钥已落盘但提示保存失败"，也不出现"只改密钥后实际听写仍用旧密钥"
    /// （密钥变化被当作显式更新信号，走控制器重建路径，让新密钥立即在下次听写生效）。
    /// </summary>
    private void SaveRecognition(AppConfig draft, string? newApiKey, string? newAssistApiKey = null)
    {
        if (draft.Llm.Enabled)
        {
            var endpoint = LlmEndpoint.Resolve(draft.Llm.BaseUrl);
            if (endpoint.Url is null) throw new InvalidOperationException(endpoint.ErrorMessage);
            if (string.IsNullOrWhiteSpace(draft.Llm.Model))
                throw new InvalidOperationException(L10n.T("启用智能校对时必须填写模型名称。"));
        }
        else if (!string.IsNullOrWhiteSpace(draft.Llm.BaseUrl))
        {
            var endpoint = LlmEndpoint.Resolve(draft.Llm.BaseUrl);
            if (endpoint.Url is null) throw new InvalidOperationException(endpoint.ErrorMessage);
        }
        if (draft.Assist.Enabled)
        {
            if (draft.Assist.TriggerValue == AssistTrigger.DedicatedHotkey)
            {
                if (!HotkeyService.IsSupportedKey(draft.Assist.Hotkey.Key)
                    || (!ModifierHotkeys.IsModifierOnlyKey(draft.Assist.Hotkey.Key) && draft.Assist.Hotkey.Modifiers.Count == 0))
                {
                    throw new InvalidOperationException(L10n.T("请为改写与回复设置有效的专属快捷键；组合键至少需要一个修饰键。"));
                }
                if (draft.Assist.Hotkey.ConflictsWith(draft.Hotkey))
                {
                    throw new InvalidOperationException(
                        L10n.F("独立热键不能与主听写热键（{0}）冲突。", draft.Hotkey.DisplayString));
                }
            }
            var (corrStatus, existingCorrKey) = LoadCachedApiKey(SecretSlot.LlmCorrection);
            var (rwStatus, existingRwKey) = LoadCachedApiKey(SecretSlot.LlmAssist);
            var effectiveCorrKey = newApiKey ?? (corrStatus == SecretReadStatus.Ok ? existingCorrKey : "");
            var effectiveRwKey = newAssistApiKey ?? (rwStatus == SecretReadStatus.Ok ? existingRwKey : "");
            var resolvedAssist = AssistLlmResolver.Resolve(draft.Llm, effectiveCorrKey, draft.Assist, effectiveRwKey);
            if (!resolvedAssist.IsOk)
            {
                throw new InvalidOperationException(AssistConfigIssueMessage(resolvedAssist, draft.Assist.LlmSourceValue));
            }
        }
        else if (draft.Assist.LlmSourceValue == AssistLlmSource.Custom && !string.IsNullOrWhiteSpace(draft.Assist.Llm.BaseUrl))
        {
            var endpoint = LlmEndpoint.Resolve(draft.Assist.Llm.BaseUrl);
            if (endpoint.Url is null) throw new InvalidOperationException(endpoint.ErrorMessage);
        }

        bool keyChanged = newApiKey is not null;
        bool assistKeyChanged = newAssistApiKey is not null;
        bool audioDeviceChanged = !string.Equals(_config.Audio.InputDevice, draft.Audio.InputDevice, StringComparison.Ordinal);
        var scope = ConfigUpdatePolicy.Diff(_config, draft, keyChanged, assistKeyChanged);
        bool keepWarmChanged = _config.Audio.KeepWarm != draft.Audio.KeepWarm;

        if ((keyChanged || assistKeyChanged || scope.BlocksDuringDictation()) && IsDictating)
        {
            // 尚未写任何东西就拒绝。
            throw new InvalidOperationException(L10n.T("正在录音/识别/输入，请等待当前听写完成后再保存此项设置"));
        }

        var prevCorrKeyResult = keyChanged ? LoadCachedApiKey(SecretSlot.LlmCorrection) : default;
        var prevRwKeyResult = assistKeyChanged ? LoadCachedApiKey(SecretSlot.LlmAssist) : default;

        if (keyChanged && !SecretStore.SaveApiKey(newApiKey!, SecretSlot.LlmCorrection))
        {
            throw new InvalidOperationException(L10n.T("API Key 写入失败，请重试（配置尚未保存）"));
        }
        if (assistKeyChanged && !SecretStore.SaveApiKey(newAssistApiKey!, SecretSlot.LlmAssist))
        {
            if (keyChanged && prevCorrKeyResult.Status != SecretReadStatus.Failed)
                SecretStore.SaveApiKey(prevCorrKeyResult.ApiKey, SecretSlot.LlmCorrection);
            throw new InvalidOperationException(L10n.T("独立 API Key 写入失败，请重试（配置尚未保存）"));
        }

        try
        {
            _configStore.Save(draft);
        }
        catch (Exception error)
        {
            // YAML 写盘失败时尽力回滚刚刚写入的密钥槽，避免密钥与配置状态分裂。
            bool rollbackIncomplete = false;
            if (keyChanged)
            {
                if (prevCorrKeyResult.Status != SecretReadStatus.Failed)
                    rollbackIncomplete |= !SecretStore.SaveApiKey(prevCorrKeyResult.ApiKey, SecretSlot.LlmCorrection);
                else
                    rollbackIncomplete = true;
            }
            if (assistKeyChanged)
            {
                if (prevRwKeyResult.Status != SecretReadStatus.Failed)
                    rollbackIncomplete |= !SecretStore.SaveApiKey(prevRwKeyResult.ApiKey, SecretSlot.LlmAssist);
                else
                    rollbackIncomplete = true;
            }
            AppLog.Error("config", "设置文件写入失败", error);
            throw new InvalidOperationException((keyChanged || assistKeyChanged) && rollbackIncomplete
                ? L10n.T("API Key 已更新，但配置保存失败，请重试保存。")
                : L10n.T("配置保存失败，请检查配置目录的写入权限。"), error);
        }

        if (keyChanged)
        {
            var trimmed = newApiKey!.Trim();
            _cachedCorrApiKey = trimmed.Length == 0 ? (SecretReadStatus.NotSaved, "") : (SecretReadStatus.Ok, trimmed);
        }
        if (assistKeyChanged)
        {
            var trimmed = newAssistApiKey!.Trim();
            _cachedAssistApiKey = trimmed.Length == 0 ? (SecretReadStatus.NotSaved, "") : (SecretReadStatus.Ok, trimmed);
        }

        bool requiresControllerRebuild = scope.RequiresHotkeyRestart() || keepWarmChanged;
        bool modelDirChanged = !string.Equals(_config.Asr.ModelDir, draft.Asr.ModelDir, StringComparison.Ordinal);

        if (keyChanged || assistKeyChanged || scope.RequiresControllerHotUpdate())
        {
            if (requiresControllerRebuild || _controller is null)
            {
                // 热键、改写触发方式或 15s 热保持策略变更需重建控制器。
                ReloadAndReevaluate();
            }
            else
            {
                // 非热键 / 非热保持变更走原地热更新，避免撕毁全局键盘钩子与空闲热保持流。
                // 运行期切换界面语言仅写盘待重启生效，不突变当前进程的 L10n.Current（避免重启前中英混排）。
                _config = draft.Validated();
                _configGeneration++;
                _traceLogger.UpdatePath(_config.Llm.TraceLogPath);
                _asrService.UpdateConfig(_config.Asr);
                _asrService.UpdateVocabulary(_config.Vocabulary);
                _controller.ApplyConfigInPlace(_config);
                RefreshAssistConfiguredCache();
                _hud?.ApplyConfig(_config.UI);
                _resultCard?.ApplyConfig(_config.UI);
                if (_setupForm is { IsDisposed: false })
                {
                    _setupForm.LoadEditableContent(_config);
                    _setupFormLoadedGeneration = _configGeneration;
                }
                UpdateTray();
                SyncOnboarding();
                if (modelDirChanged) ReevaluateReadiness();
            }
            // 换了输入设备：之前的探测结果测的是旧设备，重新测一次。
            if (audioDeviceChanged) ProbeMicrophone(isFirstProbe: false);
        }
        else
        {
            _config = draft.Validated();
            _configGeneration++;
            RefreshAssistConfiguredCache();
            _hud?.ApplyConfig(_config.UI);
            _resultCard?.ApplyConfig(_config.UI);
            if (_setupForm is { IsDisposed: false })
            {
                _setupForm.LoadEditableContent(_config);
                _setupFormLoadedGeneration = _configGeneration;
            }
        }
    }

    internal static string AssistConfigIssueMessage(AssistResolveResult result, AssistLlmSource source) => result.Issue switch
    {
        AssistConfigIssueKind.MissingBaseUrl => source == AssistLlmSource.Custom
            ? L10n.T("请填写独立服务的 Base URL。")
            : L10n.T("请先在「智能校对」页配置服务地址，或切换为「完全独立配置」。"),
        AssistConfigIssueKind.InvalidBaseUrl => result.DetailMessage ?? L10n.T("Base URL 无法解析为合法请求地址。"),
        AssistConfigIssueKind.MissingModel => source == AssistLlmSource.ReuseCorrection
            ? L10n.T("请先在「智能校对」页填写模型名称，或选择「同服务商，仅换用更强模型」。")
            : L10n.T("请填写模型名称。"),
        AssistConfigIssueKind.MissingApiKey => source == AssistLlmSource.Custom
            ? L10n.T("请填写独立 API Key（本机 localhost 服务可留空）。")
            : L10n.T("请先在「智能校对」页填写 API Key，或切换为「完全独立配置」。"),
        _ => L10n.T("模型配置不完整。"),
    };

    private void ReloadAndReevaluate()
    {
        _controller?.Stop();
        _controller?.Dispose();
        _controller = null;

        ReloadConfigurationFromDisk(applyLanguage: false);
        _asrService.UpdateConfig(_config.Asr);
        _asrService.UpdateVocabulary(_config.Vocabulary);
        if (_setupForm is { IsDisposed: false })
        {
            _setupForm.LoadEditableContent(_config);
            _setupFormLoadedGeneration = _configGeneration;
        }
        UpdateTray();
        ReevaluateReadiness();
        SyncResultCardKeyState();
    }

    // ─── 麦克风探测 ────────────────────────────────────────────

    /// <summary>当前是否有探测在飞；UI 线程读写。</summary>
    private bool _probeInFlight;
    /// <summary>探测期间又收到请求：当前探测结束后补跑一次（多次请求合并成一次）。</summary>
    private bool _probeRequestedAgain;
    private bool _probeAgainIsFirst;
    /// <summary>系统锁屏 / 睡眠 / 会话断开期间置位：禁止新开探测并撤销在飞探测，恢复后再按页面需要重试。</summary>
    private bool _isSystemInterrupted;
    private CancellationTokenSource? _probeCts;

    private void CancelInFlightMicProbe()
    {
        _probeRequestedAgain = false;
        _probeAgainIsFirst = false;
        if (_probeCts is { } cts)
        {
            // 仅取消不在此处 Dispose：后台线程可能仍在读取 token.WaitHandle，交由探测任务结束后的回调释放。
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <param name="isFirstProbe">启动后的首次探测：被拒绝时会弹出权限引导。</param>
    /// <param name="automatic">设置页轮询触发的自动探测：听写中跳过，避免再开一个采集器。人工点击照常执行。</param>
    private void ProbeMicrophone(bool isFirstProbe, bool automatic = false)
    {
        if (_isSystemInterrupted) return;
        if (automatic && IsDictating) return;
        // 单个在飞：探测要真开一次 WASAPI 采集，重叠执行既浪费又会让结果按完成顺序乱序覆盖。
        if (_probeInFlight)
        {
            _probeRequestedAgain = true;
            _probeAgainIsFirst |= isFirstProbe;
            return;
        }
        _probeInFlight = true;
        _controller?.ReleaseWarmAudio();
        var probeCts = new CancellationTokenSource();
        _probeCts = probeCts;
        var token = probeCts.Token;

        // 按当前配置的输入设备探测，与真实录音所用的设备一致；补跑的探测会重新读取配置。
        var policy = AudioInputPolicy.FromConfigValue(_config.Audio.InputDevice);
        _ = Task.Run(() => MicPermissionProbe.Probe(policy, token)).ContinueWith(t =>
        {
            UiDispatcher.Post(() =>
            {
                _probeInFlight = false;
                if (ReferenceEquals(_probeCts, probeCts)) _probeCts = null;
                var cancelled = token.IsCancellationRequested;
                probeCts.Dispose();

                var rerun = _probeRequestedAgain;
                var rerunIsFirst = _probeAgainIsFirst;
                _probeRequestedAgain = false;
                _probeAgainIsFirst = false;

                if (_isSystemInterrupted) return;
                if (rerun)
                {
                    ProbeMicrophone(rerunIsFirst || isFirstProbe); // 被丢弃的首次探测的"弹引导"职责并入补跑
                    return;
                }
                if (cancelled) return;
                if (t.IsFaulted) AppLog.Warn("coordinator", $"麦克风探测异常: {t.Exception?.GetBaseException().Message}");

                if (t.IsCompletedSuccessfully)
                {
                    _micProbe = t.Result.Result;
                    _micProbeDetail = t.Result.FailureDetail;
                }
                else
                {
                    _micProbe = MicProbeResult.Unknown;
                    _micProbeDetail = null;
                }
                if (isFirstProbe && _micProbe == MicProbeResult.AccessDenied)
                {
                    PresentBlockingGuidance(ForcedPresentation.Permissions, SetupTab.Permissions);
                }
                SyncSetupWindow();
                UpdateTray();
            });
        });
    }

    /// <summary>尚无探测结果时才探测：打开设置页 / 引导页时用，让诊断页有内容可显示，又不在每次开机时打扰用户。</summary>
    private void ProbeMicrophoneIfUnknown()
    {
        if (_micProbe == MicProbeResult.Unknown && !IsDictating) ProbeMicrophone(isFirstProbe: false);
    }

    // ─── 就绪状态机 ────────────────────────────────────────────

    /// <summary>关闭「启动时预加载」（默认开启）时只确认模型文件在不在，不把引擎拉进内存——
    /// 首次按热键才加载，且加载与录音并行（<see cref="AsrService.MakeSession"/>）。</summary>
    private void PrepareEngineForLaunch()
    {
        if (_config.Asr.PreloadOnLaunch) _ = _asrService.PreloadAsync();
        else _asrService.PrepareWithoutLoading();
    }

    private ReadinessSnapshot ReadinessSnapshot() => new(
        Asr: _asrService.State,
        AsrFailureMessage: _asrService.FailureMessage,
        Paused: _isPaused,
        Downloading: _download.IsDownloading,
        DownloadProgress: _download.Progress,
        DownloadError: _download.Error,
        PreloadOnLaunch: _config.Asr.PreloadOnLaunch,
        AutoDownloadAttempted: _hasAttemptedAutomaticModelDownload,
        Dictating: IsDictating,
        Current: _currentState);

    /// <summary>按 <see cref="ReadinessPolicy"/> 的判定刷新显示状态、热键门禁与引擎准备。必须在 UI 线程调用。</summary>
    private void ReevaluateReadiness()
    {
        var decision = ReadinessPolicy.Decide(ReadinessSnapshot());
        if (decision.StartAutomaticDownload)
        {
            // 每个进程对缺失模型自动尝试一次；开始下载后按"下载中"的事实重新判定。
            _hasAttemptedAutomaticModelDownload = true;
            _download.Start();
            decision = ReadinessPolicy.Decide(ReadinessSnapshot());
        }

        switch (decision.Engine)
        {
            case EngineStep.Preload:
                _ = _asrService.PreloadAsync();
                break;
            case EngineStep.PrepareWithoutLoading:
                _asrService.PrepareWithoutLoading();
                break;
        }
        if (decision.StopDictation)
        {
            _controller?.Stop();
            // 被拆掉的听写不会再上报收尾，登记过的暂停在这里兑现，否则会拖到以后某次听写结束才突然生效。
            if (_pauseRequested) UiDispatcher.PostAsync(ApplyRequestedPause);
        }
        _currentState = decision.State;
        if (decision.HideHud) _hud?.HideHud();
        switch (decision.Gate)
        {
            case HotkeyGate.Block:
                GateHotkeyListening(CurrentBlockedReason());
                break;
            case HotkeyGate.Release:
                ActivateReadyState();
                break;
        }
        if (decision.PresentModelGuidance) PresentBlockingGuidance(ForcedPresentation.Model, SetupTab.Recognition);

        SyncSetupWindow();
        UpdateTray();
    }

    /// <summary>未就绪的原因文案（见 <see cref="ReadinessPolicy.BlockedReason"/>）。热键照常监听，
    /// 按下时把这句话交给用户，而不是让他对着一个毫无反应的热键猜。</summary>
    private string? CurrentBlockedReason() => ReadinessPolicy.BlockedReason(ReadinessSnapshot());

    /// <summary>门禁态：热键照常监听，但按下时只给提示、不开始录音。</summary>
    private void GateHotkeyListening(string? reason)
    {
        EnsureController();
        var controller = _controller!;
        controller.BlockedReason = reason;
        if (controller.IsRunning) return;
        try
        {
            controller.Start();
        }
        catch (Exception ex)
        {
            // 门禁态下热键起不来不算故障：用户本来就还没走完准备流程。记日志即可，
            // 不要用一个红色错误态盖住"还缺什么"这条真正有用的信息。
            AppLog.Warn("coordinator", $"门禁态热键监听启动失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 托盘菜单"暂停/恢复听写"。暂停时停掉热键监听与 HUD，恢复时重新走一遍就绪判定。
    /// 听写进行中不立即暂停（那会丢掉正在说、正在识别或纠错的内容），而是登记下来，等这一段收尾后再暂停。
    /// </summary>
    private void TogglePause()
    {
        if (_isPaused)
        {
            _isPaused = false;
            ReevaluateReadiness();
        }
        else if (IsDictating)
        {
            _pauseRequested = true;
            _hud?.FlashWarning(L10n.T("将在这段听写结束后暂停"));
        }
        else
        {
            Pause(hideHud: true);
        }
    }

    /// <summary>登记过的暂停：这段听写收尾后执行。期间又开始了新的一段（推迟的插入被新听写接替）就等下一次收尾。</summary>
    private void ApplyRequestedPause()
    {
        if (!_pauseRequested || _isPaused || IsDictating) return;
        // 不收起浮窗：刚才那段的结果提示（已输入 / 已复制……）让它照常显示完。
        Pause(hideHud: false);
    }

    private void Pause(bool hideHud)
    {
        _pauseRequested = false;
        _isPaused = true;
        _controller?.Stop();
        if (hideHud) _hud?.HideHud();
        _currentState = AppStateInfo.Paused;
        UpdateTray();
        SyncSetupWindow();
    }

    /// <summary>托盘"复制上一次识别结果"：把最近一次的最终文本放回剪贴板，供插入未生效时手动粘贴。</summary>
    private void CopyLastResult()
    {
        if (_recognitionHistory.LatestText is not { } text) return;
        if (CopyRecognitionText(text) is { } error) _hud?.FlashWarning(error);
        else _hud?.ShowCopied();
    }

    private void ApplyQuickSetting(Action<AppConfig> change)
    {
        if (IsDictating || _setupForm?.HasUnsavedChanges == true) return;
        var draft = _config.Clone();
        change(draft);
        try { SaveRecognition(draft, null); }
        catch (Exception ex)
        {
            AppLog.Warn("coordinator", $"托盘快捷设置保存失败：{ex.GetType().Name}");
            _tray.ShowBalloonTip(L10n.T("保存失败"), ex.Message, ToolTipIcon.Warning);
        }
    }

    /// <summary>两个复制入口共用听写门禁与剪贴板恢复保护；返回 null 表示成功。</summary>
    private string? CopyRecognitionText(string text)
    {
        // 听写进行中复制会和插入流程抢剪贴板（还会盖掉浮窗的录音状态），等这一段结束。
        if (IsDictating) return L10n.T("正在听写，请等这一段结束后再复制");
        return _textInsertion.CopyToClipboard(text) ? null : L10n.T("复制到剪贴板失败，请重试。");
    }

    private void OpenRecognitionHistory()
    {
        if (_recognitionHistoryForm is null)
        {
            _recognitionHistoryForm = new RecognitionHistoryForm(
                _recognitionHistory,
                CopyRecognitionText,
                () => _tray.SetLastResultAvailable(_recognitionHistory.LatestText is not null),
                entry =>
                {
                    OpenSetup(SetupTab.Vocabulary);
                    _setupForm?.OpenAddVocabularyFromHistory(entry);
                });
            _recognitionHistoryForm.FormClosed += (_, _) => _recognitionHistoryForm = null;
            _recognitionHistoryForm.Show();
        }
        if (_recognitionHistoryForm.WindowState == FormWindowState.Minimized)
            _recognitionHistoryForm.WindowState = FormWindowState.Normal;
        _recognitionHistoryForm.Activate();
    }

    /// <summary>解除门禁并确保热键在监听；显示状态已由 <see cref="ReevaluateReadiness"/> 定好，启动失败时改为错误态。</summary>
    private void ActivateReadyState()
    {
        // 就绪：允许"下次再不就绪时"重新提醒一次。
        _forcedPresentations.Clear();
        EnsureController();
        _controller!.BlockedReason = null;
        if (!_controller.IsRunning)
        {
            try
            {
                _controller.Start();
            }
            catch (Exception ex)
            {
                AppLog.Error("coordinator", "启动 controller 失败", ex);
                _currentState = AppStateInfo.ErrorWith(L10n.F("热键监听失败：{0}", ex.Message));
                _hud?.HideHud();
                return;
            }
        }
        HideSetupWindowIfVisible();
    }

    private void EnsureController()
    {
        if (_controller is not null) return;
        var controller = new VoiceTyperController(_config, _asrService, _textInsertion, _traceLogger);
        BindControllerEvents(controller);
        _controller = controller;
    }

    private void BindControllerEvents(VoiceTyperController controller)
    {
        controller.StateChanged = state =>
        {
            var previous = _currentState;
            _currentState = state;
            if (state.State != AppState.Recording) CancelPendingHudShow();
            switch (state.State)
            {
                case AppState.Recording:
                    DismissResultCardIfVisible();
                    StopMicTest(L10n.T("已开始听写，测试已停止。")); // 两路采集同时开没有意义，测试让位给真正的听写
                    CancelDictationErrorRecovery();
                    _activeIntent = controller.ActiveSessionIntent;
                    _microphoneReady = false;
                    ShowRecordingHud(controller);
                    break;
                case AppState.Recognizing:
                    _hud?.SetRecognizing(_activeIntent.UsesAssistant ? L10n.T("识别指令中") : null);
                    ForwardToOnboarding(new OnboardingDictationEvent.Recognizing());
                    break;
                case AppState.Inserting:
                    // 插入可能等修饰键松开（约 0.4s）或剪贴板备份（最长 5s），继续显示"识别中"会误导。
                    _hud?.SetInserting();
                    break;
                case AppState.Error:
                    _activeIntent = new VoiceTyperController.SessionIntent.Dictate();
                    _hud?.ShowError(state.Message ?? "");
                    ScheduleDictationErrorRecovery(state);
                    ForwardToOnboarding(new OnboardingDictationEvent.Failed(state.Message ?? ""));
                    break;
                case AppState.Idle:
                    CancelDictationErrorRecovery();
                    var successNote = _pendingSuccessNote;
                    var showsWhenHidden = _pendingSuccessShowsWhenHidden;
                    _pendingSuccessNote = null;
                    _pendingSuccessShowsWhenHidden = false;
                    var finishedIntent = _activeIntent;
                    _activeIntent = new VoiceTyperController.SessionIntent.Dictate();
                    if (previous.State == AppState.Inserting)
                    {
                        if (finishedIntent is VoiceTyperController.SessionIntent.Selection)
                            _hud?.ShowSuccess(successNote, L10n.T("已改写"), HudTheme.Assist, new HudShortcutBadge("Ctrl+Z", L10n.T("撤销")), showsWhenHidden);
                        else if (finishedIntent is VoiceTyperController.SessionIntent.Generate)
                            _hud?.ShowSuccess(successNote, L10n.T("已生成"), HudTheme.Assist, showsWhenHidden: showsWhenHidden);
                        else
                            _hud?.ShowSuccess(successNote, showsWhenHidden: showsWhenHidden);
                    }
                    else _hud?.HideHud();
                    break;
                default:
                    _activeIntent = new VoiceTyperController.SessionIntent.Dictate();
                    _hud?.HideHud();
                    break;
            }
            UpdateTray();
        };

        controller.SelectionWaiting = waiting =>
        {
            if (waiting)
                _hud?.ShowPreparing(HudTheme.Assist, L10n.T("正在读取选区…"), new HudShortcutBadge("Esc", L10n.T("取消")));
            else
                _hud?.HideSelectionWaiting();
        };
        controller.MicrophoneReady = () =>
        {
            _microphoneReady = true;
            // 防闪烁延迟还没到：交给计时器到点后随「录音中」浮窗一起提示，避免短按误响。
            if (_hudShowTimer is null)
            {
                if (_config.UI.ReadySound) ReadyCuePlayer.Play();
                ShowHudRecording(controller);
            }
            // 引导页的"录音中"也以麦克风真正出声为准。
            ForwardToOnboarding(new OnboardingDictationEvent.RecordingStarted());
        };
        controller.ReleasedBeforeReady = () =>
        {
            var message = L10n.T("没有录到足够的声音。请看到「录音中」再开口。");
            _hud?.ShowNotice(L10n.T("本次录音太短"), message);
            ForwardToOnboarding(new OnboardingDictationEvent.Failed(message));
        };
        controller.PreviewUpdate = preview => _hud?.ShowPreview(preview);
        controller.PreviewWarning = message => _hud?.FlashWarning(message);
        controller.CorrectionStarted = () => _hud?.SetCorrecting(_config.Hotkey.DisplayString);
        controller.AssistStarted = mode => _hud?.SetAssisting(mode);
        controller.AssistModeResolved = mode => _hud?.UpdateAssistMode(mode,
            _activeIntent is VoiceTyperController.SessionIntent.Selection { Context.Editability: not EditabilityConfidence.Editable });
        controller.AssistRejected = (_, detail) =>
        {
            DismissResultCardIfVisible();
            _hud?.ShowAssistRejection(detail);
        };
        controller.ResultCardReady = presentation =>
        {
            AppLog.Info("coordinator", $"结果卡片展示完成 chars={presentation.Text.Length} mode={presentation.Telemetry.ModeTag.ToLogValue()} conf={presentation.Telemetry.Confidence.ToMetricsTag()}");
            _hud?.HideHud();
            _resultCard?.ApplyConfig(_config.UI);
            _resultCard?.ShowResult(presentation);
            controller.SetResultCardKeyState(true, presentation.EnterArmed, presentation.Copied);
        };
        controller.ResultCardDismissRequested = reason => _resultCard?.DismissCard(reason);
        controller.ResultCardEnterDisarmed = () => _resultCard?.SetEnterArmed(false);
        controller.EngineWait = waiting => _hud?.SetEngineWait(waiting);
        controller.AudioLevel = level =>
        {
            _hud?.UpdateLevel(level);
            ForwardToOnboarding(new OnboardingDictationEvent.Level(level));
            if (_onboardingForm is { IsDisposed: false, Visible: true })
            {
                _onboardingForm.UpdateTrialLevel(level);
            }
        };
        controller.Cancelled = () =>
        {
            _activeIntent = new VoiceTyperController.SessionIntent.Dictate();
            _hud?.ShowCanceled();
            ForwardToOnboarding(new OnboardingDictationEvent.Cancelled());
            ReevaluateReadiness();
        };
        controller.EmptyRecognition = () =>
        {
            _hud?.ShowNoSpeech();
            ForwardToOnboarding(new OnboardingDictationEvent.EmptyResult());
        };
        controller.HistoryEntryReady = (text, source, kind) =>
        {
            _recognitionHistory.Add(DateTime.Now, text, kind, source);
            _tray.SetLastResultAvailable(_recognitionHistory.LatestText is not null);
            _recognitionHistoryForm?.RefreshEntries();
        };
        controller.InsertedWithCorrectionFallbackReason = reason =>
        {
            (_pendingSuccessNote, _pendingSuccessShowsWhenHidden) = reason switch
            {
                AsrSessionTimings.LlmFallbackKind.Auth => (L10n.T("纠错 API Key 无效或无权限，已使用识别原文"), true),
                AsrSessionTimings.LlmFallbackKind.Timeout => (L10n.T("纠错超时，已使用识别原文"), false),
                AsrSessionTimings.LlmFallbackKind.RateLimited => (L10n.T("纠错请求频繁受限，已使用识别原文"), false),
                AsrSessionTimings.LlmFallbackKind.Network => (L10n.T("纠错网络连接失败，已使用识别原文"), false),
                _ => (L10n.T("已使用识别原文（纠错未成功）"), false),
            };
        };
        controller.BlockedAttempt = _ => HandleBlockedAttempt();
        // 识别文本本身不落日志，只记字数——AGENTS.md 明确禁止日志包含不必要的用户文本。
        controller.RecognizedText = text =>
        {
            AppLog.Info("coordinator", $"识别完成 chars={text?.Length ?? 0}");
            ForwardToOnboarding(new OnboardingDictationEvent.Inserted(text ?? ""));
        };
        // 摘要只含数字与枚举（DictationMetrics 禁止承载用户文本），可以放心落日志。
        controller.MetricsReported = metrics =>
        {
            AppLog.Info("metrics", metrics.SummaryLine());
            _history.Add(DateTime.Now, metrics);
            if (_setupForm is { IsDisposed: false, Visible: true })
            {
                _setupForm.UpdateRecentDictations(_history.NewestFirst());
            }
        };
        // 业务忙闲变化驱动推迟暂停与唤醒后延迟重装钩子：覆盖选区探测取消/拒止、正常收尾与推迟插入完成。
        controller.BusyChanged = busy =>
        {
            if (busy) return;
            if (_pauseRequested)
            {
                UiDispatcher.PostAsync(ApplyRequestedPause);
            }
            if (_needsResumeReinstallAfterDictation && !_isSystemInterrupted)
            {
                _needsResumeReinstallAfterDictation = false;
                UiDispatcher.PostAsync(() =>
                {
                    if (_isSystemInterrupted || IsDictating) return;
                    _controller?.HandleSystemResumed();
                    SyncResultCardKeyState();
                });
            }
        };
    }

    private void DismissResultCardIfVisible(ResultCardDismissReason reason = ResultCardDismissReason.Superseded)
    {
        bool wasVisible = _resultCard?.IsCardVisible == true;
        _resultCard?.DismissCard(reason, notifyDismiss: false);
        if (wasVisible)
        {
            _controller?.NotifyResultCardDismissed();
        }
        else
        {
            _controller?.SetResultCardKeyState(false, false);
        }
    }

    /// <summary>
    /// 按下热键即显示浮窗："麦克风启动中"，等 <see cref="VoiceTyperController.MicrophoneReady"/> 再切到"录音中"。
    /// 单独修饰键（右 Ctrl / 右 Alt）作为组合快捷键使用时也会短暂进入录音，浮窗若立即出现会闪烁，
    /// 因此延迟 150ms 再显示（从按下算起，与麦克风启动并行）；录音本身不延迟。其他热键立即显示。
    /// </summary>
    private void ShowRecordingHud(VoiceTyperController controller)
    {
        CancelPendingHudShow();
        var delay = controller.HudDelayMs;
        var theme = _activeIntent.UsesAssistant ? HudTheme.Assist : HudTheme.Dictation;
        string? preparingStatus = _activeIntent.IsReadOnlySelection ? L10n.T("麦克风启动中… · 只读") : null;
        if (delay == 0)
        {
            _hud?.ShowPreparing(theme, preparingStatus);
            return;
        }
        var timer = new System.Windows.Forms.Timer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            CancelPendingHudShow();
            if (_currentState.State != AppState.Recording) return;
            if (_microphoneReady)
            {
                if (_config.UI.ReadySound) ReadyCuePlayer.Play();
                ShowHudRecording(controller);
            }
            else _hud?.ShowPreparing(theme, preparingStatus);
        };
        _hudShowTimer = timer;
        timer.Start();
    }

    private void ShowHudRecording(VoiceTyperController controller)
    {
        var device = controller.RecordingInputDevice;
        var activeHotkey = controller.ActiveHotkeyConfig;
        HudShortcutBadge? badge;
        if (activeHotkey.ModeValue == HotkeyMode.Toggle)
        {
            badge = new HudShortcutBadge(activeHotkey.DisplayString, L10n.T("结束"));
        }
        else if (_holdEscHintRemaining > 0)
        {
            _holdEscHintRemaining--;
            badge = new HudShortcutBadge("Esc", L10n.T("取消"));
        }
        else
        {
            badge = null;
        }
        var theme = _activeIntent.UsesAssistant ? HudTheme.Assist : HudTheme.Dictation;
        string? customStatus = _activeIntent switch
        {
            VoiceTyperController.SessionIntent.Dictate { SelectionUnavailable: true } => L10n.T("录音中 · 未确认选区，按听写处理"),
            VoiceTyperController.SessionIntent.Selection { Context.Editability: EditabilityConfidence.Uncertain } unsure =>
                L10n.P("录音中 · 已选 {0} 字 · 保留原文", unsure.Context.CharCount, unsure.Context.CharCount),
            VoiceTyperController.SessionIntent.Selection rw => SelectionContext.HudSnippet(rw.Context.Text) is { } snippet
                ? (rw.Context.IsReadOnly
                    ? L10n.P("已选 {0} 字 · 只读 ·「{1}」", rw.Context.CharCount, rw.Context.CharCount, snippet)
                    : L10n.P("已选 {0} 字 ·「{1}」", rw.Context.CharCount, rw.Context.CharCount, snippet))
                : (rw.Context.IsReadOnly
                    ? L10n.P("已选 {0} 字 · 只读", rw.Context.CharCount, rw.Context.CharCount)
                    : L10n.P("已选 {0} 字", rw.Context.CharCount, rw.Context.CharCount)),
            VoiceTyperController.SessionIntent.Generate => L10n.T("生成"),
            _ => null,
        };
        if (_activeIntent is VoiceTyperController.SessionIntent.Selection { Context.Editability: not EditabilityConfidence.Uncertain })
            customStatus = L10n.F("录音中 · {0}", customStatus ?? "");
        _hud?.ShowRecording(controller.RecordingInputDeviceName, device?.SwitchedByAuto ?? false, badge, theme, customStatus);
    }

    private void CancelPendingHudShow()
    {
        _hudShowTimer?.Stop();
        _hudShowTimer?.Dispose();
        _hudShowTimer = null;
    }

    /// <summary>未就绪时按下热键：HUD 说明原因；对可自行处理的原因（缺模型 / 加载失败）把设置窗口摆到面前，
    /// 连按 5 秒内只做一次，避免反复抢焦点。</summary>
    private void HandleBlockedAttempt()
    {
        var reason = CurrentBlockedReason() ?? L10n.T("还有准备工作没有完成。");
        _hud?.ShowNotice(L10n.T("还不能听写"), reason);
        ForwardToOnboarding(new OnboardingDictationEvent.Blocked(reason));

        if (_asrService.State is not (AsrState.ModelMissing or AsrState.Failed) || _download.IsDownloading) return;
        if (_onboardingForm is { Visible: true }) return;
        var now = Environment.TickCount64;
        if (_lastBlockedGuidanceTicks != 0 && now - _lastBlockedGuidanceTicks < BlockedGuidanceThrottle.TotalMilliseconds) return;
        _lastBlockedGuidanceTicks = now;
        PresentSetupForced(SetupTab.Recognition);
    }

    /// <summary>与 <see cref="UI.RecordingHud.ShowError"/> 的自动隐藏时长（2.5s）保持一致，
    /// 让托盘状态与 HUD 同步回落，而不是一直停在红色错误态直到下一次听写。</summary>
    /// <param name="errorState">这次听写的错误态。到点时只回落它本身：期间换成了别的错误
    /// （模型加载失败、下载失败）就不能被改成"就绪"。</param>
    private void ScheduleDictationErrorRecovery(AppStateInfo errorState)
    {
        CancelDictationErrorRecovery();
        var timer = new System.Windows.Forms.Timer { Interval = 2500 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _dictationErrorRecoveryTimer = null;
            if (_currentState == errorState)
            {
                ReevaluateReadiness();
            }
        };
        _dictationErrorRecoveryTimer = timer;
        timer.Start();
    }

    private void CancelDictationErrorRecovery()
    {
        _dictationErrorRecoveryTimer?.Stop();
        _dictationErrorRecoveryTimer?.Dispose();
        _dictationErrorRecoveryTimer = null;
    }

    // ─── 模型下载 ──────────────────────────────────────────────

    /// <summary>下载开始或进度变化（<see cref="ModelDownloadOrchestrator.Changed"/>）。</summary>
    private void OnDownloadChanged()
    {
        if (!_isPaused) _currentState = AppStateInfo.DownloadingModelWith(_download.Progress);
        GateHotkeyListeningIfRunning();
        UpdateTray();
        SyncSetupWindow();
    }

    /// <param name="reason">失败原因摘要。</param>
    /// <param name="gaveUp">已放弃自动重试：此后不会再有任何主动信号。</param>
    private void OnDownloadFailed(string reason, bool gaveUp)
    {
        if (gaveUp)
        {
            // 给一条气泡兜底。第一次失败时的强制设置窗在同一未就绪期内已被去重（PresentBlockingGuidance），
            // 用户关掉它之后就只剩这条通知了。
            _tray.ShowBalloonTip(L10n.T("模型下载失败"), _download.Error ?? reason, ToolTipIcon.Error,
                () => PresentSetupForced(SetupTab.Recognition));
        }

        if (!_isPaused) _currentState = AppStateInfo.ErrorWith(L10n.F("模型下载失败: {0}", reason));
        UpdateTray();
        SyncSetupWindow();
        // 下载失败是用户必须知道的事：把设置窗口（语音模型页，带失败说明与重试按钮）摆出来——但同一段
        // 未就绪期内只做一次，自动重试的每次失败都抢一次焦点就成了骚扰。引导窗口打开时由它自己呈现。
        PresentBlockingGuidance(ForcedPresentation.Model, SetupTab.Recognition);
        GateHotkeyListeningIfRunning();
    }

    /// <summary>下载状态变化后，若控制器已在监听，刷新它的门禁文案（不启动新的监听）。</summary>
    private void GateHotkeyListeningIfRunning()
    {
        if (_controller is { IsRunning: true } && !_isPaused && !IsDictating) GateHotkeyListening(CurrentBlockedReason());
    }

    private async Task FinishModelDownloadAsync()
    {
        try
        {
            // 「启动时预加载」关闭时，下载完成只需确认文件就绪；引擎留到第一次听写再加载。
            if (_config.Asr.PreloadOnLaunch) await _asrService.ReloadAsync().ConfigureAwait(true);
            else _asrService.PrepareWithoutLoading();
            ReevaluateReadiness();
            // 下载耗时较长，用户可能已切往其他窗口：完成时弹气泡提示，被系统通知设置禁用时静默降级。
            if (_asrService.State is AsrState.Ready or AsrState.SuspendedForIdle)
            {
                _tray.ShowBalloonTip(L10n.T("语音模型已就绪"),
                    L10n.F("按 {0} 即可开始听写。", _config.Hotkey.DisplayString), ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("coordinator", "下载完成后重新加载模型失败", ex);
            _currentState = AppStateInfo.ErrorWith(L10n.F("模型加载失败: {0}", ex.Message));
            UpdateTray();
            SyncSetupWindow();
        }
    }

    /// <summary>设置页"重新加载模型"：返回非 null 表示被拒绝，内容是给用户看的原因。</summary>
    private string? ReloadModel()
    {
        // 录音/识别/纠错期间重载会把正在使用的引擎 Dispose 掉。拒绝时不改显示状态：
        // 改成 Error 会让依赖显示状态的门禁在 2.5 秒后失效，而会话其实还在。
        if (IsDictating)
        {
            var reason = L10n.T("正在听写，请等待当前听写完成后再重新加载模型");
            _hud?.FlashWarning(reason);
            return reason;
        }
        _ = ReloadModelAsync();
        return null;
    }

    private async Task ReloadModelAsync()
    {
        try
        {
            await _asrService.ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("coordinator", "重新加载模型失败", ex);
        }
    }

    /// <summary>
    /// 与 <see cref="LlmCorrector.CorrectAsync"/> 不同，失败时把具体错误抛出而不是回落原文——
    /// 用户需要看到"401 未授权 / 超时 / 网络不通"等真实原因，否则"网络不通"和"模型认为
    /// 无需修改"会被显示成同一个结果。
    /// </summary>
    private async Task<LlmTestResult> TestLlmCorrectionAsync(LlmConfig llmConfig, string apiKey)
    {
        var resolved = LlmEndpoint.Resolve(llmConfig.BaseUrl);
        if (resolved.Url is not { } chatUrl)
        {
            return new LlmTestResult(false, resolved.ErrorMessage);
        }

        using var corrector = new LlmCorrector(new LlmCorrector.Config
        {
            ChatCompletionsUrl = chatUrl,
            ApiKey = apiKey,
            Model = llmConfig.Model,
            Temperature = llmConfig.Temperature,
            MaxTokens = llmConfig.MaxTokens,
            Timeout = llmConfig.Timeout,
            Stream = llmConfig.Stream,
        }, capabilityStore: FileLlmCapabilityStore.Shared);
        var sample = L10n.T("呃，这个功能和并之后应该可以用了吧");
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await corrector.TestWithReportAsync(sample).ConfigureAwait(true);
            sw.Stop();
            var detail = result.Thinking switch
            {
                LlmCorrector.ThinkingParameterUsage.RejectedThenOmitted => L10n.T("该服务不支持关闭深度思考的参数，已自动改为不带该参数请求。"),
                LlmCorrector.ThinkingParameterUsage.OmittedByCache => L10n.T("该服务不支持关闭深度思考的参数，已自动改为不带该参数请求。"),
                _ => L10n.T("已带上关闭深度思考的参数（服务接受）。"),
            };
            var elapsed = L10n.F("耗时 {0:F2} 秒", sw.Elapsed.TotalSeconds);
            var preview = L10n.F("返回结果：{0}", result.Text);
            var header = L10n.F("{0}（{1}）", L10n.T("连接测试成功，配置可用。"), elapsed);
            return new LlmTestResult(true, $"{header}\n{preview}\n{detail}");
        }
        catch (Exception ex)
        {
            return new LlmTestResult(false, ex.Message);
        }
    }

    /// <summary>设置页「测试」沙盒：并行发 1 条改写样例 + 1 条回复样例，不接触真实前台选区。</summary>
    private async Task<LlmTestResult> TestLlmAssistAsync(ResolvedLlmConfig resolved)
    {
        using var assistant = new LlmAssistant(resolved, capabilityStore: FileLlmCapabilityStore.Shared);
        var rewriteSelected = L10n.T("不好意思，这个需求因为接口联调卡住了，估计得推迟两天才能上线。");
        var rewriteInstruction = L10n.T("翻译成自然地道的英文");
        var replySelected = L10n.T("周五下午三点你有空一起过一下上线清单吗？");
        var replyInstruction = L10n.T("帮我回一下，周五下午没空，改周四上午可以");

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var rewriteTask = assistant.TestAssistAsync(rewriteSelected, rewriteInstruction);
            var replyTask = assistant.TestAssistAsync(replySelected, replyInstruction);
            await Task.WhenAll(rewriteTask, replyTask).ConfigureAwait(true);
            var rewriteRes = await rewriteTask.ConfigureAwait(true);
            var replyRes = await replyTask.ConfigureAwait(true);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;

            static string ModeLabel(AssistMode? mode) => mode switch
            {
                AssistMode.Rewrite => L10n.T("改写"),
                AssistMode.Reply => L10n.T("回复"),
                _ => L10n.T("未标注"),
            };

            var message = L10n.F(
                "测试成功（耗时 {0:F2} 秒）。\n改写样例（模式：{1}）：{2}\n回复样例（模式：{3}）：{4}",
                elapsed,
                ModeLabel(rewriteRes.Mode),
                rewriteRes.Text,
                ModeLabel(replyRes.Mode),
                replyRes.Text);
            if (rewriteRes.Mode is null || replyRes.Mode is null)
            {
                message += "\n" + L10n.T("该模型未标注处理模式。未标注的结果会显示在卡片中，原文保持不变。");
            }
            return new LlmTestResult(true, message);
        }
        catch (Exception ex)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            return new LlmTestResult(false, L10n.F("测试失败：{0}（耗时 {1:F2} 秒）。", ex.Message, elapsed));
        }
    }

    // ─── 设置窗口 ──────────────────────────────────────────────

    private void OpenSetup(SetupTab? preferredTab = null)
    {
        _userOpenedSetup = true;
        PresentSetupForced(preferredTab);
    }

    /// <summary>
    /// 强制把设置窗口摆到用户面前，但**不**把它标记为"用户主动打开"——与 <see cref="OpenSetup"/>
    /// 的区别在于 <see cref="_userOpenedSetup"/>：这里的调用方（未就绪时的引导弹窗）不应该让
    /// <see cref="HideSetupWindowIfVisible"/> 从此永久失效，就绪后仍要能自动收起窗口。
    /// 在 <see cref="SetupForm.Present"/> 前通过 <c>SyncSetupWindow(forceSetupForm: true)</c> 一次性
    /// 填齐状态横幅与文案，既确保首次显示拿到最新状态，又避免 Show() 后立刻二次重排。
    /// </summary>
    private void PresentSetupForced(SetupTab? preferredTab)
    {
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var isFirstCreate = _setupForm is null || _setupForm.IsDisposed;
        EnsureSetupForm();
        var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool reloaded = false;
        if (isFirstCreate || _setupFormLoadedGeneration != _configGeneration)
        {
            _setupForm!.LoadEditableContent(_config);
            _setupFormLoadedGeneration = _configGeneration;
            reloaded = true;
        }
        else
        {
            _setupForm!.RefreshLightweightOnReopen();
        }
        var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        // 先于 Present() 同步状态横幅、最近耗时与标签，避免隐藏期重复刷新与窗口刚 Show() 后二次重排。
        _setupForm.UpdateRecentDictations(_history.NewestFirst());
        SyncSetupWindow(forceSetupForm: true);
        ProbeMicrophoneIfUnknown();
        if (preferredTab is { } tab) _setupForm.SelectTab(tab);
        _setupForm.Present();
        var t3 = System.Diagnostics.Stopwatch.GetTimestamp();
        AppLog.Info(
            "ui",
            $"打开设置窗口 first={(isFirstCreate ? 1 : 0)} reload={(reloaded ? 1 : 0)} " +
            $"ctor={(int)System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds}ms " +
            $"load={(int)System.Diagnostics.Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds}ms " +
            $"show={(int)System.Diagnostics.Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds}ms " +
            $"total={(int)System.Diagnostics.Stopwatch.GetElapsedTime(t0, t3).TotalMilliseconds}ms");
    }

    /// <summary>未就绪时的强制弹窗：同一个理由在一次未就绪期内只抢一次焦点（对齐
    /// macOS 的 <c>presentBlockingGuidance</c>）。之后只同步窗口内容，不再抢焦点。</summary>
    private void PresentBlockingGuidance(ForcedPresentation reason, SetupTab preferredTab)
    {
        // 引导窗口本身就在带用户处理这些事，再弹设置窗口只会抢焦点。
        if (_onboardingForm is { Visible: true }) return;
        if (_forcedPresentations.Contains(reason))
        {
            if (_setupForm is { IsDisposed: false })
            {
                // 不在此处调用 LoadEditableContent：避免后台下载自动重试失败时覆盖用户正在编辑的设置草稿。
                SyncSetupWindow();
            }
            return;
        }
        _forcedPresentations.Add(reason);
        PresentSetupForced(preferredTab);
    }

    private void EnsureSetupForm()
    {
        if (_setupForm is not null && !_setupForm.IsDisposed) return;

        var form = new SetupForm();
        form.OnSaveAll = (draft, apiKey, assistApiKey) =>
        {
            SaveRecognition(draft, apiKey, assistApiKey);
            return Task.CompletedTask;
        };
        form.OnLoadLlmApiKey = () => LoadCachedApiKey(SecretSlot.LlmCorrection);
        form.OnLoadAssistApiKey = () => LoadCachedApiKey(SecretSlot.LlmAssist);
        form.OnStartModelDownload = _download.Start;
        form.OnCancelModelDownload = _download.Cancel;
        form.OnReloadModel = ReloadModel;
        form.OnTestLlmCorrection = (llmConfig, apiKey) => TestLlmCorrectionAsync(llmConfig, apiKey);
        form.OnTestLlmAssist = resolved => TestLlmAssistAsync(resolved);
        form.OnRevealTraceLog = RevealTraceLog;
        form.OnClearTraceLog = ClearTraceLog;
        form.OnRetryMicProbe = () => ProbeMicrophone(isFirstProbe: false);
        form.OnPollMicProbe = () => ProbeMicrophone(isFirstProbe: false, automatic: true);
        form.OnPreviewHudOpacity = PreviewHudOpacity;
        form.OnPreviewHudPlacement = placement =>
        {
            if (!IsDictating) _hud?.ShowSample(placement);
        };
        form.OnBuildDiagnostics = BuildDiagnosticsReport;
        form.OnStartMicTest = StartMicTest;
        form.OnStopMicTest = () => StopMicTest();
        form.OnRestartApplication = () => RestartApplication(reopenOnboarding: false);
        form.UpdateRecentDictations(_history.NewestFirst());
        form.OnUserClosedWindow = () => _userOpenedSetup = false;
        form.OnBeginHotkeyRecording = BeginHotkeyRecording;
        form.OnEndHotkeyRecording = EndHotkeyRecording;
        // 「从最近结果添加」读最近的识别文本（只在内存，与「近期识别历史」同一份）。
        form.OnLoadRecentResults = _recognitionHistory.NewestFirst;
        form.UpdateVocabularyReport(_asrService.VocabularyReport);
        _setupForm = form;
    }

    private void RevealTraceLog(string? draftPath)
    {
        try
        {
            var resolved = CorrectionTraceLogger.ResolvePath(draftPath);
            if (!CorrectionTraceLogger.IsSafeLocalPath(resolved))
            {
                AppLog.Warn("ui", "校对日志路径未通过安全校验，拒绝打开");
                return;
            }
            if (System.IO.File.Exists(resolved))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{resolved}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                var dir = System.IO.Path.GetDirectoryName(resolved);
                if (!string.IsNullOrEmpty(dir))
                {
                    if (!CorrectionTraceLogger.IsSafeLocalPath(dir))
                    {
                        AppLog.Warn("ui", "校对日志目录未通过安全校验，拒绝创建或打开");
                        return;
                    }
                    System.IO.Directory.CreateDirectory(dir);
                    if (!CorrectionTraceLogger.IsSafeLocalPath(dir))
                    {
                        AppLog.Warn("ui", "校对日志目录创建后未通过安全校验，拒绝打开");
                        return;
                    }
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = dir,
                        UseShellExecute = true,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("ui", $"打开校对日志目录失败: {ex.GetType().Name}");
        }
    }

    private void ClearTraceLog(string? draftPath)
    {
        _traceLogger.Clear(draftPath);
    }

    /// <summary>
    /// 设置页的浮窗预览。值与已保存的不透明度相同 = 恢复（撤销、关闭窗口、改回原值）：把浮窗整个还原为已保存的设置，
    /// 位置的预览也一并撤销；否则应用新的不透明度并弹一个示例，让用户看到效果。
    /// </summary>
    private void PreviewHudOpacity(double opacity)
    {
        if (_hud is null) return;
        if (Math.Abs(opacity - _config.UI.Opacity) < 1e-9)
        {
            _hud.ApplyConfig(_config.UI);
            return;
        }
        _hud.ApplyOpacity(opacity);
        if (!IsDictating) _hud.ShowSample();
    }

    // ─── 测试麦克风 / 引导页换设备 ──────────────────────────────

    /// <summary>设置页 / 引导页点「测试麦克风」。听写进行中拒绝（两路采集同时开没有意义，还会让电平条对不上）。</summary>
    private void StartMicTest(string deviceValue)
    {
        if (IsDictating)
        {
            ReportMicTestStopped(L10n.T("正在听写，请等这一段结束后再测试麦克风。"));
            return;
        }
        // 释放 15 秒热保持中的空闲麦克风流，避免与测试流重叠占用。
        _controller?.ReleaseWarmAudio();
        _micTest ??= new MicLevelTest();
        _micTest.Start(AudioInputPolicy.FromConfigValue(deviceValue), level =>
        {
            _setupForm?.MicTestLevel(level);
            _onboardingForm?.MicTestLevel(level);
        }, ReportMicTestStopped);
    }

    /// <summary>结束麦克风测试。<paramref name="reason"/> 非空时向用户展示停止原因
    /// （例如听写开始触发的强制停止），避免面板静默重置。</summary>
    private void StopMicTest(string? reason = null)
    {
        if (_micTest is not { IsRunning: true }) return;
        _micTest.Stop();
        ReportMicTestStopped(reason);
    }

    private void ReportMicTestStopped(string? reason)
    {
        _setupForm?.MicTestStopped(reason);
        _onboardingForm?.MicTestStopped(reason);
    }

    /// <summary>引导页换输入设备：与设置页保存走同一条事务（换设备会重建控制器并重新探测麦克风）。</summary>
    private void SelectInputDevice(string value)
    {
        if (IsDictating || string.Equals(value, _config.Audio.InputDevice, StringComparison.Ordinal)) return;
        var draft = _config.Clone();
        draft.Audio.InputDevice = value;
        try
        {
            SaveRecognition(draft, null);
        }
        catch (Exception ex)
        {
            AppLog.Warn("coordinator", $"引导页保存输入设备失败：{ex.GetType().Name}");
            _hud?.ShowNotice(L10n.T("保存失败"), ex.Message);
        }
    }

    /// <summary>「复制诊断信息」的正文。只放数字、布尔与枚举名：不含识别文本、设备名、路径与密钥。</summary>
    private string BuildDiagnosticsReport()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var facts = new List<(string Key, string Value)>
        {
            ("version", AppConstants.Version),
            ("os", System.Runtime.InteropServices.RuntimeInformation.OSDescription),
            ("arch", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()),
            ("cpu_cores", Environment.ProcessorCount.ToString(inv)),
            ("asr_state", _asrService.State.ToString()),
            ("asr_threads", _config.Asr.Threads == 0 ? "auto" : _config.Asr.Threads.ToString(inv)),
            ("asr_rtf", _asrService.CalibratedRtf is { } rtf ? rtf.ToString("F3", inv) : "-"),
            ("preview_window_s", _asrService.PreviewWindowSecondsInUse.ToString(inv)),
            ("preload_on_launch", _config.Asr.PreloadOnLaunch ? "1" : "0"),
            ("idle_unload_min", _config.Asr.IdleUnloadMinutes.ToString(inv)),
            ("hotkey", _config.Hotkey.DisplayString + " / " + _config.Hotkey.ModeValue.ToYamlValue()),
            ("input_device", _config.Audio.InputDevice == AudioConfig.Auto ? "auto" : "custom"),
            ("llm_enabled", _config.Llm.Enabled ? "1" : "0"),
            ("qos_opt_out", PowerThrottling.OptedOut is { } qos ? (qos ? "1" : "0") : "-"),
            ("mic_probe", _micProbe.ToString()),
        };
        return DiagnosticsReport.Build(facts, _history.NewestFirst());
    }

    /// <summary>录制热键期间暂停全局热键监听：不然按下当前热键会触发一次听写，而不是被录进设置页。
    /// 正在听写时拒绝，避免销毁用户正在说的内容。</summary>
    private bool BeginHotkeyRecording()
    {
        if (IsDictating) return false;
        _controller?.SuspendHotkeyListening();
        return true;
    }

    private void EndHotkeyRecording()
    {
        try
        {
            _controller?.ResumeHotkeyListening();
        }
        catch (Exception ex)
        {
            // 恢复失败时控制器已把自己标记为未运行，交给就绪重评估的重试路径重新拉起。
            AppLog.Error("coordinator", "恢复热键监听失败，交由就绪重评估重试", ex);
            ReevaluateReadiness();
        }
    }

    private void HideSetupWindowIfVisible()
    {
        if (_userOpenedSetup) return;
        if (_setupForm?.HasUnsavedChanges == true) return;
        if (_setupForm is { Visible: true } form) form.Hide();
    }

    private void SyncSetupWindow(bool forceSetupForm = false)
    {
        // 隐藏状态的设置窗默认不刷（下载进度每 200ms 来一次，隐藏窗的全量控件赋值纯属浪费）；
        // 即将显示的 PresentSetupForced 通过 forceSetupForm=true 在 Show() 前一次性填齐状态。
        if (_setupForm is { IsDisposed: false } && (forceSetupForm || _setupForm.Visible))
        {
            _setupForm.UpdateStatus(
                micProbe: _micProbe,
                asrState: _asrService.State,
                asrFailureMessage: _asrService.FailureMessage,
                downloadProgress: _download.IsDownloading ? _download.Progress : null,
                hotkeyDisplay: _config.Hotkey.DisplayString,
                engineStatus: EngineStatusText(),
                downloadError: _download.Error,
                downloadDetails: _download.Details,
                modelDirectory: _asrService.ModelDirectory,
                micProbeDetail: _micProbeDetail,
                downloadStatus: _download.StatusLine
            );
        }
        SyncOnboarding();
    }

    // ─── 首启引导 ──────────────────────────────────────────────

    /// <summary>用户点托盘菜单「使用引导…」或首次启动时进入。已经打开则只是摆到面前。</summary>
    private void PresentOnboarding()
    {
        if (_onboardingForm is { IsDisposed: false } existing)
        {
            existing.Present();
            return;
        }

        var (corrStatus, corrKey) = LoadCachedApiKey(SecretSlot.LlmCorrection);
        var model = new OnboardingModel
        {
            HotkeyDisplay = _config.Hotkey.DisplayString,
            HotkeyMode = _config.Hotkey.ModeValue,
        };
        model.LoadInitialAiSetup(_config, corrStatus == SecretReadStatus.Ok ? corrKey : "");
        var form = new OnboardingForm(model)
        {
            OnRetryMicProbe = () => ProbeMicrophone(isFirstProbe: false),
            OnStartModelDownload = _download.Start,
            OnCancelModelDownload = _download.Cancel,
            OnSelectInputDevice = SelectInputDevice,
            OnStartMicTest = StartMicTest,
            OnStopMicTest = () => StopMicTest(),
            OnOpenHotkeySettings = () => OpenSetup(SetupTab.Hotkey),
            OnSelectInterfaceLanguage = SwitchInterfaceLanguageFromOnboarding,
            OnTestAiConnection = TestLlmCorrectionAsync,
            OnSaveAiSetup = draft =>
            {
                SaveAiSetupFromOnboarding(draft);
                return Task.CompletedTask;
            },
            OnSkipAiSetup = SkipAiSetupFromOnboarding,
        };
        model.OnRefreshStatus = () => ProbeMicrophone(isFirstProbe: false);
        model.OnFinish = () => form.Close();
        form.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_onboardingForm, form)) { _onboardingForm = null; _onboarding = null; }
            if (!_restartingForLanguage
                && !OnboardingRecord.IsCompleted()
                && OnboardingRecord.MarkDismissed() >= OnboardingRecord.AutoCompleteAfterDismissals)
            {
                // 连续三次 × 关闭引导即视为不再需要自动弹出，后续仍可从托盘菜单「使用引导…」手动打开。
                OnboardingRecord.MarkCompleted();
                OnboardingRecord.ResetDismissals();
            }
            // 引导期间被压住的"未就绪"引导（缺模型等）在引导结束后恢复。
            ReevaluateReadiness();
        };
        _onboarding = model;
        _onboardingForm = form;
        ProbeMicrophoneIfUnknown();
        // 引导窗口出现时，设置窗口不该同时抢在它前面。
        if (_setupForm is { Visible: true } && !_userOpenedSetup) _setupForm.Hide();
        SyncOnboarding();
        form.Present();
    }

    private void SaveAiSetupFromOnboarding(OnboardingAiSetupDraft draft)
    {
        var updated = _config.Clone();
        updated.Llm.BaseUrl = draft.BaseUrl;
        updated.Llm.Model = draft.Model;
        updated.Llm.Enabled = draft.EnableCorrection;
        updated.Assist.Enabled = draft.EnableAssist;
        updated.Assist.LlmSourceValue = AssistLlmSource.ReuseCorrection;
        SaveRecognition(updated, draft.ApiKey);
    }

    private void SkipAiSetupFromOnboarding()
    {
        // 仅在尚未配置主服务商时显式对齐离线听写默认状态，不误伤已有配置用户。
        if (!string.IsNullOrWhiteSpace(_config.Llm.BaseUrl)) return;
        if (!_config.Llm.Enabled && _config.Assist.Enabled) return;
        var updated = _config.Clone();
        updated.Llm.Enabled = false;
        updated.Assist.Enabled = true;
        try
        {
            SaveRecognition(updated, null);
        }
        catch (Exception ex)
        {
            AppLog.Warn("coordinator", $"引导页跳过 AI 配置保存失败：{ex.GetType().Name}");
        }
    }

    private void SyncOnboarding()
    {
        if (_onboarding is not { } model || _onboardingForm is not { IsDisposed: false } form) return;
        model.Mic = _micProbe;
        model.MicDetail = _micProbeDetail;
        model.AsrState = _asrService.State;
        model.DownloadProgress = _download.IsDownloading ? _download.Progress : null;
        model.DownloadStatus = _download.StatusLine;
        model.DownloadError = _download.Error;
        model.HotkeyDisplay = _config.Hotkey.DisplayString;
        model.HotkeyMode = _config.Hotkey.ModeValue;
        model.InputDevice = _config.Audio.InputDevice;
        // 模型字段总是更新（下次 Present 会用到）；整体重排只在窗口可见时做，
        // 否则下载期间每 200ms 一次的全量重排都在白做。
        if (form.Visible) form.RefreshFromModel();
    }

    private void ForwardToOnboarding(OnboardingDictationEvent dictationEvent)
    {
        if (_onboarding is not { } model || _onboardingForm is not { Visible: true } form) return;
        if (model.Handle(dictationEvent)) form.RefreshFromModel();
    }

    // ─── 检查更新 ──────────────────────────────────────────────

    /// <summary>只在用户主动点托盘菜单时跑一次，不做后台自动检查（见 <see cref="Services.UpdateChecker"/> 的注释）。</summary>
    private async Task CheckForUpdatesAsync()
    {
        if (_isCheckingForUpdates) return;
        _isCheckingForUpdates = true;
        try
        {
            var outcome = await UpdateChecker.CheckForUpdateAsync().ConfigureAwait(true);
            switch (outcome)
            {
                case UpdateChecker.Outcome.UpToDate upToDate:
                    ShowInfo(L10n.T("已是最新版本"), L10n.F("当前版本 {0}。", upToDate.Current));
                    break;
                case UpdateChecker.Outcome.UpdateAvailable available:
                    if (AskOpenPage(L10n.T("有新版本可用"),
                            L10n.F("最新版本 {0}，当前版本 {1}。", available.Release.Version, AppConstants.Version)
                            + "\n\n" + L10n.T("是否打开发布页？")))
                    {
                        OpenUrl(available.Release.PageUrl);
                    }
                    break;
                case UpdateChecker.Outcome.Indeterminate indeterminate:
                    if (AskOpenPage(L10n.T("无法比较版本号"),
                            L10n.T("已获取到最新的发布信息，但无法解析版本号。请自行到发布页确认。") + "\n\n" + L10n.T("是否打开发布页？")))
                    {
                        OpenUrl(indeterminate.PageUrl);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("update", $"检查更新失败: {ex.Message}");
            if (AskOpenPage(L10n.T("无法检查更新"),
                    L10n.F("{0}\n可以稍后重试，或直接到 GitHub 发布页查看。", ex.Message) + "\n\n" + L10n.T("是否打开发布页？")))
            {
                OpenUrl(AppConstants.RepositoryUrl + "/releases");
            }
        }
        finally
        {
            _isCheckingForUpdates = false;
        }
    }

    private bool IsLlmConfiguredForQuickToggle()
    {
        if (string.IsNullOrWhiteSpace(_config.Llm.BaseUrl) || string.IsNullOrWhiteSpace(_config.Llm.Model))
            return false;
        var keyResult = LoadCachedApiKey(SecretSlot.LlmCorrection);
        var key = keyResult.Status == SecretReadStatus.Ok ? (keyResult.ApiKey ?? "").Trim() : "";
        return key.Length > 0 || LlmEndpoint.AllowsEmptyApiKey(_config.Llm.BaseUrl);
    }

    private void RefreshTrayInputDevicesAsync()
    {
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_lastTrayDeviceRefreshTicks) < TimeSpan.FromSeconds(5)) return;
        _lastTrayDeviceRefreshTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _ = Task.Run(() =>
        {
            try
            {
                var list = AudioDeviceCatalog.ListCaptureDeviceNames();
                UiDispatcher.Post(() => _cachedInputDevices = list);
            }
            catch { /* 设备枚举失败保留上次缓存 */ }
        });
    }

    private void RequestQuit()
    {
        if (_setupForm is { IsDisposed: false, HasUnsavedChanges: true })
        {
            var answer = MessageBox.Show(
                L10n.T("设置窗口有尚未保存的更改，直接退出将丢失这些修改。确定要退出吗？"),
                L10n.T("有未保存的设置"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes)
            {
                OpenSetup();
                return;
            }
        }
        Application.Exit();
    }

    private void SwitchInterfaceLanguageFromOnboarding(AppLanguage language)
    {
        if (language == L10n.Current) return;
        var updated = _config.Clone();
        updated.UI.InterfaceLanguageValue = language;
        try
        {
            _configStore.Save(updated.Validated());
            _config = updated.Validated();
        }
        catch (Exception ex)
        {
            AppLog.Warn("ui", $"引导页切换界面语言保存失败: {ex.Message}");
            return;
        }
        _restartingForLanguage = true;
        RestartApplication(reopenOnboarding: true);
    }

    private void RestartApplication(bool reopenOnboarding = false)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = reopenOnboarding ? "--restarting --onboarding" : "--restarting",
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("ui", $"重启应用失败: {ex.Message}");
        }
        Application.Exit();
    }

    private static void ShowInfo(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

    private static bool AskOpenPage(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("update", $"打开发布页失败: {ex.Message}");
        }
    }

    private void UpdateTray()
    {
        _tray.Update(_currentState, _config.Hotkey.DisplayString, EngineStatusText());
    }

    /// <summary>
    /// 下载态不是 <see cref="AsrState"/> 的成员——下载是 <see cref="AppCoordinator"/> 的职责
    /// （<see cref="ModelDownloadOrchestrator"/>），不是引擎状态，
    /// 与 macOS <c>ASRService.State</c> 同样不含下载态一致。
    /// </summary>
    private string EngineStatusText()
    {
        if (_download.IsDownloading) return L10n.F("下载中 {0}%", (int)(_download.Progress * 100));

        return _asrService.State switch
        {
            AsrState.Ready => L10n.T("引擎已就绪"),
            AsrState.SuspendedForIdle => L10n.T("引擎已空闲卸载，下次录音自动加载"),
            AsrState.Loading => L10n.T("模型加载中…"),
            AsrState.ModelMissing => L10n.T("需要下载语音模型"),
            AsrState.Unloaded => L10n.T("引擎未加载"),
            AsrState.Failed => L10n.F("模型加载失败: {0}", _asrService.FailureMessage),
            _ => "",
        };
    }
}
