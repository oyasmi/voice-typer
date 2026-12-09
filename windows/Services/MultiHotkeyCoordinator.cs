using System;
using VoiceTyper.Core;

namespace VoiceTyper.Services;

/// <summary>
/// 单钩子双槽位热键协调器（RW-6 / RW-D11），与 macOS <c>MultiHotkeyEventFilter</c> 对等实现。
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

        // 若某槽位当前已接管物理按键：仅路由给活跃槽位，另一槽位只同步修饰键状态防漂移（RW-6 互斥）。
        if (_activeSlot == HotkeySlot.Dictation)
        {
            var (action, consume) = _primary.OnKey(vk, isDown);
            _secondary.TrackModifierOnly(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Dictation, action);
            return (HotkeySlot.Dictation, action, consume);
        }

        if (_activeSlot == HotkeySlot.Rewrite)
        {
            var (action, consume) = _secondary.OnKey(vk, isDown);
            _primary.TrackModifierOnly(vk, isDown);
            UpdateActiveSlot(HotkeySlot.Rewrite, action);
            return (HotkeySlot.Rewrite, action, consume);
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
        UpdateActiveSlot(HotkeySlot.Rewrite, secAction);
        return (HotkeySlot.Rewrite, secAction, secConsume);
    }

    public (HotkeySlot Slot, HotkeyAction Action) OnMouseButton()
    {
        if (_activeSlot == HotkeySlot.Rewrite && _secondary is not null)
        {
            var sec = _secondary.OnMouseButton();
            UpdateActiveSlot(HotkeySlot.Rewrite, sec);
            return (HotkeySlot.Rewrite, sec);
        }
        var pri = _primary.OnMouseButton();
        UpdateActiveSlot(HotkeySlot.Dictation, pri);
        if (pri != HotkeyAction.None) return (HotkeySlot.Dictation, pri);
        if (_secondary is not null)
        {
            var sec = _secondary.OnMouseButton();
            UpdateActiveSlot(HotkeySlot.Rewrite, sec);
            return (HotkeySlot.Rewrite, sec);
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
                if (_activeSlot == HotkeySlot.Rewrite) _activeSlot = null;
                return (HotkeySlot.Rewrite, HotkeyAction.Release);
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
