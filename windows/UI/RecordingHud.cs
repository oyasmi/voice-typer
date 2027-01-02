using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using VoiceTyper.Core;
using VoiceTyper.Llm;
using VoiceTyper.Support;
using static VoiceTyper.Support.NativeMethods;

namespace VoiceTyper.UI;

/// <summary>
/// 无边框、置顶、不抢焦点、完全点击穿透的 Windows Fluent 风格听写浮窗。
/// 对应 macOS 的 <c>RecordingHUDController</c>，按 Windows 11 Fluent Design 2 视觉习惯本土化：
///
/// - 紧凑起步 196–280×40px（@96DPI）Fluent 圆角条，出字平滑展宽为 380/540px 预览卡（NearCursor 限 420px），
///   单行确认收束回 128–340px 小确认条；
/// - 左侧单一核心指示器：过程态为 9 柱中心对称滚动波浪（<see cref="HudWaveformModel"/>，60fps 阻尼平滑），
///   结果态为 Fluent 状态圆徽图标；
/// - 右侧按需呈现带微立体底边的 Fluent 键帽徽章（<c>[热键] 跳过</c> / <c>[热键] 结束</c>）与等宽计时；
/// - 保留 Windows 独有的 Preparing / Inserting 阶段、<see cref="ProgressPainted"/> 首帧打点与
///   <c>HudCornerStrategyTests</c> 双圆角不变量（分层禁 DWM 圆角走 Region，不透明优先 DWM 圆角）。
/// 所有方法必须在 UI 线程调用。
/// </summary>
internal sealed class RecordingHud : Form
{
    private enum Phase { Hidden, Preparing, Recording, Recognizing, Inserting, Transient }
    private enum Glyph { None, Check, Cross, Exclaim }

    // ─── 几何常量（96 DPI 下的逻辑像素，绘制与布局时经 S() 缩放）───────────
    private const int CompactHeight = 40;
    private const int RegionCornerRadius = 10;
    private const int PreviewPadTop = 4;
    private const int PreviewPadBottom = 12;
    private const int HorizontalInset = 14;
    /// <summary>底部落点距 WorkingArea 下沿（任务栏上沿）的间距：20px 为 Win11 Flyout 黄金间距，不压聊天/终端输入栏。</summary>
    private const int BottomInset = 20;
    private const int CursorGap = 20;
    private const int CaretGap = 8;
    private const int ScreenMargin = 16;
    private const int PreviewMaxLines = 3;
    private const int LineShrinkDelayMs = 600;
    private const int AutoSwitchDeviceHintMs = 1800;
    private const int CountdownSeconds = 15;
    private const int TailFadeDurationMs = 280;
    private const int MorphDurationMs = 150;
    private const int FadeInDurationMs = 140;
    private const int FadeOutDurationMs = 120;

    // ─── Fluent Design 2 Dark 语义色板 ──────────────────────────────────
    private static readonly Color SurfaceTop = Color.FromArgb(42, 43, 48);
    private static readonly Color SurfaceBottom = Color.FromArgb(28, 29, 33);
    private static readonly Color PreparingColor = Color.FromArgb(156, 163, 175);
    private static readonly Color RecordingColor = Color.FromArgb(255, 92, 92);
    private static readonly Color RecordingPeakColor = Color.FromArgb(255, 205, 200);
    private static readonly Color RecognizingColor = Color.FromArgb(252, 185, 65);
    private static readonly Color CorrectingStartColor = Color.FromArgb(96, 205, 255);
    private static readonly Color CorrectingEndColor = Color.FromArgb(146, 138, 255);
    /// <summary>改写与回复 / 生成模式 Fluent 紫光色板。</summary>
    private static readonly Color AssistStartColor = Color.FromArgb(177, 123, 255);
    private static readonly Color AssistEndColor = Color.FromArgb(143, 117, 255);
    private static readonly Color AssistPeakColor = Color.FromArgb(243, 232, 255);
    private static readonly Color InsertingColor = Color.FromArgb(88, 212, 232);
    private static readonly Color SuccessColor = Color.FromArgb(84, 214, 128);
    private static readonly Color ErrorColor = Color.FromArgb(255, 99, 105);
    private static readonly Color CanceledColor = Color.FromArgb(172, 176, 184);

    private readonly System.Windows.Forms.Timer _animationTimer;
    private readonly Font _statusFont;
    private readonly Font _timerFont;
    private readonly Font _previewFont;
    private readonly PreviewMeasurements _previewMeasurements = new();
    private readonly Font _keycapKeyFont;
    private readonly Font _keycapActionFont;

    private readonly HudWaveformModel _waveform = new();
    private readonly float[] _lastPaintedBarHeights = new float[HudWaveformModel.BarCount];
    private int _lastPaintedElapsedSeconds = -1;
    private int _lastPaintedWaitingSeconds = -1;
    private long _lastFrameTimestamp = Stopwatch.GetTimestamp();
    private double _shimmerPhase;
    private double _caretBlinkPhase;

    private Phase _phase = Phase.Hidden;
    private long _startedTimestamp = Stopwatch.GetTimestamp();
    private double _frozenElapsedSeconds;
    private long _recognizingStartedAt;
    private string _statusText = "";
    private string _preparingStatusText = L10n.T("麦克风启动中…");
    private string _recordingStatusText = L10n.T("录音中");
    private string _recognizingStatusText = L10n.T("识别中");
    private string? _activeInputDeviceName;
    private HudShortcutBadge? _shortcutBadge;

    private string[] _previewLines = Array.Empty<string>();
    private bool _previewDidScroll;
    private string _lastPreviewSource = "";
    private int _changedChars;
    private long _previewChangedAt;

    private Glyph _glyph = Glyph.None;
    private Color _accent = RecordingColor;
    private HudTheme _theme = HudTheme.Dictation;
    private bool _statusWarning;
    private bool _isCorrecting;
    // 字段名由 HudCornerStrategyTests 通过反射检查，不得改名。
    private bool _useDwmRoundCorners;

    private HudPlacement _placement = HudPlacement.BottomCenter;
    private double _userOpacity;
    private double _fadeFromOpacity;
    private double _fadeTargetOpacity;
    private long _fadeStartedAt;
    private int _fadeDurationMs;
    private bool _isFading;
    private bool _hideAfterFade;

    // ─── 平滑几何形变插值状态 ──────────────────────────────────────────
    private Rectangle _morphFromBounds;
    private Rectangle _morphTargetBounds;
    private long _morphStartedAt;
    private bool _isMorphing;

    // ─── 定位与锚点状态 ────────────────────────────────────────────────
    private Point _anchor;
    private readonly record struct FollowPoint(int X, int CaretTop, int CaretBottom, HudCaretPlacement Placement);
    private FollowPoint _follow;
    private bool _followUsesFocusScreenFallback;
    private int _currentWidth;
    private int _widthFloor;
    private int _lineSlots;
    private Screen? _targetScreen;

    private System.Windows.Forms.Timer? _lineShrinkTimer;
    private System.Windows.Forms.Timer? _transientHideTimer;
    private System.Windows.Forms.Timer? _warningRestoreTimer;
    private System.Windows.Forms.Timer? _deviceHintRestoreTimer;
    private System.Windows.Forms.Timer? _collapseTimer;

    /// <summary>系统关闭动画（设置 → 辅助功能 → 视觉效果 → 动画效果）时禁用波浪/流光/形变/呼吸，
    /// 保留静态对称弧线与瞬时过渡。</summary>
    private static bool MotionEnabled => SystemInformation.UIEffectsEnabled;

    /// <summary>"麦克风启动中"（false）/"录音中"（true）第一次真正画到屏幕上时触发，参数二是
    /// <see cref="Stopwatch"/> 时间戳，供耗时日志打点。</summary>
    public Action<bool, long>? ProgressPainted;
    private bool? _pendingPaintReady;

    public RecordingHud(UIConfig uiConfig)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        AccessibleName = "VoiceTyper";
        AccessibleDescription = L10n.T("语音输入状态指示");
        AccessibleRole = AccessibleRole.StatusBar;
        _userOpacity = Math.Clamp(uiConfig.Opacity, ConfigLimits.OpacityMin, ConfigLimits.OpacityMax);
        Opacity = EffectiveOpacity;
        _placement = uiConfig.HudPositionValue;
        BackColor = SurfaceBottom;
        DoubleBuffered = true;
        Size = new Size(S(HudTextLayout.CompactMinWidth), S(CompactHeight));
        _currentWidth = HudTextLayout.CompactMinWidth;

