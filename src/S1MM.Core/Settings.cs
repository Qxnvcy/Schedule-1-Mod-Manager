using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace S1MM.Core;

public sealed class AppSettings
{
    public string? GamePath { get; set; }
    /// <summary>Nexus API key encrypted with Windows DPAPI (current user), base64.</summary>
    public string? ApiKeyProtected { get; set; }
    public bool AutoInstallDownloads { get; set; } = true;
    public bool DeleteArchiveAfterInstall { get; set; }
    /// <summary>Close the mod manager once Schedule I is running (mod files are locked while it plays anyway).</summary>
    public bool CloseWhenGameStarts { get; set; } = true;
    /// <summary>Block ad networks/trackers and hide ad slots in the Browse Nexus tab.</summary>
    public bool BlockAds { get; set; } = true;
    /// <summary>Keep a Start menu shortcut so Windows search finds the app.</summary>
    public bool StartMenuShortcut { get; set; } = true;
    /// <summary>The user said Steam Cloud is off for Schedule I (it can undo the save swaps profiles make).</summary>
    public bool SteamCloudNoticeAcknowledged { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;

    [JsonIgnore]
    public string? ApiKey
    {
        get => Unprotect(ApiKeyProtected);
        set => ApiKeyProtected = string.IsNullOrWhiteSpace(value) ? null : Protect(value.Trim());
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("S1MM.nexus.apikey");

    internal static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    internal static string? Unprotect(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        }
        catch (JsonException) { }
        catch (IOException) { }
        return new AppSettings();
    }

    public void Save(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Registers this exe as the handler for nxm:// links (per-user, no admin needed).</summary>
public static class NxmProtocol
{
    private const string KeyPath = @"Software\Classes\nxm";

    public static string? CurrentHandler()
    {
        using var k = Registry.CurrentUser.OpenSubKey(KeyPath + @"\shell\open\command");
        return k?.GetValue(null) as string;
    }

    public static bool IsRegisteredTo(string exePath) =>
        CurrentHandler()?.Contains(exePath, StringComparison.OrdinalIgnoreCase) == true;

    public static void Register(string exePath)
    {
        using var root = Registry.CurrentUser.CreateSubKey(KeyPath);
        root.SetValue(null, "URL:NXM Protocol");
        root.SetValue("URL Protocol", "");
        using (var icon = root.CreateSubKey("DefaultIcon")) icon.SetValue(null, $"\"{exePath}\",0");
        using var cmd = root.CreateSubKey(@"shell\open\command");
        cmd.SetValue(null, $"\"{exePath}\" \"%1\"");
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
    }
}
