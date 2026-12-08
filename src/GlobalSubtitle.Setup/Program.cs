using System.Text;
using GlobalSubtitle.Setup;

namespace GlobalSubtitle.Setup;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--verify-unzip", StringComparison.OrdinalIgnoreCase))
        {
            VerifyUnzip();
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
    }

    /// <summary>离线自检：只验证随包 zip 能解压出 ollama.exe，不走环境检测/服务/模型，结果写 _verify-result.txt。</summary>
    private static void VerifyUnzip()
    {
        var resultPath = Path.Combine(AppContext.BaseDirectory, "_verify-result.txt");
        var sb = new StringBuilder();
        try
        {
            var installer = new OllamaInstaller(new Progress<InstallProgress>());
            sb.AppendLine($"HasBundledPackage={installer.HasBundledPackage}");
            sb.AppendLine($"ZipPath={installer.ZipPath}");
            var exe = installer.ExtractBundled();
            sb.AppendLine($"ExtractedExe={exe}");
            sb.AppendLine("RESULT=OK");
        }
        catch (Exception ex)
        {
            sb.AppendLine("RESULT=FAIL");
            sb.AppendLine(ex.ToString());
        }
        File.WriteAllText(resultPath, sb.ToString());
    }
}