        _statusFont = UiFonts.Get(9.25f, bold: true);
        _timerFont = new Font("Consolas", 8.75f, FontStyle.Regular);
        _previewFont = UiFonts.Get(10.5f);
        _keycapKeyFont = UiFonts.Get(8.0f, bold: true);
        _keycapActionFont = UiFonts.Get(8.25f);

        HandleCreated += (_, _) => RefreshCornerStrategy();
        Resize += (_, _) => ApplyRoundedRegionIfNeeded();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemDisplayOrPreferenceChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemDisplayOrPreferenceChanged;

        _animationTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animationTimer.Tick += (_, _) => AnimationTick();
    }

    private double EffectiveOpacity => SystemInformation.HighContrast ? 1.0 : _userOpacity;

    private void OnSystemDisplayOrPreferenceChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _targetScreen = null;
                if (!_isFading)
                {
                    Opacity = EffectiveOpacity;
                    RefreshCornerStrategy();
                }
                if (Visible)
                {
                    _targetScreen = ResolveTargetScreen();
                    ComputeAnchor(_targetScreen);
                    Relayout(allowMorph: false);
                }
            });
        }
        catch { /* 窗体关闭竞态忽略 */ }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 保持完全点击穿透、不抢焦点、不入任务栏。
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    private int S(int pixels) => (int)Math.Round(pixels * DeviceDpi / 96.0);
    private float S(float pixels) => pixels * DeviceDpi / 96f;

    /// <summary>"不显示"下要跳过的过程类展示（录音、预览、识别、成功、取消）。</summary>
    private bool SuppressesProgress => _placement == HudPlacement.Hidden;

    // ─── 公共接口 ─────────────────────────────────────────────────

    /// <summary>已按下热键、麦克风正在打开：冷灰/紫光低幅唤醒波、不计时，明确传达"正在唤醒麦克风"或"正在读取选区"。</summary>
    public void ShowPreparing(HudTheme theme = HudTheme.Dictation, string? customStatus = null, HudShortcutBadge? shortcutBadge = null)
    {
        if (SuppressesProgress) return;
        ResetTimers();

        _phase = Phase.Preparing;
        _theme = theme;
        _isCorrecting = false;
        _widthFloor = 0;
        _glyph = Glyph.None;
        _accent = theme == HudTheme.Assist ? AssistStartColor : PreparingColor;
        _activeInputDeviceName = null;
        _shortcutBadge = shortcutBadge;
        _preparingStatusText = !string.IsNullOrWhiteSpace(customStatus)
            ? customStatus!
            : L10n.T("麦克风启动中…");
        SetStatus(_preparingStatusText);
        _waveform.Reset(HudWaveformModel.Mode.Preparing, NowSeconds());
        SetPreviewSource("");
        _pendingPaintReady = false;
        Present(anchorToScreen: true);
        EnsureFrameLoopRunning();
    }

    /// <summary>仅当当前仍停留在选区读取等待态时隐藏浮窗，防止迟到回调冲掉已切入录音/错误的新阶段。</summary>
    public void HideSelectionWaiting()
    {
        if (_phase == Phase.Preparing && _theme == HudTheme.Assist)
        {
            HideHud();
        }
    }

    /// <param name="inputDeviceName">本次录音实际使用的输入设备名。</param>
    /// <param name="switchedByAuto">是否由「自动」策略从蓝牙切换至内置麦克风（仅此时在开头短暂展示）。</param>
    /// <param name="shortcutBadge">可选键帽提示（如 Toggle 模式下的 <c>[热键] 结束</c>）。</param>
    public void ShowRecording(
        string? inputDeviceName,
        bool switchedByAuto = false,
        HudShortcutBadge? shortcutBadge = null,
        HudTheme theme = HudTheme.Dictation,
        string? customStatus = null)
    {
        if (SuppressesProgress) return;
        ResetTimers();
        var keepAnchor = _phase == Phase.Preparing && Visible;

        _phase = Phase.Recording;
        _theme = theme;
        _isCorrecting = false;
        if (!keepAnchor) _widthFloor = 0;
        _startedTimestamp = Stopwatch.GetTimestamp();
        _glyph = Glyph.None;
        _accent = theme == HudTheme.Assist ? AssistStartColor : RecordingColor;
        _activeInputDeviceName = string.IsNullOrWhiteSpace(inputDeviceName) ? null : inputDeviceName;
        _shortcutBadge = shortcutBadge;
        _recordingStatusText = !string.IsNullOrWhiteSpace(customStatus)
            ? customStatus!
            : HudTextLayout.FormatRecordingStatus(_activeInputDeviceName, switchedByAuto);
        SetStatus(_recordingStatusText);
        if (string.IsNullOrWhiteSpace(customStatus) && switchedByAuto && !string.IsNullOrWhiteSpace(_activeInputDeviceName))
        {
            ScheduleDeviceHintRestore();
        }
        _waveform.Reset(HudWaveformModel.Mode.Recording, NowSeconds());
        SetPreviewSource("");
        _pendingPaintReady = true;
        Present(anchorToScreen: !keepAnchor);
        EnsureFrameLoopRunning();
    }

    public void SetRecognizing(string? customStatus = null)
    {
        if (SuppressesProgress) return;
        CancelTransientHide();
        CancelWarningRestore();
        CancelDeviceHintRestore();
        _isCorrecting = false;
        _phase = Phase.Recognizing;
        _recognizingStartedAt = Stopwatch.GetTimestamp();
        _recognizingStatusText = !string.IsNullOrWhiteSpace(customStatus) ? customStatus! : L10n.T("识别中");
        SetStatus(_recognizingStatusText);
        _shortcutBadge = null;
        _accent = _theme == HudTheme.Assist ? AssistStartColor : RecognizingColor;
        _glyph = Glyph.None;
        _frozenElapsedSeconds = ElapsedRecordingSeconds();
        _waveform.Reset(HudWaveformModel.Mode.Recognizing, NowSeconds());
        EnsureFrameLoopRunning();
        RelayoutIfVisible();
    }

    /// <summary>识别已出结果、正在等待粘贴上屏。</summary>
    public void SetInserting()
    {
        if (SuppressesProgress || _phase is not (Phase.Recognizing or Phase.Inserting)) return;
        CancelWarningRestore();
        _isCorrecting = false;
        _phase = Phase.Inserting;
        _shortcutBadge = null;
        _accent = _theme == HudTheme.Assist ? AssistEndColor : InsertingColor;
        SetStatus(L10n.T("正在输入…"));
        _waveform.Reset(HudWaveformModel.Mode.Inserting, NowSeconds());
        EnsureFrameLoopRunning();
        RelayoutIfVisible();
    }

    /// <summary>本地识别已出结果，正在等 LLM 校对。</summary>
    public void SetCorrecting(string? skipHotkey = null)
    {
        if (SuppressesProgress || _phase != Phase.Recognizing) return;
        CancelWarningRestore();
        _theme = HudTheme.Dictation;
        _isCorrecting = true;
        _recognizingStatusText = L10n.T("校对中…");
        SetStatus(_recognizingStatusText);
        _shortcutBadge = string.IsNullOrWhiteSpace(skipHotkey)
            ? null
            : new HudShortcutBadge(skipHotkey!.Trim(), L10n.T("跳过"));
        _accent = CorrectingStartColor;
        _waveform.Reset(HudWaveformModel.Mode.Correcting, NowSeconds());
        EnsureFrameLoopRunning();
        RelayoutIfVisible();
    }

    /// <summary>改写与回复 / 生成指令已识别完成、正在等待 LLM 响应：紫光流扫，键帽严格仅显示 <c>[Esc] 取消</c>。</summary>
    public void SetAssisting(AssistTask mode)
    {
        if (SuppressesProgress || _phase != Phase.Recognizing) return;
        CancelWarningRestore();
        _theme = HudTheme.Assist;
        _isCorrecting = true;
        _recognizingStatusText = mode == AssistTask.Generate
            ? L10n.T("生成中…")
            : L10n.T("处理中…");
        SetStatus(_recognizingStatusText);
        _shortcutBadge = new HudShortcutBadge("Esc", L10n.T("取消"));
        _accent = AssistStartColor;
        _waveform.Reset(HudWaveformModel.Mode.Correcting, NowSeconds());
        EnsureFrameLoopRunning();
        RelayoutIfVisible();
    }

    /// <summary>流式解析到首行 <c>&lt;mode&gt;</c> 标签后，将等待文案从「处理中…」实时更新为「改写中…」/「回复中…」。</summary>
    public void UpdateAssistMode(AssistMode mode, bool preservesOriginal)
    {
        if (SuppressesProgress || _phase != Phase.Recognizing || _theme != HudTheme.Assist) return;
        _recognizingStatusText = mode == AssistMode.Reply
            ? L10n.T("回复中…")
            : preservesOriginal ? L10n.T("改写中 · 保留原文") : L10n.T("改写中…");
        if (!_statusWarning)
        {
            SetStatus(_recognizingStatusText);
        }
        RelayoutIfVisible();
    }

    /// <summary>改写与回复前置门禁拒止短时提示（1.8s，不受「不显示」隐藏）。</summary>
    public void ShowAssistRejection(string message) =>
        ShowTransient(
            L10n.T("已跳过"),
            message,
            Glyph.Exclaim,
            AssistStartColor,
            TimeSpan.FromSeconds(1.8));

    public void SetEngineWait(bool waiting)
    {
        if (SuppressesProgress || _isCorrecting) return;
        CancelWarningRestore();
        switch (_phase)
        {
            case Phase.Recognizing:
                _recognizingStatusText = waiting ? L10n.T("正在加载识别模型…") : L10n.T("识别中");
                SetStatus(_recognizingStatusText);
                RelayoutIfVisible();
                break;
            case Phase.Recording:
                CancelDeviceHintRestore();
                SetStatus(waiting ? L10n.T("录音中 · 模型加载中…") : _recordingStatusText);
                RelayoutIfVisible();
                break;
        }
    }

    public void HideHud()
    {
        _previewMeasurements.Clear();
        ResetTimers();
        _phase = Phase.Hidden;
        _isCorrecting = false;
        _pendingPaintReady = null;
        _activeInputDeviceName = null;
        _waveform.Reset(HudWaveformModel.Mode.Idle, NowSeconds());
        if (Visible && CanFade)
        {
            _hideAfterFade = true;
            StartFade(0.0, FadeOutDurationMs);
            return;
        }
        HideNow();
    }

    private void HideNow()
    {
        _animationTimer.Stop();
        _isFading = false;
        _isMorphing = false;
        _hideAfterFade = false;
        SetPreviewSource("");
        CancelLineShrink();
        _lineSlots = 0;
        _widthFloor = 0;
        _shortcutBadge = null;
        if (Visible) Hide();
        Opacity = EffectiveOpacity;
    }

    /// <summary>显示流式 partial 文本。本地识别引擎给出的是<b>全量</b>预览，这里整体替换而非追加。</summary>
    public void ShowPreview(string accumulated)
    {
        if (SuppressesProgress || _phase is not (Phase.Recording or Phase.Recognizing)) return;

        if (string.IsNullOrWhiteSpace(accumulated))
        {
            if (_previewLines.Length > 0 && _collapseTimer is null)
            {
                var timer = new System.Windows.Forms.Timer { Interval = 400 };
                timer.Tick += (_, _) =>
                {
                    CancelCollapse();
                    SetPreviewSource("");
                    Relayout(allowMorph: true);
                };
                _collapseTimer = timer;
                timer.Start();
            }
            return;
        }

        CancelCollapse();
        var previous = _lastPreviewSource;
        if (string.Equals(previous, accumulated, StringComparison.Ordinal)) return;
        SetPreviewSource(accumulated);
        _changedChars = accumulated.Length - CommonPrefixLength(previous, accumulated);
        _previewChangedAt = Stopwatch.GetTimestamp();
        Relayout(allowMorph: true);
    }

    private static int CommonPrefixLength(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i;
    }

    /// <summary>实时音量电平（线性 RMS），驱动 9 柱中心对称滚动波浪。仅录音阶段生效。</summary>
    public void UpdateLevel(float level)
    {
        if (_phase != Phase.Recording) return;
        _waveform.IngestLevel(level);
    }

    public void ShowSuccess(
        string? note = null,
        string? customStatus = null,
        HudTheme theme = HudTheme.Dictation,
        HudShortcutBadge? shortcutBadge = null,
        bool showsWhenHidden = false)
    {
        if (SuppressesProgress && !showsWhenHidden) return;
        var hasNote = !string.IsNullOrEmpty(note);
        var accent = hasNote
            ? RecognizingColor
            : (theme == HudTheme.Assist ? AssistStartColor : SuccessColor);
        ShowTransient(
            !string.IsNullOrWhiteSpace(customStatus) ? customStatus! : L10n.T("已输入"),
            note ?? "",
            Glyph.Check,
            accent,
            TimeSpan.FromSeconds(showsWhenHidden ? 2.5 : (hasNote ? 1.8 : (shortcutBadge is not null ? 1.2 : 0.7))),
            shortcutBadge);
    }

    public void ShowError(string message) =>
        ShowTransient(
            L10n.T("错误"),
            string.IsNullOrEmpty(message) ? L10n.T("服务异常") : message,
            Glyph.Exclaim,
            ErrorColor,
            TimeSpan.FromSeconds(2.5));

    public void ShowNoSpeech() =>
        ShowTransient(
            L10n.T("没有识别到内容"),
            L10n.T("没听到说话内容，请确认麦克风未静音、输入设备选择正确。"),
            Glyph.Exclaim,
            RecognizingColor,
            TimeSpan.FromSeconds(2.5));

    public void ShowNotice(string status, string message)
    {
        if (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting) return;
        ShowTransient(status, message, Glyph.Exclaim, RecognizingColor, TimeSpan.FromSeconds(2.5));
    }

    public void ShowCopied()
    {
        if (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting) return;
        ShowTransient(
            L10n.T("已复制"),
            L10n.T("上一次的识别结果已复制到剪贴板，可手动粘贴。"),
            Glyph.Check,
            SuccessColor,
            TimeSpan.FromSeconds(1.8));
    }

    public void ShowCanceled()
    {
        if (SuppressesProgress) return;
        ShowTransient(L10n.T("已取消"), "", Glyph.Cross, CanceledColor, TimeSpan.FromSeconds(1.0));
    }

    public void FlashWarning(string message)
    {
        if (_phase is not (Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting)) return;

        CancelWarningRestore();
        _statusText = _phase == Phase.Recording
            ? HudTextLayout.FormatWarningStatus(message, _activeInputDeviceName)
            : (string.IsNullOrEmpty(message) ? L10n.T("识别提示") : message);
        _statusWarning = true;
        RelayoutIfVisible();

        var timer = new System.Windows.Forms.Timer { Interval = 1400 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _warningRestoreTimer = null;
            _statusWarning = false;
            _statusText = _phase switch
            {
                Phase.Preparing => _preparingStatusText,
                Phase.Recording => _recordingStatusText,
                Phase.Inserting => L10n.T("正在输入…"),
                _ => _recognizingStatusText,
            };
            Invalidate();
        };
        _warningRestoreTimer = timer;
        timer.Start();
    }

    public void ApplyConfig(UIConfig config)
    {
        ApplyOpacity(config.Opacity);
        _placement = config.HudPositionValue;
        if (SuppressesProgress && (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting))
        {
            HideHud();
        }
    }

    public void ApplyOpacity(double opacity)
    {
        _isFading = false;
        _userOpacity = Math.Clamp(opacity, ConfigLimits.OpacityMin, ConfigLimits.OpacityMax);
        Opacity = EffectiveOpacity;
        RefreshCornerStrategy();
        if (_hideAfterFade) HideNow();
    }

    public void ShowSample(HudPlacement? placement = null)
    {
        if (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting) return;
        if (placement is { } preview) _placement = preview;
        if (SuppressesProgress)
        {
            HideHud();
            return;
        }
        ShowTransient(
            L10n.T("浮窗预览"),
            L10n.T("听写时，识别出的文字会实时显示在这里。"),
            Glyph.Check,
            SuccessColor,
            TimeSpan.FromSeconds(2));
    }

    // ─── 内部状态与计时器 ─────────────────────────────────────────

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void SetStatus(string text)
    {
        _statusText = text;
        _statusWarning = false;
        // 仅播报通用阶段文案，严禁把识别预览或选区正文写入无障碍名称。
        AccessibleName = text;
        if (IsHandleCreated)
        {
            AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        }
    }

    private void SetPreviewSource(string text)
    {
        _lastPreviewSource = text;
        _changedChars = 0;
        if (string.IsNullOrEmpty(text))
        {
            _previewLines = Array.Empty<string>();
            _previewMeasurements.Clear();
            _previewDidScroll = false;
        }
    }

    private void ShowTransient(
        string status,
        string message,
        Glyph glyph,
        Color accent,
        TimeSpan autoHideAfter,
        HudShortcutBadge? shortcutBadge = null)
    {
        ResetTimers();
        _waveform.Reset(HudWaveformModel.Mode.Idle, NowSeconds());

        var wasVisible = Visible;
        _phase = Phase.Transient;
        _isCorrecting = false;
        _pendingPaintReady = null;
        _shortcutBadge = shortcutBadge;
        _glyph = glyph;
        _accent = accent;
        // 无正文的单行确认（「已输入」「已取消」等）重置宽度下限，优雅收敛回紧凑确认条。
        if (string.IsNullOrWhiteSpace(message)) _widthFloor = 0;
        SetStatus(status);
        SetPreviewSource(message);
        Present(anchorToScreen: !wasVisible);

        var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, (int)autoHideAfter.TotalMilliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _transientHideTimer = null;
            HideHud();
        };
        _transientHideTimer = timer;
        timer.Start();
    }

    private void ScheduleDeviceHintRestore()
    {
        CancelDeviceHintRestore();
        var timer = new System.Windows.Forms.Timer { Interval = AutoSwitchDeviceHintMs };
        timer.Tick += (_, _) =>
        {
            CancelDeviceHintRestore();
            if (_phase != Phase.Recording) return;
            _recordingStatusText = L10n.T("录音中");
            if (!_statusWarning)
            {
                SetStatus(_recordingStatusText);
                Invalidate();
            }
        };
        _deviceHintRestoreTimer = timer;
        timer.Start();
    }

    private void ResetTimers()
    {
        CancelTransientHide();
        CancelWarningRestore();
        CancelDeviceHintRestore();
        CancelCollapse();
        CancelLineShrink();
    }

    private void CancelTransientHide()
    {
        _transientHideTimer?.Stop();
        _transientHideTimer?.Dispose();
        _transientHideTimer = null;
    }

    private void CancelWarningRestore()
    {
        _warningRestoreTimer?.Stop();
        _warningRestoreTimer?.Dispose();
        _warningRestoreTimer = null;
        _statusWarning = false;
    }

    private void CancelDeviceHintRestore()
    {
        _deviceHintRestoreTimer?.Stop();
        _deviceHintRestoreTimer?.Dispose();
        _deviceHintRestoreTimer = null;
    }

    private void CancelCollapse()
    {
        _collapseTimer?.Stop();
        _collapseTimer?.Dispose();
        _collapseTimer = null;
    }

    private void CancelLineShrink()
    {
        _lineShrinkTimer?.Stop();
        _lineShrinkTimer?.Dispose();
        _lineShrinkTimer = null;
    }

    // ─── 统一 60fps 帧循环（波形 + 形变 + 淡入淡出 + 流光 + 光标）─────────

    private bool HasActiveAnimation =>
        _isFading
        || _isMorphing
        || (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting);

    private void EnsureFrameLoopRunning()
    {
        if (!HasActiveAnimation) return;
        // 即使关闭动画，录音/识别仍需约 60fps 或低频刷新倒计时/等待秒数；这里统一由帧循环按需驱动，
        // 关闭动画且无淡入淡出时把刷新降到 250ms 省电。
        var desiredInterval = (MotionEnabled || _isFading || _isMorphing) ? 16 : 250;
        if (_animationTimer.Interval != desiredInterval) _animationTimer.Interval = desiredInterval;
        if (!_animationTimer.Enabled)
        {
            _lastFrameTimestamp = Stopwatch.GetTimestamp();
            _animationTimer.Start();
        }
    }

    private void AnimationTick()
    {
        var nowTs = Stopwatch.GetTimestamp();
        var dt = (nowTs - _lastFrameTimestamp) / (double)Stopwatch.Frequency;
        _lastFrameTimestamp = nowTs;
        var nowSec = nowTs / (double)Stopwatch.Frequency;

        bool needsRepaint = false;
        if (_isFading)
        {
            StepFade(nowTs);
            needsRepaint = true;
        }
        if (_isMorphing)
        {
            StepMorph(nowTs);
            needsRepaint = true;
        }

        if (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting)
        {
            _waveform.Step(dt, nowSec, MotionEnabled);
            var heights = _waveform.DisplayedHeights;
            for (int i = 0; i < HudWaveformModel.BarCount; i++)
            {
                if (Math.Abs(heights[i] - _lastPaintedBarHeights[i]) > 0.02f)
                {
                    _lastPaintedBarHeights[i] = heights[i];
                    needsRepaint = true;
                }
            }
            if (_isCorrecting && MotionEnabled)
            {
                _shimmerPhase = (_shimmerPhase + dt / 1.35) % 1.0;
                needsRepaint = true;
            }
            if (_phase == Phase.Recording && MotionEnabled)
            {
                _caretBlinkPhase = (_caretBlinkPhase + dt * 5.4) % (Math.PI * 2);
                needsRepaint = true;
            }
            if (_changedChars > 0 && MotionEnabled
                && Stopwatch.GetElapsedTime(_previewChangedAt).TotalMilliseconds < TailFadeDurationMs + 32)
            {
                needsRepaint = true;
            }
            if (_phase == Phase.Recording)
            {
                var elapsed = (int)ElapsedRecordingSeconds();
                if (elapsed != _lastPaintedElapsedSeconds)
                {
                    _lastPaintedElapsedSeconds = elapsed;
                    needsRepaint = true;
                }
            }
            else if (_phase is Phase.Recognizing or Phase.Inserting)
            {
                var waited = (int)Stopwatch.GetElapsedTime(_recognizingStartedAt).TotalSeconds;
                if (waited != _lastPaintedWaitingSeconds)
                {
                    _lastPaintedWaitingSeconds = waited;
                    if (waited > 2) needsRepaint = true;
                }
            }
        }

        if (Visible && needsRepaint) Invalidate();

        if (!HasActiveAnimation)
        {
            _animationTimer.Stop();
        }
    }

    // ─── 淡入淡出与形变插值 ────────────────────────────────────────

    private bool CanFade => MotionEnabled && EffectiveOpacity < 1.0 && IsHandleCreated;

    private void StartFade(double target, int durationMs)
    {
        _fadeFromOpacity = Opacity;
        _fadeTargetOpacity = target;
        _fadeStartedAt = Stopwatch.GetTimestamp();
        _fadeDurationMs = Math.Max(1, durationMs);
        _isFading = true;
        EnsureFrameLoopRunning();
    }

    private void StepFade(long nowTs)
    {
        var elapsedMs = (nowTs - _fadeStartedAt) * 1000.0 / Stopwatch.Frequency;
        var t = Math.Clamp(elapsedMs / _fadeDurationMs, 0.0, 1.0);
        // ease-out cubic
        var eased = 1.0 - Math.Pow(1.0 - t, 3);
        Opacity = _fadeFromOpacity + (_fadeTargetOpacity - _fadeFromOpacity) * eased;
        if (t < 1.0) return;

        Opacity = _fadeTargetOpacity;
        _isFading = false;
        if (_hideAfterFade) HideNow();
    }

    private void StartMorphOrSetBounds(Rectangle target, bool allowMorph)
    {
        if (Bounds == target && !_isMorphing) return;
        if (!allowMorph || !Visible || !MotionEnabled)
        {
            _isMorphing = false;
            if (Bounds != target) Bounds = target;
            return;
        }
        _morphFromBounds = Bounds;
        _morphTargetBounds = target;
        _morphStartedAt = Stopwatch.GetTimestamp();
        _isMorphing = true;
        EnsureFrameLoopRunning();
    }

    private void StepMorph(long nowTs)
    {
        var elapsedMs = (nowTs - _morphStartedAt) * 1000.0 / Stopwatch.Frequency;
        var t = Math.Clamp(elapsedMs / MorphDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3);
        var next = new Rectangle(
            Lerp(_morphFromBounds.X, _morphTargetBounds.X, eased),
            Lerp(_morphFromBounds.Y, _morphTargetBounds.Y, eased),
            Lerp(_morphFromBounds.Width, _morphTargetBounds.Width, eased),
            Lerp(_morphFromBounds.Height, _morphTargetBounds.Height, eased));
        if (Bounds != next) Bounds = next;
        if (t >= 1.0)
        {
            _isMorphing = false;
            if (Bounds != _morphTargetBounds) Bounds = _morphTargetBounds;
        }
    }

    private static int Lerp(int from, int to, double t) => (int)Math.Round(from + (to - from) * t);

    // ─── 布局与定位 ────────────────────────────────────────────────────

    private HudPlacement EffectivePlacement => SuppressesProgress ? HudPlacement.BottomCenter : _placement;

    private void Present(bool anchorToScreen)
    {
        var wasVisible = Visible;
        if (anchorToScreen)
        {
            _followUsesFocusScreenFallback = false;
            if (EffectivePlacement == HudPlacement.NearCursor)
            {
                (_follow, _targetScreen, _followUsesFocusScreenFallback) = ResolveFollowPointAndScreen();
                if (!_followUsesFocusScreenFallback)
                {
                    // 锁定展开方向（按最大三行高度预判空间，防止长高时突然上下翻转）。
                    var wa = _targetScreen.WorkingArea;
                    var reservedHeight = S(CompactHeight) + S(PreviewPadTop) + PreviewMaxLines * PreviewLineHeight() + S(PreviewPadBottom);
                    var locked = HudTextLayout.ChooseCaretPlacement(
                        _follow.CaretTop, _follow.CaretBottom, reservedHeight,
                        wa.Top, wa.Bottom, S(CaretGap), S(ScreenMargin));
                    _follow = _follow with { Placement = locked };
                }
            }
            else
            {
                _targetScreen = ResolveTargetScreen();
            }
            ComputeAnchor(_targetScreen);
        }
        else if (_targetScreen is null)
        {
            _targetScreen = ResolveTargetScreen();
            ComputeAnchor(_targetScreen);
        }

        Relayout(allowMorph: wasVisible);

        if (!wasVisible)
        {
            var initialDpi = DeviceDpi;
            if (CanFade)
            {
                Opacity = 0;
                Show();
                StartFade(EffectiveOpacity, FadeInDurationMs);
            }
            else
            {
                Show();
            }
            // 隐藏态跨 DPI 显示器首次显示时，Show() 期间可能触发 WM_DPICHANGED 且当时 Visible 尚未生效：
            // 立即按新 DPI 重算锚点与尺寸，避免首帧沿用旧屏缩放。
            if (DeviceDpi != initialDpi)
            {
                if (_targetScreen is not null) ComputeAnchor(_targetScreen);
                Relayout(allowMorph: false);
            }
        }
        else if (_hideAfterFade)
        {
            _hideAfterFade = false;
            StartFade(EffectiveOpacity, FadeInDurationMs);
        }
        Invalidate();
    }

    private Screen ResolveTargetScreen()
    {
        try
        {
            if (EffectivePlacement == HudPlacement.NearCursor && !_followUsesFocusScreenFallback)
            {
                return Screen.FromPoint(new Point(_follow.X, _follow.CaretBottom));
            }
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero) return Screen.FromHandle(fg);
        }
        catch
        {
            // 落到主屏。
        }
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void ComputeAnchor(Screen screen)
    {
        var wa = screen.WorkingArea;
        switch (EffectivePlacement)
        {
            case HudPlacement.BottomRight:
                _anchor = new Point(wa.Right - S(ScreenMargin), wa.Bottom - S(BottomInset));
                break;
            case HudPlacement.NearCursor when !_followUsesFocusScreenFallback:
                _anchor = new Point(_follow.X, _follow.CaretBottom);
                break;
            default:
                _anchor = new Point(wa.Left + wa.Width / 2, wa.Bottom - S(BottomInset));
                break;
        }
    }

    private (FollowPoint Point, Screen TargetScreen, bool UseFocusScreenFallback) ResolveFollowPointAndScreen()
    {
        var fallbackScreen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        if (CaretLocator.TryGetScreenRect(out var caret))
        {
            var pt = new FollowPoint(caret.Left, caret.Top, caret.Bottom, HudCaretPlacement.Below);
            var screen = Screen.FromPoint(new Point(caret.Left, caret.Bottom));
            return (pt, screen, false);
        }
        var cursor = Cursor.Position;
        var cursorScreen = Screen.FromPoint(cursor);
        try
        {
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var fgScreen = Screen.FromHandle(fg);
                if (!ResultCardLayout.ShouldFollowMouseFallback(fgScreen.DeviceName, cursorScreen.DeviceName))
                {
                    // 鼠标停在非焦点副屏时禁止跨屏漂移，锁定到前台焦点窗口所在屏幕底部居中。
                    return (default, fgScreen, true);
                }
                fallbackScreen = fgScreen;
            }
            else
            {
                fallbackScreen = cursorScreen;
            }
        }
        catch
        {
            fallbackScreen = cursorScreen;
        }
        var gap = S(CursorGap) - S(CaretGap);
        return (new FollowPoint(cursor.X, cursor.Y - gap, cursor.Y + gap, HudCaretPlacement.Below), fallbackScreen, false);
    }

    private void Relayout(bool allowMorph = false)
    {
        var screen = _targetScreen ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var wa = screen.WorkingArea;
        var placement = EffectivePlacement;
        var placementCap = HudTextLayout.MaxWidthForPlacement(placement);
        var maxWidthPx = Math.Min(S(placementCap), (int)(wa.Width * 0.5));

        using (var g = CreateGraphics())
        {
            var format = _previewFormat;
            float Measure(string s) => g.MeasureString(s, _previewFont, PointF.Empty, format).Width;
            float Dip(float px) => px * 96f / DeviceDpi;

            var text = _lastPreviewSource;
            int logicalWidth;
            if (_phase == Phase.Transient && string.IsNullOrWhiteSpace(text))
            {
                logicalWidth = HudTextLayout.ChooseTransientCompactWidth(Dip(StatusRowWidth(g)));
            }
            else
            {
                float previewLineWidth = _widthFloor >= placementCap || string.IsNullOrWhiteSpace(text)
                    ? 0
                    : Dip(Measure(text.Trim())) / 0.97f + 2 * HorizontalInset;
                float statusWidth = Dip(StatusRowWidth(g));
                _widthFloor = HudTextLayout.ChooseWidth(statusWidth, previewLineWidth, _widthFloor, placement);
                if (_phase == Phase.Recording && _recordingStatusText != L10n.T("录音中"))
                    _widthFloor = Math.Max(_widthFloor, Math.Min(placementCap, (int)Math.Ceiling(statusWidth)));
                logicalWidth = _widthFloor;
            }

            int width = Math.Min(S(logicalWidth), maxWidthPx);
            var (lines, didScroll) = HudTextLayout.LastLinesWithScroll(
                text, PreviewMaxLines, (width - 2 * S(HorizontalInset)) * 0.97f, Measure, _previewMeasurements);
            _previewLines = lines;
            _previewDidScroll = didScroll;
            _currentWidth = width;
        }

        UpdateLineSlots();
        var height = S(CompactHeight);
        if (_lineSlots > 0)
        {
            height += S(PreviewPadTop) + _lineSlots * PreviewLineHeight() + S(PreviewPadBottom);
        }

        Point location = placement switch
        {
            HudPlacement.BottomRight => new Point(_anchor.X - _currentWidth, _anchor.Y - height),
            HudPlacement.NearCursor when !_followUsesFocusScreenFallback => new Point(
                _follow.X - _currentWidth / 2,
                HudTextLayout.ResolveNearCaretTop(_follow.CaretTop, _follow.CaretBottom, height, _follow.Placement, S(CaretGap))),
            _ => new Point(_anchor.X - _currentWidth / 2, _anchor.Y - height),
        };
        location.X = Math.Clamp(location.X, wa.Left + S(ScreenMargin), Math.Max(wa.Left + S(ScreenMargin), wa.Right - _currentWidth - S(ScreenMargin)));
        location.Y = Math.Clamp(location.Y, wa.Top + S(ScreenMargin), Math.Max(wa.Top + S(ScreenMargin), wa.Bottom - height - S(ScreenMargin)));

        StartMorphOrSetBounds(new Rectangle(location, new Size(_currentWidth, height)), allowMorph);
        Invalidate();
    }

    private void RelayoutIfVisible()
    {
        if (Visible) Relayout(allowMorph: true);
        else Invalidate();
    }

    private float StatusRowWidth(Graphics g)
    {
        bool showsWaveform = _phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting;
        float width = 2 * S(HorizontalInset) + (showsWaveform ? S(44f) : S(16f)) + S(10f);
        width += g.MeasureString(_statusText, _statusFont).Width;
        if (!_statusWarning && _shortcutBadge is { } badge)
        {
            width += MeasureKeycapBadgeWidth(g, badge) + S(10f);
        }
        if (_phase is Phase.Recording or Phase.Recognizing or Phase.Inserting)
        {
            width += g.MeasureString("120s", _timerFont).Width + S(10f);
        }
        return width + S(4f);
    }

    private float MeasureKeycapBadgeWidth(Graphics g, HudShortcutBadge badge)
    {
        var keySize = g.MeasureString(badge.Key, _keycapKeyFont, PointF.Empty, _previewFormat);
        var actionSize = g.MeasureString(badge.Action, _keycapActionFont, PointF.Empty, _previewFormat);
        return keySize.Width + S(12f) + S(5f) + actionSize.Width;
    }

    private void UpdateLineSlots()
    {
        var lines = _previewLines.Length;
        var defer = lines > 0 && lines < _lineSlots
            && (_phase is Phase.Recording or Phase.Recognizing or Phase.Inserting);
        if (!defer)
        {
            CancelLineShrink();
            _lineSlots = lines;
            return;
        }
        if (_lineShrinkTimer is not null) return;

        var timer = new System.Windows.Forms.Timer { Interval = LineShrinkDelayMs };
        timer.Tick += (_, _) =>
        {
            CancelLineShrink();
            _lineSlots = _previewLines.Length;
            Relayout(allowMorph: true);
        };
        _lineShrinkTimer = timer;
        timer.Start();
    }

    private int PreviewLineHeight() => (int)Math.Ceiling(_previewFont.GetHeight(DeviceDpi) * 1.15);

    private readonly StringFormat _previewFormat = CreatePreviewFormat();
    private readonly StringFormat _statusFormat = CreateStatusFormat();

    private static StringFormat CreatePreviewFormat()
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        return format;
    }

    private static StringFormat CreateStatusFormat()
    {
        var format = (StringFormat)StringFormat.GenericDefault.Clone();
        format.Trimming = StringTrimming.EllipsisCharacter;
        format.FormatFlags |= StringFormatFlags.NoWrap;
        format.LineAlignment = StringAlignment.Center;
        return format;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        _previewMeasurements.Clear();
        base.OnDpiChanged(e);
        if (Visible)
        {
            if (_targetScreen is not null) ComputeAnchor(_targetScreen);
            Relayout(allowMorph: false);
        }
    }

    // ─── DWM / Region 双圆角策略（严格保留 HudCornerStrategyTests 不变量）──

    private void RefreshCornerStrategy()
    {
        if (!IsHandleCreated) return;

        bool isLayered = (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_LAYERED) != 0;
        if (isLayered)
        {
            TrySetDwmAttribute(DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DONOTROUND);
            TrySetDwmAttribute(DWMWA_BORDER_COLOR, DWMWA_COLOR_NONE);
            _useDwmRoundCorners = false;
        }
        else
        {
            _useDwmRoundCorners = TrySetDwmAttribute(DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        }
        ApplyRoundedRegionIfNeeded();
    }

    private bool TrySetDwmAttribute(int attribute, int value)
    {
        try
        {
            return DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyRoundedRegionIfNeeded()
    {
        if (!IsHandleCreated) return;
        if (_useDwmRoundCorners)
        {
            if (Region is not null)
            {
                var old = Region;
                Region = null;
                old.Dispose();
            }
            return;
        }
        var previous = Region;
        Region = BuildRoundedRegion(ClientRectangle, S(RegionCornerRadius));
        previous?.Dispose();
    }

    // ─── Fluent GDI+ 绘制 ──────────────────────────────────────────────

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        bool highContrast = SystemInformation.HighContrast;
        DrawSurface(g, highContrast);

        var inset = S(HorizontalInset);
        var rowCenterY = S(CompactHeight) / 2f;
        var x = (float)inset;

        // 左侧单一核心指示器：过程态画 9 柱中心对称波浪，结果态画 Fluent 状态圆徽。
        if (_phase is Phase.Preparing or Phase.Recording or Phase.Recognizing or Phase.Inserting)
        {
            var waveWidth = S(44f);
            DrawWaveform(g, new RectangleF(x, rowCenterY - S(11f), waveWidth, S(22f)), highContrast);
            x += waveWidth + S(10f);
        }
        else
        {
            var badgeSize = S(16f);
            DrawGlyphBadge(g, new RectangleF(x, rowCenterY - badgeSize / 2f, badgeSize, badgeSize), highContrast);
            x += badgeSize + S(9f);
        }

        // 右侧元素从右向左排列：计时 → 可选 Fluent 键帽徽章。
        float rightEdge = Width - inset;
        if (_phase is Phase.Recording or Phase.Recognizing or Phase.Inserting)
        {
            var elapsed = (int)(_phase == Phase.Recording ? ElapsedRecordingSeconds() : _frozenElapsedSeconds);
            if (elapsed > 0)
            {
                var timerText = $"{elapsed}s";
                var timerSize = g.MeasureString(timerText, _timerFont);
                var timerColor = highContrast ? SystemColors.WindowText : Color.FromArgb(128, 255, 255, 255);
                using var timerBrush = new SolidBrush(timerColor);
                g.DrawString(timerText, _timerFont, timerBrush, rightEdge - timerSize.Width, rowCenterY - timerSize.Height / 2f);
                rightEdge -= timerSize.Width + S(8f);
            }
        }

        if (!_statusWarning && _shortcutBadge is { } badge)
        {
            var badgeWidth = MeasureKeycapBadgeWidth(g, badge);
            // 仅在剩余空间足够给状态文字时绘制键帽，绝不把状态文字压没。
            if (rightEdge - badgeWidth - x >= S(54f))
            {
                DrawKeycapBadge(g, badge, rightEdge - badgeWidth, rowCenterY, highContrast);
                rightEdge -= badgeWidth + S(10f);
            }
        }

        // 状态文字（纠错态使用横向高光流扫 LinearGradientBrush）。
        var statusText = CurrentStatusText(out var countingDown);
        var statusRect = new RectangleF(x, 0, Math.Max(0, rightEdge - x), S(CompactHeight));
        DrawStatusText(g, statusText, statusRect, countingDown, highContrast);

        // 预览 / 提示正文（顶部渐隐 + 尾字平滑淡入 + 脉冲光标）。
        if (_previewLines.Length > 0)
        {
            DrawPreviewLines(g, inset, highContrast);
        }

        if (_pendingPaintReady is { } ready)
        {
            _pendingPaintReady = null;
            ProgressPainted?.Invoke(ready, Stopwatch.GetTimestamp());
        }
    }

    private void DrawSurface(Graphics g, bool highContrast)
    {
        var rect = new RectangleF(0, 0, Width, Height);
        if (highContrast)
        {
            g.Clear(SystemColors.Window);
            using var hcBorder = new Pen(SystemColors.Highlight, Math.Max(1f, S(1.5f)));
            var hcRect = new RectangleF(0.75f, 0.75f, Width - 1.5f, Height - 1.5f);
            if (_useDwmRoundCorners)
            {
                g.DrawRectangle(hcBorder, hcRect.X, hcRect.Y, hcRect.Width, hcRect.Height);
            }
            else
            {
                using var hcPath = BuildRoundedPath(hcRect, S(RegionCornerRadius - 0.5f));
                g.DrawPath(hcBorder, hcPath);
            }
            return;
        }

        // 1. Fluent Smoke 纵向微渐变表面
        using (var bgBrush = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(0, Math.Max(1f, Height)),
            SurfaceTop,
            SurfaceBottom))
        {
            g.FillRectangle(bgBrush, rect);
        }

        // 2. 左侧克制状态径向柔光（Preparing 态显著压暗以强化"等待中 → 真正开录"的视觉跃迁，alpha ≤ 32）
        var glowColor = _statusWarning ? RecognizingColor : _accent;
        if (glowColor.A > 0)
        {
            int glowAlpha = _phase == Phase.Preparing ? 10 : 30;
            var glowWidth = Math.Clamp(Width * 0.48f, S(120f), S(200f));
            var glowHeight = S(84f);
            var glowRect = new RectangleF(-glowWidth * 0.25f, S(CompactHeight) / 2f - glowHeight / 2f, glowWidth, glowHeight);
            using var glowPath = new GraphicsPath();
            glowPath.AddEllipse(glowRect);
            using var glowBrush = new PathGradientBrush(glowPath)
            {
                CenterPoint = new PointF(S(HorizontalInset + 18f), S(CompactHeight) / 2f),
                CenterColor = Color.FromArgb(glowAlpha, glowColor.R, glowColor.G, glowColor.B),
                SurroundColors = new[] { Color.FromArgb(0, glowColor.R, glowColor.G, glowColor.B) },
            };
            g.FillPath(glowBrush, glowPath);
        }

        // 3. Fluent Control Elevation 光学描边
        if (!_useDwmRoundCorners)
        {
            var radius = S(RegionCornerRadius);
            // 外圈深色 hairline：保证在纯白 Word/Edge 窗口上边缘利落不发虚
            using (var outerPen = new Pen(Color.FromArgb(115, 0, 0, 0), 1f))
            using (var outerPath = BuildRoundedPath(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), radius))
            {
                g.DrawPath(outerPen, outerPath);
            }
            // 内圈顶部受光高光渐变描边（Fluent 标志性顶光层次）
            using var innerGrad = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(0, Math.Max(1f, Height)),
                Color.FromArgb(62, 255, 255, 255),
                Color.FromArgb(16, 255, 255, 255));
            using var innerPen = new Pen(innerGrad, 1f);
            using var innerPath = BuildRoundedPath(new RectangleF(1.5f, 1.5f, Width - 3f, Height - 3f), Math.Max(1f, radius - 1f));
            g.DrawPath(innerPen, innerPath);
        }
        else
        {
            // Win11 DWM 原生圆角路径：在客户区顶沿补一条极轻的 Fluent 顶部光泽线
            using var topGlowPen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f);
            g.DrawLine(topGlowPen, S(6f), 0.5f, Math.Max(S(6f), Width - S(6f)), 0.5f);
        }
    }

    private void DrawStatusText(Graphics g, string statusText, RectangleF statusRect, bool countingDown, bool highContrast)
    {
        if (highContrast)
        {
            using var hcBrush = new SolidBrush(SystemColors.WindowText);
            g.DrawString(statusText, _statusFont, hcBrush, statusRect, _statusFormat);
            return;
        }

        if (_statusWarning || countingDown)
        {
            using var warnBrush = new SolidBrush(RecognizingColor);
            g.DrawString(statusText, _statusFont, warnBrush, statusRect, _statusFormat);
            return;
        }

        if (_isCorrecting && MotionEnabled && statusRect.Width > 8f)
        {
            // 纠错中横向单道流光扫描：画刷跨度取 3 倍文字宽，
            // u ∈ [0.16, 0.84] 保证 5 个 ColorBlend 节点严格递增且不在文字上重复平铺。
            var textWidth = Math.Max(S(48f), Math.Min(statusRect.Width, g.MeasureString(statusText, _statusFont).Width + S(8f)));
            var u = 0.16f + (float)_shimmerPhase * 0.68f;
            var baseCol = _theme == HudTheme.Assist
                ? Color.FromArgb(165, 224, 198, 255)
                : Color.FromArgb(148, 210, 228, 255);
            var peakCol = _theme == HudTheme.Assist
                ? Color.FromArgb(255, 250, 244, 255)
                : Color.FromArgb(255, 245, 250, 255);
            using var shimmerBrush = new LinearGradientBrush(
                new PointF(statusRect.X - textWidth, 0),
                new PointF(statusRect.X + textWidth * 2f, 0),
                baseCol,
                baseCol);
            shimmerBrush.InterpolationColors = new ColorBlend
            {
                Colors = new[] { baseCol, baseCol, peakCol, baseCol, baseCol },
                Positions = new[] { 0f, u - 0.12f, u, u + 0.12f, 1f },
            };
            g.DrawString(statusText, _statusFont, shimmerBrush, statusRect, _statusFormat);
            return;
        }

        int statusAlpha = _phase == Phase.Preparing ? 142 : 196;
        using var statusBrush = new SolidBrush(Color.FromArgb(statusAlpha, 255, 255, 255));
        g.DrawString(statusText, _statusFont, statusBrush, statusRect, _statusFormat);
    }

    private void DrawKeycapBadge(Graphics g, HudShortcutBadge badge, float startX, float centerY, bool highContrast)
    {
        var keySize = g.MeasureString(badge.Key, _keycapKeyFont, PointF.Empty, _previewFormat);
        var keyPadX = S(6f);
        var capHeight = S(18f);
        var capWidth = keySize.Width + keyPadX * 2;
        var capRect = new RectangleF(startX, centerY - capHeight / 2f, capWidth, capHeight);
        var radius = S(4f);

        using (var capPath = BuildRoundedPath(capRect, radius))
        {
            using var fillBrush = new SolidBrush(highContrast ? SystemColors.Window : Color.FromArgb(24, 255, 255, 255));
            g.FillPath(fillBrush, capPath);

            using var borderPen = new Pen(highContrast ? SystemColors.WindowText : Color.FromArgb(52, 255, 255, 255), 1f);
            g.DrawPath(borderPen, capPath);
        }

        // Fluent 键帽底部微立体高光线，贴合 Windows 键帽视觉习惯。
        if (!highContrast)
        {
            using var bevelPen = new Pen(Color.FromArgb(40, 255, 255, 255), 1f);
            g.DrawLine(bevelPen, capRect.X + radius, capRect.Bottom - 0.5f, capRect.Right - radius, capRect.Bottom - 0.5f);
        }

        using (var keyBrush = new SolidBrush(highContrast ? SystemColors.WindowText : Color.FromArgb(220, 255, 255, 255)))
        {
            g.DrawString(badge.Key, _keycapKeyFont, keyBrush,
                capRect.X + keyPadX, centerY - keySize.Height / 2f, _previewFormat);
        }

        var actionSize = g.MeasureString(badge.Action, _keycapActionFont, PointF.Empty, _previewFormat);
        using var actionBrush = new SolidBrush(highContrast ? SystemColors.WindowText : Color.FromArgb(136, 255, 255, 255));
        g.DrawString(badge.Action, _keycapActionFont, actionBrush,
            capRect.Right + S(5f), centerY - actionSize.Height / 2f, _previewFormat);
    }

    private void DrawPreviewLines(Graphics g, int inset, bool highContrast)
    {
        var lineHeight = PreviewLineHeight();
        var y = (float)(S(CompactHeight) + S(PreviewPadTop));
        var format = _previewFormat;
        var contentMaxX = Width - inset;

        // 计算尾字平滑淡入的当前 alpha（280ms ease-out：135 → 238）。
        var (dimRemaining, freshAlpha) = FreshTailFadeState();
        var dimPerLine = new int[_previewLines.Length];
        for (int i = _previewLines.Length - 1; i >= 0 && dimRemaining > 0; i--)
        {
            dimPerLine[i] = Math.Min(dimRemaining, _previewLines[i].Length);
            dimRemaining -= dimPerLine[i];
        }

        var baseColor = highContrast ? SystemColors.WindowText : Color.FromArgb(238, 255, 255, 255);
        using var previewBrush = new SolidBrush(baseColor);
        using var freshBrush = new SolidBrush(highContrast ? SystemColors.GrayText : Color.FromArgb(freshAlpha, 255, 255, 255));

        float lastLineEndX = inset;
        float lastLineY = y;

        for (int i = 0; i < _previewLines.Length; i++)
        {
            var line = _previewLines[i];
            var stable = line[..(line.Length - dimPerLine[i])];
            var fresh = line[stable.Length..];
            float lineX = inset;

            // 超三行整行滚动时，对第一行施加柔和顶部纵向渐隐。
            Brush lineStableBrush = previewBrush;
            LinearGradientBrush? topFadeBrush = null;
            if (i == 0 && _previewDidScroll && !highContrast)
            {
                topFadeBrush = new LinearGradientBrush(
                    new PointF(0, y),
                    new PointF(0, y + Math.Max(1f, lineHeight)),
                    Color.FromArgb(100, 255, 255, 255),
                    baseColor);
                lineStableBrush = topFadeBrush;
            }

            try
            {
                if (stable.Length > 0)
                {
                    g.DrawString(stable, _previewFont, lineStableBrush, lineX, y, format);
                    lineX += g.MeasureString(stable, _previewFont, PointF.Empty, format).Width;
                }
                if (fresh.Length > 0)
                {
                    g.DrawString(fresh, _previewFont, freshBrush, lineX, y, format);
                    lineX += g.MeasureString(fresh, _previewFont, PointF.Empty, format).Width;
                }
            }
            finally
            {
                topFadeBrush?.Dispose();
            }

            lastLineEndX = lineX;
            lastLineY = y;
            y += lineHeight;
        }

        // 录音态脉冲输入光标（纯绘制覆盖，不影响文本折行）。
        if (_phase == Phase.Recording && MotionEnabled)
        {
            var caretW = Math.Max(1.5f, S(2f));
            var caretH = S(13f);
            var caretX = lastLineEndX + S(3f);
            if (caretX + caretW <= contentMaxX - 1f)
            {
                var pulse = 0.5 + 0.5 * Math.Sin(_caretBlinkPhase);
                var alpha = (int)(60 + 170 * pulse);
                var peak = _theme == HudTheme.Assist ? AssistPeakColor : RecordingPeakColor;
                var caretColor = highContrast
                    ? SystemColors.Highlight
                    : Color.FromArgb(alpha, peak.R, peak.G, peak.B);
                var caretRect = new RectangleF(caretX, lastLineY + (lineHeight - caretH) / 2f - S(0.5f), caretW, caretH);
                using var caretBrush = new SolidBrush(caretColor);
                using var caretPath = BuildRoundedPath(caretRect, caretW / 2f);
                g.FillPath(caretBrush, caretPath);
            }
        }
    }

    private (int Count, int Alpha) FreshTailFadeState()
    {
        if (_changedChars <= 0 || !MotionEnabled || _phase is not (Phase.Recording or Phase.Recognizing or Phase.Inserting))
        {
            return (0, 238);
        }
        var elapsedMs = Stopwatch.GetElapsedTime(_previewChangedAt).TotalMilliseconds;
        if (elapsedMs >= TailFadeDurationMs) return (0, 238);
        var progress = Math.Clamp(elapsedMs / TailFadeDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - progress, 2);
        return (_changedChars, (int)(135 + 103 * eased));
    }

    private string CurrentStatusText(out bool countingDown)
    {
        countingDown = false;
        if (_statusWarning) return _statusText;
        if (_phase == Phase.Recording)
        {
            var remaining = AppConstants.MaxSessionSeconds - (int)ElapsedRecordingSeconds();
            if (remaining > CountdownSeconds) return _statusText;
            countingDown = true;
            return L10n.F("录音将在 {0} 秒后自动结束", Math.Max(remaining, 0));
        }
        if (_phase is Phase.Recognizing or Phase.Inserting)
        {
            var waited = (int)Stopwatch.GetElapsedTime(_recognizingStartedAt).TotalSeconds;
            if (waited > 2) return L10n.F("{0} · {1}s", _statusText, waited);
        }
        return _statusText;
    }

    private double ElapsedRecordingSeconds() => Stopwatch.GetElapsedTime(_startedTimestamp).TotalSeconds;

    private void DrawGlyphBadge(Graphics g, RectangleF rect, bool highContrast)
    {
        var accent = highContrast ? SystemColors.Highlight : _accent;
        // 外圈极淡柔光环
        if (!highContrast)
        {
            var halo = RectangleF.Inflate(rect, S(2.5f), S(2.5f));
            using var haloBrush = new SolidBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            g.FillEllipse(haloBrush, halo);
        }

        using (var brush = new SolidBrush(accent))
        {
            g.FillEllipse(brush, rect);
        }
        if (_glyph == Glyph.None) return;

        using var pen = new Pen(highContrast ? SystemColors.HighlightText : Color.FromArgb(245, 255, 255, 255), Math.Max(1.6f, S(1.8f)))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        var cx = rect.X + rect.Width / 2f;
        var cy = rect.Y + rect.Height / 2f;
        var u = rect.Width / 12f;
        switch (_glyph)
        {
            case Glyph.Check:
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - 2.9f * u, cy + 0.1f * u),
                    new PointF(cx - 0.8f * u, cy + 2.3f * u),
                    new PointF(cx + 3.1f * u, cy - 2.2f * u),
                });
                break;
            case Glyph.Cross:
                g.DrawLine(pen, cx - 2.4f * u, cy - 2.4f * u, cx + 2.4f * u, cy + 2.4f * u);
                g.DrawLine(pen, cx - 2.4f * u, cy + 2.4f * u, cx + 2.4f * u, cy - 2.4f * u);
                break;
            case Glyph.Exclaim:
                g.DrawLine(pen, cx, cy - 3.2f * u, cx, cy + 0.7f * u);
                g.DrawLine(pen, cx, cy + 2.7f * u, cx, cy + 2.9f * u);
                break;
        }
    }

    private void DrawWaveform(Graphics g, RectangleF area, bool highContrast)
    {
        var heights = _waveform.DisplayedHeights;
        var barWidth = S(2.5f);
        var barSpacing = S(2.5f);
        var totalWidth = HudWaveformModel.BarCount * barWidth + (HudWaveformModel.BarCount - 1) * barSpacing;
        var startX = area.X + (area.Width - totalWidth) / 2f;
        var midY = area.Y + area.Height / 2f;
        var heightSpan = HudWaveformModel.MaxBarHeight - HudWaveformModel.MinBarHeight;

        for (int i = 0; i < HudWaveformModel.BarCount; i++)
        {
            var logicalH = heights[i];
            var barHeight = Math.Clamp(S(logicalH), S(HudWaveformModel.MinBarHeight), area.Height);
            var energyRatio = Math.Clamp((logicalH - HudWaveformModel.MinBarHeight) / heightSpan, 0f, 1f);
            var color = highContrast ? SystemColors.Highlight : WaveformBarColor(i, energyRatio);

            var barX = startX + i * (barWidth + barSpacing);
            var barRect = new RectangleF(barX, midY - barHeight / 2f, barWidth, barHeight);
            using var brush = new SolidBrush(color);
            using var path = BuildRoundedPath(barRect, barWidth / 2f);
            g.FillPath(brush, path);
        }
    }

    private Color WaveformBarColor(int index, float energyRatio)
    {
        var distance = Math.Abs(index - HudWaveformModel.CenterIndex);
        var edgeAlpha = (int)Math.Round(Math.Max(0.70, 1.0 - distance * 0.065) * 255);
        if (_theme == HudTheme.Assist)
        {
            return _waveform.CurrentMode switch
            {
                HudWaveformModel.Mode.Preparing => Color.FromArgb((int)(edgeAlpha * 0.75), AssistStartColor),
                HudWaveformModel.Mode.Recording => BlendColor(AssistStartColor, AssistPeakColor, energyRatio * 0.55f, edgeAlpha),
                HudWaveformModel.Mode.Recognizing => Color.FromArgb(edgeAlpha, AssistStartColor),
                HudWaveformModel.Mode.Correcting => BlendColor(
                    AssistStartColor,
                    AssistEndColor,
                    index / (float)(HudWaveformModel.BarCount - 1) * 0.90f,
                    Math.Max(194, edgeAlpha)),
                HudWaveformModel.Mode.Inserting => Color.FromArgb(edgeAlpha, AssistEndColor),
                _ => Color.FromArgb(140, 255, 255, 255),
            };
        }
        return _waveform.CurrentMode switch
        {
            HudWaveformModel.Mode.Preparing => Color.FromArgb((int)(edgeAlpha * 0.75), PreparingColor),
            HudWaveformModel.Mode.Recording => BlendColor(RecordingColor, RecordingPeakColor, energyRatio * 0.55f, edgeAlpha),
            HudWaveformModel.Mode.Recognizing => Color.FromArgb(edgeAlpha, RecognizingColor),
            HudWaveformModel.Mode.Correcting => BlendColor(
                CorrectingStartColor,
                CorrectingEndColor,
                index / (float)(HudWaveformModel.BarCount - 1) * 0.90f,
                Math.Max(194, edgeAlpha)),
            HudWaveformModel.Mode.Inserting => Color.FromArgb(edgeAlpha, InsertingColor),
            _ => Color.FromArgb(140, 255, 255, 255),
        };
    }

    private static Color BlendColor(Color from, Color to, float fraction, int alpha)
    {
        var t = Math.Clamp(fraction, 0f, 1f);
        int r = (int)Math.Round(from.R + (to.R - from.R) * t);
        int g = (int)Math.Round(from.G + (to.G - from.G) * t);
        int b = (int)Math.Round(from.B + (to.B - from.B) * t);
        return Color.FromArgb(Math.Clamp(alpha, 0, 255), r, g, b);
    }

    private static Region BuildRoundedRegion(Rectangle rect, float radius)
    {
        using var path = BuildRoundedPath(rect, radius);
        return new Region(path);
    }

    private static GraphicsPath BuildRoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        var d = radius * 2f;
        if (d <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplayOrPreferenceChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSystemDisplayOrPreferenceChanged;
            Region?.Dispose();
            Region = null;
            _animationTimer.Dispose();
            _transientHideTimer?.Dispose();
            _warningRestoreTimer?.Dispose();
            _deviceHintRestoreTimer?.Dispose();
            _collapseTimer?.Dispose();
            _lineShrinkTimer?.Dispose();
            _timerFont.Dispose();
            _previewFormat.Dispose();
            _statusFormat.Dispose();
        }
        base.Dispose(disposing);
    }
}
