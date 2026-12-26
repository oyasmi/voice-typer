using System;
using VoiceTyper.Core;

namespace VoiceTyper.Services;

/// <summary>
/// 单钩子双槽位热键协调器，与 macOS <c>MultiHotkeyEventFilter</c> 对等实现。
/// 纯逻辑、不依赖 Win32 钩子，可脱离真机单测。
/// </summary>
internal sealed class MultiHotkeyCoordinator
{
    private readonly HotkeyStateMachine _primary;
    private readonly HotkeyStateMachine? _secondary;
    private HotkeySlot? _activeSlot;
    private volatile bool _acceptsCancelWhenInactive;

    public MultiHotkeyCoordinator(HotkeyStateMachine primary, HotkeyStateMachine? secondary = null)
    {
        _primary = primary;
        _secondary = secondary;
    }

    public bool AcceptsCancelWhenInactive
    {
        get => _acceptsCancelWhenInactive;
        set
        {
            _acceptsCancelWhenInactive = value;
            _primary.AcceptsCancelWhenInactive = value;
            // 副状态机在非活跃时不单独响应 Esc，避免与主状态机双发 Cancel。
            if (_secondary is not null) _secondary.AcceptsCancelWhenInactive = false;
        }
    }

    public bool IsAnyEngaged => _primary.IsEngaged || (_secondary?.IsEngaged ?? false);

    public bool IsAnyActivelyRecording => _primary.IsActivelyRecording || (_secondary?.IsActivelyRecording ?? false);

    public void SeedModifier(int vk)
    {
        _primary.SeedModifier(vk);
        _secondary?.SeedModifier(vk);
    }

    public (HotkeySlot Slot, HotkeyAction Action, bool Consume) OnKey(int vk, bool isDown)
    {
        if (_secondary is null)
        {
            var (action, consume) = _primary.OnKey(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Dictation, action);
            return (HotkeySlot.Dictation, action, consume);
        }

        // 若某槽位当前已接管物理按键：仅路由给活跃槽位，另一槽位同步修饰键并在 keyUp 时清理残留等待状态，
        // 避免组合键松键顺序交错导致非活跃槽卡死在 AwaitingFullRelease。
        if (_activeSlot == HotkeySlot.Dictation)
        {
            var (action, consume) = _primary.OnKey(vk, isDown);
            bool otherConsume = false;
            if (!isDown) (_, otherConsume) = _secondary.OnKey(vk, isDown: false);
            else _secondary.TrackModifierOnly(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Dictation, action);
            return (HotkeySlot.Dictation, action, consume || otherConsume);
        }

        if (_activeSlot == HotkeySlot.Assist)
        {
            var (action, consume) = _secondary.OnKey(vk, isDown);
            bool otherConsume = false;
            if (!isDown) (_, otherConsume) = _primary.OnKey(vk, isDown: false);
            else _primary.TrackModifierOnly(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Assist, action);
            return (HotkeySlot.Assist, action, consume || otherConsume);
        }

        // 无活跃槽位：优先检查主槽位（含 AcceptsCancelWhenInactive 时的 Esc 取消）。
        var (priAction, priConsume) = _primary.OnKey(vk, isDown);
        if (priAction != HotkeyAction.None || priConsume)
        {
            _secondary.TrackModifierOnly(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Dictation, priAction);
            return (HotkeySlot.Dictation, priAction, priConsume);
        }

        var (secAction, secConsume) = _secondary.OnKey(vk, isDown);
        UpdateActiveSlot(HotkeySlot.Assist, secAction);
        return (HotkeySlot.Assist, secAction, secConsume);
    }

