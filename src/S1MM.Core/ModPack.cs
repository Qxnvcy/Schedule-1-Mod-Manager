using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace S1MM.Core;

/// <summary>One mod inside a pack: what it was called, which Nexus page it came from, and the files that belong to it.</summary>
public sealed class ModPackEntry
{
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public int? NexusModId { get; set; }
    public int? NexusFileId { get; set; }
    /// <summary>Paths relative to the game folder, with '/' separators.</summary>
    public List<string> Files { get; set; } = new();
}

public sealed class ModPackManifest
{
    public int Format { get; set; } = 1;
    public string? Runtime { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<ModPackEntry> Mods { get; set; } = new();
    /// <summary>Files that belong to the mods but could not be packed (missing, broken link, unreadable). Not saved in the zip.</summary>
    [JsonIgnore] public List<ModPackSkippedFile> Skipped { get; } = new();
}

/// <summary>A file left out of a pack, relative to the game folder with '/' separators, and why.</summary>
public sealed record ModPackSkippedFile(string File, string Reason);

/// <summary>What <see cref="ModPack.Export"/> wrote, and the files it had to leave out.</summary>
public sealed record ModPackExportResult(int Mods, int Files, IReadOnlyList<ModPackSkippedFile> Skipped);

/// <summary>
/// Exports the installed mods (and their configs) to one .zip, and reads such a zip back.
/// The zip mirrors the game folder (Mods/, Plugins/, UserLibs/, UserData/) plus a manifest that keeps
/// each mod's name, version and Nexus ids, so importing gives the same per-mod installs and update checks.
/// </summary>
public static class ModPack
{
    public const string ManifestName = "s1mm-modpack.json";
    private static readonly string[] PackFolders = { "Mods", "Plugins", "UserLibs", "UserData" };
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    /// <summary>Builds the manifest for these mods without writing anything.</summary>
    public static ModPackManifest Build(GameInstall game, IReadOnlyList<InstallRecord> records, IEnumerable<ModInfo> mods)
    {
        var manifest = new ModPackManifest { Runtime = game.Runtime.ToString() };
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byRecord = new Dictionary<string, ModPackEntry>();

        foreach (var mod in mods)
        {
            var baseRel = Path.GetRelativePath(game.RootPath, ModScanner.IsDisabledName(mod.FilePath)
                ? mod.FilePath[..^GameConstants.DisabledSuffix.Length] : mod.FilePath);
            var owner = records.FirstOrDefault(r => r.Files.Any(f => string.Equals(f, baseRel, StringComparison.OrdinalIgnoreCase)));

            ModPackEntry entry;
            if (owner != null)
            {
                if (byRecord.TryGetValue(owner.Id, out var existing)) entry = existing;
                else
                {
                    entry = new ModPackEntry
                    {
                        Name = owner.Name, Version = owner.Version, NexusModId = owner.NexusModId, NexusFileId = owner.NexusFileId,
                    };
                    byRecord[owner.Id] = entry;
                    manifest.Mods.Add(entry);
                    foreach (var rel in owner.Files) AddFile(game, manifest, entry, claimed, rel);
                }
            }
            else
            {
                // placed by hand: no record, so the mod's own file and its stamp are all there is
                entry = new ModPackEntry { Name = mod.Name, Version = mod.Version, NexusModId = mod.NexusModId };
                manifest.Mods.Add(entry);
                AddFile(game, manifest, entry, claimed, baseRel);
                AddFile(game, manifest, entry, claimed, Path.GetRelativePath(game.RootPath, InGameStampPath(mod.FilePath)), optional: true);
            }
            AddFile(game, manifest, entry, claimed, baseRel);
            foreach (var cfg in mod.RelatedConfigs)
                AddFile(game, manifest, entry, claimed, Path.GetRelativePath(game.RootPath, cfg));
        }
        manifest.Mods.RemoveAll(m => m.Files.Count == 0);
        return manifest;
    }

    // The stamp sits next to the dll as X.s1mm-version (see ModCatalog.StampPath in the in-game project).
    private static string InGameStampPath(string dllPath) =>
        Path.ChangeExtension(Path.Combine(Path.GetDirectoryName(dllPath)!, ModScanner.StripDisabled(Path.GetFileName(dllPath))), ".s1mm-version");

