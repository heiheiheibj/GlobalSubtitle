using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.Core.Configuration;

/// <summary>Windows DPAPI (CurrentUser) secret protection for stored API keys.</summary>
public static class DpapiSecretProtector
{
    public static bool IsProtected(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.StartsWith("dpapi:", StringComparison.Ordinal);

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
            return string.Empty;
        if (IsProtected(plainText))
            return plainText;
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), null, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(encrypted);
    }

    public static string Unprotect(string? storedValue)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
            return string.Empty;
        if (!IsProtected(storedValue))
            return storedValue;
        try
        {
            var bytes = Convert.FromBase64String(storedValue["dpapi:".Length..]);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Loads / normalizes / saves JSON options under %LOCALAPPDATA%\GlobalSubtitle\v1\settings.json.
/// API keys are DPAPI-protected at rest.
/// </summary>
public static class OptionsStore
{
    private static readonly object Gate = new();
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlobalSubtitle", "v1");
    private static readonly string SettingsPath = Path.Combine(SettingsDirectory, "settings.json");

    public static GlobalSubtitleOptions Load()
    {
        lock (Gate)
        {
            var options = TryRead();
            options ??= new GlobalSubtitleOptions();

            var key = options.Translation.ApiKey;
            bool hadPlaintext = !string.IsNullOrWhiteSpace(key) && !DpapiSecretProtector.IsProtected(key);
            options.Translation.ApiKey = DpapiSecretProtector.Unprotect(key);
            options.Normalize();

            if (hadPlaintext)
                SaveLocked(options);
            return options;
        }
    }

    public static void Save(GlobalSubtitleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();
        lock (Gate)
        {
            SaveLocked(options);
        }
    }

    private static void SaveLocked(GlobalSubtitleOptions options)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var clone = Clone(options);
            clone.Translation.ApiKey = DpapiSecretProtector.Protect(options.Translation.ApiKey);
            var json = System.Text.Json.JsonSerializer.Serialize(clone,
                new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLog.Error("[Config] 保存设置失败", ex);
        }
    }

    private static GlobalSubtitleOptions? TryRead()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return null;
            var json = File.ReadAllText(SettingsPath);
            return System.Text.Json.JsonSerializer.Deserialize<GlobalSubtitleOptions>(
                json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            Core.Logging.AppLog.Error("[Config] 读取设置失败，使用默认配置", ex);
            return null;
        }
    }

    private static GlobalSubtitleOptions Clone(GlobalSubtitleOptions source) =>
        System.Text.Json.JsonSerializer.Deserialize<GlobalSubtitleOptions>(
            System.Text.Json.JsonSerializer.Serialize(source)) ?? new GlobalSubtitleOptions();
}

public static class SettingsPathProvider
{
    public static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlobalSubtitle", "v1", "settings.json");
}