    public (HotkeySlot Slot, HotkeyAction Action) OnMouseButton()
    {
        if (_activeSlot == HotkeySlot.Assist && _secondary is not null)
        {
            var sec = _secondary.OnMouseButton();
            UpdateActiveSlot(HotkeySlot.Assist, sec);
            return (HotkeySlot.Assist, sec);
        }
        var pri = _primary.OnMouseButton();
        UpdateActiveSlot(HotkeySlot.Dictation, pri);
        if (pri != HotkeyAction.None) return (HotkeySlot.Dictation, pri);
        if (_secondary is not null)
        {
            var sec = _secondary.OnMouseButton();
            UpdateActiveSlot(HotkeySlot.Assist, sec);
            return (HotkeySlot.Assist, sec);
        }
        return (HotkeySlot.Dictation, HotkeyAction.None);
    }

    public (HotkeySlot Slot, HotkeyAction Action) ResetIfReleased(Func<int, bool> isPhysicallyDown)
    {
        var pri = _primary.ResetIfReleased(isPhysicallyDown);
        if (pri == HotkeyAction.Release)
        {
            if (_activeSlot == HotkeySlot.Dictation) _activeSlot = null;
            return (HotkeySlot.Dictation, HotkeyAction.Release);
        }
        if (_secondary is not null)
        {
            var sec = _secondary.ResetIfReleased(isPhysicallyDown);
            if (sec == HotkeyAction.Release)
            {
                if (_activeSlot == HotkeySlot.Assist) _activeSlot = null;
                return (HotkeySlot.Assist, HotkeyAction.Release);
            }
        }
        if (!IsAnyEngaged) _activeSlot = null;
        return (HotkeySlot.Dictation, HotkeyAction.None);
    }

    private void UpdateActiveSlot(HotkeySlot slot, HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.Press:
                _activeSlot = slot;
                break;
            case HotkeyAction.Release:
            case HotkeyAction.Cancel:
            case HotkeyAction.GestureCancel:
                if (_activeSlot == slot) _activeSlot = null;
                break;
        }
    }
}

internal enum ResultCardKeyAction
{
    None,
    DismissEsc,
    DismissEnter,
    DismissPaste,
    EnterDisarmed,
}

internal static class ResultCardKeyActionExtensions
{
    public static ResultCardDismissReason? ToDismissReason(this ResultCardKeyAction action) => action switch
    {
        ResultCardKeyAction.DismissEsc => ResultCardDismissReason.Esc,
        ResultCardKeyAction.DismissEnter => ResultCardDismissReason.Enter,
        ResultCardKeyAction.DismissPaste => ResultCardDismissReason.Paste,
        _ => null,
    };
}

/// <summary>
/// 结果卡片的安全全局键控过滤器，与 macOS <c>ResultCardKeyFilter</c> 对等：
/// - 卡片展示时按配置武装 Esc（以及仅在 <c>enterArmed</c> 时武装 Enter）关闭卡片（关窗后启动 30s 剪贴板恢复）；
/// - 外部纯 Ctrl+V 粘贴时放行按键并自动关闭卡片；
/// - 任意其他非修饰键按下立即解除 Enter 拦截并放行原键，绝不劫持外部应用的回车；
/// - 严格配对消费已吞按键的 keyUp。
/// </summary>
internal sealed class ResultCardKeyFilter
{
    private const int VkEscape = 0x1B;
    private const int VkReturn = 0x0D;
    private const int VkV = 0x56;

    private const int FlagVisible = 1 << 0;
    private const int FlagEnterArmed = 1 << 1;
    private const int FlagDismissOnPaste = 1 << 2;

    // 打包为单一 volatile 位掩码，确保 UI 线程与钩子线程之间状态切换原子可见。
    private volatile int _flags;
    private readonly HashSet<int> _consumedVks = new();

    public bool IsVisible => (_flags & FlagVisible) != 0;
    public bool IsEnterArmed => (_flags & FlagEnterArmed) != 0;

    public void SetState(bool visible, bool enterArmed, bool dismissOnPaste = true)
    {
        int next = 0;
        if (visible) next |= FlagVisible;
        if (visible && enterArmed) next |= FlagEnterArmed;
        if (dismissOnPaste) next |= FlagDismissOnPaste;
        _flags = next;
    }

