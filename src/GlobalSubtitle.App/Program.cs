using GlobalSubtitle.App;
using GlobalSubtitle.Core.Logging;

namespace GlobalSubtitle.App;

internal static class Program
{
    private const string SingleInstanceMutexName = "GlobalSubtitle_App";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isNew);
        if (!isNew)
        {
            // 第二实例：单实例 Mutex 立即退出。
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("[App] 未处理异常", e.ExceptionObject as Exception);

        var context = new TrayAppContext();
        try
        {
            // 字幕框默认隐藏：只有采集运行中才显示（框可见 ⇔ 字幕运行中）。
            Application.Run();
        }
        finally
        {
            context.Dispose();
        }
    }
}
