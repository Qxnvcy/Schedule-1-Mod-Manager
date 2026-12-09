using System.IO;
using System.Windows;
using Microsoft.Win32;
using S1MM.Core;

namespace S1MM.App;

/// <summary>Import / Export on the Mods tab: the whole mod list, with configs, to one zip and back.</summary>
public partial class MainWindow
{
    private async void ExportMods_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        var game = _game!;
        var installer = _installer!;
        var mods = _modRows.Select(r => r.Mod).ToList();
        if (mods.Count == 0) { SetStatus("There are no mods to export."); return; }

        var dlg = new SaveFileDialog
        {
            Title = "Export mod pack",
            Filter = "Mod pack (*.zip)|*.zip",
            FileName = $"S1MM mod pack {DateTime.Now:yyyy-MM-dd}.zip",
            DefaultExt = ".zip",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            SetStatus("Exporting mods…");
            var result = await Task.Run(() =>
            {
                var manifest = ModPack.Build(game, installer.Records.ToList(), mods);
                return ModPack.Export(game, manifest, dlg.FileName);
            });
            SetStatus($"Exported {result.Mods} mod(s), {result.Files} file(s) to {Path.GetFileName(dlg.FileName)}.{ReportSkipped(result)}");
        }
        catch (Exception ex)
        {
            Log.Error("Exporting the mod pack failed", ex);
            MessageBox.Show(this, $"Could not export the mod pack:\n\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("Export failed.");
        }
    }

    /// <summary>
    /// Logs and shows the files an export left out (missing, broken links, locked), if any. Used by Export mod pack
    /// and Export profile. Returns text to append to the status line ("" when nothing was skipped).
    /// </summary>
    private string ReportSkipped(ModPackExportResult result)
    {
        if (result.Skipped.Count == 0) return "";
        var list = string.Join("\n", result.Skipped.Select(s => $"  {s.File}: {s.Reason}"));
        Log.Warn($"Mod pack export left out {result.Skipped.Count} file(s) it could not read:\n{list}");
        const int shown = 10;
        var preview = string.Join("\n", result.Skipped.Take(shown).Select(s => $"• {s.File}: {s.Reason}"));
        if (result.Skipped.Count > shown) preview += $"\n…and {result.Skipped.Count - shown} more (see the log).";
        MessageBox.Show(this,
            $"The mod pack was saved, but {result.Skipped.Count} file(s) could not be read and were left out:\n\n{preview}\n\n" +
            "A file deployed by another mod manager (e.g. Vortex) as a link whose target is gone shows up here; " +
            "redeploy or reinstall that mod and export again to include it.",
            Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        return $" Skipped {result.Skipped.Count} missing or unreadable file(s) (see the log).";
    }

    private async void ImportMods_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        var dlg = new OpenFileDialog
        {
            Title = "Import mod pack",
            Filter = "Mod pack (*.zip)|*.zip|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        var manifest = ModPack.ReadManifest(dlg.FileName);
        if (manifest == null)
        {
            // not one of our packs: a normal mod archive goes through the usual install
            await InstallFileAsync(dlg.FileName, interactive: true);
            return;
        }
        await ImportPackAsync(dlg.FileName, manifest);
    }

    /// <summary>Installs a mod pack. Returns what the status bar says afterwards, or null when it was cancelled or failed.</summary>
    private async Task<string?> ImportPackAsync(string zipPath, ModPackManifest manifest)
    {
        await _installLock.WaitAsync();
        string? packDir = null;
        try
        {
            var installer = _installer!;
            bool IsInstalled(ModPackEntry m) => installer.Records.Any(r =>
                (m.NexusModId != null && r.NexusModId == m.NexusModId) ||
                string.Equals(r.Name, m.Name, StringComparison.OrdinalIgnoreCase));

            int total = manifest.Mods.Count;
            int already = manifest.Mods.Count(IsInstalled);
            bool replace = true;
            if (already == 0)
            {
                if (MessageBox.Show(this, $"Install the {total} mod(s) in {Path.GetFileName(zipPath)}?", Title,
                        MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return null;
            }
            else
            {
                var answer = MessageBox.Show(this,
                    $"{Path.GetFileName(zipPath)} has {total} mod(s); {already} of them are already installed.\n\n" +
                    "Yes: install all and replace the installed copies with the pack's versions.\n" +
                    "No: only add the mods you don't have yet.\n\n" +
                    "Your existing config files are always kept.",
                    Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Cancel) return null;
                replace = answer == MessageBoxResult.Yes;
            }
            if (!EnsureGameNotRunning("importing")) return null;

            SetStatus($"Reading {Path.GetFileName(zipPath)}…");
            packDir = await Task.Run(() => ModPack.Extract(zipPath));

            int done = 0, skipped = 0, failed = 0;
            foreach (var entry in manifest.Mods)
            {
                if (!replace && IsInstalled(entry)) { skipped++; continue; }
                SetStatus($"Installing {entry.Name}…");
                InstallPlan? plan = null;
                try
                {
                    plan = await Task.Run(() => installer.PlanPackEntry(packDir, entry));
                    var p = plan;
                    int notesFrom = p.Warnings.Count;
                    var record = await Task.Run(() => installer.Execute(p, entry.Name, entry.NexusModId, entry.NexusFileId, zipPath));
                    plan = null; // Execute cleaned up its staging
                    foreach (var note in p.Warnings.Skip(notesFrom)) Log.Info($"{record.Name}: {note}"); // kept shared helpers
                    StampVersions(record, replace: true);
                    done++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Error($"Importing {entry.Name} from {zipPath} failed", ex);
                }
                finally
                {
                    if (plan != null) ModInstaller.Cleanup(plan);
                }
            }

            RefreshAll();
            var msg = $"Imported {done} mod(s)";
            if (skipped > 0) msg += $", skipped {skipped} already installed";
            if (failed > 0) msg += $", {failed} failed (see the log)";
            SetStatus(msg + ".");
            if (!_game!.MelonLoaderInstalled && done > 0)
                SetStatus(msg + ". Note: MelonLoader isn't installed, so mods won't load until it is.");
            return msg + ".";
        }
        catch (Exception ex)
        {
            Log.Error($"Importing {zipPath} failed", ex);
            MessageBox.Show(this, $"Could not import the mod pack:\n\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("Import failed.");
            return null;
        }
        finally
        {
            if (packDir != null)
            {
                try { Directory.Delete(packDir, true); } catch { /* best effort */ }
            }
            _installLock.Release();
        }
    }
}
