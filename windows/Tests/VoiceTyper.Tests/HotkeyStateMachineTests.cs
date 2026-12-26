using VoiceTyper.Services;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// 热键按键状态机。纯逻辑、不依赖 Win32 钩子与 UI 线程。
/// 真机仍需验证：目标应用收不到被接管的热键、中文 IME / AltGr 不受影响。
/// </summary>
public class HotkeyStateMachineTests
{
    private const int F2 = 0x71;
    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_ESCAPE = 0x1B;

    private static HotkeyStateMachine CtrlF2() => new(F2, HotkeyModifiers.Ctrl);

    [Theory]
    [InlineData(VK_LCONTROL, false)]
    [InlineData(VK_LCONTROL, true)]
    [InlineData(VK_RCONTROL, false)]
    [InlineData(VK_RCONTROL, true)]
    public void CtrlTab_ConsumesTab_AndEndsOnce_WithEitherReleaseOrder(int ctrl, bool releaseCtrlFirst)
    {
        var sm = new HotkeyStateMachine(0x09, HotkeyModifiers.Ctrl);
        Assert.Equal((HotkeyAction.None, false), sm.OnKey(ctrl, isDown: true));
        Assert.Equal((HotkeyAction.Press, true), sm.OnKey(0x09, isDown: true));
        Assert.Equal((HotkeyAction.None, true), sm.OnKey(0x09, isDown: true));
        var first = releaseCtrlFirst ? ctrl : 0x09;
        var second = releaseCtrlFirst ? 0x09 : ctrl;
        Assert.Equal((HotkeyAction.Release, !releaseCtrlFirst), sm.OnKey(first, isDown: false));
        Assert.Equal((HotkeyAction.None, releaseCtrlFirst), sm.OnKey(second, isDown: false));
        Assert.Equal((HotkeyAction.None, false), sm.OnKey(0x09, isDown: true));
    }

    [Fact]
    public void Press_FiresOnlyWhenModifiersMatchExactly()
    {
        var sm = CtrlF2();

        // 只按主键、无修饰键：放行，不触发。
        var (a1, c1) = sm.OnKey(F2, isDown: true);
        Assert.Equal(HotkeyAction.None, a1);
        Assert.False(c1);
        sm.OnKey(F2, isDown: false);

        // Ctrl 按下（放行、不消费），再按 F2：触发 Press 且消费。
        var (am, cm) = sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.Equal(HotkeyAction.None, am);
        Assert.False(cm);

        var (a2, c2) = sm.OnKey(F2, isDown: true);
        Assert.Equal(HotkeyAction.Press, a2);
        Assert.True(c2);
    }

