using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpCompress.Archives;

namespace S1MM.Core;

public sealed record PlannedFile(string SourcePath, string TargetRelative, bool Overwrites, bool Skipped, string? Reason = null);

public sealed class InstallPlan
{
    public required string StagingDir { get; init; }
    public List<PlannedFile> Files { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>Files (relative to game root) to delete because the install supersedes them.</summary>
    public List<string> Removals { get; } = new();
    public string SuggestedName { get; set; } = "";
    public string? SuggestedVersion { get; set; }
    public bool IsMelonLoader { get; set; }
    /// <summary>The archive is just the MelonLoader installer program: nothing in it gets installed; the user runs it.</summary>
    public bool IsMelonLoaderInstaller { get; set; }
}

/// <summary>
/// Installs mods from .zip/.7z/.rar archives or loose .dll files, working out
/// where each file belongs (Mods / Plugins / UserLibs / UserData / game root).
/// </summary>
public sealed class ModInstaller
{
    private static readonly string[] KnownFolders = { "Mods", "Plugins", "UserLibs", "UserData", "MelonLoader" };
    private static readonly string[] DocExtensions = { ".md", ".txt", ".pdf", ".url", ".html", ".htm", ".rtf", ".png", ".jpg", ".jpeg", ".gif", ".webp" };
    private static readonly string[] DocNames = { "readme", "license", "licence", "changelog", "credits", "install", "instructions" };
    private static readonly string[] ProgramExtensions = { ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".com", ".scr", ".lnk" };

    private readonly GameInstall _game;
    private readonly InstallRegistry _registry;

    public ModInstaller(GameInstall game, InstallRegistry registry)
    {
        _game = game;
        _registry = registry;
    }

    public static bool IsSupportedFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".7z" or ".rar" or ".dll";

