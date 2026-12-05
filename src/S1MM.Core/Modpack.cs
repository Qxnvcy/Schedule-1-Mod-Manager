using System.IO.Compression;
using System.Text.Json;

namespace S1MM.Core;

/// <summary>modpack.json inside a .s1pack: what the pack holds and which files are on.</summary>
public sealed class ModpackManifest
{
    public int Format { get; set; } = 1;
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedWith { get; set; }
    public string? GameRuntime { get; set; }
    public string? MelonLoaderVersion { get; set; }
    public List<ModpackMod> Mods { get; set; } = new();
    /// <summary>Pack paths ("Mods/X.dll") of the mod files that are on in the exported profile.</summary>
    public List<string> EnabledFiles { get; set; } = new();
}

/// <summary>One mod in a pack, with every file it brings (pack paths) and where to find it on Nexus.</summary>
public sealed class ModpackMod
{
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public string? Author { get; set; }
    public int? NexusModId { get; set; }
    public string? NexusUrl { get; set; }
    public string MainFile { get; set; } = "";
    public List<string> Files { get; set; } = new();
}

/// <summary>
/// The .s1pack format: a zip holding modpack.json plus the mods' files, laid out like the game folder
/// ("Mods/X.dll", "UserData/X.cfg") with forward slashes.
/// </summary>
public static class ModpackFile
{
    public const string Extension = ".s1pack";
    public const string ManifestName = "modpack.json";
    /// <summary>The only game folders a pack may write to.</summary>
    public static readonly string[] AllowedRoots = { "Mods", "Plugins", "UserLibs", "UserData" };

    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static bool IsModpack(string path) => string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A pack path the importer may write: relative, no "." or ".." parts, no characters Windows rejects,
    /// and inside one of <see cref="AllowedRoots"/>. A folder may be just the root ("Mods/").
    /// </summary>
    internal static bool IsSafePath(string packPath, bool isFolder = false)
    {
        var parts = (isFolder ? packPath.TrimEnd('/', '\\') : packPath).Split('/', '\\');
        if (parts.Length < (isFolder ? 1 : 2)) return false;
        if (!AllowedRoots.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return false;
        var invalid = Path.GetInvalidFileNameChars();
        return parts.All(p => p.Length > 0 && p != "." && p != ".." && p.IndexOfAny(invalid) < 0);
    }
    public static string ToPackPath(string gameRelative) => gameRelative.Replace('\\', '/');
    public static string ToGameRelative(string packPath) => packPath.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>The file in the game folder for a game-relative path, or its ".disabled" copy; null when neither exists.</summary>
    internal static string? SourceOf(GameInstall game, string gameRelative)
    {
        var path = Path.Combine(game.RootPath, gameRelative);
        if (File.Exists(path)) return path;
        return File.Exists(path + GameConstants.DisabledSuffix) ? path + GameConstants.DisabledSuffix : null;
    }
}

/// <summary>Builds a modpack from a profile's enabled mods and writes it as a .s1pack.</summary>
public static class ModpackExporter
{
    private static readonly string[] ModRoots = { "Mods", "Plugins", "UserLibs" };

