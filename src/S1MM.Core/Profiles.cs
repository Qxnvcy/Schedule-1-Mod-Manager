using System.Text.Json;

namespace S1MM.Core;

/// <summary>A named mod setup: which mods are on, plus its own saves (kept aside while another profile is active).</summary>
public sealed class Profile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Game-relative paths of the mod files that are on in this profile ("Mods\X.dll", never ".disabled").</summary>
    public List<string> EnabledMods { get; set; } = new();
}

/// <summary>
/// This Windows user's profiles, kept in &lt;Dir&gt;\profiles.json. The active profile's saves are the game's own
/// Saves folder; every other profile's saves wait in &lt;Dir&gt;\&lt;id&gt;\Saves. Changes are saved straight away.
/// </summary>
public sealed class ProfileStore
{
    private sealed class FileModel
    {
        public string? ActiveId { get; set; }
        public List<Profile> Profiles { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly List<Profile> _profiles = new();
    private string? _activeId;

    public ProfileStore(string dir)
    {
        Dir = dir;
        Load();
    }

    public static ProfileStore ForCurrentUser() => new(Path.Combine(AppPaths.DataDir, "profiles"));

    public string Dir { get; }
    public string FilePath => Path.Combine(Dir, "profiles.json");
    public IReadOnlyList<Profile> Profiles => _profiles;
    public Profile? Active => _profiles.FirstOrDefault(p => p.Id == _activeId);
    /// <summary>Set when profiles.json was damaged and a new list was started; a message for the user.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Where this profile's saves are kept while it isn't active.</summary>
    public string SavesDirFor(Profile p) => Path.Combine(Dir, p.Id, "Saves");

    /// <summary>The active profile; the first time, a "Default" profile made from the mods that are on right now.</summary>
    public Profile EnsureDefault(GameInstall game)
    {
        if (Active is { } active) return active;
        if (_profiles.Count > 0)
        {
            SetActive(_profiles[0]);
            return _profiles[0];
        }
        var profile = new Profile { Name = "Default", EnabledMods = ProfileMods.ReadEnabled(game) };
        _profiles.Add(profile);
        _activeId = profile.Id;
        Save();
        return profile;
    }

    public Profile Create(string name, IEnumerable<string> enabledMods)
    {
        var profile = new Profile { Name = CheckName(name), EnabledMods = enabledMods.ToList() };
        _profiles.Add(profile);
        Save();
        return profile;
    }

    public void Rename(Profile p, string name)
    {
        Own(p).Name = CheckName(name);
        Save();
    }

    /// <summary>Forgets a profile. Its stored saves are the caller's to back up or delete.</summary>
    public void Remove(Profile p)
    {
        Own(p);
        if (p.Id == _activeId)
            throw new InvalidOperationException("The active profile can't be deleted. Switch to another profile first.");
        _profiles.Remove(p);
        Save();
    }

    public void SetActive(Profile p)
    {
        _activeId = Own(p).Id;
        Save();
    }

    /// <summary>"Name", or "Name (2)", "Name (3)"… when that is taken.</summary>
    public string UniqueName(string wanted)
    {
        wanted = wanted.Trim();
        bool Taken(string n) => _profiles.Any(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase));
        if (!Taken(wanted)) return wanted;
        for (int i = 2; ; i++)
        {
            var candidate = $"{wanted} ({i})";
            if (!Taken(candidate)) return candidate;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new FileModel { ActiveId = _activeId, Profiles = _profiles }, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>
    /// Reads profiles.json. A file that can't be read right now (locked, no access) throws: starting with an empty list
    /// would save over every profile.
    /// </summary>
    private void Load()
    {
        if (!File.Exists(FilePath)) return;
        FileModel? model;
        try
        {
            model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath));
        }
        catch (JsonException)
        {
            // Keep the damaged file for whoever wants to repair it; a fresh list is saved over the original.
            File.Copy(FilePath, FilePath + ".bad", overwrite: true);
            LoadProblem = $"Your profiles list was damaged, so a new one was started. The old list was kept as {FilePath}.bad, " +
                          $"and the saves of your other profiles are still in {Dir}.";
            return;
        }
        if (model == null) return;

        bool changed = false;
        var ids = new HashSet<Guid>();
        foreach (var p in (model.Profiles ?? new()).OfType<Profile>())
        {
            bool isActive = _activeId == null && model.ActiveId != null && p.Id == model.ActiveId;
            // An id names the folder holding the profile's saves. A hand-edited "." or a copied entry must never point
            // at another profile's folder, so it gets a new id (and an empty folder of its own).
            if (!Guid.TryParseExact(p.Id, "N", out var id) || !ids.Add(id))
            {
                id = Guid.NewGuid();
                ids.Add(id);
                changed = true;
            }
            p.Id = id.ToString("N");
            if (isActive) _activeId = p.Id;
            _profiles.Add(p);
        }
        if (changed) Save();
    }

