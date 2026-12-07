using System.Text;
using System.Text.Json;

namespace S1MM.Core;

/// <summary>One key/value line in a MelonPreferences (TOML) or INI file.</summary>
public sealed class ConfigEntry
{
    public string Category { get; set; } = "";
    public string Key { get; set; } = "";
    /// <summary>Raw value text as it appears in the file (strings keep their quotes).</summary>
    public string RawValue { get; set; } = "";
    public string? Comment { get; set; }
    internal int LineIndex { get; set; }

    public bool IsBool => RawValue is "true" or "false";
    public bool IsQuotedString => RawValue.Length >= 2 && RawValue[0] == '"' && RawValue[^1] == '"';
    /// <summary>TOML literal string ('...'): no escapes.</summary>
    internal bool IsLiteralString => RawValue.Length >= 2 && RawValue[0] == '\'' && RawValue[^1] == '\'';

    /// <summary>Value shown to the user: strings are unquoted.</summary>
    public string DisplayValue
    {
        get => IsQuotedString ? UnescapeToml(RawValue[1..^1])
            : IsLiteralString ? RawValue[1..^1]
            : RawValue;
    }

    /// <summary>Decodes TOML basic-string escapes (\" \\ \n \t \r \b \f \uXXXX \UXXXXXXXX) in one left-to-right pass.</summary>
    internal static string UnescapeToml(string s)
    {
        if (s.IndexOf('\\') < 0) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
            char n = s[++i];
            switch (n)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u' or 'U':
                    int len = n == 'u' ? 4 : 8;
                    if (s.Length - (i + 1) >= len &&
                        int.TryParse(s.AsSpan(i + 1, len), System.Globalization.NumberStyles.AllowHexSpecifier,
                            System.Globalization.CultureInfo.InvariantCulture, out var cp) &&
                        cp is >= 0 and <= 0x10FFFF && cp is < 0xD800 or > 0xDFFF)
                    {
                        sb.Append(char.ConvertFromUtf32(cp));
                        i += len;
                    }
                    else sb.Append('\\').Append(n);
                    break;
                default: sb.Append('\\').Append(n); break;
            }
        }
        return sb.ToString();
    }

    internal static string EscapeToml(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (char.IsControl(c)) sb.Append($"\\u{(int)c:X4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// A line-preserving document for MelonPreferences .cfg / .toml and .ini files.
/// Edits only rewrite the value portion of changed lines so comments and layout survive.
/// </summary>
public sealed class KeyValueDocument
{
    private readonly List<string> _lines;
    public List<ConfigEntry> Entries { get; } = new();
    public ConfigFormat Format { get; }
    public string NewLine { get; }

    private KeyValueDocument(List<string> lines, ConfigFormat format, string newLine)
    {
        _lines = lines;
        Format = format;
        NewLine = newLine;
        Parse();
    }

    public static KeyValueDocument Load(string text, ConfigFormat format)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        return new KeyValueDocument(lines, format, nl);
    }

    private void Parse()
    {
        Entries.Clear();
        string category = "";
        string? pendingComment = null;
        char commentChar = Format == ConfigFormat.Ini ? ';' : '#';
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i].Trim();
            if (line.Length == 0) { pendingComment = null; continue; }
            if (line[0] == '#' || line[0] == ';')
            {
                var c = line.TrimStart('#', ';').Trim();
                pendingComment = pendingComment == null ? c : pendingComment + " " + c;
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                category = line.Trim('[', ']').Trim().Trim('"');
                pendingComment = null;
                continue;
            }
            int eq = FindAssignment(line);
            if (eq <= 0) { pendingComment = null; continue; }
            var key = line[..eq].Trim().Trim('"');
            var value = StripTrailingComment(line[(eq + 1)..].Trim(), commentChar);
            if (Format == ConfigFormat.MelonPreferences && SpansMultipleLines(value, ref i))
            {
                // Multi-line arrays / strings can't be edited line-by-line safely; leave them to the raw editor.
                pendingComment = null;
                continue;
            }
            Entries.Add(new ConfigEntry
            {
                Category = category,
                Key = key,
                RawValue = value,
                Comment = pendingComment,
                LineIndex = i,
            });
            pendingComment = null;
        }
    }

    /// <summary>
    /// True when a TOML value continues on later lines (multi-line string or unclosed array/inline table).
    /// Advances <paramref name="i"/> to the value's last line.
    /// </summary>
    private bool SpansMultipleLines(string value, ref int i)
    {
        foreach (var delim in new[] { "\"\"\"", "'''" })
        {
            if (!value.StartsWith(delim)) continue;
            if (value.Length >= 6 && value.IndexOf(delim, 3, StringComparison.Ordinal) >= 0) return false;
            while (++i < _lines.Count && !_lines[i].Contains(delim)) { }
            return true;
        }
        if (value.Length == 0 || (value[0] != '[' && value[0] != '{')) return false;
        int depth = BracketDepth(value);
        if (depth <= 0) return false;
        while (depth > 0 && ++i < _lines.Count)
            depth += BracketDepth(StripTrailingComment(_lines[i].Trim(), '#'));
        return true;
    }

    private static int BracketDepth(string s)
    {
        int depth = 0;
        char quote = '\0';
        for (int k = 0; k < s.Length; k++)
        {
            char c = s[k];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"') { k++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
        }
        return depth;
    }

    private static int FindAssignment(string line)
    {
        bool inQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuote = !inQuote;
            else if (line[i] == '=' && !inQuote) return i;
        }
        return -1;
    }

    internal static string StripTrailingComment(string value, char commentChar)
    {
        bool inQuote = false;
        int depth = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inQuote && c == '\\') { i++; continue; } // skip the escaped character (handles \\ and \")
            if (c == '"') inQuote = !inQuote;
            else if (!inQuote && (c == '[' || c == '{')) depth++;
            else if (!inQuote && (c == ']' || c == '}')) depth--;
            else if (!inQuote && depth <= 0 && c == commentChar) return value[..i].TrimEnd();
        }
        return value;
    }

    /// <summary>
    /// Sets an entry from user text. For TOML, strings get re-quoted when the original was quoted
    /// (or the new text isn't a valid bare TOML value).
    /// </summary>
    public void SetValue(ConfigEntry entry, string userText)
    {
        string raw;
        if (Format == ConfigFormat.MelonPreferences)
        {
            if (entry.IsQuotedString || entry.IsLiteralString || !LooksLikeBareTomlValue(userText))
                raw = "\"" + ConfigEntry.EscapeToml(userText) + "\"";
            else
            {
                raw = userText.Trim();
                // Keep floats floats: MelonPreferences rejects (and resets) a float entry written as "5".
                if (IsTomlFloat(entry.RawValue) && IsTomlInteger(raw)) raw += ".0";
            }
        }
        else raw = userText;

        var original = _lines[entry.LineIndex];
        int eq = FindAssignment(original);
        if (eq < 0) throw new InvalidOperationException("Line no longer contains an assignment.");
        char commentChar = Format == ConfigFormat.Ini ? ';' : '#';
        var afterEq = original[(eq + 1)..];
        var oldValue = StripTrailingComment(afterEq.Trim(), commentChar);
        var trailing = afterEq.Trim().Length > oldValue.Length ? " " + afterEq.Trim()[oldValue.Length..].TrimStart() : "";
        var keyPart = original[..eq].TrimEnd();
        _lines[entry.LineIndex] = $"{keyPart} = {raw}{trailing}";
        entry.RawValue = raw;
    }

    internal static bool LooksLikeBareTomlValue(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return false;
        if (s is "true" or "false") return true;
        if (s.StartsWith('[') && s.EndsWith(']')) return true;
        if (s.StartsWith('{') && s.EndsWith('}')) return true;
        if (s.StartsWith('"') && s.EndsWith('"') && s.Length >= 2) return true;
        // TOML numbers only: .NET would also accept "Infinity", "NaN", ".5", "1." which TOML rejects.
        return IsTomlInteger(s) || IsTomlFloat(s);
    }

    private static readonly System.Text.RegularExpressions.Regex TomlInt = new(
        @"^([+-]?(0|[1-9](_?\d)*)|0x[0-9A-Fa-f](_?[0-9A-Fa-f])*|0o[0-7](_?[0-7])*|0b[01](_?[01])*)$");
    private static readonly System.Text.RegularExpressions.Regex TomlFloat = new(
        @"^([+-]?(0|[1-9](_?\d)*)((\.\d(_?\d)*)([eE][+-]?\d(_?\d)*)?|[eE][+-]?\d(_?\d)*)|[+-]?(inf|nan))$");

    internal static bool IsTomlInteger(string s) => TomlInt.IsMatch(s.Trim());
    internal static bool IsTomlFloat(string s) => TomlFloat.IsMatch(s.Trim());

    public override string ToString() => string.Join(NewLine, _lines);
}