    /// <summary>
    /// Adds a file when its content exists (as is or disabled), it is in a pack folder, and no other mod claimed it.
    /// A symlink counts only when its target exists (File.Exists is true for a link whose target is gone).
    /// A missing file or broken link goes to <see cref="ModPackManifest.Skipped"/> unless it is <paramref name="optional"/>.
    /// </summary>
    private static void AddFile(GameInstall game, ModPackManifest manifest, ModPackEntry entry, HashSet<string> claimed, string rel, bool optional = false)
    {
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length < 2 || parts.Contains("..") || !PackFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return;
        // a disabled mod only exists as X.dll.disabled; keep the file as it is on disk
        string? onDisk = null, problem = null;
        foreach (var candidate in new[] { rel, rel + GameConstants.DisabledSuffix })
        {
            if (FileLinks.ResolveContent(Path.Combine(game.RootPath, candidate), out var why) != null) { onDisk = candidate; break; }
            // one of the two names is normally absent; keep the more telling reason (e.g. a broken link)
            if (problem == null || why != FileLinks.NotFound) problem = why;
        }
        if (onDisk == null)
        {
            var missing = rel.Replace('\\', '/');
            if (!optional && claimed.Add(missing)) manifest.Skipped.Add(new ModPackSkippedFile(missing, problem ?? FileLinks.NotFound));
            return;
        }
        var norm = onDisk.Replace('\\', '/');
        if (claimed.Add(norm)) entry.Files.Add(norm);
    }

    /// <summary>
    /// Writes the zip. Files are read through symlinks, so a link's target content is packed. A file that can't be
    /// opened (missing, broken link, locked) is left out and reported instead of failing the whole export, and a
    /// mod enabled or disabled since <see cref="Build"/> is packed under its current name. The manifest is written
    /// last so it lists exactly the files that went in. Returns the counts plus every skipped file (Build's and Export's).
    /// </summary>
    public static ModPackExportResult Export(GameInstall game, ModPackManifest manifest, string zipPath)
    {
        var tmp = zipPath + ".tmp";
        int files = 0;
        var skipped = new List<ModPackSkippedFile>(manifest.Skipped);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                foreach (var mod in manifest.Mods)
                {
                    var packed = new List<string>();
                    foreach (var rel in mod.Files)
                    {
                        var (input, name, problem) = OpenForPack(game, rel);
                        if (input == null)
                        {
                            skipped.Add(new ModPackSkippedFile(rel, problem ?? FileLinks.NotFound));
                            continue;
                        }
                        using (input)
                        {
                            if (!written.Add(name)) continue; // its twin name was already packed

                            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                            using var output = e.Open();
                            input.CopyTo(output);
                        }
                        packed.Add(name);
                        files++;
                    }
                    mod.Files = packed;
                }
                manifest.Mods.RemoveAll(m => m.Files.Count == 0);
                var entry = zip.CreateEntry(ManifestName);
                using (var s = entry.Open()) JsonSerializer.Serialize(s, manifest, Json);
            }
            File.Move(tmp, zipPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
        return new ModPackExportResult(manifest.Mods.Count, files, skipped);
    }

    /// <summary>
    /// Opens a manifest file for reading (following symlinks), falling back to its enabled/disabled twin when the
    /// mod was toggled after the manifest was built. Returns the stream and the name to store it under, or why it can't be read.
    /// </summary>
    private static (Stream? Input, string Name, string? Problem) OpenForPack(GameInstall game, string rel)
    {
        var twin = rel.EndsWith(".dll" + GameConstants.DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? rel[..^GameConstants.DisabledSuffix.Length]
            : rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? rel + GameConstants.DisabledSuffix : null;
        string? problem = null;
        foreach (var name in twin == null ? new[] { rel } : new[] { rel, twin })
        {
            var src = Path.Combine(game.RootPath, name.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                // a running game keeps its files open for reading only; share so they can still be copied
                return (new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), name, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a broken link fails as "not found" on the link's own path; say which target is missing
                string why = ex is FileNotFoundException or DirectoryNotFoundException
                    ? (FileLinks.ResolveContent(src, out var linkProblem) == null ? linkProblem : null) ?? FileLinks.NotFound
                    : ex.Message;
                if (problem == null || why != FileLinks.NotFound) problem = why;
                // only a file that is gone may have been renamed; a locked or unreadable one must not fall back to a stale twin
                if (ex is not (FileNotFoundException or DirectoryNotFoundException)) break;
            }
        }
        return (null, rel, problem);
    }

    /// <summary>Reads the manifest of a zip, or null when it isn't a mod pack made by this program.</summary>
    public static ModPackManifest? ReadManifest(string zipPath)
    {
        try
        {
            if (!string.Equals(Path.GetExtension(zipPath), ".zip", StringComparison.OrdinalIgnoreCase)) return null;
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry(ManifestName);
            if (entry == null) return null;
            using var s = entry.Open();
            var m = JsonSerializer.Deserialize<ModPackManifest>(s, Json);
            return m is { Format: 1 } && m.Mods != null ? m : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Unpacks a pack into a fresh staging folder (zip-slip safe).</summary>
    public static string Extract(string zipPath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "S1MM", "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { ModInstaller.ExtractArchive(zipPath, dir); }
        catch { try { Directory.Delete(dir, true); } catch { } throw; }
        return dir;
    }
}
