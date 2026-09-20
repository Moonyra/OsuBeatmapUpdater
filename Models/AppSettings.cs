using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OsuBeatmapUpdater.Models;

public sealed class AppSettings
{
    public string DataFolder { get; set; } = "";
    public string DownloadFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "osu-updates");
    public string ClientId { get; set; } = "";
    public string ClientSecretProtected { get; set; } = "";
    public int MirrorIndex { get; set; }
    public bool NoVideo { get; set; } = true;

    /// <summary>0 = System, 1 = Light, 2 = Dark, 3 = osu!</summary>
    public int Theme { get; set; } = 3;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OsuBeatmapUpdater", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // kaputte Datei -> Standardwerte
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Einstellungen sind nicht kritisch
        }
    }

    // Das Client-Secret wird mit Windows-DPAPI (nur für deinen Benutzer) verschlüsselt abgelegt.
    public string GetClientSecret()
    {
        if (string.IsNullOrEmpty(ClientSecretProtected)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ClientSecretProtected), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    public void SetClientSecret(string secret)
    {
        ClientSecretProtected = string.IsNullOrEmpty(secret)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
    }
}

public sealed record MirrorOption(string Name, string UrlWithVideo, string UrlNoVideo)
{
    public override string ToString() => Name;
}
