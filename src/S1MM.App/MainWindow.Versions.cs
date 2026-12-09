using System.IO;
using S1MM.Core;
using S1MM.InGame;

namespace S1MM.App;

/// <summary>Keeps the version shown in the mod manager and mod menu equal to the version that was downloaded.</summary>
public partial class MainWindow
{
    /// <summary>Stamps installs made before versions were recorded.</summary>
    private void StampInstalledVersions()
    {
        if (_installer == null) return;
        foreach (var record in _installer.Records.ToList()) StampVersions(record, replace: false);
    }

    private void StampVersions(InstallRecord record, bool replace)
    {
        if (_installer == null || _game == null || string.IsNullOrWhiteSpace(record.Version)) return;
        try
        {
            var written = new List<string>();
            // Only the mod's own dlls: libraries in UserLibs/ have versions of their own.
            foreach (var rel in record.Files.Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                         (f.StartsWith("Mods", StringComparison.OrdinalIgnoreCase) || f.StartsWith("Plugins", StringComparison.OrdinalIgnoreCase))))
            {
                var dll = Path.Combine(_game.RootPath, rel);
                if (!File.Exists(dll)) dll += GameConstants.DisabledSuffix;
                if (!File.Exists(dll)) continue;
                // A helper bundled with several mods has a version of its own, not this mod's.
                if (_installer.FindOwners(dll).Count > 1) continue;
                var stamp = ModCatalog.StampPath(dll);
                // When catching up, never overwrite, and skip a dll that changed after the install.
                if (!replace && (File.Exists(stamp) || File.GetLastWriteTimeUtc(dll) > record.InstalledAt)) continue;
                ModCatalog.WriteStamp(dll, record.Version);
                written.Add(Path.GetRelativePath(_game.RootPath, stamp));
            }
            _installer.Track(record, written); // so uninstall removes the stamps too
        }
        catch (Exception ex) { Log.Error($"Couldn't record the version of {record.Name}", ex); }
    }
}