    public void Reset()
    {
        _flags = 0;
        _consumedVks.Clear();
    }

    /// <summary>仅在可见卡片且按键为 Esc / 武装态 Enter / 粘贴关闭态 V 时才需要查询修饰键，避免全局打字期无谓调用 Win32。</summary>
    public bool NeedsModifierQuery(int vk, bool isDown)
    {
        int f = _flags;
        return isDown && (f & FlagVisible) != 0 && !_consumedVks.Contains(vk)
            && (vk == VkEscape || (vk == VkReturn && (f & FlagEnterArmed) != 0) || (vk == VkV && (f & FlagDismissOnPaste) != 0));
    }

    public (ResultCardKeyAction Action, bool Consume) OnKey(
        int vk,
        bool isDown,
        Func<(bool HasModifiers, bool IsPureCtrl)> queryModifiers)
    {
        if (NeedsModifierQuery(vk, isDown))
        {
            var (hasModifiers, isPureCtrl) = queryModifiers();
            return OnKey(vk, isDown, hasModifiers, isPureCtrl);
        }
        return OnKey(vk, isDown, hasModifiers: false, isPureCtrl: false);
    }

    public (ResultCardKeyAction Action, bool Consume) OnKey(int vk, bool isDown, bool hasModifiers, bool isPureCtrl = false) =>
        OnKey(vk, isDown, hasModifiers, isPureCtrl, isRepeat: false);

    public (ResultCardKeyAction Action, bool Consume) OnKey(int vk, bool isDown, bool hasModifiers, bool isPureCtrl, bool isRepeat)
    {
        if (!isDown)
        {
            return _consumedVks.Remove(vk)
                ? (ResultCardKeyAction.None, true)
                : (ResultCardKeyAction.None, false);
        }

        if (_consumedVks.Contains(vk))
        {
            if (isRepeat)
            {
                return (ResultCardKeyAction.None, true);
            }
            // 若曾丢失抬起事件（如 UAC 弹窗切走），下次全新按下时清理旧消费标记避免永久吞键。
            _consumedVks.Remove(vk);
        }

        int f = _flags;
        if ((f & FlagVisible) == 0)
        {
            return (ResultCardKeyAction.None, false);
        }

        if (IsModifierVk(vk))
        {
            return (ResultCardKeyAction.None, false);
        }

        if (!hasModifiers && vk == VkEscape)
        {
            _flags = f & ~(FlagVisible | FlagEnterArmed);
            _consumedVks.Add(vk);
            return (ResultCardKeyAction.DismissEsc, true);
        }

        if (!hasModifiers && (f & FlagEnterArmed) != 0 && vk == VkReturn)
        {
            _flags = f & ~(FlagVisible | FlagEnterArmed);
            _consumedVks.Add(vk);
            return (ResultCardKeyAction.DismissEnter, true);
        }

        // 用户按纯 Ctrl+V 粘贴时放行按键（不消费），同时自动关闭结果卡片。
        if ((f & FlagDismissOnPaste) != 0 && isPureCtrl && vk == VkV)
        {
            _flags = f & ~(FlagVisible | FlagEnterArmed);
            return (ResultCardKeyAction.DismissPaste, false);
        }

        if ((f & FlagEnterArmed) != 0)
        {
            _flags = f & ~FlagEnterArmed;
            return (ResultCardKeyAction.EnterDisarmed, false);
        }

        return (ResultCardKeyAction.None, false);
    }

    private static bool IsModifierVk(int vk) => vk is
        0x10 or 0xA0 or 0xA1 // Shift / LShift / RShift
        or 0x11 or 0xA2 or 0xA3 // Ctrl / LCtrl / RCtrl
        or 0x12 or 0xA4 or 0xA5 // Alt / LAlt / RAlt
        or 0x5B or 0x5C; // LWin / RWin
}
