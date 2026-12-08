using Microsoft.Win32;

namespace GlobalSubtitle.Setup;

public enum GpuKind
{
    /// <summary>NVIDIA CUDA / AMD ROCm 可用（Ollama GPU 推理）。</summary>
    CudaOrAmd,
    /// <summary>仅有 Intel/其它显卡或纯 CPU：可运行但明显更慢。</summary>
    CpuOnly
}

public sealed record GpuInfo(GpuKind Kind, string Description)
{
    public bool HasGpu => Kind == GpuKind.CudaOrAmd;
}

/// <summary>
/// 显卡检测：注册表显示适配器（无需额外 NuGet）+ nvidia-smi 交叉确认。
/// 判据与 Ollama Windows 的 GPU 支持一致：NVIDIA(CUDA) / AMD(ROCm) 视为可 GPU 推理；
/// Intel 核显需专用 IPEX 版 Ollama，标准包只能走 CPU。
/// </summary>
public static class GpuDetector
{
    public static GpuInfo Detect()
    {
        var names = ReadAdapterNames();
        bool nvidia = names.Any(n => n.Contains("nvidia", StringComparison.OrdinalIgnoreCase));
        bool amd = names.Any(n => n.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
                                  n.Contains("radeon", StringComparison.OrdinalIgnoreCase));
        if (!nvidia && IsNvidiaSmiAvailable())
            nvidia = true;

        var desc = names.Count > 0 ? string.Join("、", names) : "未检测到独立显卡";
        return nvidia
            ? new GpuInfo(GpuKind.CudaOrAmd, desc + "（NVIDIA CUDA 可用）")
            : amd
                ? new GpuInfo(GpuKind.CudaOrAmd, desc + "（AMD ROCm，视驱动支持）")
                : new GpuInfo(GpuKind.CpuOnly, desc + "（只能 CPU 推理，速度较慢）");
    }

    private static List<string> ReadAdapterNames()
    {
        var result = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key is null)
                return result;
            foreach (var sub in key.GetSubKeyNames())
            {
                if (!sub.All(char.IsDigit))
                    continue;
                using var sk = key.OpenSubKey(sub);
                var name = sk?.GetValue("DriverDesc") as string;
                if (!string.IsNullOrWhiteSpace(name) && !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                    result.Add(name.Trim());
            }
        }
        catch { }
        return result;
    }

    private static bool IsNvidiaSmiAvailable()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "-L",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null)
                return false;
            if (!p.WaitForExit(3000))
            {
                p.Kill();
                return false;
            }
            var output = p.StandardOutput.ReadToEnd();
            return p.ExitCode == 0 && output.Contains("GPU 0", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
