using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
using S1MM.Core;

namespace S1MM.App;

// Profiles tab: each profile has its own set of enabled mods and its own saves.
public partial class MainWindow
{
    private ProfileStore? _profiles;
    private readonly ObservableCollection<ProfileRow> _profileRows = new();
    /// <summary>Set when loading the profiles needs the user's attention (a damaged list, an undone switch); shown once the window is up.</summary>
    private string? _profileRecoveryMessage;
    /// <summary>True while a profile switch runs; the window is disabled and can't be closed meanwhile.</summary>
    private bool _switching;

    private ProfileSwitcher NewSwitcher() => new(_profiles!, _game!, SaveFolders.SavesDir, SaveFolders.BackupsDir);

    /// <summary>Loads the profiles (making "Default" the first time) and undoes a switch that a crash cut short.</summary>
    private void LoadProfiles(GameInstall game)
    {
        try
        {
            _profiles = ProfileStore.ForCurrentUser();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Starting with an empty list would save over every profile, so profiles stay off until the file can be read.
            Log.Error("Reading the profiles failed", ex);
            _profiles = null;
            _profileRecoveryMessage = $"Your profiles couldn't be read ({ex.Message}), so they're turned off for now. " +
                                      "Nothing was changed. Restart the mod manager to try again.";
            if (_startupDone) ShowProfileRecoveryMessage();
            return;
        }
        string? recovered;
        try
        {
            recovered = new ProfileSwitcher(_profiles, game, SaveFolders.SavesDir, SaveFolders.BackupsDir).RecoverInterruptedSwitch();
        }
        catch (Exception ex)
        {
            Log.Error("Undoing an unfinished profile switch failed", ex);
            recovered = $"The last profile switch didn't finish, and undoing it failed: {ex.Message}\n\nThe mod manager will try again the next time it starts.";
        }
        var messages = new[] { _profiles.LoadProblem, recovered }.OfType<string>().ToList();
        _profileRecoveryMessage = messages.Count > 0 ? string.Join("\n\n", messages) : null;
        _profiles.EnsureDefault(game);
        if (_startupDone) ShowProfileRecoveryMessage();
    }

