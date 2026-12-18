using System;
using System.Threading;
using System.Windows.Forms;
using VoiceTyper.App;
using VoiceTyper.Support;

namespace VoiceTyper;

internal static class Program
{
    // 会话范围（Local\）而非 Global\：不跨登录会话互斥，同机多用户可各自独立运行。
    private const string MutexName = "Local\\VoiceTyper.Unified.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        var openOnboardingOnStart = Array.Exists(args, a => string.Equals(a, "--onboarding", StringComparison.OrdinalIgnoreCase));
        var isRestarting = Array.Exists(args, a => string.Equals(a, "--restarting", StringComparison.OrdinalIgnoreCase));

        // 单例保护；与旧客户端（VoiceTyperClient）用不同的 mutex 名，两个应用可同时安装但不建议同时运行。
        // 托盘菜单与设置窗口都是带着文案构造出来的，界面语言必须在这之前定下来。
        L10n.Bootstrap();

        using var mutex = AcquireSingleInstanceMutex(isRestarting, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                L10n.T("VoiceTyper 已经在运行（请检查系统托盘）。"),
                "VoiceTyper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
            return 0;
        }

        try
        {
            AppLog.Initialize();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[VoiceTyper] AppLog.Initialize 失败: {ex.Message}");
        }

        PowerThrottling.TryOptOut();

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        }
        catch { /* 已在 app.manifest 中声明，这里失败也无所谓 */ }
        // 跟随 Windows 系统浅色 / 深色主题（.NET 10 WinForms 原生支持），让标准控件与设置页自绘 Fluent 色板保持一致。
        try
        {
            Application.SetColorMode(SystemColorMode.System);
        }
        catch { /* 旧环境或受限宿主下回退默认浅色 */ }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // 必须在安装 WindowsFormsSynchronizationContext（可能创建内部控件）之前设置，
        // 否则 WinForms 会因控件已经创建而抛出 InvalidOperationException。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        WindowsFormsSynchronizationContext.AutoInstall = true;
        if (SynchronizationContext.Current is null)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }
        UiDispatcher.Install();

        Application.ThreadException += (_, e) =>
        {
            AppLog.Error("app", "未处理的 UI 线程异常", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) AppLog.Error("app", "未处理的后台线程异常", ex);
        };

        try
        {
            Application.Run(new TrayApplicationContext(openOnboardingOnStart));
        }
        catch (Exception ex)
        {
            AppLog.Error("app", "Application.Run 异常退出", ex);
            try { MessageBox.Show(L10n.F("VoiceTyper 启动失败：\n\n{0}", ex.Message), "VoiceTyper", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            catch { }
            return 1;
        }

        return 0;
    }

    /// <summary>获取单实例互斥体；应用内重启时会短暂等待前一个实例释放互斥体，避免误报「已经在运行」。</summary>
    private static Mutex? AcquireSingleInstanceMutex(bool waitForPreviousExit, out bool createdNew)
    {
        var deadline = waitForPreviousExit ? Environment.TickCount64 + 3000 : 0;
        while (true)
        {
            var mutex = TryCreateSingleInstanceMutex(out createdNew);
            if (createdNew || !waitForPreviousExit || Environment.TickCount64 >= deadline)
            {
                return mutex;
            }
            mutex?.Dispose();
            Thread.Sleep(100);
        }
    }

    /// <summary>创建会话范围单实例互斥体。命名冲突 / 权限不足时退化为"不做单例保护"
    /// 而非拒绝启动。</summary>
    private static Mutex? TryCreateSingleInstanceMutex(out bool createdNew)
    {
        try
        {
            return new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Threading.WaitHandleCannotBeOpenedException
            or System.IO.IOException)
        {
            Console.Error.WriteLine($"[VoiceTyper] 单实例互斥体创建失败，跳过单例保护: {ex.Message}");
            createdNew = true;
            return null;
        }
    }
}