/// <summary>Finds and edits mod configuration files under UserData/.</summary>
public static class ConfigService
{
    private static readonly string[] IgnoredDirs = { "MelonLoader", "Il2CppAssemblyGenerator", "Logs", "Cache" };

    public static ConfigFormat DetectFormat(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cfg" or ".toml" => ConfigFormat.MelonPreferences,
            ".json" or ".jsonc" => ConfigFormat.Json,
            ".ini" => ConfigFormat.Ini,
            _ => ConfigFormat.Text,
        };
    }

    public static bool IsConfigExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".cfg" or ".toml" or ".json" or ".jsonc" or ".ini" or ".xml" or ".yaml" or ".yml" or ".txt";

    /// <summary>Lists config files in UserData (recursive, skipping loader internals and big files).</summary>
    public static List<ConfigFileInfo> Scan(GameInstall game, long maxBytes = 2 * 1024 * 1024)
    {
        var result = new List<ConfigFileInfo>();
        var root = game.UserDataPath;
        if (!Directory.Exists(root)) return result;
        var stack = new Stack<(string dir, int depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            IEnumerable<string> files, dirs;
            try
            {
                files = Directory.EnumerateFiles(dir).ToList();
                dirs = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            foreach (var f in files)
            {
                if (!IsConfigExtension(f)) continue;
                var name = Path.GetFileName(f);
                if (name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                // .txt files in UserData are usually logs; only keep obvious settings files.
                if (Path.GetExtension(f).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("config", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("setting", StringComparison.OrdinalIgnoreCase)) continue;
                var fi = new FileInfo(f);
                long length;
                try { length = fi.Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; } // vanished / locked
                if (length > maxBytes) continue;
                result.Add(new ConfigFileInfo
                {
                    FilePath = fi.FullName,
                    RelativePath = Path.GetRelativePath(root, fi.FullName),
                    Format = DetectFormat(f),
                    SizeBytes = fi.Length,
                    Modified = fi.LastWriteTime,
                });
            }
            if (depth < 4)
                foreach (var d in dirs)
                    if (!IgnoredDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                        stack.Push((d, depth + 1));
        }
        return result.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Normalises a name for fuzzy matching: lowercase alphanumerics only.</summary>
    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Links configs to mods by comparing normalised names of the file, its folder,
    /// and (for MelonPreferences) its categories against mod name / assembly file name.
    /// </summary>
    private static readonly string[] LoaderConfigNames = { "Loader", "MelonPreferences", "MelonStartScreen", "MelonLoader" };

    /// <summary>
    /// Partial-name score: the shorter name must be a prefix of the longer one, or make up at least
    /// half of it, so generic words like "loader" don't match "S1API.Mono.MelonLoader".
    /// </summary>
    internal static int SubstringScore(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (shorter.Length < 4 || !longer.Contains(shorter)) return 0;
        bool prefix = longer.StartsWith(shorter, StringComparison.Ordinal);
        return prefix || shorter.Length * 2 >= longer.Length ? shorter.Length : 0;
    }

    public static void LinkConfigsToMods(IList<ModInfo> mods, IList<ConfigFileInfo> configs)
    {
        foreach (var m in mods) m.RelatedConfigs.Clear();
        var keys = mods.Select(m => (mod: m, keys: new[]
            {
                Normalize(m.Name),
                Normalize(Path.GetFileNameWithoutExtension(m.BaseFileName)),
            }.Where(k => k.Length >= 3).Distinct().ToArray())).ToList();

        foreach (var cfg in configs)
        {
            // MelonLoader's own settings files never belong to a mod.
            if (cfg.RelativePath.IndexOfAny(new[] { '\\', '/' }) < 0 &&
                LoaderConfigNames.Contains(Path.GetFileNameWithoutExtension(cfg.FilePath), StringComparer.OrdinalIgnoreCase))
                continue;
            var candidates = new List<string>
            {
                Normalize(Path.GetFileNameWithoutExtension(cfg.FilePath)),
            };
            var parts = cfg.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Length > 1) candidates.Add(Normalize(parts[0]));
            candidates.RemoveAll(c => c.Length < 3);

            ModInfo? best = null;
            int bestScore = 0;
            foreach (var (mod, mk) in keys)
            foreach (var k in mk)
            foreach (var c in candidates)
            {
                int score = c == k ? 100 : SubstringScore(c, k);
                if (score > bestScore) { bestScore = score; best = mod; }
            }
            if (best != null && bestScore >= 4)
            {
                cfg.OwnerModName = best.Name;
                best.RelatedConfigs.Add(cfg.FilePath);
            }
        }
    }

    public static string ReadText(string path) => File.ReadAllText(path);

    /// <summary>Validates content for the format. Returns null when OK, otherwise an error message.</summary>
    public static string? Validate(string text, ConfigFormat format)
    {
        if (format != ConfigFormat.Json) return null;
        try
        {
            using var _ = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return null;
        }
        catch (JsonException e) { return e.Message; }
    }

    /// <summary>
    /// Writes the file atomically, keeping a one-deep ".bak" backup of the previous content. A config that is a link
    /// (deployed by another mod manager) is replaced with a real file rather than edited through; the message for the
    /// log is returned. With <paramref name="gameRoot"/>, refuses to write into a folder that is itself a link.
    /// </summary>
    public static string? Save(string path, string text, string? gameRoot = null)
    {
        RefuseLinkedFolder(path, gameRoot);
        var bak = path + ".bak";
        if (File.Exists(path)) LinkSafeFile.Copy(path, bak); // reads through a link, so the backup holds what the mod saw
        var link = LinkSafeFile.WriteAllText(path, text, new UTF8Encoding(false));
        return link == null ? null : LinkSafeFile.DescribeReplaced(path, link);
    }

    public static bool RestoreBackup(string path, string? gameRoot = null)
    {
        var bak = path + ".bak";
        if (!File.Exists(bak)) return false;
        RefuseLinkedFolder(path, gameRoot);
        LinkSafeFile.Copy(bak, path);
        return true;
    }

    private static void RefuseLinkedFolder(string path, string? gameRoot)
    {
        if (gameRoot != null && LinkSafeFile.FindLinkedFolder(gameRoot, path) is { } folder)
            throw new IOException($"'{folder}' is a link to {LinkSafeFile.FolderLinkTargetOf(folder)} (probably deployed by another mod manager " +
                                  "such as Vortex), so saving here would change that manager's files. Edit the config there instead.");
    }

    public static string PrettyJson(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }
}
