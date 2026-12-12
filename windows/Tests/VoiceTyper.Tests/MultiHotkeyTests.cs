using VoiceTyper.Core;
using VoiceTyper.Services;
using VoiceTyper.Support;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>验证单钩子双槽位热键协调器：双槽互斥、修饰键同步、Esc 取消与双魔数。</summary>
public class MultiHotkeyTests
{
    private const int VK_SPACE = 0x20;
    private const int VK_D = 'D';

    [Fact]
    public void PrimaryAndSecondary_TriggerIndependently()
    {
        var primary = HotkeyStateMachine.ForModifierOnly(HotkeyStateMachine.VK_RCONTROL);
        var secondary = new HotkeyStateMachine(VK_SPACE, HotkeyModifiers.Ctrl | HotkeyModifiers.Alt);
        var coord = new MultiHotkeyCoordinator(primary, secondary);

        // 主槽：右 Ctrl 按下与松开
        var p1 = coord.OnKey(HotkeyStateMachine.VK_RCONTROL, true);
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Press, false), p1);
        var r1 = coord.OnKey(HotkeyStateMachine.VK_RCONTROL, false);
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Release, false), r1);

        // 副槽：左 Ctrl + 左 Alt + Space
        Assert.Equal(HotkeyAction.None, coord.OnKey(HotkeyStateMachine.VK_LCONTROL, true).Action);
        Assert.Equal(HotkeyAction.None, coord.OnKey(HotkeyStateMachine.VK_LMENU, true).Action);
        var p2 = coord.OnKey(VK_SPACE, true);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Press, true), p2);
        var r2 = coord.OnKey(VK_SPACE, false);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Release, true), r2);
        coord.OnKey(HotkeyStateMachine.VK_LMENU, false);
        coord.OnKey(HotkeyStateMachine.VK_LCONTROL, false);
    }

    [Fact]
    public void MutualExclusion_IgnoresOtherSlotWhileActive()
    {
        var primary = new HotkeyStateMachine(VK_D, HotkeyModifiers.Ctrl | HotkeyModifiers.Shift);
        var secondary = new HotkeyStateMachine(VK_SPACE, HotkeyModifiers.Ctrl | HotkeyModifiers.Alt);
        var coord = new MultiHotkeyCoordinator(primary, secondary);

        coord.OnKey(HotkeyStateMachine.VK_LCONTROL, true);
        coord.OnKey(HotkeyStateMachine.VK_LSHIFT, true);
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Press, true), coord.OnKey(VK_D, true));

        // 主槽活跃期间按下 Space：绝不触发 Rewrite
        var ignored = coord.OnKey(VK_SPACE, true);
        Assert.Equal(HotkeyAction.None, ignored.Action);
        Assert.False(ignored.Consume);

        // 松开主键后副槽可正常触发
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Release, true), coord.OnKey(VK_D, false));
        coord.OnKey(HotkeyStateMachine.VK_LSHIFT, false);
        coord.OnKey(HotkeyStateMachine.VK_LMENU, true);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Press, true), coord.OnKey(VK_SPACE, true));
    }

    [Fact]
    public void EscapeCancelsActiveSecondaryAndInactiveWaitOnce()
    {
        var primary = HotkeyStateMachine.ForModifierOnly(HotkeyStateMachine.VK_RCONTROL);
        var secondary = new HotkeyStateMachine(VK_SPACE, HotkeyModifiers.Ctrl | HotkeyModifiers.Alt);
        var coord = new MultiHotkeyCoordinator(primary, secondary);

        coord.OnKey(HotkeyStateMachine.VK_LCONTROL, true);
        coord.OnKey(HotkeyStateMachine.VK_LMENU, true);
        Assert.Equal(HotkeyAction.Press, coord.OnKey(VK_SPACE, true).Action);

        var esc = coord.OnKey(NativeMethods.VK_ESCAPE, true);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Cancel, true), esc);

        // 释放主键与修饰键
        coord.OnKey(VK_SPACE, false);
        coord.OnKey(HotkeyStateMachine.VK_LMENU, false);
        coord.OnKey(HotkeyStateMachine.VK_LCONTROL, false);

        // 非活跃等待期 Esc 取消
        coord.AcceptsCancelWhenInactive = true;
        var waitEsc = coord.OnKey(NativeMethods.VK_ESCAPE, true);
        Assert.Equal(HotkeyAction.Cancel, waitEsc.Action);
        Assert.True(waitEsc.Consume);
    }

    [Fact]
    public void SyntheticMagicConstants_MatchSpecAndAreDistinct()
    {
        Assert.Equal(new System.IntPtr(0x56545041), NativeMethods.SyntheticPasteMagic);
        Assert.Equal(new System.IntPtr(0x56544350), NativeMethods.SyntheticCopyMagic);
        Assert.NotEqual(NativeMethods.SyntheticPasteMagic, NativeMethods.SyntheticCopyMagic);
    }

    [Fact]
    public void ResultCardKeyFilter_HandlesEnterEscDisarmAndPairedKeyUp()
    {
        var filter = new ResultCardKeyFilter();
        filter.SetState(visible: true, enterArmed: true);

        // 1. 刚打开按 Enter：仅关闭卡片（不影响 30s 剪贴板暂存），配对消费 keyUp
        var enterDown = filter.OnKey(0x0D, isDown: true, hasModifiers: false);
        Assert.Equal((ResultCardKeyAction.DismissEnter, true), enterDown);
        Assert.False(filter.IsVisible);
        Assert.Equal((ResultCardKeyAction.None, true), filter.OnKey(0x0D, isDown: false, hasModifiers: false));

        // 2. 再次打开后敲其他键：自动解除 Enter 拦截并放行原键
        filter.SetState(visible: true, enterArmed: true);
        var typing = filter.OnKey('A', isDown: true, hasModifiers: false);
        Assert.Equal((ResultCardKeyAction.EnterDisarmed, false), typing);
        Assert.True(filter.IsVisible);
        Assert.False(filter.IsEnterArmed);

        // 解除后按 Enter：放行给外部应用
        Assert.Equal((ResultCardKeyAction.None, false), filter.OnKey(0x0D, isDown: true, hasModifiers: false));

        // 此时 Esc 仍可关闭浮卡并配对吞掉 keyUp
        Assert.Equal((ResultCardKeyAction.DismissEsc, true), filter.OnKey(NativeMethods.VK_ESCAPE, isDown: true, hasModifiers: false));
        Assert.Equal((ResultCardKeyAction.None, true), filter.OnKey(NativeMethods.VK_ESCAPE, isDown: false, hasModifiers: false));

        // 卡片展示期间按纯 Ctrl+V 粘贴，必须放行按键（不消费）同时自动关闭浮卡
        filter.SetState(visible: true, enterArmed: true);
        Assert.Equal(
            (ResultCardKeyAction.DismissPaste, false),
            filter.OnKey(0x56, isDown: true, hasModifiers: true, isPureCtrl: true));
        Assert.False(filter.IsVisible);
        Assert.Equal(
            (ResultCardKeyAction.None, false),
            filter.OnKey(0x56, isDown: false, hasModifiers: true, isPureCtrl: true));
    }

    [Fact]
    public void FailedCopyDoesNotDismissCardOnPaste()
    {
        var filter = new ResultCardKeyFilter();
        filter.SetState(true, false, dismissOnPaste: false);
        Assert.Equal((ResultCardKeyAction.None, false), filter.OnKey(0x56, true, true, true));
        Assert.True(filter.IsVisible);
        Assert.Equal((ResultCardKeyAction.DismissEsc, true), filter.OnKey(0x1B, true, false));
    }
}
