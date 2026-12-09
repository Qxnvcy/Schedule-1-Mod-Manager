using System.Collections.ObjectModel;
using System.IO;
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
            var zip = SaveFolders.Backup(_profiles.SavesDirFor(p), SaveFolders.DeletedProfilesDir, p.Name, keep: int.MaxValue);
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
        List<CopySaveDialog.SaveChoice> saves;
        try
        {
            saves = SavesToCopy(_profiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Listing saves to copy failed", ex);
            MessageBox.Show(this, $"Couldn't read your saves: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (saves.Count == 0)
        {
            MessageBox.Show(this, "Your other profiles and your save backups have no saves yet.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new CopySaveDialog(saves) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Chosen is not { } chosen) return;
        if (!EnsureGameNotRunning("copying a save")) return;
        try
        {
            int slots = SaveSlots.Count(_game!);
            var copied = chosen.BackupZip != null
                ? SaveFolders.CopySlotFromBackup(chosen.BackupZip, chosen.Slot, SaveFolders.SavesDir, slots)
                : SaveFolders.CopySlot(chosen.ProfileSavesDir!, chosen.Slot, SaveFolders.SavesDir, slots);
            if (copied == null)
            {
                MessageBox.Show(this, $"All {slots} save slots of this profile are in use, so there's no room for a copy.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            RefreshAll();
            SetStatus($"Copied {chosen.Slot} ({chosen.From}) into {Path.GetFileName(copied)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Log.Error("Copying a save failed", ex);
            MessageBox.Show(this, $"Couldn't copy the save: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>The saves of every inactive profile, then the saves in every backup, newest backup first.</summary>
    private static List<CopySaveDialog.SaveChoice> SavesToCopy(ProfileStore profiles)
    {
        var saves = new List<CopySaveDialog.SaveChoice>();
        foreach (var p in profiles.Profiles.Where(p => p != profiles.Active))
        {
            var dir = profiles.SavesDirFor(p);
            foreach (var slot in SaveFolders.ListSlots(dir))
                saves.Add(new(p.Name, slot, LastWritten(Path.Combine(dir, slot)).ToString("g"), ProfileSavesDir: dir));
        }
        foreach (var backup in SaveFolders.ListBackups(SaveFolders.BackupsDir))
        {
            IReadOnlyList<BackupSlot> slots;
            try { slots = SaveFolders.ListSlotsInBackup(backup.ZipPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.Error($"Skipping the save backup {backup.ZipPath}", ex);
                continue;
            }
            var from = backup.OfDeletedProfile
                ? $"Deleted profile \"{backup.ProfileName}\""
                : $"Backup of \"{backup.ProfileName}\", {backup.TakenAt:g}";
            foreach (var slot in slots)
                saves.Add(new(from, slot.Slot, slot.LastWritten.ToString("g"), BackupZip: backup.ZipPath));
        }
        return saves;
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
    // Mod packs (MainWindow.ModPack.cs): a profile goes out as one, and one comes back in as a profile
    // ------------------------------------------------------------------------------------

    /// <summary>Exports the active profile's mods (the ones that are on) and their configs as a mod pack.</summary>
    private async void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || _profiles?.Active is not { } active || _installer == null) return;
        if (ProfilesGrid.SelectedItem is ProfileRow { Profile: var selected } && selected != active)
        {
            // Its mods are off on disk while another profile is active, so they'd go into the pack turned off.
            MessageBox.Show(this, $"A mod pack holds the mods that are on now. Switch to \"{selected.Name}\" first, then export it.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var game = _game!;
        var installer = _installer;
        try
        {
            var manifest = await Task.Run(() => ProfilePacks.Build(game, installer.Records.ToList()));
            if (manifest.Mods.Count == 0)
            {
                // Every mod that's on may be a missing file or a broken link (e.g. Vortex): say so rather than "none are on".
                var why = manifest.Skipped.Count == 0
                    ? $"No mods are on in \"{active.Name}\", so there's nothing to export."
                    : $"None of the files of the mods that are on in \"{active.Name}\" could be read, so there's nothing to export:\n\n" +
                      string.Join("\n", manifest.Skipped.Take(10).Select(s => $"• {s.File}: {s.Reason}"));
                MessageBox.Show(this, why, Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new SaveFileDialog
            {
                Title = $"Export \"{active.Name}\" as a mod pack",
                Filter = "Mod pack (*.zip)|*.zip",
                FileName = $"{FileNames.Safe(active.Name)} mod pack.zip",
                DefaultExt = ".zip",
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(this) != true) return;
            SetStatus($"Exporting \"{active.Name}\"…");
            var result = await Task.Run(() => ModPack.Export(game, manifest, dlg.FileName));
            SetStatus($"Exported \"{active.Name}\": {result.Mods} mod(s), {result.Files} file(s) in {Path.GetFileName(dlg.FileName)}.{ReportSkipped(result)}");
        }
        catch (Exception ex)
        {
            Log.Error($"Exporting profile '{active.Name}' as a mod pack failed", ex);
            MessageBox.Show(this, $"Couldn't export \"{active.Name}\": {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("Export failed.");
        }
    }

    /// <summary>Installs a mod pack and makes a profile that turns its mods on. The profile you're on keeps the mods it had on.</summary>
    private async void ProfileFromPack_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame() || _profiles == null || !EnsureSteamCloudOff()) return;
        var open = new OpenFileDialog { Title = "Make a profile from a mod pack", Filter = "Mod pack (*.zip)|*.zip" };
        if (open.ShowDialog(this) != true) return;
        var zip = open.FileName;
        if (ModPack.ReadManifest(zip) is not { } manifest)
        {
            MessageBox.Show(this, $"{Path.GetFileName(zip)} isn't a mod pack. Mod packs are made with Export profile or Export mod pack.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var name = TextPromptDialog.Ask(this, "New profile from a mod pack",
            "Name the new profile. It starts with the pack's mods on and no saves.", _profiles.UniqueName(Path.GetFileNameWithoutExtension(zip)));
        if (name == null) return;
        if (BusyReason() is { } busy)
        {
            MessageBox.Show(this, $"The mod pack can't be installed right now because {busy}.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var game = _game!;
        var before = ProfileMods.ReadEnabled(game);
        if (await ImportPackAsync(zip, manifest) is not { } imported) return;

        Profile? created = null;
        Exception? failure = null;
        await _installLock.WaitAsync();
        try
        {
            // The pack's mods went in turned on; the profile you're on goes back to the mods it had on.
            created = ProfilePacks.MakeProfile(_profiles, game, before, manifest, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("Making a profile from a mod pack failed", ex);
            failure = ex;
        }
        finally
        {
            _installLock.Release();
        }
        RefreshAll();
        if (created == null)
        {
            MessageBox.Show(this, $"The pack's mods were installed, but making the profile didn't finish: {failure?.Message}", Title,
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        SetStatus($"{imported} Made the profile \"{created.Name}\".");
        if (MessageBox.Show(this, $"Made the profile \"{created.Name}\" with the pack's mods.\n\nSwitch to it now?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await SwitchToAsync(created);
    }
}
