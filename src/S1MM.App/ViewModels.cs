using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using S1MM.Core;
using S1MM.InGame;

namespace S1MM.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>One row of the Profiles tab.</summary>
public sealed class ProfileRow : Observable
{
    public ProfileRow(Profile profile, bool isActive, int modsOn, int saves)
    {
        Profile = profile;
        IsActive = isActive;
        ModsOn = modsOn;
        Saves = saves;
    }

    public Profile Profile { get; }
    public bool IsActive { get; }
    public string ActiveMark => IsActive ? "●" : "";
    public string Name => Profile.Name;
    public int ModsOn { get; }
    public int Saves { get; }
    public string Created => Profile.CreatedAt.ToLocalTime().ToString("g");
}

public sealed class ModRow : Observable
{
    public ModInfo Mod { get; private set; }
    private string? _updateStatus;
    private bool _enabled;

    /// <summary>Called when the user ticks/unticks the Enabled box. Returns false to revert.</summary>
    public Func<ModRow, bool, bool>? OnToggle { get; set; }

    /// <param name="bundledWith">How many installed mods ship this file; more than one makes it a shared helper.</param>
    public ModRow(ModInfo mod, int bundledWith = 0)
    {
        Mod = mod;
        _enabled = mod.Enabled;
        IsBundled = bundledWith > 1;
        // A bundled helper's X.png was saved from the Nexus page of whichever of its mods installed it first.
        Icon = IsBundled ? null : LoadIcon(mod);
        // It has no Nexus page of its own, so no update check: say why the Update column stays empty.
        if (IsBundled) _updateStatus = $"Bundled with {bundledWith} mods";
    }

    /// <summary>A helper dll several installed mods ship (e.g. WoodStudios.Look.dll).</summary>
    public bool IsBundled { get; }

    // Same palette as the in-game menu's letter badges, so a mod keeps its colour in both places.
    private static readonly Brush[] BadgeBrushes = new[]
        {
            "#2E7D4F", "#2F6690", "#7A4BA8", "#A8553A", "#8A7A2B", "#2B7F86", "#A0405F", "#55606B",
        }
        .Select(hex =>
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return (Brush)b;
        })
        .ToArray();

    /// <summary>The mod's own picture (or the mod menu's own icon for S1MM.InGame); null shows the letter badge.</summary>
    public ImageSource? Icon { get; }
    public string Initials => Icon == null ? ModCatalog.Initials(Mod.Name) : "";
    public Brush BadgeBrush => Icon == null ? BadgeBrushes[ModCatalog.ColorIndex(Mod.Name, BadgeBrushes.Length)] : Brushes.Transparent;

    private static ImageSource? LoadIcon(ModInfo mod)
    {
        try
        {
            Uri uri;
            if (string.Equals(mod.BaseFileName, "S1MM.InGame.dll", StringComparison.OrdinalIgnoreCase))
                uri = new Uri("pack://application:,,,/Assets/menu-128.png");
            else if (ModCatalog.FindIcon(Path.GetDirectoryName(mod.FilePath)!, mod.BaseFileName) is { } path)
                uri = new Uri(path);
            else
                return null;

            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = uri;
            image.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked (uninstall must work)
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.DecodePixelWidth = 64;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception) { return null; } // broken or unreadable picture: letter badge instead
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            if (OnToggle != null && !OnToggle(this, value)) { Raise(); return; }
            _enabled = value;
            Raise();
            Raise(nameof(FileName));
        }
    }

    public string Name => Mod.Name;
    public string Version => Mod.Version ?? "";
    public string Author => Mod.Author ?? "";
    public string Location => Mod.Location.ToString();
    public string Runtime => Mod.TargetRuntime ?? "";
    public string FileName => Mod.FileName;
    public string Configs => Mod.RelatedConfigs.Count == 0 ? "" : Mod.RelatedConfigs.Count.ToString();
    public string Kind => Mod.IsMelonMod ? "Melon" : "Library";
    public string Size => Mod.SizeBytes < 1024 * 1024 ? $"{Mod.SizeBytes / 1024.0:0.#} KB" : $"{Mod.SizeBytes / 1024.0 / 1024.0:0.#} MB";
    public string NexusId => Mod.NexusModId?.ToString() ?? "";
    public bool RuntimeMismatch { get; set; }
    public string Warning => RuntimeMismatch ? $"Built for {Mod.TargetRuntime}" : "";

    public string? UpdateStatus { get => _updateStatus; set => Set(ref _updateStatus, value); }
}

public enum DownloadState { Queued, Downloading, Downloaded, Installing, Installed, Failed, Cancelled }

public sealed class DownloadItem : Observable
{
    private double _progress;
    private DownloadState _state;
    private string _status = "Queued";
    private string? _filePath;
    private string _name = "";

    public string Name { get => _name; set => Set(ref _name, value); }
    public int? ModId { get; init; }
    public int? FileId { get; init; }
    public string? Version { get; set; }
    /// <summary>An update the user already agreed to, so don't ask which version to keep.</summary>
    public bool IsUpdate { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    public Microsoft.Web.WebView2.Core.CoreWebView2DownloadOperation? WebOperation { get; set; }

    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string? FilePath { get => _filePath; set { if (Set(ref _filePath, value)) Raise(nameof(CanInstall)); } }
    public string Status { get => _status; set => Set(ref _status, value); }

    public DownloadState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(CanInstall));
            Raise(nameof(CanCancel));
        }
    }

    public bool CanInstall => State is DownloadState.Downloaded or DownloadState.Installed or DownloadState.Failed && FilePath != null && System.IO.File.Exists(FilePath);
    public bool CanCancel => State is DownloadState.Queued or DownloadState.Downloading;
}

public sealed class ConfigEntryRow : Observable
{
    private readonly KeyValueDocument _doc;
    public ConfigEntry Entry { get; }
    public Action? Changed { get; set; }

    public ConfigEntryRow(KeyValueDocument doc, ConfigEntry entry)
    {
        _doc = doc;
        Entry = entry;
    }

    public string Category => Entry.Category;
    public string Key => Entry.Key;
    public string? Comment => Entry.Comment;
    public bool IsBool => Entry.IsBool;

    public bool BoolValue
    {
        get => Entry.RawValue == "true";
        set { Value = value ? "true" : "false"; Raise(); }
    }

    public string Value
    {
        get => Entry.DisplayValue;
        set
        {
            if (value == Entry.DisplayValue) return;
            _doc.SetValue(Entry, value);
            Raise();
            Raise(nameof(BoolValue));
            Changed?.Invoke();
        }
    }
}

public sealed class NexusListRow
{
    public required NexusMod Mod { get; init; }
    public string Title => Mod.DisplayName;
    public string Sub => $"{Mod.Author} · v{Mod.Version} · {Mod.EndorsementCount} endorsements";
    public string Summary => Mod.DisplaySummary;
}
