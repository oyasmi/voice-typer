using System;
using System.Runtime.InteropServices;
using VoiceTyper.Support;
using VoiceTyper.UI;
using Xunit;

namespace VoiceTyper.Tests;

/// <summary>
/// SendInput 的 INPUT/InputUnion 原生 ABI 布局回归（R1-2）。
/// 这些断言只覆盖托管结构体大小与字段偏移，<b>不能替代</b>真机上"记事本收到粘贴文本"的验证。
/// </summary>
public class NativeLayoutTests
{
    [Fact]
    public void Input_MatchesNativeSize()
    {
        // x64/arm64 原生 INPUT = 4(type) + 4(pad) + 32(union, 由 MOUSEINPUT 决定) = 40。
        Assert.Equal(40, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    [Fact]
    public void InputUnion_StartsAfterTypeAndPadding()
    {
        // KEYBDINPUT 通过联合体 U 落在 INPUT 起始 +8 字节处（type 4 + 4 对齐填充）。
        Assert.Equal(8, (int)Marshal.OffsetOf<NativeMethods.INPUT>(nameof(NativeMethods.INPUT.U)));
    }

    [Fact]
    public void MouseInput_DominatesUnionSize()
    {
        // 联合体大小由最大成员 MOUSEINPUT（32 字节）决定，而非 KEYBDINPUT（24 字节）。
        Assert.Equal(32, Marshal.SizeOf<NativeMethods.MOUSEINPUT>());
        Assert.Equal(24, Marshal.SizeOf<NativeMethods.KEYBDINPUT>());
        Assert.Equal(32, Marshal.SizeOf<NativeMethods.InputUnion>());
    }

    [Fact]
    public void GuiThreadInfo_MatchesNativeSize()
    {
        // 原生 GUITHREADINFO：2 个 DWORD + 6 个句柄 + RECT(16)；x64/arm64 为 72，x86 为 48。
        Assert.Equal(IntPtr.Size == 8 ? 72 : 48, Marshal.SizeOf<NativeMethods.GUITHREADINFO>());
        Assert.Equal(IntPtr.Size == 8 ? 56 : 32, (int)Marshal.OffsetOf<NativeMethods.GUITHREADINFO>(nameof(NativeMethods.GUITHREADINFO.rcCaret)));
    }

    [Fact]
    public void CaretRect_EmptyOrDegenerateIsNotUsable()
    {
        Assert.False(CaretLocator.IsUsable(default));
        Assert.False(CaretLocator.IsUsable(new NativeMethods.RECT { Left = 10, Top = 20, Right = 12, Bottom = 20 }));
        Assert.True(CaretLocator.IsUsable(new NativeMethods.RECT { Left = 10, Top = 20, Right = 12, Bottom = 38 }));
    }

    [Fact]
    public void Msg_MatchesNativeSize()
    {
        // 原生 MSG：HWND、UINT(+填充)、WPARAM、LPARAM、DWORD、POINT(8)；x64/arm64 为 48，x86 为 28。
        Assert.Equal(IntPtr.Size == 8 ? 48 : 28, Marshal.SizeOf<NativeMethods.MSG>());
        Assert.Equal(IntPtr.Size == 8 ? 16 : 8, (int)Marshal.OffsetOf<NativeMethods.MSG>(nameof(NativeMethods.MSG.wParam)));
    }

    [Fact]
    public void ProcessPowerThrottlingState_IsThreeDwords()
    {
        Assert.Equal(12, Marshal.SizeOf<NativeMethods.PROCESS_POWER_THROTTLING_STATE>());
    }

    [Fact]
    public void ScrollInfo_MatchesNativeSize()
    {
        Assert.Equal(28, Marshal.SizeOf<NativeMethods.SCROLLINFO>());
    }

    [Fact]
    public void ParaFormat2_MatchesNativeSizeAndOffsets()
    {
        // richedit.h PARAFORMAT2（pshpack4）：固定 188 字节。
        Assert.Equal(188, Marshal.SizeOf<NativeMethods.PARAFORMAT2>());
        Assert.Equal(28, (int)Marshal.OffsetOf<NativeMethods.PARAFORMAT2>(nameof(NativeMethods.PARAFORMAT2.rgxTabs)));
        Assert.Equal(156, (int)Marshal.OffsetOf<NativeMethods.PARAFORMAT2>(nameof(NativeMethods.PARAFORMAT2.dySpaceBefore)));
        Assert.Equal(164, (int)Marshal.OffsetOf<NativeMethods.PARAFORMAT2>(nameof(NativeMethods.PARAFORMAT2.dyLineSpacing)));
        Assert.Equal(170, (int)Marshal.OffsetOf<NativeMethods.PARAFORMAT2>(nameof(NativeMethods.PARAFORMAT2.bLineSpacingRule)));
    }
}
