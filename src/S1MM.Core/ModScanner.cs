namespace S1MM.Core;

/// <summary>Finds mod assemblies in Mods/, Plugins/ and UserLibs/ and toggles them.</summary>
public static class ModScanner
{
    public static bool IsDisabledName(string fileName) =>
        fileName.EndsWith(".dll" + GameConstants.DisabledSuffix, StringComparison.OrdinalIgnoreCase);

    public static bool IsModFileName(string fileName) =>
        fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || IsDisabledName(fileName);

    public static string StripDisabled(string fileName) =>
        IsDisabledName(fileName) ? fileName[..^GameConstants.DisabledSuffix.Length] : fileName;

    public static List<ModInfo> Scan(GameInstall game)
    {
        var list = new List<ModInfo>();
        foreach (var loc in new[] { ModLocation.Mods, ModLocation.Plugins, ModLocation.UserLibs })
        {
            var dir = game.PathFor(loc);
            if (!Directory.Exists(dir)) continue;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            foreach (var f in files)
                if (IsModFileName(Path.GetFileName(f))) list.Add(Describe(f, loc));

            // Some mods ship inside a sub-folder of Mods/. Only accept real Melon assemblies there
            // so that bundled asset/helper dlls aren't listed as mods.
            if (loc != ModLocation.UserLibs)
            {
                foreach (var sub in SafeDirs(dir))
                foreach (var f in SafeFiles(sub))
                {
                    if (!IsModFileName(Path.GetFileName(f))) continue;
                    var m = Describe(f, loc);
                    if (m.IsMelonMod) list.Add(m);
                }
            }
        }
        return list.OrderBy(m => m.Location).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.EnumerateFiles(dir).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    public static ModInfo Describe(string path, ModLocation loc)
    {
        var fi = new FileInfo(path);
        var meta = MelonInfoReader.Read(path);
        var baseName = Path.GetFileNameWithoutExtension(StripDisabled(fi.Name));
        return new ModInfo
        {
            FilePath = fi.FullName,
            Location = loc,
            Enabled = !IsDisabledName(fi.Name),
            Name = meta.Name ?? meta.AssemblyName ?? baseName,
            Version = meta.Version ?? meta.AssemblyVersion,
            Author = meta.Author,
            DownloadLink = meta.DownloadLink,
            TargetRuntime = meta.TargetRuntime,
            IsMelonMod = meta.IsMelon,
            // a symlink (e.g. deployed by Vortex) has length 0 itself; report its target's size
            SizeBytes = FileLinks.ContentLength(path),
            Modified = fi.Exists ? fi.LastWriteTime : default,
            NexusModId = NexusLinks.TryParseModId(meta.DownloadLink),
        };
    }

    /// <summary>Enable or disable a mod by renaming "X.dll" ⇄ "X.dll.disabled". Returns the new path.</summary>
    public static string SetEnabled(ModInfo mod, bool enabled)
    {
        if (mod.Enabled == enabled && File.Exists(mod.FilePath)) return mod.FilePath;
        var dir = Path.GetDirectoryName(mod.FilePath)!;
        var baseName = mod.BaseFileName;
        var target = Path.Combine(dir, enabled ? baseName : baseName + GameConstants.DisabledSuffix);
        if (File.Exists(target))
            throw new IOException($"Cannot {(enabled ? "enable" : "disable")} '{baseName}': '{Path.GetFileName(target)}' already exists.");
        File.Move(mod.FilePath, target);
        mod.FilePath = target;
        mod.Enabled = enabled;
        return target;
    }

    /// <summary>Returns names of mods whose runtime doesn't match the game's.</summary>
    public static bool IsRuntimeMismatch(ModInfo mod, GameRuntime game) =>
        game != GameRuntime.Unknown && mod.TargetRuntime is "IL2CPP" or "Mono" &&
        !string.Equals(mod.TargetRuntime, game.ToString(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Like <see cref="IsRuntimeMismatch(ModInfo, GameRuntime)"/>, but ignores mods that ship both
    /// runtime builds plus a loader plugin that picks the right one (e.g. S1API + S1APILoader).
    /// </summary>
    public static bool IsRuntimeMismatch(ModInfo mod, GameRuntime game, IReadOnlyCollection<ModInfo> allMods) =>
        IsRuntimeMismatch(mod, game) &&
        !IsLoaderManagedVariant(mod.FileName,
            allMods.Where(m => m.Location == ModLocation.Plugins).Select(m => m.FileName),
            allMods.Where(m => m.Location == mod.Location && !ReferenceEquals(m, mod)).Select(m => m.FileName),
            game);

    private static readonly string[] RuntimeTokens = { ".Mono.", ".Il2Cpp." };

    /// <summary>"S1API" for "S1API.Mono.MelonLoader.dll"; null when the name has no runtime token.</summary>
    public static string? RuntimeVariantPrefix(string fileName)
    {
        var n = StripDisabled(fileName);
        foreach (var token in RuntimeTokens)
        {
            int idx = n.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return n[..idx];
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="modFileName"/> is one runtime build of a mod whose enabled loader plugin
    /// ("&lt;prefix&gt;Loader*.dll") and enabled build for <paramref name="game"/> are both present.
    /// </summary>
    public static bool IsLoaderManagedVariant(string modFileName, IEnumerable<string> pluginFileNames,
        IEnumerable<string> siblingFileNames, GameRuntime game)
    {
        if (game == GameRuntime.Unknown) return false;
        var prefix = RuntimeVariantPrefix(modFileName);
        if (prefix == null) return false;

        bool hasLoader = pluginFileNames.Any(p =>
            !IsDisabledName(p) &&
            p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            p.Contains("Loader", StringComparison.OrdinalIgnoreCase));
        if (!hasLoader) return false;

        var wanted = prefix + (game == GameRuntime.IL2CPP ? ".Il2Cpp." : ".Mono.");
        return siblingFileNames.Any(s => !IsDisabledName(s) && s.StartsWith(wanted, StringComparison.OrdinalIgnoreCase));
    }
}