    [Fact]
    public void ExtraModifier_BlocksPress()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(VK_LSHIFT, isDown: true); // Ctrl+Shift ≠ 期望的 Ctrl
        var (a, c) = sm.OnKey(F2, isDown: true);
        Assert.Equal(HotkeyAction.None, a);
        Assert.False(c);
    }

    [Fact]
    public void ReleaseMainKeyFirst_FiresRelease_AndConsumesMainKeyEvents()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(F2, isDown: true);

        var (a, c) = sm.OnKey(F2, isDown: false);
        Assert.Equal(HotkeyAction.Release, a);
        Assert.True(c);

        // Ctrl up 之后放行（不消费），不再触发任何动作。
        var (a2, c2) = sm.OnKey(VK_LCONTROL, isDown: false);
        Assert.Equal(HotkeyAction.None, a2);
        Assert.False(c2);
    }

    [Fact]
    public void ReleaseModifierFirst_FiresRelease_ButDoesNotConsumeModifierEvent()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(F2, isDown: true);

        // 先松 Ctrl：按"松开"处理，但修饰键事件必须放行以保持前台应用的配对。
        var (a, c) = sm.OnKey(VK_LCONTROL, isDown: false);
        Assert.Equal(HotkeyAction.Release, a);
        Assert.False(c);

        // 主键仍按住：auto-repeat 被吞掉，不重启。
        var (a2, c2) = sm.OnKey(F2, isDown: true);
        Assert.Equal(HotkeyAction.None, a2);
        Assert.True(c2);

        // 主键最终抬起：消费，回到 Idle。
        var (a3, c3) = sm.OnKey(F2, isDown: false);
        Assert.Equal(HotkeyAction.None, a3);
        Assert.True(c3);
    }

    [Fact]
    public void BothCtrlsHeld_ReleasingOne_DoesNotCountAsCtrlReleased()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(VK_RCONTROL, isDown: true);
        sm.OnKey(F2, isDown: true); // Press

        // 松开右 Ctrl，左 Ctrl 仍按住：Ctrl 位仍在，不触发 Release。
        var (a, _) = sm.OnKey(VK_RCONTROL, isDown: false);
        Assert.Equal(HotkeyAction.None, a);

        // 松开左 Ctrl：现在 Ctrl 真正释放，触发 Release。
        var (a2, _) = sm.OnKey(VK_LCONTROL, isDown: false);
        Assert.Equal(HotkeyAction.Release, a2);
    }

    [Fact]
    public void EscCancels_ThenHeldMainKeyAutoRepeat_DoesNotRestart()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(F2, isDown: true); // Press

        var (a, c) = sm.OnKey(VK_ESCAPE, isDown: true);
        Assert.Equal(HotkeyAction.Cancel, a);
        Assert.True(c);

        // 手指还按在 F2 上，auto-repeat keydown 必须被吞掉，不能重新开始录音。
        for (int i = 0; i < 5; i++)
        {
            var (ar, cr) = sm.OnKey(F2, isDown: true);
            Assert.Equal(HotkeyAction.None, ar);
            Assert.True(cr);
        }

        // F2 真正抬起后回到 Idle，下一次 Ctrl+F2 能正常触发。
        sm.OnKey(F2, isDown: false);
        var (a2, _) = sm.OnKey(F2, isDown: true);
        Assert.Equal(HotkeyAction.Press, a2);
    }

    [Fact]
    public void EngagedMainKey_AutoRepeat_IsSwallowed()
    {
        var sm = CtrlF2();
        sm.OnKey(VK_LCONTROL, isDown: true);
        sm.OnKey(F2, isDown: true);

        var (a, c) = sm.OnKey(F2, isDown: true); // repeat
        Assert.Equal(HotkeyAction.None, a);
        Assert.True(c);
    }

    [Fact]
    public void IsEngaged_TracksActiveDictationWindow()
    {
        var sm = CtrlF2();
        Assert.False(sm.IsEngaged);

        sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.False(sm.IsEngaged);

        sm.OnKey(F2, isDown: true);
        Assert.True(sm.IsEngaged); // Engaged

        sm.OnKey(VK_ESCAPE, isDown: true);
        Assert.True(sm.IsEngaged); // AwaitingFullRelease（主键仍按住）

        sm.OnKey(F2, isDown: false);
        Assert.False(sm.IsEngaged); // 回到 Idle
    }

    // ─── 卡键看门狗 ──────────────────────────────────────────────

    private static void EngageCtrlF2(HotkeyStateMachine sm)
    {
        sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.Equal(HotkeyAction.Press, sm.OnKey(F2, isDown: true).action);
    }

    [Fact]
    public void Watchdog_ComboWithModifierPhysicallyUp_ReleasesAfterTwoObservations()
    {
        var sm = CtrlF2();
        EngageCtrlF2(sm);

        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false)); // 第一次只是怀疑
        Assert.True(sm.IsEngaged);
        Assert.Equal(HotkeyAction.Release, sm.ResetIfReleased(_ => false));
        Assert.False(sm.IsEngaged);

        // 复位之后是干净的：重新按下 Ctrl + F2 能再次触发，不会被过期的修饰键记录挡住。
        sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.Equal(HotkeyAction.Press, sm.OnKey(F2, isDown: true).action);
    }

    [Fact]
    public void Watchdog_ComboWithModifierStillDown_NeverFires_EvenThoughMainKeyReadsUp()
    {
        // 主键事件被钩子消费，GetAsyncKeyState 对它永远是"未按下"，所以看门狗不能看主键。
        var sm = CtrlF2();
        EngageCtrlF2(sm);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(vk => vk == VK_LCONTROL));
        }
        Assert.True(sm.IsEngaged);
    }

    [Fact]
    public void Watchdog_NeedsConsecutiveObservations()
    {
        var sm = CtrlF2();
        EngageCtrlF2(sm);
        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false));
        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(vk => vk == VK_LCONTROL)); // 又读到按下：计数清零
        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false));
        Assert.True(sm.IsEngaged);
    }

    [Fact]
    public void Watchdog_AwaitingFullRelease_IsNotTreatedAsStuck()
    {
        // 先松修饰键、主键仍按住：状态机在吞主键的 auto-repeat，防止"取消即重启"，不能被看门狗清掉。
        var sm = CtrlF2();
        EngageCtrlF2(sm);
        Assert.Equal(HotkeyAction.Release, sm.OnKey(VK_LCONTROL, isDown: false).action);
        for (int i = 0; i < 5; i++) Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false));
        Assert.True(sm.IsEngaged);
        Assert.True(sm.OnKey(F2, isDown: true).consume); // auto-repeat 仍被吞
    }

    [Fact]
    public void Watchdog_ModifierOnly_ReleasesWhenTargetPhysicallyUp()
    {
        var sm = HotkeyStateMachine.ForModifierOnly(VK_RCONTROL);
        Assert.Equal(HotkeyAction.Press, sm.OnKey(VK_RCONTROL, isDown: true).action);

        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(vk => vk == VK_RCONTROL)); // 仍按着
        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false));
        Assert.Equal(HotkeyAction.Release, sm.ResetIfReleased(_ => false));
        Assert.False(sm.IsEngaged);
        Assert.Equal(HotkeyAction.Press, sm.OnKey(VK_RCONTROL, isDown: true).action);
    }

    [Fact]
    public void Watchdog_ModifierOnly_InvalidatedGesture_ResetsSilently()
    {
        var sm = HotkeyStateMachine.ForModifierOnly(VK_RCONTROL);
        sm.OnKey(VK_RCONTROL, isDown: true);
        Assert.Equal(HotkeyAction.GestureCancel, sm.OnKey(0x43, isDown: true).action);

        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false));
        Assert.Equal(HotkeyAction.None, sm.ResetIfReleased(_ => false)); // 已作废：回到空闲但不再发松键
        Assert.False(sm.IsEngaged);
    }

    [Fact]
    public void EscCancel_ConsumesEscKeyUp_AndLeavesMainKeyCycleClean()
    {
        var sm = CtrlF2();
        Assert.False(sm.IsActivelyRecording);

        sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.Equal((HotkeyAction.Press, true), sm.OnKey(F2, isDown: true));
        Assert.True(sm.IsActivelyRecording);

        Assert.Equal((HotkeyAction.Cancel, true), sm.OnKey(VK_ESCAPE, isDown: true));
        Assert.False(sm.IsActivelyRecording);
        Assert.Equal((HotkeyAction.None, true), sm.OnKey(VK_ESCAPE, isDown: false));

        // 抬起主键与修饰键后，下一次组合键周期必须正常触发。
        Assert.Equal((HotkeyAction.None, true), sm.OnKey(F2, isDown: false));
        Assert.Equal((HotkeyAction.None, false), sm.OnKey(VK_LCONTROL, isDown: false));
        Assert.False(sm.IsEngaged);

        sm.OnKey(VK_LCONTROL, isDown: true);
        Assert.Equal((HotkeyAction.Press, true), sm.OnKey(F2, isDown: true));
        Assert.Equal((HotkeyAction.Release, true), sm.OnKey(F2, isDown: false));
    }
}
