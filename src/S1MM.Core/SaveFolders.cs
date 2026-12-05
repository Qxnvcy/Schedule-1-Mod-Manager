using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace S1MM.Core;

/// <summary>Turns any text (a profile or modpack name) into something Windows accepts as a file name.</summary>
public static class FileNames
{
    public static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        return cleaned.Length == 0 ? "untitled" : cleaned;
    }
}

/// <summary>
/// Schedule I's save folder (…\LocalLow\TVGS\Schedule I\Saves\&lt;SteamID64&gt;\SaveGame_N) and the file
/// operations that give each profile its own saves: moving them in and out, backups and copying one slot.
/// </summary>
public static class SaveFolders
{
    /// <summary>The game's Saves folder, or the S1MM_SAVES_DIR environment variable (handy for testing).</summary>
    public static string SavesDir { get; set; } =
        Environment.GetEnvironmentVariable("S1MM_SAVES_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(LocalLowPath(), "TVGS", "Schedule I", "Saves");

    /// <summary>Zip backups of the Saves folder, made before every profile switch.</summary>
    public static string BackupsDir => Path.Combine(AppPaths.DataDir, "save-backups");

    private static readonly Regex SlotName = new(@"^SaveGame_(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Moves everything inside <paramref name="from"/> into <paramref name="to"/> (created if needed).
    /// Never overwrites: if any entry already exists in the target, throws <see cref="IOException"/> before moving anything.
    /// A missing or empty source does nothing.
    /// </summary>
    public static void MoveContents(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        var entries = Directory.EnumerateFileSystemEntries(from)
            .OrderBy(e => Path.GetFileName(e), StringComparer.Ordinal)
            .ToList();
        if (entries.Count == 0) return;

        foreach (var entry in entries)
        {
            var dest = Path.Combine(to, Path.GetFileName(entry));
            if (File.Exists(dest) || Directory.Exists(dest))
                throw new IOException($"'{dest}' already exists, so no saves were moved.");
        }

        Directory.CreateDirectory(to);
        bool sameVolume = SameVolume(from, to);
        foreach (var entry in entries)
        {
            var dest = Path.Combine(to, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                if (sameVolume) Directory.Move(entry, dest);
                else MoveDirectoryAcrossVolumes(entry, dest);
            }
            else
            {
                File.Move(entry, dest); // copies and deletes when the volumes differ
            }
        }
    }

    /// <summary>
    /// Zips the whole Saves folder into <paramref name="backupsDir"/> and keeps only the newest <paramref name="keep"/> zips there.
    /// Returns the zip's path, or null when there is nothing to back up.
    /// </summary>
    public static string? Backup(string savesDir, string backupsDir, string label, int keep = 20)
    {
        if (!Directory.Exists(savesDir)) return null;
        var files = Directory.EnumerateFiles(savesDir, "*", SearchOption.AllDirectories).ToList();
        if (files.Count == 0) return null;

        Directory.CreateDirectory(backupsDir);
        var stem = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + FileNames.Safe(label);
        var path = Path.Combine(backupsDir, stem + ".zip");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(backupsDir, $"{stem}-{n}.zip");

        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var file in files)
                zip.CreateEntryFromFile(file, Path.GetRelativePath(savesDir, file).Replace('\\', '/'), CompressionLevel.Optimal);
        }
        File.Move(tmp, path);

        // Names start with the timestamp, so name order is age order.
        foreach (var old in Directory.GetFiles(backupsDir, "*.zip").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).Skip(keep))
        {
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* try again next time */ }
        }
        return path;
    }

    /// <summary>Save slots ("7656\SaveGame_1") relative to <paramref name="savesDir"/>, by SteamID then slot number.</summary>
    public static IReadOnlyList<string> ListSlots(string savesDir)
    {
        if (!Directory.Exists(savesDir)) return Array.Empty<string>();
        var slots = new List<(string steamId, int number, string rel)>();
        foreach (var steamDir in Directory.EnumerateDirectories(savesDir))
        foreach (var slotDir in Directory.EnumerateDirectories(steamDir))
        {
            var match = SlotName.Match(Path.GetFileName(slotDir));
            if (!match.Success) continue;
            int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            slots.Add((Path.GetFileName(steamDir), number, Path.GetRelativePath(savesDir, slotDir)));
        }
        return slots
            .OrderBy(s => s.steamId, StringComparer.Ordinal)
            .ThenBy(s => s.number)
            .Select(s => s.rel)
            .ToList();
    }

    public static int CountSaves(string savesDir) => ListSlots(savesDir).Count;

    /// <summary>
    /// Copies one save slot into the first free SaveGame_N (N = 1…<paramref name="maxSlots"/>) under the same SteamID
    /// folder of <paramref name="toSavesDir"/>. Returns the new slot's path, or null when every slot is taken.
    /// </summary>
    public static string? CopySlot(string fromSavesDir, string slotRelative, string toSavesDir, int maxSlots = 5)
    {
        var source = Path.Combine(fromSavesDir, slotRelative);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Save not found: {source}");
        var steamId = Path.GetDirectoryName(slotRelative);
        if (string.IsNullOrEmpty(steamId)) throw new ArgumentException($"Not a save slot: {slotRelative}", nameof(slotRelative));

        for (int i = 1; i <= maxSlots; i++)
        {
            var dest = Path.Combine(toSavesDir, steamId, "SaveGame_" + i.ToString(CultureInfo.InvariantCulture));
            if (Directory.Exists(dest) || File.Exists(dest)) continue;
            CopyDirectory(source, dest);
            return dest;
        }
        return null;
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(dest, Path.GetRelativePath(source, file)));
    }

    /// <summary>Copy, check the copy, then delete the original (Directory.Move can't cross drives).</summary>
    private static void MoveDirectoryAcrossVolumes(string source, string dest)
    {
        CopyDirectory(source, dest);
        static (int count, long bytes) Measure(string dir)
        {
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
            return (files.Count, files.Sum(f => f.Length));
        }
        if (Measure(source) != Measure(dest))
        {
            try { Directory.Delete(dest, true); } catch { /* best effort */ }
            throw new IOException($"Copying '{source}' to '{dest}' didn't produce the same files, so it was left where it was.");
        }
        Directory.Delete(source, true);
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static readonly Guid LocalAppDataLow = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    /// <summary>%USERPROFILE%\AppData\LocalLow (Unity games keep their saves there).</summary>
    internal static string LocalLowPath()
    {
        try
        {
            int hr = SHGetKnownFolderPath(LocalAppDataLow, 0, IntPtr.Zero, out var ptr);
            try
            {
                if (hr == 0 && Marshal.PtrToStringUni(ptr) is { Length: > 0 } path) return path;
            }
            finally
            {
                if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
    }
}