    private Profile Own(Profile p) =>
        _profiles.Contains(p) ? p : throw new ArgumentException("That profile isn't in this list.", nameof(p));

    private static string CheckName(string name) =>
        string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("A profile needs a name.", nameof(name)) : name.Trim();
}

public sealed record SwitchResult(Profile Active, IReadOnlyList<string> MissingMods, string? BackupZip);

/// <summary>How far a profile switch got; kept on disk while it runs so a crash can be undone at the next start.</summary>
internal sealed record SwitchJournal(string FromId, string ToId, string Step);

/// <summary>
/// Switches profiles: backs up the Saves folder, sets the old profile's saves aside, brings the new profile's saves in
/// and turns its mods on. If any step fails, everything is put back the way it was.
/// </summary>
public sealed class ProfileSwitcher
{
    // In order. Undoing a step that never ran is harmless: its folders are empty.
    private static readonly string[] Steps = { "backup", "saves-out", "saves-in", "mods" };

    // Profile folders with a switch running in this process. Its journal isn't a crash for a recovery check to undo.
    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);

    private readonly ProfileStore _store;
    private readonly GameInstall _game;
    private readonly string _savesDir;
    private readonly string _backupsDir;

    public ProfileSwitcher(ProfileStore store, GameInstall game, string savesDir, string backupsDir)
    {
        _store = store;
        _game = game;
        _savesDir = savesDir;
        _backupsDir = backupsDir;
    }

    /// <summary>Tests use this to fail a switch at a given step: "backup", "saves-out", "saves-in", "mods" or "commit".</summary>
    internal Action<string>? StepHook { get; set; }

    internal static string JournalPath(ProfileStore store) => Path.Combine(store.Dir, "switch.json");

    public SwitchResult Switch(Profile to)
    {
        var from = _store.Active ?? throw new InvalidOperationException("There's no active profile to switch from.");
        if (to == from) return new SwitchResult(from, Array.Empty<string>(), null);
        if (File.Exists(JournalPath(_store)))
            throw new InvalidOperationException("The last profile switch didn't finish. Restart S1MM so it can undo it, then try again.");
        var setAside = _store.SavesDirFor(from);
        if (Directory.Exists(setAside) && Directory.EnumerateFileSystemEntries(setAside).Any())
            throw new InvalidOperationException(
                $"\"{from.Name}\" is active but also has saves set aside in {setAside}. " +
                "Move them out of that folder, for example into the game's Saves folder, then try again.");

        var key = Path.GetFullPath(_store.Dir);
        lock (Running)
            if (!Running.Add(key)) throw new InvalidOperationException("A profile switch is already running.");
        try
        {
            return Run(from, to, setAside);
        }
        finally
        {
            lock (Running) Running.Remove(key);
        }
    }

    private SwitchResult Run(Profile from, Profile to, string setAside)
    {
        from.EnabledMods = ProfileMods.ReadEnabled(_game);
        _store.Save();

        var journal = new SwitchJournal(from.Id, to.Id, Steps[0]);
        void Enter(string step)
        {
            journal = journal with { Step = step };
            WriteJournal(journal);
            StepHook?.Invoke(step);
        }

        try
        {
            Enter("backup");
            var zip = SaveFolders.Backup(_savesDir, _backupsDir, from.Name);

            Enter("saves-out");
            SaveFolders.MoveContents(_savesDir, setAside);

            Enter("saves-in");
            SaveFolders.MoveContents(_store.SavesDirFor(to), _savesDir);
            Directory.CreateDirectory(_savesDir);

            Enter("mods");
            var applied = ProfileMods.Apply(_game, to.EnabledMods);

            StepHook?.Invoke("commit");
            _store.SetActive(to);
            File.Delete(JournalPath(_store));
            return new SwitchResult(to, applied.Missing, zip);
        }
        catch (Exception failure)
        {
            try
            {
                Rollback(journal, from, to);
            }
            catch (Exception undo)
            {
                // The journal stays, so the next start tries the rest of the undo again.
                throw new IOException(
                    $"Switching to \"{to.Name}\" failed ({failure.Message}), and undoing it didn't finish either ({undo.Message}). " +
                    "S1MM will try again the next time it starts.", failure);
            }
            File.Delete(JournalPath(_store));
            throw;
        }
    }

