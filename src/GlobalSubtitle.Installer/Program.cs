using GlobalSubtitle.Installer;

namespace GlobalSubtitle.Installer;

internal static class Program
{
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        // 静默模式（自动化验证/批量部署）：--dir <目标目录> [--no-shortcut] [--no-launch]
        if (args.Length > 0)
        {
            string? dir = null;
            bool shortcut = true, launch = true;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--dir" when i + 1 < args.Length:
                        dir = args[++i];
                        break;
                    case "--no-shortcut":
                        shortcut = false;
                        break;
                    case "--no-launch":
                        launch = false;
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(dir))
            {
                Console.Error.WriteLine("用法：GlobalSubtitle.Installer.exe --dir <目标目录> [--no-shortcut] [--no-launch]");
                return 2;
            }
            var form = new InstallerForm(silent: true);
            var code = await form.RunSilentAsync(dir, shortcut, launch).ConfigureAwait(false);
            Environment.Exit(code); // WinExe 静默模式：确保进程立即退出，不被滞留句柄挂住
            return code;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new InstallerForm());
        return 0;
    }
}