    /// <summary>Extracts (if needed) and works out where everything goes. Nothing in the game folder is touched.</summary>
    public InstallPlan Plan(string sourcePath)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Mod file not found", sourcePath);
        var staging = Path.Combine(Path.GetTempPath(), "S1MM", "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        try
        {
            if (ext == ".dll")
                File.Copy(sourcePath, Path.Combine(staging, Path.GetFileName(sourcePath)));
            else
                ExtractArchive(sourcePath, staging);

            var plan = new InstallPlan { StagingDir = staging };
            plan.SuggestedName = CleanArchiveName(Path.GetFileNameWithoutExtension(sourcePath));
            BuildPlan(plan, staging, Path.GetFileNameWithoutExtension(sourcePath));
            return plan;
        }
        catch
        {
            try { Directory.Delete(staging, true); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// Plans one mod of an unpacked mod pack. The files move into a staging folder of their own, because
    /// <see cref="Execute"/> deletes the staging folder and the other mods in the pack still need theirs.
    /// </summary>
    public InstallPlan PlanPackEntry(string packDir, ModPackEntry entry)
    {
        var staging = Path.Combine(Path.GetTempPath(), "S1MM", "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var plan = new InstallPlan { StagingDir = staging, SuggestedName = entry.Name, SuggestedVersion = entry.Version };
        var packFull = Path.GetFullPath(packDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var rel in entry.Files)
        {
            var parts = rel.Split('/', '\\');
            if (parts.Length < 2 || parts.Contains("..") || !PackFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) continue;
            var src = Path.GetFullPath(Path.Combine(packDir, Path.Combine(parts)));
            if (!src.StartsWith(packFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(src)) continue;
            var dst = Path.Combine(staging, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Move(src, dst);
            AddFile(plan, dst, rel);
            // a disabled mod replaces an enabled copy of itself, not sits next to it
            if (rel.EndsWith(GameConstants.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var enabledRel = NormalizeRel(rel[..^GameConstants.DisabledSuffix.Length]);
                if (File.Exists(ResolveTarget(enabledRel))) plan.Removals.Add(enabledRel);
            }
        }
        if (plan.Files.Count(f => !f.Skipped) == 0) plan.Warnings.Add("Nothing installable was found for this mod in the pack.");
        AddLinkWarnings(plan);
        return plan;
    }

    private static readonly string[] PackFolders = { "Mods", "Plugins", "UserLibs", "UserData" };

    /// <summary>Extracts an archive, rejecting entries that would escape the destination (zip-slip).</summary>
    public static void ExtractArchive(string archivePath, string destDir)
    {
        var destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        // Solid RAR / 7z archives must be read sequentially; per-entry streams either throw or
        // re-decompress the whole solid block for every file.
        if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                var entry = reader.Entry;
                if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;
                var target = SafeTarget(destFull, entry.Key);
                using var src = reader.OpenEntryStream();
                using var dst = File.Create(target);
                src.CopyTo(dst);
            }
            return;
        }
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;
            var target = SafeTarget(destFull, entry.Key);
            using var src = entry.OpenEntryStream();
            using var dst = File.Create(target);
            src.CopyTo(dst);
        }
    }

    private static string SafeTarget(string destFull, string key)
    {
        var rel = key.Replace('\\', '/').TrimStart('/');
        var target = Path.GetFullPath(Path.Combine(destFull, rel));
        if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Archive entry '{key}' points outside the extraction folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        return target;
    }

    /// <summary>
    /// "Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh": what Nexus and Vortex name a download now. That is the
    /// file's name, the mod id, the file version, the upload time (colons turned into dashes) and a random id.
    /// The id may be missing and underscores may stand in for the spaces. Only a name with the time stamp matches.
    /// </summary>
    private static readonly Regex NexusDownloadName = new(
        @"^(?<name>.+?)[ _]\d+[ _](?<version>[^\s_]+)[ _]\d{4}-\d{2}-\d{2}T\d{2}[-_]\d{2}(?:[-_]\d{2})?Z(?:[ _][A-Za-z0-9]+)?$",
        RegexOptions.CultureInvariant);

    /// <summary>A version that ends a name: "1.2.0", "v1.2" or "1.0.2.6b". A bare number ("Northtown Island 2") is not one.</summary>
    private static readonly Regex TrailingVersion = new(
        @"[ _]+(?:v\d+(?:\.\d+)*|\d+(?:\.\d+)+)[a-z]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string CleanArchiveName(string name)
    {
        // Nexus and Vortex downloads look like "Cool Mod 123 1.2.0 2026-12-07T10-28Z KXeTeCe6i"
        var download = NexusDownloadName.Match(name);
        if (download.Success)
        {
            var modName = WithoutRepeatedVersion(download.Groups["name"].Value.Trim(), download.Groups["version"].Value);
            if (modName.Length > 0) return modName;
        }

        // Older Nexus archives look like "Cool Mod-123-1-2-0-1712345678"
        var parts = name.Split('-');
        int cut = parts.Length;
        while (cut > 1 && parts[cut - 1].Trim().All(char.IsDigit)) cut--;
        var cleaned = string.Join("-", parts.Take(cut)).Trim();
        return cleaned.Length > 0 ? cleaned : name;
    }

    /// <summary>"S1API Forked 3.2.0" for the 3.2.0 file: the file's version isn't part of the mod's name.</summary>
    private static string WithoutRepeatedVersion(string name, string version)
    {
        var tail = TrailingVersion.Match(name);
        if (!tail.Success) return name;
        // IsNewer is false both ways only for the same version ("1.0.0" is "1"); any other version stays in the name.
        var shown = tail.Value.Trim(' ', '_');
        if (VersionUtil.IsNewer(shown, version) || VersionUtil.IsNewer(version, shown)) return name;
        var rest = name[..tail.Index].TrimEnd(' ', '_', '-');
        return rest.Length > 0 ? rest : name;
    }

    internal static bool IsDocFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (ext is ".md" or ".pdf" or ".url" or ".html" or ".htm" or ".rtf") return true;
        if (ext == ".txt" && !name.Contains("config")) return true;
        if (DocNames.Any(d => name.StartsWith(d)) && (ext.Length == 0 || DocExtensions.Contains(ext))) return true;
        return false;
    }

    /// <summary>Programs and scripts: MelonLoader never loads these, so they don't belong straight in Mods/ and the like.</summary>
    internal static bool IsProgramFile(string path) =>
        ProgramExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>The official MelonLoader installer ("MelonLoader.Installer.exe"), which the user has to run.</summary>
    internal static bool IsMelonLoaderInstallerFile(string path) =>
        IsProgramFile(path) && Path.GetFileName(path).StartsWith("MelonLoader.Installer", StringComparison.OrdinalIgnoreCase);

    /// <summary>Descends through wrapper folders ("ModName/ModName-1.0/...") that hold nothing else.</summary>
    internal static string FindContentRoot(string dir)
    {
        var current = dir;
        for (int i = 0; i < 6; i++)
        {
            if (HasKnownFolder(current)) return current;
            var files = Directory.GetFiles(current).Where(f => !IsDocFile(f)).ToList();
            var dirs = Directory.GetDirectories(current);
            if (files.Count == 0 && dirs.Length == 1) { current = dirs[0]; continue; }
            break;
        }
        return current;
    }

    private static bool HasKnownFolder(string dir) =>
        Directory.GetDirectories(dir).Any(d => KnownFolders.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase));

    private static string CanonicalFolder(string name) =>
        KnownFolders.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));

    private void BuildPlan(InstallPlan plan, string staging, string archiveName)
    {
        var root = FindContentRoot(staging);

        // MelonLoader itself: version.dll + MelonLoader/ folder → game root.
        bool isMl = File.Exists(Path.Combine(root, "version.dll")) &&
                    Directory.GetDirectories(root).Any(d => Path.GetFileName(d).Equals("MelonLoader", StringComparison.OrdinalIgnoreCase));
        if (isMl)
        {
            plan.IsMelonLoader = true;
            plan.SuggestedName = "MelonLoader";
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                AddFile(plan, f, NormalizeRel(Path.GetRelativePath(root, f)));
            return;
        }

        if (HasKnownFolder(root))
        {
            foreach (var d in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(d);
                if (KnownFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    var canon = CanonicalFolder(name);
                    foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                        AddFile(plan, f, Path.Combine(canon, Path.GetRelativePath(d, f)));
                }
                else
                {
                    plan.Warnings.Add($"Ignored unrecognised folder '{name}' in archive.");
                }
            }
            foreach (var f in Directory.GetFiles(root))
                ClassifyLooseFile(plan, f, Path.GetFileName(f));
        }
        else
        {
            // No layout given: dlls → Mods/Plugins/UserLibs by inspection, asset folders → Mods/, configs → UserData.
            foreach (var f in Directory.GetFiles(root))
                ClassifyLooseFile(plan, f, Path.GetFileName(f));
            foreach (var d in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(d);
                var dlls = Directory.GetFiles(d, "*.dll", SearchOption.AllDirectories);
                bool hasMelon = dlls.Any(x => MelonInfoReader.Read(x).IsMelon);
                if (hasMelon && !Directory.GetDirectories(d).Any())
                {
                    // e.g. "IL2CPP/" and "Mono/" variant folders – pick the one matching the game.
                    var variantRuntime = name.Contains("mono", StringComparison.OrdinalIgnoreCase) ? GameRuntime.Mono
                        : name.Contains("il2cpp", StringComparison.OrdinalIgnoreCase) ? GameRuntime.IL2CPP
                        : GameRuntime.Unknown;
                    if (variantRuntime != GameRuntime.Unknown && _game.Runtime != GameRuntime.Unknown && variantRuntime != _game.Runtime)
                    {
                        plan.Warnings.Add($"Skipped '{name}/' (built for {variantRuntime}, your game is {_game.Runtime}).");
                        continue;
                    }
                    foreach (var f in Directory.GetFiles(d))
                        ClassifyLooseFile(plan, f, Path.GetFileName(f));
                    continue;
                }
                foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                {
                    if (IsDocFile(f)) continue;
                    AddFile(plan, f, Path.Combine("Mods", name, Path.GetRelativePath(d, f)));
                }
            }
        }

        if (plan.Files.Count(f => !f.Skipped) == 0)
        {
            plan.Warnings.Add("Nothing installable was found in this file.");
            plan.IsMelonLoaderInstaller = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(IsMelonLoaderInstallerFile);
        }

        var main = PickMainDll(archiveName, plan.Files
            .Where(f => IsModDll(f.TargetRelative))
            .Select(f => (f.SourcePath, f.TargetRelative)));
        if (main != null)
        {
            var meta = main.Meta;
            if (meta.Name != null) plan.SuggestedName = meta.Name;
            plan.SuggestedVersion = meta.Version;
            if (meta.TargetRuntime is "IL2CPP" or "Mono" && _game.Runtime != GameRuntime.Unknown &&
                !meta.TargetRuntime.Equals(_game.Runtime.ToString(), StringComparison.OrdinalIgnoreCase) &&
                !IsLoaderManagedInPlan(plan, main.Rel))
                plan.Warnings.Add($"'{Path.GetFileName(main.Rel)}' targets {meta.TargetRuntime} but your game is {_game.Runtime}. It probably won't load.");
        }
    }

    private static bool IsModDll(string rel)
    {
        var top = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
               (top.Equals("Mods", StringComparison.OrdinalIgnoreCase) || top.Equals("Plugins", StringComparison.OrdinalIgnoreCase));
    }

    internal sealed record MainDll(string Path, string Rel, MelonMetadata Meta, bool MatchesArchive);

    /// <summary>
    /// The dll an install is named after. Archives often bundle small shared helper mods next to the real one
    /// (e.g. "WoodStudios.Look.dll" ships with every Wood Studios mod), so the first dll alphabetically isn't
    /// necessarily the mod itself. In order: a dll with a [MelonInfo] name; one whose name appears earliest in
    /// the archive name (Nexus archives start with the mod's name); a mod over a plugin; the largest; listing order.
    /// </summary>
    internal static MainDll? PickMainDll(string archiveName, IEnumerable<(string Path, string Rel)> dlls)
    {
        var candidates = dlls.Select(d =>
        {
            var meta = MelonInfoReader.Read(d.Path);
            long size;
            try { size = new FileInfo(d.Path).Length; } catch (IOException) { size = 0; } catch (UnauthorizedAccessException) { size = 0; }
            return (d.Path, d.Rel, Meta: meta, Size: size, Keys: NameKeys(d.Path, meta));
        }).ToList();
        if (candidates.Count == 0) return null;

        // A part every dll shares (a "WoodStudios." prefix) says nothing about which one is the mod.
        var shared = candidates.Count > 1
            ? candidates.Skip(1).Aggregate(new HashSet<string>(candidates[0].Keys), (acc, c) => { acc.IntersectWith(c.Keys); return acc; })
            : new HashSet<string>();
        var archive = NameKey(archiveName);

        var best = candidates.Select((c, i) =>
        {
            int pos = int.MaxValue, len = 0;
            foreach (var k in c.Keys.Where(k => !shared.Contains(k)))
            {
                int at = archive.IndexOf(k, StringComparison.Ordinal);
                if (at >= 0 && (at < pos || (at == pos && k.Length > len))) { pos = at; len = k.Length; }
            }
            return (c, i, pos, len);
        })
            .OrderByDescending(x => x.c.Meta.Name != null)
            .ThenBy(x => x.pos)
            .ThenByDescending(x => x.len)
            .ThenByDescending(x => x.c.Rel.StartsWith("Mods", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.c.Size)
            .ThenBy(x => x.i)
            .First();
        return new MainDll(best.c.Path, best.c.Rel, best.c.Meta, best.pos != int.MaxValue);
    }

    /// <summary>Lower-case letters and digits only, so "Split Wallets", "Split_Wallets" and "SplitWallets" compare equal.</summary>
    private static string NameKey(string? s) =>
        s == null ? "" : new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>The names a dll might go by in an archive name: its [MelonInfo] name, assembly name, file name and the parts of that.</summary>
    private static HashSet<string> NameKeys(string path, MelonMetadata meta)
    {
        var stem = ModScanner.StripDisabled(Path.GetFileName(path));
        stem = Path.GetFileNameWithoutExtension(stem);
        return new[] { meta.Name, meta.AssemblyName, stem }
            .Concat(stem.Split('.', '_', '-', ' '))
            .Select(NameKey)
            .Where(k => k.Length >= 3)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Checks the archive plus what's already installed for a "both builds + loader plugin" layout.</summary>
    private bool IsLoaderManagedInPlan(InstallPlan plan, string targetRel)
    {
        static string Folder(string rel) => rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        var planned = plan.Files.Where(f => !f.Skipped).Select(f => f.TargetRelative).ToList();
        IEnumerable<string> Existing(string dir) =>
            Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>() : Array.Empty<string>();

        var plugins = planned.Where(p => Folder(p).Equals("Plugins", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFileName).OfType<string>()
            .Concat(Existing(_game.PluginsPath));
        var folder = Folder(targetRel);
        var siblings = planned.Where(p => Folder(p).Equals(folder, StringComparison.OrdinalIgnoreCase) &&
                                          !p.Equals(targetRel, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName).OfType<string>()
            .Concat(Existing(GameFolders.Resolve(_game.RootPath, folder)));
        return ModScanner.IsLoaderManagedVariant(Path.GetFileName(targetRel), plugins, siblings, _game.Runtime);
    }

    private void ClassifyLooseFile(InstallPlan plan, string file, string name)
    {
        // Docs and a Thunderstore package's manifest.json and icon.png describe the package, not the mod: nothing
        // to install. Dropped quietly, because any warning would make every one-click install open the install dialog.
        if (IsDocFile(file) || IsPackageManifest(file) || IsPackageIcon(file)) return;
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext == ".dll")
        {
            var meta = MelonInfoReader.Read(file);
            string folder = !meta.IsDotNetAssembly ? "UserLibs" // native helper
                : meta.IsMelon ? (meta.IsPlugin ? "Plugins" : "Mods")
                : "UserLibs";
            AddFile(plan, file, Path.Combine(folder, name));
        }
        else if (ConfigService.IsConfigExtension(file))
            AddFile(plan, file, Path.Combine("UserData", name));
        else
            AddFile(plan, file, Path.Combine("Mods", name));
    }

    private static string NormalizeRel(string rel)
    {
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length > 1 && KnownFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            parts[0] = CanonicalFolder(parts[0]);
        return Path.Combine(parts);
    }

    private void AddFile(InstallPlan plan, string source, string targetRel)
    {
        targetRel = NormalizeRel(targetRel);
        // A program straight in Mods/, Plugins/, UserLibs/, UserData/ (or the game root) is never loaded: skip it rather
        // than leave junk there. One inside a mod's own sub-folder (Mods/SomeMod/tool.exe) may be a helper the mod runs.
        if (!plan.IsMelonLoader && IsProgramFile(targetRel) &&
            targetRel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length <= 2)
        {
            var file = Path.GetFileName(targetRel);
            plan.Warnings.Add(IsMelonLoaderInstallerFile(targetRel)
                ? $"Skipped '{file}': it's the MelonLoader installer. Run it yourself to install or update MelonLoader."
                : $"Skipped '{file}': programs aren't installed into the game. Run it yourself if the mod's instructions say to.");
            return;
        }
        var target = ResolveTarget(targetRel);
        bool exists = File.Exists(target);
        bool isUserConfig = targetRel.StartsWith("UserData", StringComparison.OrdinalIgnoreCase) && exists;
        if (isUserConfig)
        {
            plan.Files.Add(new PlannedFile(source, targetRel, true, true, "Keeping your existing config"));
            return;
        }
        // Remove a stale ".disabled" copy of the same dll; otherwise both would be listed.
        if (targetRel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(target + GameConstants.DisabledSuffix))
            plan.Removals.Add(targetRel + GameConstants.DisabledSuffix);

        if (plan.Files.Any(p => string.Equals(p.TargetRelative, targetRel, StringComparison.OrdinalIgnoreCase)))
        {
            plan.Warnings.Add($"Duplicate file '{targetRel}' in archive; using the first one.");
            return;
        }
        plan.Files.Add(new PlannedFile(source, targetRel, exists, false));
    }

    /// <summary>Maps a canonical relative path ("Mods/x.dll") onto the real (case-preserving) folder.</summary>
    private string ResolveTarget(string rel)
    {
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length > 1 && KnownFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            return Path.Combine(new[] { GameFolders.Resolve(_game.RootPath, parts[0]) }.Concat(parts.Skip(1)).ToArray());
        var full = Path.GetFullPath(Path.Combine(_game.RootPath, rel));
        return full;
    }

    private IEnumerable<string> WrittenOrRemoved(InstallPlan plan) =>
        plan.Files.Where(f => !f.Skipped).Select(f => f.TargetRelative).Concat(plan.Removals);

    /// <summary>Warns about game files the install would replace that are links into another mod manager's folder.</summary>
    private void AddLinkWarnings(InstallPlan plan)
    {
        var linkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in WrittenOrRemoved(plan))
        {
            var target = ResolveTarget(rel);
            if (LinkSafeFile.FindLinkedFolder(_game.RootPath, target) is { } folder)
            {
                if (linkedFolders.Add(folder)) plan.Warnings.Add(LinkedFolderMessage(folder));
            }
            else if (!plan.Removals.Contains(rel) && LinkSafeFile.LinkTargetOf(target) is { } link)
                plan.Warnings.Add($"'{rel}' is a link to {link} (probably deployed by another mod manager such as Vortex). " +
                                  "It will be replaced with a real file; the file it points to is left unchanged.");
        }
    }

    private string LinkedFolderMessage(string folder) =>
        $"Can't install: the folder '{Path.GetRelativePath(_game.RootPath, folder)}' is a link to {LinkSafeFile.FolderLinkTargetOf(folder)} " +
        "(probably deployed by another mod manager such as Vortex), so writing into it would change that manager's files. " +
        "Undeploy (purge) the mods in that manager first.";

    /// <summary>Copies planned files into the game and records them for uninstall.</summary>
    public InstallRecord Execute(InstallPlan plan, string? name = null, int? nexusModId = null, int? nexusFileId = null, string? sourceArchive = null)
    {
        var rootFull = Path.GetFullPath(_game.RootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var record = new InstallRecord
        {
            Name = name ?? plan.SuggestedName,
            Version = plan.SuggestedVersion,
            NexusModId = nexusModId,
            NexusFileId = nexusFileId,
            SourceArchive = sourceArchive,
        };

        // Replace an earlier install of the same Nexus mod / name so uninstall stays accurate.
        var previous = _registry.Records.FirstOrDefault(r =>
            (nexusModId != null && r.NexusModId == nexusModId) ||
            (string.Equals(r.Name, record.Name, StringComparison.OrdinalIgnoreCase) &&
             (nexusModId == null || r.NexusModId == null || r.NexusModId == nexusModId)));

        // Refuse before touching anything: a file in a linked folder would really be written into the link's target.
        foreach (var rel in WrittenOrRemoved(plan))
            if (LinkSafeFile.FindLinkedFolder(_game.RootPath, ResolveTarget(rel)) is { } folder)
                throw new IOException(LinkedFolderMessage(folder));

        foreach (var rem in plan.Removals)
        {
            var p = ResolveTarget(rem);
            if (File.Exists(p)) File.Delete(p);
        }

        foreach (var f in plan.Files.Where(f => !f.Skipped))
        {
            var target = Path.GetFullPath(ResolveTarget(f.TargetRelative));
            if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Refusing to write outside the game folder: {f.TargetRelative}");
            var rel = Path.GetRelativePath(_game.RootPath, target);
            // Still this install's file either way, so uninstalling another mod that ships it leaves it be.
            record.Files.Add(rel);
            if (KeepInstalledSharedDll(plan, f.SourcePath, target, rel, previous)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f.SourcePath, target, overwrite: true);
        }

        if (previous != null)
        {
            // Delete files from the old version that the new version no longer ships.
            // Files the plan skipped (existing user configs) are still "shipped": keep them and keep tracking them.
            var keep = new HashSet<string>(record.Files, StringComparer.OrdinalIgnoreCase);
            foreach (var f in plan.Files.Where(f => f.Skipped))
            {
                var rel = Path.GetRelativePath(_game.RootPath, Path.GetFullPath(ResolveTarget(f.TargetRelative)));
                if (previous.Files.Contains(rel, StringComparer.OrdinalIgnoreCase) && keep.Add(rel))
                    record.Files.Add(rel);
            }
            foreach (var old in previous.Files.Where(o => !keep.Contains(o) && !IsOwnedByOther(o, previous)))
                TryDeleteGameFile(old);
            _registry.Records.Remove(previous);
        }
        _registry.Records.Add(record);
        _registry.Save();
        Cleanup(plan);
        return record;
    }

    /// <summary>Adds files written after the install (e.g. its icon) so uninstalling removes them too.</summary>
    public void Track(InstallRecord record, IReadOnlyCollection<string> relativePaths)
    {
        if (relativePaths.Count == 0) return;
        record.Files.AddRange(relativePaths.Except(record.Files, StringComparer.OrdinalIgnoreCase));
        _registry.Save();
    }

    /// <summary>
    /// Renames records that earlier versions named after a bundled helper dll (e.g. four different mods all called
    /// "Wood Studios Look"). Only a name that is the [MelonInfo] name of one of the record's own dlls is changed, and
    /// only to the dll its archive name points at, so names the user typed or Nexus/pack names are left alone.
    /// Returns how many records changed.
    /// </summary>
    public int RepairRecordNames()
    {
        int changed = 0;
        foreach (var record in _registry.Records)
        {
            if (string.IsNullOrEmpty(record.SourceArchive)) continue;
            var dlls = new List<(string Path, string Rel)>();
            foreach (var rel in record.Files.Where(IsModDll))
            {
                var full = Path.Combine(_game.RootPath, rel);
                if (!File.Exists(full)) full += GameConstants.DisabledSuffix;
                if (File.Exists(full)) dlls.Add((full, rel));
            }
            if (dlls.Count < 2) continue;

            var metas = dlls.Select(d => MelonInfoReader.Read(d.Path)).ToList();
            var current = metas.FirstOrDefault(m => string.Equals(m.Name, record.Name, StringComparison.OrdinalIgnoreCase));
            if (current == null) continue;
            var main = PickMainDll(Path.GetFileNameWithoutExtension(record.SourceArchive), dlls);
            if (main is not { MatchesArchive: true, Meta.Name: { } name } ||
                string.Equals(name, record.Name, StringComparison.OrdinalIgnoreCase)) continue;

            record.Name = name;
            // A Nexus install's version is the Nexus file version; a local one's came from the wrong dll.
            if (record.NexusModId == null && record.Version == current.Version) record.Version = main.Meta.Version;
            changed++;
        }
        if (changed > 0) _registry.Save();
        return changed;
    }

    public static void Cleanup(InstallPlan plan)
    {
        try { if (Directory.Exists(plan.StagingDir)) Directory.Delete(plan.StagingDir, true); } catch { }
    }

    /// <summary>Removes every file an install wrote (including disabled variants).</summary>
    public int Uninstall(InstallRecord record)
    {
        int n = 0;
        foreach (var rel in record.Files)
        {
            // A shared file (e.g. a common UserLibs dependency) stays while another install still uses it.
            if (IsOwnedByOther(rel, record)) continue;
            if (TryDeleteGameFile(rel)) n++;
        }
        _registry.Records.Remove(record);
        _registry.Save();
        return n;
    }

    /// <param name="self">The install to leave out; null counts every record.</param>
    private bool IsOwnedByOther(string rel, InstallRecord? self) =>
        _registry.Records.Any(r => !ReferenceEquals(r, self) &&
                                   r.Files.Any(f => string.Equals(f, rel, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Helpers several mods bundle (e.g. Mods/WoodStudios.Look.dll) must not be downgraded by installing a mod
    /// that ships an older copy: the other mods were installed with the newer one. True (and a note in the
    /// plan's warnings) when the installed copy is kept. Only applies to a dll another install also lists;
    /// a mod's own files are always replaced, so choosing an older version of a mod still works.
    /// </summary>
    private bool KeepInstalledSharedDll(InstallPlan plan, string source, string target, string rel, InstallRecord? previous)
    {
        if (!rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(target) || !IsOwnedByOther(rel, previous))
            return false;
        // Versions that can't be read or compared: replace, as before.
        if (CompareDllVersions(target, source) is not (int cmp, var installed, var incoming) || cmp < 0) return false;
        if (cmp > 0)
            plan.Warnings.Add($"Kept the newer {Path.GetFileName(target)} ({installed}) already installed instead of this mod's {incoming}; other mods use it too.");
        return true; // equal: the same version is already there
    }

    /// <summary>
    /// Compares two copies of a dll by [MelonInfo] version, else by assembly version (0.0.0.0 counts as unset,
    /// as many mods never set it). Null when neither pair can be compared.
    /// </summary>
    internal static (int Cmp, string Installed, string Incoming)? CompareDllVersions(string installedPath, string incomingPath)
    {
        var a = MelonInfoReader.Read(installedPath);
        var b = MelonInfoReader.Read(incomingPath);
        if (VersionUtil.Compare(a.Version, b.Version) is int byMelon) return (byMelon, a.Version!, b.Version!);
        static string? Asm(MelonMetadata m) => m.AssemblyVersion is "0.0.0.0" ? null : m.AssemblyVersion;
        if (VersionUtil.Compare(Asm(a), Asm(b)) is int byAssembly) return (byAssembly, a.AssemblyVersion!, b.AssemblyVersion!);
        return null;
    }

    private bool TryDeleteGameFile(string rel)
    {
        var rootFull = Path.GetFullPath(_game.RootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(_game.RootPath, rel));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) return false;
        // Deleting inside a linked folder would delete another mod manager's staged file.
        if (LinkSafeFile.FindLinkedFolder(_game.RootPath, full) != null) return false;
        bool deleted = false;
        foreach (var candidate in new[] { full, full + GameConstants.DisabledSuffix })
        {
            if (!File.Exists(candidate)) continue;
            try { File.Delete(candidate); deleted = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        // prune empty folders up to (not including) the known top-level folder
        var dir = Path.GetDirectoryName(full);
        while (dir != null && dir.Length > rootFull.Length &&
               !KnownFolders.Any(k => string.Equals(Path.GetFullPath(GameFolders.Resolve(_game.RootPath, k)), dir, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                else break;
            }
            catch { break; }
            dir = Path.GetDirectoryName(dir);
        }
        return deleted;
    }

    public IReadOnlyList<InstallRecord> Records => _registry.Records;

    /// <summary>
    /// Finds the install record that owns a given file (e.g. a mod dll). Null when no install lists it, and
    /// also when several do: such a file is a helper bundled with several mods (see <see cref="FindOwners"/>),
    /// and crediting it to one of them would give it that mod's Nexus page, version and update checks.
    /// </summary>
    public InstallRecord? FindOwner(string fullPath) => FindOwners(fullPath) is [var only] ? only : null;

    /// <summary>Every install record that lists a given file; more than one means it's bundled with several mods.</summary>
    public IReadOnlyList<InstallRecord> FindOwners(string fullPath)
    {
        var rel = Path.GetRelativePath(_game.RootPath, ModScanner.IsDisabledName(fullPath)
            ? fullPath[..^GameConstants.DisabledSuffix.Length] : fullPath);
        return _registry.Records.Where(r => r.Files.Any(f => string.Equals(f, rel, StringComparison.OrdinalIgnoreCase))).ToList();
    }
}

/// <summary>Persists install records per game folder under %AppData%\S1MM\installs.</summary>
public sealed class InstallRegistry
{
    private readonly string _path;
    public List<InstallRecord> Records { get; private set; } = new();

    public InstallRegistry(string path)
    {
        _path = path;
        Load();
    }

    public static InstallRegistry ForGame(GameInstall game, string? appDataDir = null)
    {
        var baseDir = appDataDir ?? AppPaths.DataDir;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(game.RootPath.ToLowerInvariant())))[..16];
        return new InstallRegistry(Path.Combine(baseDir, "installs", hash + ".json"));
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
                Records = JsonSerializer.Deserialize<List<InstallRecord>>(File.ReadAllText(_path)) ?? new();
        }
        catch (JsonException) { Records = new(); }
        catch (IOException) { Records = new(); }
        catch (UnauthorizedAccessException) { Records = new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Records, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }
}

public static class AppPaths
{
    /// <summary>%AppData%\S1MM, or the S1MM_DATA_DIR environment variable (handy for testing a fresh profile).</summary>
    public static string DataDir { get; set; } =
        Environment.GetEnvironmentVariable("S1MM_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "S1MM");
    public static string DownloadsDir => Path.Combine(DataDir, "downloads");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string WebViewDataDir => Path.Combine(DataDir, "webview");
    public static string LogFile => Path.Combine(DataDir, "s1mm.log");
}
