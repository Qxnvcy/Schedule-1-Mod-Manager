namespace S1MM.Tests;

/// <summary>
/// A test that needs to create symbolic links. Skipped, with the reason, when this process can't (Windows only
/// allows it with Developer Mode on or when elevated). Named apart from the SymlinkFact of the mod pack tests so the
/// two can live in one project.
/// </summary>
public sealed class SymlinkTestFactAttribute : FactAttribute
{
    public SymlinkTestFactAttribute()
    {
        if (Symlinks.Unavailable is { } reason) Skip = reason;
    }
}

public static class Symlinks
{
    private static readonly Lazy<string?> Probe = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "S1MM.Tests", "symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), target);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"This process can't create symbolic links (turn on Windows Developer Mode or run elevated): {e.Message}";
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    });

    /// <summary>Why symbolic links can't be made here, or null when they can.</summary>
    public static string? Unavailable => Probe.Value;

    /// <summary>Makes a directory junction, which needs no special rights (unlike a directory symbolic link).</summary>
    public static void CreateJunction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException($"mklink /J failed: {err}");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    public static void CreateHardLink(string link, string target)
    {
        if (!CreateHardLink(link, target, IntPtr.Zero))
            throw new IOException($"CreateHardLink failed: error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
    }
}
