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

    [Fact]
    public void ResultCardKeyFilter_DefersModifierQueries_UntilVisibleActionKeyDown()
    {
        var filter = new ResultCardKeyFilter();
        int queries = 0;
        (bool, bool) Query()
        {
            queries++;
            return (false, false);
        }

        // 1. 卡片不可见时：常规打字、Esc、Enter、V 的按下与松开一律 0 次修饰键查询
        foreach (var vk in new[] { (int)'A', (int)'Z', 0x1B, 0x0D, 0x56 })
        {
            Assert.Equal((ResultCardKeyAction.None, false), filter.OnKey(vk, isDown: true, Query));
            Assert.Equal((ResultCardKeyAction.None, false), filter.OnKey(vk, isDown: false, Query));
        }
        Assert.Equal(0, queries);

        // 2. 卡片可见且武装 Enter：敲无关字母键不查修饰键，同时照常解除 Enter 拦截
        filter.SetState(visible: true, enterArmed: true);
        Assert.Equal((ResultCardKeyAction.EnterDisarmed, false), filter.OnKey('A', isDown: true, Query));
        Assert.Equal(0, queries);
        Assert.False(filter.IsEnterArmed);

        // Enter 已解除武装：按下也不必查修饰键
        Assert.Equal((ResultCardKeyAction.None, false), filter.OnKey(0x0D, isDown: true, Query));
        Assert.Equal(0, queries);

        // Esc 按下才查 1 次修饰键，松开配对吞键且不查修饰键
        Assert.Equal((ResultCardKeyAction.DismissEsc, true), filter.OnKey(0x1B, isDown: true, Query));
        Assert.Equal(1, queries);
        Assert.Equal((ResultCardKeyAction.None, true), filter.OnKey(0x1B, isDown: false, Query));
        Assert.Equal(1, queries);

        // 卡片可见且粘贴关闭开启：按 V 查 1 次修饰键（返回纯 Ctrl）关闭卡片
        filter.SetState(visible: true, enterArmed: false, dismissOnPaste: true);
        Assert.Equal(
            (ResultCardKeyAction.DismissPaste, false),
            filter.OnKey(0x56, isDown: true, () => { queries++; return (true, true); }));
        Assert.Equal(2, queries);
    }

    [Fact]
    public void InactiveComboSlot_ReceivesKeyUpToClearAwaitingFullRelease()
    {
        var primary = new HotkeyStateMachine(VK_D, HotkeyModifiers.Ctrl | HotkeyModifiers.Shift);
        var secondary = new HotkeyStateMachine(VK_SPACE, HotkeyModifiers.Ctrl | HotkeyModifiers.Alt);
        var coord = new MultiHotkeyCoordinator(primary, secondary);

        // 先激活主槽，然后先松修饰键进入 AwaitingFullRelease，再由副槽接管活跃态。
        coord.OnKey(HotkeyStateMachine.VK_LCONTROL, true);
        coord.OnKey(HotkeyStateMachine.VK_LSHIFT, true);
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Press, true), coord.OnKey(VK_D, true));
        Assert.Equal((HotkeySlot.Dictation, HotkeyAction.Release, false), coord.OnKey(HotkeyStateMachine.VK_LSHIFT, false));
        Assert.True(primary.IsEngaged);

        // 此时副槽触发（假设 primary 尚未松 D，先测试副槽活跃期间松 D 的转发路径）。
        // 直接构造 primary 处于 AwaitingFullRelease 且 secondary 活跃的场景：
        coord.OnKey(VK_D, false);
        Assert.False(primary.IsEngaged);

        coord.OnKey(HotkeyStateMachine.VK_LMENU, true);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Press, true), coord.OnKey(VK_SPACE, true));

        // 副槽活跃期间松开修饰键：先松主槽独占的 Shift 不会影响副槽；再松共用的 Ctrl 会触发副槽 Release，
        // 且主槽必须同步收到 Ctrl 抬起事件，避免副槽结束后主槽残留已按下的修饰键状态。
        Assert.Equal(HotkeyAction.None, coord.OnKey(HotkeyStateMachine.VK_LSHIFT, false).Action);
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.Release, false), coord.OnKey(HotkeyStateMachine.VK_LCONTROL, false));
        Assert.Equal((HotkeySlot.Assist, HotkeyAction.None, true), coord.OnKey(VK_SPACE, false));
        coord.OnKey(HotkeyStateMachine.VK_LMENU, false);

        // 此时仅按 Shift+D 不应触发（因为 Ctrl 已在副槽活跃期间被同步释放）。
        coord.OnKey(HotkeyStateMachine.VK_LSHIFT, true);
        Assert.Equal(HotkeyAction.None, coord.OnKey(VK_D, true).Action);
        coord.OnKey(VK_D, false);
        coord.OnKey(HotkeyStateMachine.VK_LSHIFT, false);
    }

    [Fact]
    public void HotkeyService_NeedsMenuBarMask_CoversAltAndWinCombos()
    {
        Assert.True(HotkeyService.NeedsMenuBarMask(new HotkeyConfig { Modifiers = new() { "ctrl", "alt" }, Key = "space" }));
        Assert.True(HotkeyService.NeedsMenuBarMask(new HotkeyConfig { Modifiers = new() { "win", "shift" }, Key = "d" }));
        Assert.True(HotkeyService.NeedsMenuBarMask(new HotkeyConfig { Modifiers = new(), Key = ModifierHotkeys.RightAlt }));
        Assert.False(HotkeyService.NeedsMenuBarMask(new HotkeyConfig { Modifiers = new() { "ctrl", "shift" }, Key = "d" }));
        Assert.False(HotkeyService.NeedsMenuBarMask(new HotkeyConfig { Modifiers = new(), Key = ModifierHotkeys.RightCtrl }));
    }

    [Fact]
    public void HotkeyService_HealthCheck_SkipsReinstallWhileAnyHotkeyEngaged()
    {
        // 热键处于活跃按住态时，即使静默窗口已达阈值也绝不盲目重装，并清零可疑标记
        bool reinstallWhileEngaged = HotkeyService.ShouldTriggerHealthReinstall(
            hookMissing: false, isAnyEngaged: true,
            sinceUserInputMs: 1_000, sinceHookActivityMs: 200_000,
            healthCheckIntervalMs: 30_000, silenceSuspectMs: 120_000,
            suspectLastTick: true, out bool nextSuspect);
        Assert.False(reinstallWhileEngaged);
        Assert.False(nextSuspect);

        // 空闲态需连续两次可疑才触发重装
        bool firstTick = HotkeyService.ShouldTriggerHealthReinstall(
            hookMissing: false, isAnyEngaged: false,
            sinceUserInputMs: 1_000, sinceHookActivityMs: 200_000,
            healthCheckIntervalMs: 30_000, silenceSuspectMs: 120_000,
            suspectLastTick: false, out nextSuspect);
        Assert.False(firstTick);
        Assert.True(nextSuspect);

        bool secondTick = HotkeyService.ShouldTriggerHealthReinstall(
            hookMissing: false, isAnyEngaged: false,
            sinceUserInputMs: 1_000, sinceHookActivityMs: 230_000,
            healthCheckIntervalMs: 30_000, silenceSuspectMs: 120_000,
            suspectLastTick: nextSuspect, out _);
        Assert.True(secondTick);
    }
}