    private void ShowProfileRecoveryMessage()
    {
        if (_profileRecoveryMessage is not { } message) return;
        _profileRecoveryMessage = null;
        MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshProfiles(int enabledModsNow)
    {
        ProfilesGrid.ItemsSource ??= _profileRows;
        _profileRows.Clear();
        if (_profiles == null) return;
        foreach (var p in _profiles.Profiles)
        {
            bool active = p == _profiles.Active;
            _profileRows.Add(new ProfileRow(p, active,
                active ? enabledModsNow : p.EnabledMods.Count,
                SaveFolders.CountSaves(active ? SaveFolders.SavesDir : _profiles.SavesDirFor(p))));
        }
    }

    private Profile? SelectedProfile()
    {
        if (ProfilesGrid.SelectedItem is ProfileRow row) return row.Profile;
        SetStatus("Select a profile first.");
        return null;
    }

    /// <summary>Asks once whether Steam Cloud is off for Schedule I, since it can undo save swaps. False = don't go ahead.</summary>
    private bool EnsureSteamCloudOff()
    {
        if (_settings.SteamCloudNoticeAcknowledged) return true;
        var answer = MessageBox.Show(this,
            "Each profile keeps its own saves, so the mod manager moves save files when you switch. " +
            "Steam Cloud can put another profile's saves back or overwrite them.\n\n" +
            "Turn it off first: Steam → Library → right-click Schedule I → Properties → General → " +
            "turn off \"Keep game saves in the Steam Cloud\".\n\n" +
            "Have you turned it off?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return false;
        _settings.SteamCloudNoticeAcknowledged = true;
        SaveSettings();
        return true;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || _profiles == null || !EnsureSteamCloudOff()) return;
        var name = TextPromptDialog.Ask(this, "New profile",
            "Name the new profile. It starts with the mods you have on now and no saves.", _profiles.UniqueName("New profile"));
        if (name == null) return;
        var profile = _profiles.Create(_profiles.UniqueName(name), ProfileMods.ReadEnabled(_game!));
        RefreshAll();
        SetStatus($"Created \"{profile.Name}\". Select it and click Switch to when you want to use it.");
    }

    private async void SwitchProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || SelectedProfile() is not { } profile) return;
        await SwitchToAsync(profile);
    }

    private async Task SwitchToAsync(Profile p)
    {
        if (_profiles == null || _game == null) return;
        if (p == _profiles.Active)
        {
            SetStatus($"\"{p.Name}\" is already the active profile.");
            return;
        }
        if (IsGameRunning())
        {
            MessageBox.Show(this, "Close Schedule I before switching profiles. Its saves and mods are in use while it runs.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (BusyReason() is { } busy)
        {
            MessageBox.Show(this, $"Profiles can't be switched right now because {busy}.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!EnsureSteamCloudOff()) return;

        await _installLock.WaitAsync();
        // Until the switch is done, nothing may touch profiles, saves or mods, or pick another game folder.
        var content = (UIElement)Content;
        content.IsEnabled = false;
        _switching = true;
        try
        {
            var switcher = NewSwitcher();
            SetStatus($"Switching to \"{p.Name}\"…");
            var result = await Task.Run(() => switcher.Switch(p));
            RefreshAll();
            var status = $"Switched to \"{result.Active.Name}\".";
            if (result.MissingMods.Count > 0)
                status += $" {result.MissingMods.Count} mod(s) in this profile aren't installed any more.";
            SetStatus(status);
        }
        catch (Exception ex)
        {
            Log.Error($"Switching to profile '{p.Name}' failed", ex);
            RefreshAll();
            // A failed undo comes wrapped (with the original failure inside) and explains itself.
            var tail = ex.InnerException == null ? "\n\nNothing was changed." : "";
            MessageBox.Show(this, $"Couldn't switch profiles: {ex.Message}{tail}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _switching = false;
            content.IsEnabled = true;
            _installLock.Release();
        }
    }

    private void RenameProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles == null || SelectedProfile() is not { } p) return;
        var name = TextPromptDialog.Ask(this, "Rename profile", "New name:", p.Name);
        if (name == null || name == p.Name) return;
        // A change of case alone keeps the name; anything else must not clash with another profile.
        _profiles.Rename(p, string.Equals(name, p.Name, StringComparison.OrdinalIgnoreCase) ? name : _profiles.UniqueName(name));
        RefreshAll();
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles == null || SelectedProfile() is not { } p) return;
        if (p == _profiles.Active)
        {
            MessageBox.Show(this, "The active profile can't be deleted. Switch to another profile first.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, $"Delete \"{p.Name}\"? Its saves are kept in a backup zip.", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            // Kept apart from the switch backups, which only keep the newest 20.
            var zip = SaveFolders.Backup(_profiles.SavesDirFor(p), Path.Combine(SaveFolders.BackupsDir, "deleted-profiles"), p.Name, keep: int.MaxValue);
            var folder = Path.GetDirectoryName(_profiles.SavesDirFor(p))!;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            _profiles.Remove(p);
            RefreshAll();
            SetStatus(zip != null ? $"Deleted \"{p.Name}\". Its saves are backed up in {zip}." : $"Deleted \"{p.Name}\".");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Deleting profile '{p.Name}' failed", ex);
            MessageBox.Show(this, $"Couldn't delete \"{p.Name}\": {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopySave_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || _profiles == null) return;
        var saves = new List<CopySaveDialog.SaveChoice>();
        foreach (var p in _profiles.Profiles.Where(p => p != _profiles.Active))
        {
            var dir = _profiles.SavesDirFor(p);
            foreach (var slot in SaveFolders.ListSlots(dir))
                saves.Add(new CopySaveDialog.SaveChoice(p, slot, LastWritten(Path.Combine(dir, slot)).ToString("g")));
        }
        if (saves.Count == 0)
        {
            MessageBox.Show(this, "None of your other profiles has a save yet.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new CopySaveDialog(saves) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Chosen is not { } chosen) return;
        if (!EnsureGameNotRunning("copying a save")) return;
        try
        {
            var copied = SaveFolders.CopySlot(_profiles.SavesDirFor(chosen.Owner), chosen.Slot, SaveFolders.SavesDir);
            if (copied == null)
            {
                MessageBox.Show(this, "No free save slot in this profile.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            RefreshAll();
            SetStatus($"Copied {chosen.Slot} from \"{chosen.ProfileName}\" into {Path.GetFileName(copied)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("Copying a save failed", ex);
            MessageBox.Show(this, $"Couldn't copy the save: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static DateTime LastWritten(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(File.GetLastWriteTime)
            .DefaultIfEmpty(Directory.GetLastWriteTime(dir)).Max();

    private void OpenSaveBackups_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SaveFolders.BackupsDir);
        OpenPath(SaveFolders.BackupsDir);
    }

    // ------------------------------------------------------------------------------------
    // Modpacks
    // ------------------------------------------------------------------------------------

    /// <summary>Exports the selected profile (or the active one) as a .s1pack.</summary>
    private async void ExportModpack_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || _profiles?.Active is not { } active || _installer == null) return;
        var profile = ProfilesGrid.SelectedItem is ProfileRow row ? row.Profile : active;
        var game = _game!;
        var installer = _installer;
        // The active profile's mods are whatever is on right now; another profile's are as it last left them.
        var enabled = profile == active ? ProfileMods.ReadEnabled(game) : profile.EnabledMods.ToList();
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

        ModpackManifest manifest;
        long totalBytes;
        try
        {
            (manifest, totalBytes) = await Task.Run(() =>
            {
                var m = ModpackExporter.BuildManifest(game, installer, enabled, profile.Name, version);
                return (m, ModpackExporter.TotalBytes(game, m));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Reading mods for a modpack failed", ex);
            MessageBox.Show(this, $"Couldn't read the mods to export: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (manifest.Mods.Count == 0)
        {
            MessageBox.Show(this, $"No mods are on in \"{profile.Name}\", so there's nothing to export.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new ModpackExportDialog(manifest, totalBytes) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        manifest.Name = dlg.PackName;
        var save = new SaveFileDialog
        {
            Title = "Save modpack",
            Filter = "Modpack (*.s1pack)|*.s1pack",
            FileName = FileNames.Safe(dlg.PackName) + ModpackFile.Extension,
        };
        if (save.ShowDialog(this) != true) return;
        try
        {
            SetStatus($"Exporting \"{manifest.Name}\"…");
            await Task.Run(() => ModpackExporter.Write(game, manifest, save.FileName));
            SetStatus($"Exported {manifest.Mods.Count} mod(s) to {save.FileName}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Exporting a modpack failed", ex);
            MessageBox.Show(this, $"Couldn't export the modpack: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportModpack_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        var dlg = new OpenFileDialog { Title = "Choose a modpack", Filter = "Modpack (*.s1pack)|*.s1pack" };
        if (dlg.ShowDialog(this) != true) return;
        await ImportModpackAsync(dlg.FileName);
    }

    /// <summary>Checks a .s1pack, shows what it holds, installs it and makes a profile from it.</summary>
    private async Task ImportModpackAsync(string path)
    {
        if (!RequireGame() || _profiles == null || _installer == null) return;
        Profile? created = null;
        await _installLock.WaitAsync();
        try
        {
            if (!EnsureGameNotRunning("installing")) return;
            var importer = new ModpackImporter(_game!, _installer);
            ModpackPreview preview;
            try
            {
                preview = await Task.Run(() => importer.Read(path));
            }
            catch (InvalidDataException ex)
            {
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                var dlg = new ModpackImportDialog(preview) { Owner = this };
                if (dlg.ShowDialog() != true) return;
                bool overwriteConfigs = dlg.OverwriteConfigs;
                var packName = string.IsNullOrWhiteSpace(preview.Manifest.Name) ? Path.GetFileNameWithoutExtension(path) : preview.Manifest.Name;
                SetStatus($"Installing \"{packName}\"…");
                var records = await Task.Run(() => importer.Install(preview, overwriteConfigs));
                foreach (var record in records) StampVersions(record, replace: true);
                created = _profiles.Create(_profiles.UniqueName(packName), ModpackImporter.ProfileEnabledMods(preview.Manifest));
                RefreshAll();
                SetStatus($"Installed {records.Count} mod(s) from \"{packName}\" and made the profile \"{created.Name}\".");
            }
            finally
            {
                ModpackImporter.Cleanup(preview);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Error("Importing a modpack failed", ex);
            RefreshAll();
            MessageBox.Show(this, $"Couldn't import the modpack: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _installLock.Release();
        }

        if (created != null &&
            MessageBox.Show(this, "Switch to it now?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await SwitchToAsync(created);
    }
}
