namespace S1MM.Core;

public static class VersionUtil
{
    /// <summary>True when <paramref name="remote"/> is a strictly newer version than <paramref name="local"/>.</summary>
    public static bool IsNewer(string? remote, string? local)
    {
        if (string.IsNullOrWhiteSpace(remote)) return false;
        if (string.IsNullOrWhiteSpace(local)) return false;
        if (TryParse(remote, out var r) && TryParse(local, out var l)) return r > l;
        return !string.Equals(remote.Trim().TrimStart('v', 'V'), local.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compares two versions (&lt;0, 0, &gt;0 like <see cref="IComparable.CompareTo"/>). Null when either is
    /// missing or not a number version, so the caller can't mistake "unknown" for "older".
    /// </summary>
    public static int? Compare(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return null;
        return TryParse(a, out var x) && TryParse(b, out var y) ? x.CompareTo(y) : null;
    }

    private static bool TryParse(string s, out Version v)
    {
        s = s.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s[..cut];
        if (!s.Contains('.')) s += ".0";
        if (!Version.TryParse(s, out var parsed)) { v = null!; return false; }
        // Normalise missing components to 0 so "1.0" == "1.0.0" == "1.0.0.0"
        // (System.Version treats an absent component as -1, which makes "1.0.0" > "1.0").
        v = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }
}
