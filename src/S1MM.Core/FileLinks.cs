namespace S1MM.Core;

/// <summary>
/// File checks that look through symbolic links. Other mod managers (Vortex) deploy mods as symlinks, and
/// <see cref="File.Exists"/> / <see cref="FileInfo.Length"/> describe the link itself: a link whose target is
/// gone still "exists", and every link has length 0. Opening the file follows the link, so the two disagree.
/// </summary>
internal static class FileLinks
{
    public const string NotFound = "file not found";

    /// <summary>
    /// The full path of the file whose content <paramref name="path"/> gives (the final link target for a
    /// symlink, else the path itself), or null when there is no such file. <paramref name="problem"/> says why.
    /// </summary>
    public static string? ResolveContent(string path, out string? problem)
    {
        problem = null;
        FileInfo fi;
        try { fi = new FileInfo(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = e.Message;
            return null;
        }
        if (!fi.Exists) { problem = NotFound; return null; }
        if (fi.LinkTarget == null) return fi.FullName;
        try
        {
            var target = fi.ResolveLinkTarget(returnFinalTarget: true);
            if (target is FileInfo { Exists: true }) return target.FullName;
            problem = $"broken link: its target '{target?.FullName ?? fi.LinkTarget}' is missing";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = $"unreadable link: {e.Message}";
        }
        return null;
    }

    /// <summary>The size of the content behind <paramref name="path"/> (the link target's size for a symlink), or 0.</summary>
    public static long ContentLength(string path)
    {
        var resolved = ResolveContent(path, out _);
        if (resolved == null) return 0;
        try { return new FileInfo(resolved).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }
}