    /// <summary>
    /// Call at startup: if a switch was cut short (a crash, a power cut), puts everything back as it was before it
    /// and returns a message for the user. Returns null when there was nothing to undo.
    /// </summary>
    public string? RecoverInterruptedSwitch()
    {
        lock (Running)
            if (Running.Contains(Path.GetFullPath(_store.Dir))) return null;
        var path = JournalPath(_store);
        if (!File.Exists(path)) return null;

        SwitchJournal? journal = null;
        try { journal = JsonSerializer.Deserialize<SwitchJournal>(File.ReadAllText(path)); }
        catch (JsonException) { }
        var from = _store.Profiles.FirstOrDefault(p => p.Id == journal?.FromId);
        var to = _store.Profiles.FirstOrDefault(p => p.Id == journal?.ToId);
        if (journal == null || from == null || to == null || Array.IndexOf(Steps, journal.Step) < 0)
        {
            File.Move(path, path + ".bad", overwrite: true);
            return "The last profile switch didn't finish, and S1MM couldn't tell how to undo it. " +
                   $"Check your saves in {_savesDir}. The switch record was kept as {path}.bad.";
        }

        Rollback(journal, from, to);
        File.Delete(path);
        return $"The last profile switch didn't finish, so it was undone. You're on \"{from.Name}\".";
    }

    /// <summary>Undoes the steps the journal reached, newest first, recording each undo so running it twice is safe.</summary>
    private void Rollback(SwitchJournal journal, Profile from, Profile to)
    {
        bool Reached(string step) => Array.IndexOf(Steps, journal.Step) >= Array.IndexOf(Steps, step);

        if (Reached("saves-in"))
        {
            SaveFolders.MoveContents(_savesDir, _store.SavesDirFor(to));
            WriteJournal(journal = journal with { Step = "saves-out" });
        }
        if (Reached("saves-out"))
        {
            SaveFolders.MoveContents(_store.SavesDirFor(from), _savesDir);
            WriteJournal(journal = journal with { Step = "backup" });
        }
        ProfileMods.Apply(_game, from.EnabledMods);
        _store.SetActive(from);
    }

    private void WriteJournal(SwitchJournal journal)
    {
        var path = JournalPath(_store);
        Directory.CreateDirectory(_store.Dir);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(journal));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>Reads and applies which mods are on, by game-relative path.</summary>
public static class ProfileMods
{
    public sealed record ApplyResult(int TurnedOn, int TurnedOff, IReadOnlyList<string> Missing);

    /// <summary>Game-relative paths ("Mods\X.dll") of every mod file that is on.</summary>
    public static List<string> ReadEnabled(GameInstall game) =>
        ModScanner.Scan(game).Where(m => m.Enabled).Select(m => Path.GetRelativePath(game.RootPath, m.FilePath)).ToList();

    /// <summary>
    /// Turns on exactly the listed mods and turns every other mod off. Listed mods that aren't installed
    /// are returned in <see cref="ApplyResult.Missing"/>.
    /// </summary>
    public static ApplyResult Apply(GameInstall game, IReadOnlyCollection<string> enabledMods)
    {
        var wanted = new HashSet<string>(enabledMods, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int on = 0, off = 0;
        // X.dll and a leftover X.dll.disabled share a key; when the mod should be on and a copy already is, leave the rest.
        foreach (var copies in ModScanner.Scan(game).GroupBy(m => KeyOf(game, m), StringComparer.OrdinalIgnoreCase))
        {
            found.Add(copies.Key);
            if (wanted.Contains(copies.Key))
            {
                if (copies.Any(m => m.Enabled)) continue;
                ModScanner.SetEnabled(copies.First(), true);
                on++;
            }
            else
            {
                foreach (var mod in copies.Where(m => m.Enabled))
                {
                    ModScanner.SetEnabled(mod, false);
                    off++;
                }
            }
        }
        var missing = enabledMods.Where(e => !found.Contains(e)).ToList();
        return new ApplyResult(on, off, missing);
    }

    private static string KeyOf(GameInstall game, ModInfo mod) =>
        Path.GetRelativePath(game.RootPath, Path.Combine(Path.GetDirectoryName(mod.FilePath)!, mod.BaseFileName));
}