    public static ModpackManifest BuildManifest(GameInstall game, ModInstaller installer, IReadOnlyCollection<string> enabledMods,
        string packName, string appVersion)
    {
        var manifest = new ModpackManifest
        {
            Name = packName,
            CreatedWith = $"S1MM {appVersion}",
            GameRuntime = game.Runtime == GameRuntime.Unknown ? null : game.Runtime.ToString(),
            MelonLoaderVersion = game.MelonLoaderVersion,
        };

        var mods = ModScanner.Scan(game);
        ConfigService.LinkConfigsToMods(mods, ConfigService.Scan(game));
        // Keyed like a profile's list: game-relative, without ".disabled". When both copies exist, the one that's on wins.
        var byKey = new Dictionary<string, ModInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            var key = KeyOf(game, mod);
            if (!byKey.TryGetValue(key, out var seen) || (!seen.Enabled && mod.Enabled)) byKey[key] = mod;
        }

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in enabledMods.OrderBy(RootOrder))
        {
            if (!byKey.TryGetValue(entry, out var mod)) continue; // not installed, so nothing to pack
            var main = KeyOf(game, mod);
            manifest.EnabledFiles.Add(ModpackFile.ToPackPath(main));
            if (taken.Contains(main)) continue; // an earlier mod in the pack already brings this file

            var record = installer.FindOwner(mod.FilePath);
            var files = new List<string> { main };
            if (record != null) files.AddRange(record.Files);
            files.AddRange(mod.RelatedConfigs.Select(c => Path.GetRelativePath(game.RootPath, c)));

            int? nexusId = record?.NexusModId ?? mod.NexusModId;
            manifest.Mods.Add(new ModpackMod
            {
                Name = record?.Name is { Length: > 0 } recordName ? recordName
                    : mod.Name.Length > 0 ? mod.Name : Path.GetFileNameWithoutExtension(mod.BaseFileName),
                Version = record?.Version ?? mod.Version,
                Author = mod.Author,
                NexusModId = nexusId,
                NexusUrl = nexusId is int id ? NexusLinks.ModPage(id) : null,
                MainFile = ModpackFile.ToPackPath(main),
                Files = files.Where(f => Exportable(game, f) && taken.Add(f)).Select(ModpackFile.ToPackPath).ToList(),
            });
        }
        return manifest;
    }

    /// <summary>Size of every file the pack will hold, before compression.</summary>
    public static long TotalBytes(GameInstall game, ModpackManifest m) =>
        PackFiles(m).Sum(f => ModpackFile.SourceOf(game, ModpackFile.ToGameRelative(f)) is { } path ? new FileInfo(path).Length : 0);

    /// <summary>Writes the pack to a temporary file first, so a failed export never leaves a half-written pack behind.</summary>
    public static void Write(GameInstall game, ModpackManifest m, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var tmp = outputPath + ".tmp";
        try
        {
            using (var fs = File.Create(tmp))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                using (var manifest = zip.CreateEntry(ModpackFile.ManifestName, CompressionLevel.Optimal).Open())
                    JsonSerializer.Serialize(manifest, m, ModpackFile.JsonOptions);
                foreach (var file in PackFiles(m))
                {
                    var source = ModpackFile.SourceOf(game, ModpackFile.ToGameRelative(file))
                                 ?? throw new FileNotFoundException($"'{file}' isn't in the game folder any more.", file);
                    zip.CreateEntryFromFile(source, file, CompressionLevel.Optimal);
                }
            }
            File.Move(tmp, outputPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    private static IEnumerable<string> PackFiles(ModpackManifest m) =>
        m.Mods.SelectMany(x => x.Files).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Only real files under Mods/Plugins/UserLibs/UserData; never version stamps, .bak files or MelonLoader's own configs.</summary>
    private static bool Exportable(GameInstall game, string gameRelative)
    {
        var parts = gameRelative.Split('\\', '/');
        if (parts.Length < 2 || !ModpackFile.AllowedRoots.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return false;
        if (parts.Any(p => p is "" or "." or "..")) return false;
        var name = parts[^1];
        if (name.EndsWith(".s1mm-version", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            return false;
        if (parts[0].Equals("UserData", StringComparison.OrdinalIgnoreCase) && ConfigService.IsLoaderConfig(string.Join('\\', parts.Skip(1))))
            return false;
        return ModpackFile.SourceOf(game, gameRelative) != null;
    }

    private static int RootOrder(string gameRelative)
    {
        var root = gameRelative.Split('\\', '/')[0];
        var i = Array.FindIndex(ModRoots, r => r.Equals(root, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? ModRoots.Length : i;
    }

    private static string KeyOf(GameInstall game, ModInfo mod) =>
        Path.GetRelativePath(game.RootPath, Path.Combine(Path.GetDirectoryName(mod.FilePath)!, mod.BaseFileName));
}

public enum PackModStatus { New, Identical, Different }

/// <summary>One mod of a pack being imported, compared with what the game already has.</summary>
public sealed class PackModPreview
{
    public required ModpackMod Mod { get; init; }
    public PackModStatus Status { get; init; }
    /// <summary>The game's copy of the main file (may be the ".disabled" one), when there is one.</summary>
    public string? InstalledPath { get; init; }
    public string? InstalledVersion { get; init; }
    /// <summary>Untick to keep your own version of a mod.</summary>
    public bool Install { get; set; } = true;
}

/// <summary>A pack that has been checked and unpacked, ready to show to the user and install.</summary>
public sealed class ModpackPreview
{
    public required ModpackManifest Manifest { get; init; }
    public required string PackPath { get; init; }
    public required string ExtractedDir { get; init; }
    public List<PackModPreview> Mods { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>Game-relative paths of the pack's configs that you already have.</summary>
    public List<string> ExistingConfigs { get; } = new();
}

/// <summary>Checks a .s1pack, shows what it would change, and installs its mods through <see cref="ModInstaller"/>.</summary>
public sealed class ModpackImporter
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly GameInstall _game;
    private readonly ModInstaller _installer;

    public ModpackImporter(GameInstall game, ModInstaller installer)
    {
        _game = game;
        _installer = installer;
    }

    /// <summary>Checks the pack and unpacks it to a temporary folder. Throws <see cref="InvalidDataException"/> with a message for the user.</summary>
    public ModpackPreview Read(string packPath)
    {
        var manifest = ReadAndCheck(packPath);
        var dir = Path.Combine(Path.GetTempPath(), "S1MM", "packs", Guid.NewGuid().ToString("N"));
        var preview = new ModpackPreview { Manifest = manifest, PackPath = packPath, ExtractedDir = dir };
        try
        {
            Directory.CreateDirectory(dir);
            ModInstaller.ExtractArchive(packPath, dir);

            foreach (var mod in manifest.Mods)
            {
                var installed = ModpackFile.SourceOf(_game, ModpackFile.ToGameRelative(mod.MainFile));
                preview.Mods.Add(new PackModPreview
                {
                    Mod = mod,
                    Status = installed == null ? PackModStatus.New : HaveAll(mod, dir) ? PackModStatus.Identical : PackModStatus.Different,
                    InstalledPath = installed,
                    InstalledVersion = installed == null ? null : MelonInfoReader.Read(installed).Version,
                });
            }

            preview.ExistingConfigs.AddRange(manifest.Mods.SelectMany(m => m.Files)
                .Where(IsConfig)
                .Select(ModpackFile.ToGameRelative)
                .Where(f => File.Exists(Path.Combine(_game.RootPath, f)))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            if (manifest.GameRuntime != null && _game.Runtime != GameRuntime.Unknown &&
                !manifest.GameRuntime.Equals(_game.Runtime.ToString(), StringComparison.OrdinalIgnoreCase))
                preview.Warnings.Add($"This pack was made for the {manifest.GameRuntime} version of the game, but yours is {_game.Runtime}. Its mods may not load.");
            if (!_game.MelonLoaderInstalled)
                preview.Warnings.Add("MelonLoader isn't installed, so these mods won't load until you install it.");
            else if (manifest.MelonLoaderVersion != null && _game.MelonLoaderVersion != null &&
                     !manifest.MelonLoaderVersion.Equals(_game.MelonLoaderVersion, StringComparison.OrdinalIgnoreCase))
                preview.Warnings.Add($"This pack was made with MelonLoader {manifest.MelonLoaderVersion}, and you have {_game.MelonLoaderVersion}.");
            return preview;
        }
        catch
        {
            Cleanup(preview);
            throw;
        }
    }

    /// <summary>
    /// Installs every mod whose <see cref="PackModPreview.Install"/> is ticked, one install record each. A mod you
    /// already have byte for byte only gets its configs. The profile you're on keeps its mods as they were: the
    /// profile made from the pack is the one that turns the pack's mods on.
    /// </summary>
    public IReadOnlyList<InstallRecord> Install(ModpackPreview preview, bool overwriteConfigs)
    {
        var onBefore = new HashSet<string>(ProfileMods.ReadEnabled(_game), StringComparer.OrdinalIgnoreCase);
        var records = new List<InstallRecord>();
        try
        {
            foreach (var item in preview.Mods.Where(m => m.Install))
            {
                if (item.Status == PackModStatus.Identical) InstallConfigs(item.Mod, preview.ExtractedDir, overwriteConfigs);
                else records.Add(InstallMod(item.Mod, preview, overwriteConfigs));
            }
        }
        catch
        {
            // The install's own failure is the one to report.
            try { KeepModsAsTheyWere(preview, onBefore); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        KeepModsAsTheyWere(preview, onBefore);
        return records;
    }

    private InstallRecord InstallMod(ModpackMod mod, ModpackPreview preview, bool overwriteConfigs)
    {
        var staging = Path.Combine(Path.GetTempPath(), "S1MM", "staging", Guid.NewGuid().ToString("N"));
        InstallPlan? plan = null;
        try
        {
            foreach (var file in mod.Files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var rel = ModpackFile.ToGameRelative(file);
                var dest = Path.Combine(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(preview.ExtractedDir, rel), dest);
            }
            plan = _installer.PlanFolder(staging, overwriteConfigs);
            // Read checked the pack; check what the installer made of it too.
            var outside = plan.Files.Where(f => !f.Skipped).FirstOrDefault(f => !ModpackFile.IsSafePath(f.TargetRelative));
            if (outside != null) throw new InvalidDataException($"This modpack can't be installed safely: {outside.TargetRelative}");
            plan.SuggestedVersion = mod.Version;
            return _installer.Execute(plan, mod.Name, mod.NexusModId, null, preview.PackPath);
        }
        finally
        {
            if (plan != null) ModInstaller.Cleanup(plan);
            else try { Directory.Delete(staging, true); } catch { /* best effort */ }
        }
    }

    /// <summary>For a mod you already have: adds the configs you don't have, and replaces yours only when asked (keeping a backup).</summary>
    private void InstallConfigs(ModpackMod mod, string extractedDir, bool overwriteConfigs)
    {
        foreach (var file in mod.Files.Where(IsConfig))
        {
            var rel = ModpackFile.ToGameRelative(file);
            var source = Path.Combine(extractedDir, rel);
            var target = Path.Combine(_game.RootPath, rel);
            if (File.Exists(target))
            {
                if (!overwriteConfigs || ModInstaller.SameContent(source, target)) continue;
                File.Copy(target, ModInstaller.FreeBackupPath(target));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }
    }

    /// <summary>
    /// Turns off what the install turned on, so the profile you're on keeps its mods. A mod that was already on keeps
    /// all its files on: its new version may bring a library it needs.
    /// </summary>
    private void KeepModsAsTheyWere(ModpackPreview preview, HashSet<string> onBefore)
    {
        var keepOn = new HashSet<string>(preview.Mods
            .Where(m => onBefore.Contains(ModpackFile.ToGameRelative(m.Mod.MainFile)))
            .SelectMany(m => m.Mod.Files.Select(ModpackFile.ToGameRelative)), StringComparer.OrdinalIgnoreCase);
        foreach (var mod in ModScanner.Scan(_game).Where(m => m.Enabled))
        {
            var rel = Path.GetRelativePath(_game.RootPath, mod.FilePath);
            if (!onBefore.Contains(rel) && !keepOn.Contains(rel)) ModScanner.SetEnabled(mod, false);
        }
    }

    /// <summary>True when the game already has every file of the mod, byte for byte. Configs don't count: the user decides about those.</summary>
    private bool HaveAll(ModpackMod mod, string extractedDir) =>
        mod.Files.Where(f => !IsConfig(f)).All(f =>
            ModpackFile.SourceOf(_game, ModpackFile.ToGameRelative(f)) is { } mine &&
            ModInstaller.SameContent(mine, Path.Combine(extractedDir, ModpackFile.ToGameRelative(f))));

    private static bool IsConfig(string packPath) => packPath.StartsWith("UserData/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The pack's enabled files as a profile's list (game-relative paths).</summary>
    public static List<string> ProfileEnabledMods(ModpackManifest m) => m.EnabledFiles.Select(ModpackFile.ToGameRelative).ToList();

    public static void Cleanup(ModpackPreview preview)
    {
        try { if (Directory.Exists(preview.ExtractedDir)) Directory.Delete(preview.ExtractedDir, true); } catch { /* best effort */ }
    }

    /// <summary>Reads modpack.json and checks every name in the zip and the manifest before anything is unpacked.</summary>
    private static ModpackManifest ReadAndCheck(string packPath)
    {
        using var zip = OpenZip(packPath);
        var manifestEntry = zip.GetEntry(ModpackFile.ManifestName)
                            ?? throw new InvalidDataException("This isn't a modpack: it has no modpack.json.");
        ModpackManifest? manifest;
        try
        {
            using var stream = manifestEntry.Open();
            manifest = JsonSerializer.Deserialize<ModpackManifest>(stream, ReadOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("This modpack's modpack.json is damaged.");
        }
        if (manifest == null) throw new InvalidDataException("This modpack's modpack.json is empty.");
        if (manifest.Format > 1)
            throw new InvalidDataException("This modpack was made by a newer version of the mod manager. Update the mod manager and try again.");
        if (manifest.Format < 1) throw new InvalidDataException("This modpack's format isn't one this mod manager understands.");
        manifest.Mods ??= new();
        manifest.EnabledFiles ??= new();

        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == ModpackFile.ManifestName) continue;
            bool isFolder = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (!ModpackFile.IsSafePath(entry.FullName, isFolder)) throw Unsafe(entry.FullName);
            if (!isFolder) entries.Add(entry.FullName.Replace('\\', '/'));
        }

        foreach (var mod in manifest.Mods)
        {
            mod.Files ??= new();
            if (string.IsNullOrEmpty(mod.MainFile)) throw new InvalidDataException($"The mod \"{mod.Name}\" in this modpack has no main file.");
            foreach (var file in mod.Files.Append(mod.MainFile))
            {
                if (!ModpackFile.IsSafePath(file)) throw Unsafe(file);
                if (!entries.Contains(file)) throw new InvalidDataException($"This modpack is incomplete: {file} is missing.");
            }
            if (!mod.Files.Contains(mod.MainFile, StringComparer.OrdinalIgnoreCase)) mod.Files.Insert(0, mod.MainFile);
        }
        foreach (var file in manifest.EnabledFiles)
            if (!ModpackFile.IsSafePath(file)) throw Unsafe(file);
        return manifest;
    }

    private static InvalidDataException Unsafe(string path) => new($"This modpack can't be installed safely: {path}");

    private static ZipArchive OpenZip(string path)
    {
        try { return ZipFile.OpenRead(path); }
        catch (InvalidDataException) { throw new InvalidDataException("This file isn't a modpack: it isn't a zip file, or it's damaged."); }
    }
}
