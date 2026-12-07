using System.Diagnostics;
using System.IO;
using System.Windows;

namespace S1MM.App;

public partial class MainWindow
{
    /// <summary>The official MelonLoader installer.</summary>
    private const string MelonLoaderDownloadUrl = "https://github.com/LavaGang/MelonLoader.Installer/releases/latest";

    /// <summary>Warns when the game is there but MelonLoader isn't, and offers to open its download page.</summary>
    private void WarnIfMelonLoaderMissing()
    {
        if (_game == null || _game.MelonLoaderInstalled) return;

        var problem = _game.MelonLoaderVersion != null
            ? "MelonLoader looks incomplete (version.dll is missing), so mods won't load."
            : "MelonLoader wasn't found for Schedule I, so mods won't load.";
        var answer = MessageBox.Show(this,
            problem + "\n\n" +
            "Open the official MelonLoader download page in your browser?\n\n" +
            "After downloading: close the game, run the installer, choose Schedule I and install MelonLoader v0.7.3. " +
            "Start the game once, then press Refresh here.",
            "MelonLoader needed", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes) return;

        try { Process.Start(new ProcessStartInfo(MelonLoaderDownloadUrl) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Log.Error("Couldn't open the MelonLoader download page", ex);
            MessageBox.Show(this, $"Couldn't open your browser. Go to:\n{MelonLoaderDownloadUrl}", Title);
        }
    }

    /// <summary>
    /// Tells the user that <paramref name="archivePath"/> is the MelonLoader installer, which they run themselves
    /// (it is never run from here), and offers to show the file in Explorer.
    /// </summary>
    private void ExplainMelonLoaderInstaller(string archivePath)
    {
        var answer = MessageBox.Show(this,
            $"{Path.GetFileName(archivePath)} is the MelonLoader installer, not a mod, so nothing was put in your game folder.\n\n" +
            "To install or update MelonLoader: close the game, open this file and run MelonLoader.Installer.exe, " +
            "choose Schedule I and install MelonLoader v0.7.3. Start the game once, then press Refresh here.\n\n" +
            "Show the file in File Explorer?",
            "MelonLoader installer", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes) return;

        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{archivePath}\"") { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Log.Error($"Couldn't show {archivePath} in Explorer", ex);
            MessageBox.Show(this, $"Couldn't open File Explorer. The file is here:\n{archivePath}", Title);
        }
    }
}
