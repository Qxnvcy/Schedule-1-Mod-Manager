using System.Text;

namespace S1MM.Core;

/// <summary>
/// Writes game files without writing through links. Other mod managers (Vortex) deploy mods as symbolic links
/// or hard links to their own staging folder; File.Copy over such a link overwrites the file it points to,
/// which silently changes that manager's copy of a different mod. Here every write goes to a temporary file
/// next to the target and is then renamed over it, which replaces the link itself (or the hard-linked name)
/// and leaves the file it pointed to untouched.
/// </summary>
public static class LinkSafeFile
{
    /// <summary>Where a symbolic link (or junction) at <paramref name="path"/> points, as stored in the link; null when it isn't one.</summary>
    public static string? LinkTargetOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LinkTarget : null; // Exists is true for a broken link too: it looks at the link, not its target
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Where a folder symbolic link or junction at <paramref name="path"/> points; null when it isn't one.</summary>
    public static string? FolderLinkTargetOf(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            return di.Exists ? di.LinkTarget : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The first folder below <paramref name="root"/> on the way to <paramref name="path"/> that is a symbolic link
    /// or junction, or null when there is none. The root itself and the folders above it are not checked.
    /// </summary>
    public static string? FindLinkedFolder(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        while (dir != null && dir.Length > rootFull.Length &&
               dir.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            if (FolderLinkTargetOf(dir) != null) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>
    /// Makes <paramref name="target"/> a real file holding what <paramref name="writeTemp"/> writes to the path it is given.
    /// Returns where <paramref name="target"/> pointed when it was a symbolic link (now replaced), otherwise null.
    /// </summary>
    public static string? Replace(string target, Action<string> writeTemp)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.s1mm-tmp");
        try
        {
            writeTemp(tmp);
            var link = LinkTargetOf(target);
            // A rename replaces the directory entry: a link at target is swapped for the new file, not followed.
            File.Move(tmp, target, overwrite: true);
            return link;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Copies <paramref name="source"/> (read through, if it is a link) to <paramref name="target"/> without writing through a link there.</summary>
    public static string? Copy(string source, string target) => Replace(target, tmp => File.Copy(source, tmp));

    public static string? WriteAllText(string target, string text, Encoding encoding) =>
        Replace(target, tmp => File.WriteAllText(tmp, text, encoding));

    /// <summary>"Replaced link Mods\X.dll (pointed to ...)" for the log.</summary>
    public static string DescribeReplaced(string shownPath, string linkTarget) =>
        $"Replaced link {shownPath} (pointed to {linkTarget}) with a real file; the file it pointed to was left unchanged.";
}
