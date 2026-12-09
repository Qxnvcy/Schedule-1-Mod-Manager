using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using S1MM.Core;
using S1MM.InGame;

namespace S1MM.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private GameInstall? _game;
    private InstallRegistry? _registry;
    private ModInstaller? _installer;
    private readonly NexusClient _nexus;

    private readonly ObservableCollection<ModRow> _modRows = new();
    private readonly ObservableCollection<DownloadItem> _downloads = new();
    private List<ConfigFileInfo> _configs = new();

    // config editor state
    private ConfigFileInfo? _currentConfig;
    private KeyValueDocument? _currentDoc;
    private bool _configDirty;
    private bool _rawChangedSinceParse;
    private bool _suppressRawEvent;
    private bool _suppressConfigSelection;

    private bool _webInitStarted;
    private bool _webReady;
    private string? _pendingNavigation;
    private readonly SemaphoreSlim _installLock = new(1, 1);
    private bool _startupDone;
    private readonly List<string> _pendingArgs = new();
    private string? _lastNxm;
    private DateTime _lastNxmAt;

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        _settings = AppSettings.Load();
        // Math.Clamp throws when min > max (screen smaller than MinWidth/MinHeight) and returns NaN for a NaN setting.
        if (double.IsFinite(_settings.WindowWidth))
            Width = Math.Max(MinWidth, Math.Min(_settings.WindowWidth, SystemParameters.VirtualScreenWidth));
        if (double.IsFinite(_settings.WindowHeight))
            Height = Math.Max(MinHeight, Math.Min(_settings.WindowHeight, SystemParameters.VirtualScreenHeight));

        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        _nexus = new NexusClient(_settings.ApiKey, appVersion: version);

        ModsGrid.ItemsSource = _modRows;
        DownloadsGrid.ItemsSource = _downloads;
        AutoInstallBox.IsChecked = _settings.AutoInstallDownloads;
        DeleteArchiveBox.IsChecked = _settings.DeleteArchiveAfterInstall;
        CloseWhenGameStartsBox.IsChecked = _settings.CloseWhenGameStarts;
        BlockAdsBox.IsChecked = _settings.BlockAds;
        CheckForCrashesBox.IsChecked = _settings.CheckForCrashes;
        StartMenuBox.IsChecked = _settings.StartMenuShortcut;
        StartMenuShortcut.Apply(_settings.StartMenuShortcut);
        AboutText.Text = $"Schedule I Mod Manager v{version}\nData folder: {AppPaths.DataDir}\n" +
                         "Mods are enabled/disabled by renaming .dll ⇄ .dll.disabled, the same convention other managers use.";

        Drop += Window_Drop;
        DragOver += Window_DragOver;
        Closing += Window_Closing;
    }

    // ====================================================================================
    // Startup (the loading screen is up during LoadAsync; this window isn't visible yet)
    // ====================================================================================

    private Task _iconTask = Task.CompletedTask;
    private List<ModUpdate>? _updatesToOffer;

    public async Task LoadAsync(Action<string> progress)
    {
        progress("Finding Schedule I and reading your mods…");
        // Let the loading screen paint before the (synchronous) disk scan.
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        InitializeGame();
        // Silent without a key or a game: no pop-ups on launch.
        if (_game == null || !_nexus.HasKey) return;
        progress("Getting mod icons…");
        await _iconTask;
        progress("Checking for mod updates…");
        await CheckForUpdatesAsync();
    }

    /// <summary>Everything that needs the window on screen.</summary>
    public void FinishStartup()
    {
        _startupDone = true;
        ShowProfileRecoveryMessage();
        WarnIfMelonLoaderMissing();
        // Command-line and forwarded arguments arrive before the game is known.
        var pending = _pendingArgs.ToList();
        _pendingArgs.Clear();
        foreach (var a in pending) HandleExternalArgument(a);
        StartGameWatcher();
        _ = CheckForCrashAsync(gameJustExited: false);
        if (_updatesToOffer is { } updates)
        {
            _updatesToOffer = null;
            _ = OfferUpdatesAsync(updates);
        }
    }

    // ====================================================================================
    // Close when the game starts
    // ====================================================================================

    private System.Windows.Threading.DispatcherTimer? _gameWatch;
    private bool _gameWasRunning;
    private DateTime? _launchRequestedAt;

    /// <summary>Polls for Schedule I starting (from our Launch button or from Steam) so we can get out of the way.</summary>
    private void StartGameWatcher()
    {
        _gameWasRunning = IsGameRunning(); // already running when we opened: don't close on that
        _gameWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        bool polling = false;
        _gameWatch.Tick += async (_, _) =>
        {
            // Listing processes takes long enough to hitch the cursor, so do it off the UI thread.
            if (polling) return;
            polling = true;
            bool running = await Task.Run(IsGameRunning);
            polling = false;
            if (!_gameWatch.IsEnabled) return; // window closed while we were looking
            if (running && !_gameWasRunning) OnGameStarted();
            if (!running && _gameWasRunning) _ = CheckForCrashAsync(gameJustExited: true);
            _gameWasRunning = running;
            if (_launchRequestedAt is DateTime t && !running && DateTime.Now - t > TimeSpan.FromSeconds(90))
            {
                _launchRequestedAt = null;
                SetStatus("Schedule I didn't start within 90 seconds, so the mod manager stayed open.");
            }
        };
        _gameWatch.Start();
        Closed += (_, _) => _gameWatch?.Stop();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>
    /// True while any modal UI is up: WPF ShowDialog windows, MessageBox.Show and the common file dialogs
    /// all disable the owner window (MessageBox/file dialogs aren't in OwnedWindows and don't set IsThreadModal).
    /// </summary>
    private bool IsModalUiOpen()
    {
        if (OwnedWindows.Count > 0 || System.Windows.Interop.ComponentDispatcher.IsThreadModal) return true;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        return hwnd != IntPtr.Zero && !IsWindowEnabled(hwnd);
    }

    private void OnGameStarted()
    {
        _launchRequestedAt = null;
        if (!_settings.CloseWhenGameStarts) return;

        // A config grid cell still being edited only marks the config dirty once committed; commit it now so
        // Window_Closing doesn't pop a "Save changes?" prompt (or we close over unsaved edits).
        if (!IsModalUiOpen()) CommitPendingCellEdit();
        string? reason = BusyReason();
        if (reason != null)
        {
            SetStatus($"Schedule I started. The mod manager stayed open because {reason}.");
            return;
        }
        Log.Info("Schedule I started; closing the mod manager.");
        Close();
    }

    /// <summary>Why the mod manager shouldn't close or start something big right now, or null when it's free.</summary>
    private string? BusyReason() =>
        _downloads.Any(d => d.CanCancel || d.State == DownloadState.Installing) || _installLock.CurrentCount == 0
            ? "a download or install is still running"
            : IsModalUiOpen() ? "a dialog is open"
            : _configDirty ? "you have unsaved config changes"
            : null;

    // ====================================================================================
    // Game detection & refresh
    // ====================================================================================

    private void InitializeGame()
    {
        GameInstall? game = null;
        if (GameLocator.IsGameRoot(_settings.GamePath))
            game = GameLocator.Inspect(_settings.GamePath!);
        else
        {
            var found = GameLocator.FindInstalls();
            if (found.Count > 0) game = found[0];
        }

        if (game == null)
        {
            GameStatusText.Text = "Schedule I was not found automatically — set the game folder in Settings.";
            Tabs.SelectedItem = SettingsTab;
            UpdateSettingsUi();
            return;
        }
        SetGame(game);
    }

    private void SetGame(GameInstall game)
    {
        _game = game;
        _settings.GamePath = game.RootPath;
        SaveSettings();
        _registry = InstallRegistry.ForGame(game);
        _installer = new ModInstaller(game, _registry);
        try { _installer.RepairRecordNames(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("Couldn't repair install record names", ex); }
        LoadProfiles(game);
        UpdateGameStatus();
        RefreshAll();
        UpdateSettingsUi();
        if (_startupDone) WarnIfMelonLoaderMissing();
    }

    private void UpdateGameStatus()
    {
        if (_game == null) return;
        string ml = _game.MelonLoaderInstalled
            ? $"MelonLoader {_game.MelonLoaderVersion}"
            : _game.MelonLoaderVersion != null
                ? "⚠ MelonLoader files found but version.dll is missing — mods won't load"
                : "⚠ MelonLoader not installed — mods won't load";
        string branch = _game.SteamBranch != null ? $" · branch: {_game.SteamBranch}" : "";
        string profile = _profiles?.Active is { } active ? $"Profile: {active.Name}  ·  " : "";
        GameStatusText.Text = $"{profile}{_game.RootPath}  ·  {_game.Runtime}{branch}  ·  {ml}";
    }

    private void RefreshAll()
    {
        if (_game == null) return;
        _game = GameLocator.Inspect(_game.RootPath) with { SteamBranch = _game.SteamBranch };
        UpdateGameStatus();
        StampInstalledVersions();
        var mods = ModScanner.Scan(_game);
        // How many installs ship each file: more than one means a helper bundled with several mods.
        var bundledWith = mods.ToDictionary(m => m, m => _installer?.FindOwners(m.FilePath).Count ?? 0);
        // A bundled helper shows its own version: its stamp holds the version of whichever mod wrote it.
        foreach (var m in mods.Where(m => bundledWith[m] <= 1)) m.Version = ModCatalog.StampedVersion(m.FilePath) ?? m.Version;
        _configs = ConfigService.Scan(_game);
        ConfigService.LinkConfigsToMods(mods, _configs);

        // keep update-check results across refreshes
        // (keys can repeat, e.g. X.dll next to X.dll.disabled or the same dll in a sub-folder, so no ToDictionary)
        var oldStatus = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _modRows.Where(r => !r.IsBundled)) oldStatus.TryAdd(r.Mod.BaseFileName + "|" + r.Mod.Location, r.UpdateStatus);
        _modRows.Clear();
        foreach (var m in mods)
        {
            // FindOwner is null for a bundled helper, so it never gets one of its mods' Nexus IDs (or update checks).
            if (m.NexusModId == null && _installer?.FindOwner(m.FilePath) is { NexusModId: int id }) m.NexusModId = id;
            var row = new ModRow(m, bundledWith[m])
            {
                OnToggle = ToggleMod,
                RuntimeMismatch = ModScanner.IsRuntimeMismatch(m, _game.Runtime, mods),
            };
            if (!row.IsBundled && oldStatus.TryGetValue(m.BaseFileName + "|" + m.Location, out var st)) row.UpdateStatus = st;
            _modRows.Add(row);
        }
        ApplyModFilter();
        ApplyConfigFilter();
        _ = UpdateNexusBadgesAsync();
        int enabled = mods.Count(m => m.Enabled);
        RefreshProfiles(enabled);
        SetStatus($"{mods.Count} mod file(s) ({enabled} enabled), {_configs.Count} config file(s).");
        if (!_iconsBackfilled && _nexus.HasKey)
        {
            _iconsBackfilled = true; // once per session
            _iconTask = BackfillIconsAsync();
        }
    }

    private bool _iconsBackfilled;

    /// <summary>Fetches Nexus pictures for mods that were installed before icons were saved.</summary>
    private async Task BackfillIconsAsync()
    {
        await _installLock.WaitAsync();
        try
        {
            var installer = _installer!;
            var game = _game!;
            var records = _modRows.Select(r => installer.FindOwner(r.Mod.FilePath))
                .Where(r => r?.NexusModId != null).Select(r => r!).Distinct().ToList();
            int count = 0;
            foreach (var record in records)
            {
                try
                {
                    var icons = await NexusIcons.SaveAsync(_nexus, game, record, record.NexusModId!.Value);
                    installer.Track(record, icons);
                    count += icons.Count;
                }
                catch (Exception ex) { Log.Error($"Couldn't get the Nexus icon for mod {record.NexusModId}", ex); }
            }
            if (count > 0)
            {
                RefreshAll();
                SetStatus($"Added {count} mod icon(s) from Nexus.");
            }
        }
        catch (Exception ex) { Log.Error("Fetching mod icons failed", ex); }
        finally { _installLock.Release(); }
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        if (_nexus.HourlyRemaining != null)
            RateLimitText.Text = $"Nexus API: {_nexus.HourlyRemaining}/h, {_nexus.DailyRemaining}/day left";
    }

    private static bool IsGameRunning()
    {
        Process[] procs;
        try { procs = Process.GetProcessesByName("Schedule I"); }
        catch { return false; }
        foreach (var p in procs) p.Dispose(); // polled every 2 s: don't leak process handles
        return procs.Length > 0;
    }

    private bool EnsureGameNotRunning(string action)
    {
        if (!IsGameRunning()) return true;
        return MessageBox.Show(this, $"Schedule I is running. Mod files are locked while the game runs, so {action} may fail.\n\nContinue anyway?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private bool RequireGame()
    {
        if (_game != null) return true;
        MessageBox.Show(this, "Set the Schedule I game folder in Settings first.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
        Tabs.SelectedItem = SettingsTab;
        return false;
    }

    // ====================================================================================
    // Mods tab
    // ====================================================================================

    private bool ToggleMod(ModRow row, bool enable)
    {
        if (!EnsureGameNotRunning(enable ? "enabling" : "disabling")) return false;
        try
        {
            ModScanner.SetEnabled(row.Mod, enable);
            SetStatus($"{(enable ? "Enabled" : "Disabled")} {row.Name}.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Toggle failed", ex);
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private List<ModRow> SelectedMods() => ModsGrid.SelectedItems.OfType<ModRow>().ToList();

    private void EnableSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in SelectedMods()) r.Enabled = true;
    }

    private void DisableSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in SelectedMods()) r.Enabled = false;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAll();

    private void ModFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyModFilter();

    private void ApplyModFilter()
    {
        var view = CollectionViewSource.GetDefaultView(_modRows);
        var q = ModFilter.Text.Trim();
        view.Filter = string.IsNullOrEmpty(q) ? null : o => o is ModRow r &&
            (r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             r.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             r.Author.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        var rows = SelectedMods();
        if (rows.Count == 0) { SetStatus("Select one or more mods first."); return; }
        if (!EnsureGameNotRunning("uninstalling")) return;

        var records = new List<InstallRecord>();
        var looseFiles = new List<string>();
        var bundled = new List<string>();
        foreach (var r in rows)
        {
            // A helper several mods ship belongs to them all: it goes when the last of them is uninstalled.
            var owners = _installer!.FindOwners(r.Mod.FilePath);
            if (owners.Count > 1) bundled.Add($"{r.Mod.FileName} — bundled with {owners.Count} mods ({string.Join(", ", owners.Select(o => o.Name))}), stays until they're uninstalled");
            else if (owners.Count == 1) { if (!records.Contains(owners[0])) records.Add(owners[0]); }
            else looseFiles.Add(r.Mod.FilePath);
        }
        if (records.Count == 0 && looseFiles.Count == 0)
        {
            MessageBox.Show(this, string.Join("\n", bundled.Select(b => "• " + b)), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var msg = "Uninstall the selected mod(s)?\n\n";
        foreach (var b in bundled) msg += $"• {b}\n";
        foreach (var rec in records) msg += $"• {rec.Name} — {rec.Files.Count} file(s) installed by this manager\n";
        foreach (var f in looseFiles) msg += $"• {Path.GetFileName(f)} (moved to the Recycle Bin)\n";
        if (MessageBox.Show(this, msg, Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        int removed = 0;
        try
        {
            foreach (var rec in records) removed += _installer!.Uninstall(rec);
            foreach (var f in looseFiles)
            {
                if (!File.Exists(f)) continue;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                removed++;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Uninstall failed", ex);
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshAll();
        SetStatus($"Removed {removed} file(s).");
    }

    private void ModsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ModsGrid.SelectedItem is ModRow r && r.Mod.RelatedConfigs.Count > 0) OpenConfigForMod(r);
    }

    private void EditModConfig_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModRow r) { SetStatus("Select a mod first."); return; }
        if (r.Mod.RelatedConfigs.Count == 0)
        {
            SetStatus($"No config file found for {r.Name}. Most mods create theirs after the game runs once with the mod enabled.");
            return;
        }
        OpenConfigForMod(r);
    }

    private void OpenConfigForMod(ModRow r)
    {
        var cfg = _configs.FirstOrDefault(c => string.Equals(c.FilePath, r.Mod.RelatedConfigs[0], StringComparison.OrdinalIgnoreCase));
        if (cfg == null) return;
        ConfigFilter.Text = "";
        Tabs.SelectedItem = ConfigsTab;
        ConfigsList.SelectedItem = cfg;
        ConfigsList.ScrollIntoView(cfg);
    }

    private void OpenModOnNexus_Click(object sender, RoutedEventArgs e)
    {
        if (ModsGrid.SelectedItem is not ModRow r) { SetStatus("Select a mod first."); return; }
        var url = r.Mod.NexusModId is int id
            ? NexusLinks.ModPage(id)
            : $"{GameConstants.NexusModsUrl}?keyword={Uri.EscapeDataString(r.Name)}";
        NavigateWeb(url);
    }

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        Directory.CreateDirectory(_game!.ModsPath);
        OpenPath(_game.ModsPath);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireApiKey()) return;
        await CheckForUpdatesAsync();
    }

    private bool _checkingUpdates;

    private async Task CheckForUpdatesAsync()
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        try { await CheckForUpdatesCoreAsync(); }
        catch (Exception ex) { Log.Error("Update check failed", ex); }
        finally { _checkingUpdates = false; }
    }

    private async Task CheckForUpdatesCoreAsync()
    {
        var rows = _modRows.Where(r => r.Mod.NexusModId != null).ToList();
        if (rows.Count == 0)
        {
            SetStatus("No mods with a known Nexus ID. Mods installed through this manager's Nexus browser are tracked automatically.");
            return;
        }
        var outdated = new List<ModUpdate>();
        int updates = 0;
        foreach (var group in rows.GroupBy(r => r.Mod.NexusModId!.Value))
        {
            SetStatus($"Checking {group.First().Name}…");
            try
            {
                var remote = await _nexus.GetModAsync(group.Key);
                var latest = LatestVersion(remote.Version, await _nexus.GetFilesAsync(group.Key));
                foreach (var r in _modRows.Where(r => r.Mod.NexusModId == group.Key))
                {
                    // A stamped mod's listed version is already right (or the dll's own, if replaced by hand).
                    var installedVersion = File.Exists(ModCatalog.StampPath(r.Mod.FilePath))
                        ? r.Mod.Version
                        : _installer?.FindOwner(r.Mod.FilePath)?.Version ?? r.Mod.Version;
                    bool newer = VersionUtil.IsNewer(latest, installedVersion);
                    r.UpdateStatus = newer ? $"⬆ {latest}" : "Up to date";
                    if (newer) updates++;
                    if (newer && outdated.All(u => u.ModId != group.Key))
                        outdated.Add(new ModUpdate { ModId = group.Key, Name = r.Name, Current = installedVersion ?? "?", Latest = latest! });
                }
            }
            catch (Exception ex)
            {
                foreach (var r in _modRows.Where(r => r.Mod.NexusModId == group.Key)) r.UpdateStatus = "Check failed";
                Log.Error($"Update check for {group.Key} failed", ex);
                if (ex is NexusApiException { Status: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.TooManyRequests })
                {
                    SetStatus(ex.Message);
                    return;
                }
            }
        }
        SetStatus(updates == 0 ? "All tracked mods are up to date." : $"{updates} update(s) available.");
        if (outdated.Count == 0) return;
        // During loading there's no window to put the question on yet.
        if (IsVisible) await OfferUpdatesAsync(outdated);
        else _updatesToOffer = outdated;
    }

    // ====================================================================================
    // Installing
    // ====================================================================================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (var f in files.Where(ModInstaller.IsSupportedFile))
            await InstallFileAsync(f, interactive: true);
    }

    private async void InstallFromFile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        var dlg = new OpenFileDialog
        {
            Title = "Choose mod archive(s) or dll(s)",
            Filter = "Mod files (*.zip;*.7z;*.rar;*.dll)|*.zip;*.7z;*.rar;*.dll|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames) await InstallFileAsync(f, interactive: true);
    }

    /// <summary>Plans, optionally confirms, and installs a mod file. Returns true on success.</summary>
    private async Task<bool> InstallFileAsync(string path, bool interactive, int? modId = null, int? fileId = null, string? version = null,
        bool askVersion = true, bool freshDownload = false)
    {
        if (!RequireGame()) return false;
        await _installLock.WaitAsync();
        InstallPlan? plan = null;
        try
        {
            if (!EnsureGameNotRunning("installing")) return false;
            SetStatus($"Reading {Path.GetFileName(path)}…");
            var installer = _installer!;
            plan = await Task.Run(() => installer.Plan(path));

            if (plan.IsMelonLoaderInstaller)
            {
                SetStatus($"Didn't install {Path.GetFileName(path)}: it's the MelonLoader installer, not a mod.");
                ExplainMelonLoaderInstaller(path);
                return false;
            }

            if (askVersion && !plan.IsMelonLoader && FindInstalled(plan, modId) is { } installed)
            {
                var incoming = string.IsNullOrWhiteSpace(version) ? plan.SuggestedVersion : version;
                var choice = new VersionDialog(installed.Name, installed.Version, incoming, Path.GetFileName(path), freshDownload) { Owner = this };
                choice.ShowDialog();
                if (choice.KeepNew != true)
                {
                    // Only a download we just made is deleted, and only when "Keep Installed" was pressed.
                    if (choice.KeepNew == false && freshDownload)
                    {
                        try { File.Delete(path); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error($"Couldn't delete {path}", ex); }
                    }
                    SetStatus($"Kept the installed version of {installed.Name}.");
                    return false;
                }
            }

            string name = plan.SuggestedName;
            if (interactive || plan.Warnings.Count > 0 || plan.IsMelonLoader)
            {
                var dlg = new InstallDialog(plan, Path.GetFileName(path)) { Owner = this };
                if (dlg.ShowDialog() != true)
                {
                    SetStatus("Install cancelled.");
                    return false;
                }
                name = dlg.ModName;
            }
            // Prefer the Nexus file version: update checks compare against the Nexus mod version, and dll
            // versions are often not bumped, which would report an update forever.
            if (!string.IsNullOrWhiteSpace(version)) plan.SuggestedVersion = version;

            var p = plan;
            int notesFrom = p.Warnings.Count;
            var record = await Task.Run(() => installer.Execute(p, name, modId, fileId, path));
            plan = null; // Execute cleaned up staging
            // Execute adds a note for each shared helper it kept because the installed copy is newer.
            var notes = string.Join(" ", p.Warnings.Skip(notesFrom));
            if (notes.Length > 0) Log.Info($"{record.Name}: {notes}");
            StampVersions(record, replace: true);
            if (modId is int nexusId)
            {
                SetStatus($"Getting the icon for {record.Name}…");
                try { installer.Track(record, await NexusIcons.SaveAsync(_nexus, _game!, record, nexusId)); }
                catch (Exception ex) { Log.Error($"Couldn't get the Nexus icon for mod {nexusId}", ex); } // the install still succeeded
            }
            RefreshAll();
            SetStatus($"Installed {record.Name} ({record.Files.Count} file(s)).{(notes.Length > 0 ? " " + notes : "")}");
            if (!_game!.MelonLoaderInstalled && !p.IsMelonLoader)
                SetStatus($"Installed {record.Name}. Note: MelonLoader isn't installed, so mods won't load until it is.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Install of {path} failed", ex);
            MessageBox.Show(this, $"Could not install {Path.GetFileName(path)}:\n\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("Install failed.");
            return false;
        }
        finally
        {
            if (plan != null) ModInstaller.Cleanup(plan);
            _installLock.Release();
        }
    }

    // ====================================================================================
    // Configs tab
    // ====================================================================================

    private void ConfigFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyConfigFilter();

    private void ApplyConfigFilter()
    {
        var q = ConfigFilter.Text.Trim();
        var selectedPath = _currentConfig?.FilePath;
        var items = string.IsNullOrEmpty(q)
            ? _configs
            : _configs.Where(c => c.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                  (c.OwnerModName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        _suppressConfigSelection = true;
        ConfigsList.ItemsSource = items;
        ConfigsList.SelectedItem = items.FirstOrDefault(c => string.Equals(c.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase));
        _suppressConfigSelection = false;
    }

    private void ConfigsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigSelection) return;
        if (ConfigsList.SelectedItem is not ConfigFileInfo cfg) return;
        if (_currentConfig != null && string.Equals(cfg.FilePath, _currentConfig.FilePath, StringComparison.OrdinalIgnoreCase)) return;
        if (!ConfirmDiscardConfig())
        {
            // _currentConfig may be an instance from before the last refresh; reselect by path.
            var path = _currentConfig?.FilePath;
            _suppressConfigSelection = true;
            ConfigsList.SelectedItem = ConfigsList.Items.OfType<ConfigFileInfo>()
                .FirstOrDefault(c => string.Equals(c.FilePath, path, StringComparison.OrdinalIgnoreCase));
            _suppressConfigSelection = false;
            return;
        }
        LoadConfig(cfg);
    }

    private bool ConfirmDiscardConfig()
    {
        CommitPendingCellEdit();
        if (!_configDirty || _currentConfig == null) return true;
        var r = MessageBox.Show(this, $"Save changes to {_currentConfig.RelativePath}?", Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) return SaveCurrentConfig();
        return true;
    }

    private void LoadConfig(ConfigFileInfo cfg)
    {
        string text;
        try { text = ConfigService.ReadText(cfg.FilePath); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _currentConfig = cfg;
        ConfigTitle.Text = Path.GetFileName(cfg.FilePath) + (cfg.OwnerModName != null ? $"  —  {cfg.OwnerModName}" : "");
        ConfigPathText.Text = cfg.FilePath;
        FormatJsonBtn.Visibility = cfg.Format == ConfigFormat.Json ? Visibility.Visible : Visibility.Collapsed;

        _suppressRawEvent = true;
        ConfigRawText.Text = text;
        _suppressRawEvent = false;

        bool hasForm = cfg.Format is ConfigFormat.MelonPreferences or ConfigFormat.Ini;
        ConfigFormTab.Visibility = hasForm ? Visibility.Visible : Visibility.Collapsed;
        if (hasForm)
        {
            BuildConfigForm(text, cfg.Format);
            ConfigViewTabs.SelectedItem = ConfigFormTab;
        }
        else
        {
            _currentDoc = null;
            ConfigEntriesGrid.ItemsSource = null;
            ConfigViewTabs.SelectedItem = ConfigRawTab;
        }
        SetConfigDirty(false);
        _rawChangedSinceParse = false;
    }

    private void BuildConfigForm(string text, ConfigFormat format)
    {
        _currentDoc = KeyValueDocument.Load(text, format);
        var rows = _currentDoc.Entries.Select(en => new ConfigEntryRow(_currentDoc, en) { Changed = OnFormValueChanged }).ToList();
        var view = new ListCollectionView(rows);
        if (rows.Any(r => !string.IsNullOrEmpty(r.Category)))
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ConfigEntryRow.Category)));
        ConfigEntriesGrid.ItemsSource = view;
    }

    private void OnFormValueChanged()
    {
        if (_currentDoc == null) return;
        _suppressRawEvent = true;
        ConfigRawText.Text = _currentDoc.ToString();
        _suppressRawEvent = false;
        _rawChangedSinceParse = false;
        SetConfigDirty(true);
    }

    private void ConfigRawText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRawEvent || _currentConfig == null) return;
        _rawChangedSinceParse = true;
        SetConfigDirty(true);
    }

    private void ConfigViewTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != ConfigViewTabs) return;
        if (ConfigViewTabs.SelectedItem == ConfigFormTab && _rawChangedSinceParse && _currentConfig != null)
        {
            BuildConfigForm(ConfigRawText.Text, _currentConfig.Format);
            _rawChangedSinceParse = false;
        }
    }

    private void SetConfigDirty(bool dirty)
    {
        _configDirty = dirty;
        SaveConfigBtn.IsEnabled = dirty;
        ConfigDirtyText.Text = dirty ? "● Unsaved changes" : "";
    }

    private bool SaveCurrentConfig()
    {
        if (_currentConfig == null) return true;
        CommitPendingCellEdit();

        var text = ConfigRawText.Text;
        var err = ConfigService.Validate(text, _currentConfig.Format);
        if (err != null &&
            MessageBox.Show(this, $"This doesn't look like valid JSON:\n\n{err}\n\nSave anyway?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return false;
        try
        {
            if (ConfigService.Save(_currentConfig.FilePath, text, _game?.RootPath) is { } replaced) Log.Info(replaced);
            SetConfigDirty(false);
            SetStatus($"Saved {_currentConfig.RelativePath} (previous version kept as .bak).");
            if (IsGameRunning()) SetStatus($"Saved {_currentConfig.RelativePath}. Restart the game for mods to pick up the change.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Config save failed", ex);
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>Commits an in-progress config cell edit (its TextBox binding only updates on LostFocus).</summary>
    private void CommitPendingCellEdit()
    {
        if (Keyboard.FocusedElement is TextBox tb && tb != ConfigRawText && ConfigEntriesGrid.IsAncestorOf(tb))
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e) => SaveCurrentConfig();

    private void ReloadConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_currentConfig == null) return;
        if (_configDirty && MessageBox.Show(this, "Discard unsaved changes?", Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        LoadConfig(_currentConfig);
    }

    private void RestoreConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_currentConfig == null) return;
        if (!File.Exists(_currentConfig.FilePath + ".bak")) { SetStatus("No backup exists for this file yet (one is made each time you save)."); return; }
        if (MessageBox.Show(this, "Replace the file with the backup from the last save?", Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        try { ConfigService.RestoreBackup(_currentConfig.FilePath, _game?.RootPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        LoadConfig(_currentConfig);
        SetStatus("Backup restored.");
    }

    private void FormatJson_Click(object sender, RoutedEventArgs e)
    {
        try { ConfigRawText.Text = ConfigService.PrettyJson(ConfigRawText.Text); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Invalid JSON", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenConfigExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_currentConfig != null) OpenPath(_currentConfig.FilePath);
    }

    // ====================================================================================
    // Browse Nexus (WebView2)
    // ====================================================================================

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Tabs) return;
        if (Tabs.SelectedItem == BrowseTab) _ = EnsureWebAsync();
        if (Tabs.SelectedItem == LogTab) LoadGameLog();
    }

    private async Task EnsureWebAsync()
    {
        if (_webInitStarted) return;
        _webInitStarted = true;
        try
        {
            Directory.CreateDirectory(AppPaths.WebViewDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDataDir);
            await Web.EnsureCoreWebView2Async(env);
            _webEnv = env;
            var core = Web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = true;
            // Every request (main page, iframes, workers) goes through our ad filter; it only acts while BlockAds is on.
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += Core_WebResourceRequested;
            await ApplyAdBlockingAsync(reload: false);
            core.NavigationStarting += Core_NavigationStarting;
            core.LaunchingExternalUriScheme += Core_LaunchingExternalUriScheme;
            core.NewWindowRequested += Core_NewWindowRequested;
            core.DownloadStarting += Core_DownloadStarting;
            core.SourceChanged += (_, _) => AddressBar.Text = core.Source;
            core.NavigationStarting += (_, _) => _blockedRequests = 0;
            core.NavigationCompleted += (_, a) =>
            {
                if (!a.IsSuccess) SetStatus($"Page failed to load ({a.WebErrorStatus}).");
                else if (_settings.BlockAds) SetStatus($"Page loaded · {_blockedRequests} ad/tracker requests blocked so far.");
            };
            Web.Visibility = Visibility.Visible;
            WebPlaceholder.Visibility = Visibility.Collapsed;
            _webReady = true;
            await UpdateNexusBadgesAsync();
            core.Navigate(_pendingNavigation ?? GameConstants.NexusModsUrl);
            _pendingNavigation = null;
        }
        catch (Exception ex)
        {
            _webInitStarted = false;
            Log.Error("WebView2 init failed", ex);
            WebPlaceholder.Text = "The built-in browser needs the Microsoft Edge WebView2 Runtime.\n" +
                                  "Install it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and restart.\n\n" + ex.Message;
        }
    }

    private CoreWebView2Environment? _webEnv;
    private string? _adCssScriptId;
    private int _blockedRequests;

    /// <summary>Turns the page-hiding CSS and strict tracking prevention on/off to match the setting.</summary>
    private async Task ApplyAdBlockingAsync(bool reload)
    {
        if (Web.CoreWebView2 is not { } core) return;
        try
        {
            if (_settings.BlockAds && _adCssScriptId == null)
            {
                var id = await core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlocker.InjectionScript);
                // The setting may have been toggled (or another call may have added the script) during the await.
                if (_settings.BlockAds && _adCssScriptId == null) _adCssScriptId = id;
                else core.RemoveScriptToExecuteOnDocumentCreated(id);
            }
            else if (!_settings.BlockAds && _adCssScriptId != null)
            {
                core.RemoveScriptToExecuteOnDocumentCreated(_adCssScriptId);
                _adCssScriptId = null;
            }
            core.Profile.PreferredTrackingPreventionLevel = _settings.BlockAds
                ? CoreWebView2TrackingPreventionLevel.Strict
                : CoreWebView2TrackingPreventionLevel.Balanced;
            if (reload) core.Reload();
        }
        catch (Exception ex)
        {
            Log.Error("Applying ad blocking failed", ex);
        }
    }

    private void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!_settings.BlockAds || _webEnv == null) return;
        if (!AdBlocker.IsBlocked(e.Request.Uri)) return;
        e.Response = _webEnv.CreateWebResourceResponse(null, 403, "Blocked", "");
        _blockedRequests++;
    }

    private void NavigateWeb(string url)
    {
        Tabs.SelectedItem = BrowseTab;
        if (_webReady)
        {
            try { Web.CoreWebView2.Navigate(url); }
            catch (ArgumentException) { SetStatus($"Invalid address: {url}"); }
        }
        else
        {
            _pendingNavigation = url;
            _ = EnsureWebAsync();
        }
    }

    private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            _ = HandleNxmAsync(e.Uri);
        }
    }

    private void Core_LaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
    {
        if (e.Uri.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            _ = HandleNxmAsync(e.Uri);
        }
    }

    private void Core_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Keep everything in the embedded browser instead of spawning popups.
        e.Handled = true;
        if (e.Uri.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase)) _ = HandleNxmAsync(e.Uri);
        else if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))
            Web.CoreWebView2.Navigate(e.Uri);
    }

    private void Core_DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var op = e.DownloadOperation;
        Directory.CreateDirectory(AppPaths.DownloadsDir);
        // Edge may already have added " (2)" because the file exists; compare on the real name.
        var fileName = System.Text.RegularExpressions.Regex.Replace(
            NexusClient.SafeFileName(Path.GetFileName(e.ResultFilePath)), @" \(\d+\)(?=\.[^.]+$)", "");
        e.Handled = true; // hide Edge's download flyout; we show our own list

        var pageUrl = Web.CoreWebView2.Source;
        var deferral = e.GetDeferral();
        // Show the question after the event returns: a dialog inside a WebView2 handler can re-enter it.
        Dispatcher.BeginInvoke(() =>
        {
            using (deferral) StartWebDownload(e, op, fileName, pageUrl);
        });
    }

    private void StartWebDownload(CoreWebView2DownloadStartingEventArgs e, CoreWebView2DownloadOperation op, string fileName, string pageUrl)
    {
        var target = Path.Combine(AppPaths.DownloadsDir, fileName);
        if (_downloads.Any(d => d.State == DownloadState.Downloading && string.Equals(d.Name, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            e.Cancel = true;
            Tabs.SelectedItem = DownloadsTab;
            SetStatus($"{fileName} is already downloading.");
            return;
        }
        e.ResultFilePath = target; // replace the old copy instead of making "name (2)"

        var item = new DownloadItem
        {
            Name = Path.GetFileName(e.ResultFilePath),
            ModId = NexusLinks.TryParseModId(pageUrl),
            FileId = TryParseFileId(pageUrl),
            IsUpdate = _manualUpdates.Any(u => u.ModId == NexusLinks.TryParseModId(pageUrl)),
            WebOperation = op,
            State = DownloadState.Downloading,
            Status = "Downloading…",
        };
        _downloads.Insert(0, item);
        Tabs.SelectedItem = DownloadsTab;
        SetStatus($"Downloading {item.Name}…");

        op.BytesReceivedChanged += (_, _) =>
        {
            var total = op.TotalBytesToReceive;
            if (total is > 0) item.Progress = (double)op.BytesReceived / total.Value;
            item.Status = $"Downloading… {op.BytesReceived / 1024.0 / 1024.0:0.0} MB";
        };
        op.StateChanged += async (_, _) =>
        {
            switch (op.State)
            {
                case CoreWebView2DownloadState.Completed:
                    item.Progress = 1;
                    item.FilePath = op.ResultFilePath;
                    item.State = DownloadState.Downloaded;
                    item.Status = "Downloaded";
                    await AfterDownloadAsync(item);
                    break;
                case CoreWebView2DownloadState.Interrupted:
                    if (item.State == DownloadState.Cancelled) break; // user pressed Cancel
                    item.State = DownloadState.Failed;
                    item.Status = $"Failed: {op.InterruptReason}";
                    break;
            }
        };
    }

    private static int? TryParseFileId(string? url)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var q = System.Web.HttpUtility.ParseQueryString(u.Query);
        return int.TryParse(q["file_id"] ?? q["id"], out var id) ? id : null;
    }


    private void WebBack_Click(object sender, RoutedEventArgs e) { if (_webReady && Web.CanGoBack) Web.GoBack(); }
    private void WebForward_Click(object sender, RoutedEventArgs e) { if (_webReady && Web.CanGoForward) Web.GoForward(); }
    private void WebReload_Click(object sender, RoutedEventArgs e) { if (_webReady) Web.Reload(); }
    private void WebHome_Click(object sender, RoutedEventArgs e) => NavigateWeb(GameConstants.NexusModsUrl);

    private void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var text = AddressBar.Text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = text.Contains('.') && !text.Contains(' ')
            ? "https://" + text
            : $"{GameConstants.NexusModsUrl}?keyword={Uri.EscapeDataString(text)}";
        NavigateWeb(text);
    }

    private async void NexusList_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind }) return;
        if (!RequireApiKey()) return;
        try
        {
            SetStatus("Loading list from Nexus…");
            var mods = await _nexus.GetListAsync(kind);
            NexusList.ItemsSource = mods.Where(m => m.Available).Select(m => new NexusListRow { Mod = m }).ToList();
            NexusListColumn.Width = new GridLength(330);
            SetStatus($"Loaded {mods.Count} mods.");
        }
        catch (Exception ex)
        {
            Log.Error("Nexus list failed", ex);
            SetStatus(ex.Message);
        }
    }

    private void HideNexusList_Click(object sender, RoutedEventArgs e) => NexusListColumn.Width = new GridLength(0);

    private void NexusList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NexusList.SelectedItem is NexusListRow row) NavigateWeb(NexusLinks.ModPage(row.Mod.ModId));
    }

    // ====================================================================================
    // nxm:// + downloads
    // ====================================================================================

    public void HandleExternalArgument(string arg)
    {
        if (!_startupDone) { _pendingArgs.Add(arg); return; }
        if (arg.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase)) _ = HandleNxmAsync(arg);
        else if (File.Exists(arg) && ModInstaller.IsSupportedFile(arg)) _ = InstallFileAsync(arg, interactive: true);
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private bool RequireApiKey()
    {
        if (_nexus.HasKey) return true;
        MessageBox.Show(this,
            "This needs a Nexus Mods API key.\n\nGo to Settings → \"Get my API key\", copy your personal key, paste it in and press \"Save & validate\".\n\n" +
            "Without a key you can still use \"Manual Download\" buttons in the Browse tab.",
            Title, MessageBoxButton.OK, MessageBoxImage.Information);
        Tabs.SelectedItem = SettingsTab;
        return false;
    }

    private async Task HandleNxmAsync(string uri)
    {
        // WebView2 can report the same nxm:// click through more than one event
        // (NavigationStarting, LaunchingExternalUriScheme, NewWindowRequested); only handle it once.
        if (string.Equals(uri, _lastNxm, StringComparison.OrdinalIgnoreCase) && DateTime.UtcNow - _lastNxmAt < TimeSpan.FromSeconds(3))
            return;
        _lastNxm = uri;
        _lastNxmAt = DateTime.UtcNow;
        if (!NxmLink.TryParse(uri, out var link) || link == null)
        {
            SetStatus($"Unrecognised nxm link: {uri}");
            return;
        }
        if (!link.Game.Equals(GameConstants.NexusDomain, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"That link is for '{link.Game}', not Schedule I.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!RequireApiKey()) return;
        if (link.IsExpired(DateTimeOffset.UtcNow))
        {
            SetStatus("That download link has expired — click the download button on Nexus again.");
            return;
        }

        await DownloadModFileAsync(link.ModId, link.FileId, link.Key, link.Expires);
    }

    private async Task DownloadModFileAsync(int modId, int fileId, string? key, long? expires, bool install = false)
    {
        var item = new DownloadItem
        {
            Name = $"Mod {modId} / file {fileId}", ModId = modId, FileId = fileId, Status = "Resolving…",
            IsUpdate = install || _manualUpdates.Any(u => u.ModId == modId),
        };
        _downloads.Insert(0, item);
        Tabs.SelectedItem = DownloadsTab;
        try
        {
            try
            {
                var files = await _nexus.GetFilesAsync(modId, item.Cts.Token);
                var f = files.FirstOrDefault(x => x.FileId == fileId);
                if (f != null)
                {
                    item.Name = f.FileName ?? f.Name ?? item.Name;
                    item.Version = f.Version;
                }
            }
            catch (NexusApiException) { /* metadata is optional */ }

            var links = await _nexus.GetDownloadLinksAsync(modId, fileId, key, expires, item.Cts.Token);
            var url = links.FirstOrDefault()?.Uri ?? throw new InvalidOperationException("Nexus returned no download servers.");
            item.State = DownloadState.Downloading;
            item.Status = "Downloading…";
            var progress = new Progress<double>(p => { item.Progress = p; item.Status = $"Downloading… {p:P0}"; });
            // Only trust the Nexus name as a file name when it has an installable extension
            // (display names like "Cool Mod v1.2" would otherwise be saved without ".zip").
            var hint = ModInstaller.IsSupportedFile(item.Name) ? item.Name : null;
            var dest = await _nexus.DownloadAsync(url, AppPaths.DownloadsDir, hint, progress, item.Cts.Token);
            item.FilePath = dest;
            item.Name = Path.GetFileName(dest);
            item.State = DownloadState.Downloaded;
            item.Status = "Downloaded";
            SetStatus($"Downloaded {item.Name}.");
            // "Update Mods" means install, even if auto-install is off.
            if (install) await InstallDownloadAsync(item, interactive: false, freshDownload: true);
            else await AfterDownloadAsync(item);
        }
        catch (OperationCanceledException) when (item.Cts.IsCancellationRequested)
        {
            item.State = DownloadState.Cancelled;
            item.Status = "Cancelled";
        }
        catch (Exception ex)
        {
            Log.Error("nxm download failed", ex);
            item.State = DownloadState.Failed;
            item.Status = ex is NexusApiException { Status: System.Net.HttpStatusCode.Forbidden }
                ? "Failed: Nexus refused the link (free accounts must click the button on the site each time)."
                : $"Failed: {ex.Message}";
        }
    }

    private async Task AfterDownloadAsync(DownloadItem item)
    {
        if (item.FilePath == null || !ModInstaller.IsSupportedFile(item.FilePath)) return;
        // Browser downloads don't say their version; ask Nexus so the choice (and update checks) are accurate.
        if (item.Version == null && item.ModId is int id && _nexus.HasKey)
        {
            try
            {
                var files = await _nexus.GetFilesAsync(id);
                item.Version = files.FirstOrDefault(f => f.FileId == item.FileId ||
                    string.Equals(f.FileName, item.Name, StringComparison.OrdinalIgnoreCase))?.Version;
            }
            catch (Exception ex) { Log.Error($"Couldn't get the file version for mod {id}", ex); }
        }
        if (!_settings.AutoInstallDownloads && !await IsAlreadyInstalledAsync(item))
        {
            item.Status = "Downloaded — select it and press 'Install selected'";
            return;
        }
        await InstallDownloadAsync(item, interactive: false, freshDownload: true);
    }

    private async Task InstallDownloadAsync(DownloadItem item, bool interactive, bool freshDownload = false)
    {
        if (item.FilePath == null || !File.Exists(item.FilePath)) return;
        item.State = DownloadState.Installing;
        item.Status = "Installing…";
        var ok = await InstallFileAsync(item.FilePath, interactive, item.ModId, item.FileId, item.Version,
            askVersion: !item.IsUpdate, freshDownload: freshDownload);
        item.State = ok ? DownloadState.Installed : DownloadState.Downloaded;
        item.Status = ok ? "Installed ✓" : File.Exists(item.FilePath) ? "Not installed" : "Kept installed version (download deleted)";
        if (ok && item.ModId is int installedId) OnModInstalled(installedId);
        if (ok && _settings.DeleteArchiveAfterInstall)
        {
            try { File.Delete(item.FilePath); item.Status = "Installed ✓ (archive deleted)"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async void InstallSelectedDownload_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is DownloadItem d && d.CanInstall) await InstallDownloadAsync(d, interactive: true);
        else SetStatus("Select a finished download first.");
    }

    private void CancelSelectedDownload_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is not DownloadItem d || !d.CanCancel) return;
        d.State = DownloadState.Cancelled; // set first so the WebView2 Interrupted callback leaves it alone
        d.Status = "Cancelled";
        d.Cts.Cancel();
        try { d.WebOperation?.Cancel(); } catch { }
    }

    private void ClearDownloads_Click(object sender, RoutedEventArgs e)
    {
        foreach (var d in _downloads.Where(d => !d.CanCancel && d.State != DownloadState.Installing).ToList()) _downloads.Remove(d);
    }

    private void OpenDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DownloadsDir);
        OpenPath(AppPaths.DownloadsDir);
    }

    // ====================================================================================
    // Game log
    // ====================================================================================

    private void ReloadLog_Click(object sender, RoutedEventArgs e) => LoadGameLog();

    private void LoadGameLog()
    {
        if (_game == null) return;
        var path = _game.MelonLogPath;
        if (!File.Exists(path)) { LogText.Text = $"No MelonLoader log yet ({path}). Run the game once with MelonLoader installed."; return; }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            if (LogErrorsOnly.IsChecked == true)
                text = string.Join(Environment.NewLine, text.Split('\n').Select(l => l.TrimEnd('\r'))
                    .Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || l.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("Exception", StringComparison.Ordinal)));
            LogText.Text = text;
            LogText.ScrollToEnd();
        }
        catch (Exception ex) { LogText.Text = ex.Message; }
    }

    // ====================================================================================
    // Settings
    // ====================================================================================

    private void UpdateSettingsUi()
    {
        GamePathBox.Text = _game?.RootPath ?? "(not set)";
        GameDetailsText.Text = _game == null ? "" :
            $"Runtime: {_game.Runtime}   ·   MelonLoader: {(_game.MelonLoaderInstalled ? _game.MelonLoaderVersion : _game.MelonLoaderVersion != null ? "files present, version.dll missing" : "not installed")}" +
            (_game.SteamBranch != null ? $"   ·   Steam branch: {_game.SteamBranch}" : "") +
            $"\nMods: {_game.ModsPath}\nUserData: {_game.UserDataPath}";
        // Show the saved key as dots so it does not look lost; leave anything the user is typing alone.
        if (ApiKeyBox.Password.Length == 0) ApiKeyBox.Password = _settings.ApiKey ?? "";
        ApiStatusText.Text = _nexus.HasKey ? "Your API key is saved. It stays until you replace it or press Clear." : "No API key saved.";
        var exe = Environment.ProcessPath ?? "";
        NxmStatusText.Text = NxmProtocol.IsRegisteredTo(exe) ? "✓ This app handles nxm:// links"
            : NxmProtocol.CurrentHandler() is string h ? $"Currently handled by: {h}" : "Not registered";
    }

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) { Log.Error("Saving settings failed", ex); }
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        var found = GameLocator.FindInstalls();
        if (found.Count == 0)
        {
            MessageBox.Show(this, "Couldn't find Schedule I in any Steam library. Use Browse… to pick the folder that contains \"Schedule I.exe\".", Title);
            return;
        }
        SetGame(found[0]);
        SetStatus($"Found Schedule I at {found[0].RootPath}.");
    }

    private void BrowseGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select the Schedule I folder (contains \"Schedule I.exe\")" };
        if (dlg.ShowDialog(this) != true) return;
        if (!GameLocator.IsGameRoot(dlg.FolderName))
        {
            MessageBox.Show(this, $"\"{GameConstants.ExeName}\" isn't in that folder.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetGame(GameLocator.Inspect(dlg.FolderName));
    }

    private async void SaveApiKey_Click(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        if (key.Length == 0 && !_nexus.HasKey) { ApiStatusText.Text = "Paste your API key first."; return; }
        if (key.Length > 0)
        {
            _settings.ApiKey = key;
            _nexus.ApiKey = key;
            SaveSettings();
        }
        ApiStatusText.Text = "Validating…";
        try
        {
            var user = await _nexus.ValidateAsync();
            ApiStatusText.Text = $"✓ Signed in as {user.Name}{(user.IsPremium ? " (Premium — direct downloads available)" : " (free account — use the download buttons on Nexus)")}.";
            SetStatus("Nexus API key saved.");
        }
        catch (Exception ex)
        {
            ApiStatusText.Text = $"✗ {ex.Message}";
        }
    }

    private void ClearApiKey_Click(object sender, RoutedEventArgs e)
    {
        _settings.ApiKey = null;
        _nexus.ApiKey = null;
        SaveSettings();
        ApiKeyBox.Clear();
        UpdateSettingsUi();
    }

    private void GetApiKey_Click(object sender, RoutedEventArgs e) => NavigateWeb("https://www.nexusmods.com/settings/api-keys");

    private void RegisterNxm_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        try
        {
            NxmProtocol.Register(exe);
            SetStatus("Registered as the nxm:// handler.");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
        UpdateSettingsUi();
    }

    private void UnregisterNxm_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath ?? "";
        if (!NxmProtocol.IsRegisteredTo(exe))
        {
            SetStatus("nxm:// isn't registered to this app, so nothing was changed.");
            return;
        }
        NxmProtocol.Unregister();
        UpdateSettingsUi();
    }

    private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.AutoInstallDownloads = AutoInstallBox.IsChecked == true;
        _settings.DeleteArchiveAfterInstall = DeleteArchiveBox.IsChecked == true;
        _settings.CloseWhenGameStarts = CloseWhenGameStartsBox.IsChecked == true;
        _settings.CheckForCrashes = CheckForCrashesBox.IsChecked == true;
        bool blockAds = BlockAdsBox.IsChecked == true;
        bool adsChanged = blockAds != _settings.BlockAds;
        _settings.BlockAds = blockAds;
        bool startMenu = StartMenuBox.IsChecked == true;
        if (startMenu != _settings.StartMenuShortcut) StartMenuShortcut.Apply(startMenu);
        _settings.StartMenuShortcut = startMenu;
        SaveSettings();
        if (adsChanged) _ = ApplyAdBlockingAsync(reload: true);
    }

    // ====================================================================================
    // Header / misc
    // ====================================================================================

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireGame()) return;
        if (_configDirty && !ConfirmDiscardConfig()) return;
        _launchRequestedAt = DateTime.Now;
        try
        {
            GameLocator.LaunchViaSteam();
            SetStatus(_settings.CloseWhenGameStarts
                ? "Launching Schedule I through Steam… this window closes once the game is running."
                : "Launching Schedule I through Steam…");
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo(_game!.ExePath) { WorkingDirectory = _game.RootPath, UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
        }
    }

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (RequireGame()) OpenPath(_game!.RootPath);
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error($"Open {path} failed", ex); }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_switching)
        {
            // Quitting mid-switch would leave it to be undone at the next start; it only takes a moment.
            e.Cancel = true;
            SetStatus("Wait for the profile switch to finish, then close the mod manager.");
            return;
        }
        if (!ConfirmDiscardConfig()) { e.Cancel = true; return; }
        if (_downloads.Any(d => d.CanCancel || d.State == DownloadState.Installing) &&
            MessageBox.Show(this, "Downloads or installs are still running. Quit anyway?", Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        foreach (var d in _downloads) d.Cts.Cancel();
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        SaveSettings();
        _nexus.Dispose();
    }
}
