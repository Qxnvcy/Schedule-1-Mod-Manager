using S1MM.Core;

namespace S1MM.Tests;

public class KeyValueDocumentTests
{
    private const string Toml =
        "# Top comment\n" +
        "[MoreGuns]\n" +
        "# Enables the mod\n" +
        "# second line\n" +
        "Enabled = true\n" +
        "Damage = 1.5\n" +
        "Name = \"Big \\\"Gun\\\"\"\n" +
        "Tags = [ \"a\", \"b#c\" ]\n" +
        "Count = 3 # inline comment\n" +
        "Path = \"C:\\\\Games\" # where\n" +
        "Hash = \"#notacomment\"\n" +
        "\n" +
        "[\"Other Category\"]\n" +
        "Speed=10\n";

    private static ConfigEntry E(KeyValueDocument d, string key) => d.Entries.Single(e => e.Key == key);

    [Fact]
    public void Parses_melonpreferences_toml()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);

        Assert.Equal(new[] { "Enabled", "Damage", "Name", "Tags", "Count", "Path", "Hash", "Speed" }, d.Entries.Select(e => e.Key));
        Assert.All(d.Entries.Take(7), e => Assert.Equal("MoreGuns", e.Category));
        Assert.Equal("Other Category", E(d, "Speed").Category);

        var enabled = E(d, "Enabled");
        Assert.True(enabled.IsBool);
        Assert.Equal("Enables the mod second line", enabled.Comment);
        Assert.Null(E(d, "Damage").Comment);

        Assert.Equal("1.5", E(d, "Damage").RawValue);
        var name = E(d, "Name");
        Assert.True(name.IsQuotedString);
        Assert.Equal("Big \"Gun\"", name.DisplayValue);
        Assert.Equal("[ \"a\", \"b#c\" ]", E(d, "Tags").RawValue);
        Assert.Equal("3", E(d, "Count").RawValue);
        Assert.Equal("\"C:\\\\Games\"", E(d, "Path").RawValue);
        Assert.Equal(@"C:\Games", E(d, "Path").DisplayValue);
        Assert.Equal("#notacomment", E(d, "Hash").DisplayValue);
        Assert.Equal("10", E(d, "Speed").RawValue);
    }

    [Fact]
    public void Unchanged_document_round_trips_exactly()
    {
        Assert.Equal(Toml, KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences).ToString());
        var crlf = Toml.Replace("\n", "\r\n");
        var d = KeyValueDocument.Load(crlf, ConfigFormat.MelonPreferences);
        Assert.Equal("\r\n", d.NewLine);
        Assert.Equal(crlf, d.ToString());
    }

    private static void AssertOnlyLineChanged(string before, string after, int changedLine, string nl = "\n")
    {
        var a = before.Split(nl);
        var b = after.Split(nl);
        Assert.Equal(a.Length, b.Length);
        for (int i = 0; i < a.Length; i++)
            if (i != changedLine) Assert.Equal(a[i], b[i]);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void SetValue_preserves_other_lines_and_trailing_comment(string nl)
    {
        var text = Toml.Replace("\n", nl);
        var d = KeyValueDocument.Load(text, ConfigFormat.MelonPreferences);
        var count = E(d, "Count");
        d.SetValue(count, "42");
        var after = d.ToString();
        AssertOnlyLineChanged(text, after, 8, nl);
        Assert.Equal("Count = 42 # inline comment", after.Split(nl)[8]);
        Assert.Equal("42", count.RawValue);

        var re = KeyValueDocument.Load(after, ConfigFormat.MelonPreferences);
        Assert.Equal("42", E(re, "Count").RawValue);
    }

    [Fact]
    public void SetValue_string_stays_quoted_and_escaped()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Name"), "He said \"hi\" \\o/");
        var after = d.ToString();
        AssertOnlyLineChanged(Toml, after, 6);
        Assert.Equal("Name = \"He said \\\"hi\\\" \\\\o/\"", after.Split('\n')[6]);

        var re = KeyValueDocument.Load(after, ConfigFormat.MelonPreferences);
        Assert.Equal("He said \"hi\" \\o/", E(re, "Name").DisplayValue);
    }

    [Fact]
    public void SetValue_numeric_text_into_string_stays_quoted()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Name"), "123");
        Assert.Equal("\"123\"", E(d, "Name").RawValue);
        d.SetValue(E(d, "Hash"), "true");
        Assert.Equal("\"true\"", E(d, "Hash").RawValue);
    }

    [Fact]
    public void SetValue_bools_and_numbers_stay_bare()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Enabled"), "false");
        d.SetValue(E(d, "Damage"), " 2.75 ");
        d.SetValue(E(d, "Speed"), "-3");
        var lines = d.ToString().Split('\n');
        Assert.Equal("Enabled = false", lines[4]);
        Assert.Equal("Damage = 2.75", lines[5]);
        Assert.Equal("Speed = -3", lines[13]);
    }

    [Fact]
    public void SetValue_invalid_bare_text_on_number_gets_quoted()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Damage"), "lots");
        Assert.Equal("\"lots\"", E(d, "Damage").RawValue);
    }

    [Fact]
    public void SetValue_array_stays_bare()
    {
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Tags"), "[ \"x\" ]");
        Assert.Equal("Tags = [ \"x\" ]", d.ToString().Split('\n')[7]);
    }

    [Fact]
    public void SetValue_string_ending_in_backslash_with_trailing_comment_round_trips()
    {
        // A Windows path ending in '\' is escaped as "...\\" — the closing quote must still be recognised.
        var d = KeyValueDocument.Load(Toml, ConfigFormat.MelonPreferences);
        d.SetValue(E(d, "Path"), @"C:\Games\");
        var after = d.ToString();
        Assert.Equal("Path = \"C:\\\\Games\\\\\" # where", after.Split('\n')[9]);

        var re = KeyValueDocument.Load(after, ConfigFormat.MelonPreferences);
        var path = E(re, "Path");
        Assert.True(path.IsQuotedString, $"RawValue was: {path.RawValue}");
        Assert.Equal(@"C:\Games\", path.DisplayValue);
    }

    [Fact]
    public void Ini_parsing_and_editing()
    {
        const string ini = "; a comment\n[General]\n; volume level\nvolume=5 ; trailing\nname=Bob\ncolor=#fff\n\n[Other]\nkey = value\n";
        var d = KeyValueDocument.Load(ini, ConfigFormat.Ini);

        Assert.Equal(new[] { "volume", "name", "color", "key" }, d.Entries.Select(e => e.Key));
        Assert.Equal("5", E(d, "volume").RawValue);
        Assert.Equal("volume level", E(d, "volume").Comment);
        Assert.Equal("#fff", E(d, "color").RawValue);
        Assert.Equal("Other", E(d, "key").Category);

        d.SetValue(E(d, "name"), "Alice Smith");
        d.SetValue(E(d, "volume"), "7");
        var after = d.ToString();
        var lines = after.Split('\n');
        Assert.Equal("name = Alice Smith", lines[4]);
        Assert.Equal("volume = 7 ; trailing", lines[3]);
        foreach (var i in new[] { 0, 1, 2, 5, 6, 7, 8, 9 })
            Assert.Equal(ini.Split('\n')[i], lines[i]);
    }

    [Fact]
    public void Lines_without_assignment_are_ignored()
    {
        var d = KeyValueDocument.Load("[A]\njust text\n= novalue\nk = v\n", ConfigFormat.MelonPreferences);
        var e = Assert.Single(d.Entries);
        Assert.Equal("k", e.Key);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("12", true)]
    [InlineData("1_000", true)]
    [InlineData("-1.5e3", true)]
    [InlineData("[1, 2]", true)]
    [InlineData("{ a = 1 }", true)]
    [InlineData("\"q\"", true)]
    [InlineData("hello", false)]
    [InlineData("", false)]
    [InlineData("True", false)]
    public void LooksLikeBareTomlValue(string s, bool expected) =>
        Assert.Equal(expected, KeyValueDocument.LooksLikeBareTomlValue(s));
}

public class ConfigServiceTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    [Theory]
    [InlineData("a.cfg", ConfigFormat.MelonPreferences)]
    [InlineData("a.TOML", ConfigFormat.MelonPreferences)]
    [InlineData("a.json", ConfigFormat.Json)]
    [InlineData("a.jsonc", ConfigFormat.Json)]
    [InlineData("a.ini", ConfigFormat.Ini)]
    [InlineData("a.xml", ConfigFormat.Text)]
    public void DetectFormat(string file, ConfigFormat expected) => Assert.Equal(expected, ConfigService.DetectFormat(file));

    [Theory]
    [InlineData("MelonPreferences.cfg", true)]
    [InlineData("Loader.cfg", true)]
    [InlineData("Foo\\MelonPreferences.cfg", false)]
    [InlineData("Foo/MelonPreferences.cfg", false)]
    [InlineData("Foo.json", false)]
    public void IsLoaderConfig_matches_only_top_level_loader_files(string path, bool expected) =>
        Assert.Equal(expected, ConfigService.IsLoaderConfig(path));

    [Fact]
    public void Validate_json()
    {
        Assert.Null(ConfigService.Validate("{ \"a\": 1, // comment\n \"b\": [1,2,], /* block */ }", ConfigFormat.Json));
        Assert.NotNull(ConfigService.Validate("{ \"a\": }", ConfigFormat.Json));
        Assert.NotNull(ConfigService.Validate("{ \"a\": 1", ConfigFormat.Json));
        Assert.NotNull(ConfigService.Validate("", ConfigFormat.Json));
        Assert.Null(ConfigService.Validate("not json at all", ConfigFormat.MelonPreferences));
    }

    [Fact]
    public void PrettyJson_indents()
    {
        var pretty = ConfigService.PrettyJson("{\"a\":1,// c\n\"b\":[1,2,],}");
        Assert.Contains("\n", pretty);
        Assert.Null(ConfigService.Validate(pretty, ConfigFormat.Json));
    }

    [Fact]
    public void Save_makes_backup_and_restore_works()
    {
        var p = _tmp.File("cfg.json", "v1");
        ConfigService.Save(p, "v2");
        Assert.Equal("v2", File.ReadAllText(p));
        Assert.Equal("v1", File.ReadAllText(p + ".bak"));
        Assert.False(File.Exists(p + ".tmp"));

        Assert.True(ConfigService.RestoreBackup(p));
        Assert.Equal("v1", File.ReadAllText(p));
    }

    [Fact]
    public void Save_new_file_has_no_backup_and_no_bom()
    {
        var p = _tmp.Combine("new.cfg");
        ConfigService.Save(p, "k = \"é\"");
        Assert.False(File.Exists(p + ".bak"));
        Assert.False(ConfigService.RestoreBackup(p));
        var bytes = File.ReadAllBytes(p);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal("k = \"é\"", File.ReadAllText(p));
    }

    private GameInstall GameWithUserData(string userData = "UserData")
    {
        var root = FakeGame.Create(_tmp);
        Directory.CreateDirectory(Path.Combine(root, userData));
        return GameLocator.Inspect(root);
    }

    [Fact]
    public void Scan_userdata()
    {
        var g = GameWithUserData();
        var ud = g.UserDataPath;
        void W(string rel, string content = "x")
        {
            var p = Path.Combine(ud, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, content);
        }
        W("MelonPreferences.cfg");
        W("MoreGuns.cfg");
        W("MoreGuns.cfg.bak");
        W("settings.json.bak");
        W("log.txt");
        W("output_log.txt");
        W("MyMod_config.txt");
        W("ModSettings.txt");
        W("Loader.ini");
        W(Path.Combine("MelonLoader", "Loader.cfg"));
        W(Path.Combine("Il2CppAssemblyGenerator", "Config.cfg"));
        W(Path.Combine("FastTravel", "settings.json"));
        W(Path.Combine("A", "B", "C", "deep.yaml"));
        W("image.png");
        W("big.json", new string('x', 5000));

        var cfgs = ConfigService.Scan(g, maxBytes: 4096);
        var rel = cfgs.Select(c => c.RelativePath).ToList();

        Assert.Equal(new[]
        {
            Path.Combine("A", "B", "C", "deep.yaml"),
            Path.Combine("FastTravel", "settings.json"),
            "Loader.ini",
            "MelonPreferences.cfg",
            "ModSettings.txt",
            "MoreGuns.cfg",
            "MyMod_config.txt",
        }, rel);
        Assert.Equal(ConfigFormat.Json, cfgs.Single(c => c.RelativePath.EndsWith("settings.json")).Format);
        Assert.Equal(ConfigFormat.MelonPreferences, cfgs.Single(c => c.RelativePath == "MoreGuns.cfg").Format);
        Assert.All(cfgs, c => Assert.True(Path.IsPathFullyQualified(c.FilePath)));
    }

    [Fact]
    public void Scan_lowercase_userdata_and_missing()
    {
        var g = GameWithUserData("userdata");
        File.WriteAllText(Path.Combine(g.UserDataPath, "a.cfg"), "x");
        Assert.Single(ConfigService.Scan(g));

        var g2 = GameLocator.Inspect(FakeGame.Create(_tmp, "Other"));
        Assert.Empty(ConfigService.Scan(g2));
    }

    private static ConfigFileInfo Cfg(string root, string rel) => new()
    {
        FilePath = Path.Combine(root, rel),
        RelativePath = rel,
        Format = ConfigService.DetectFormat(rel),
    };

    [Fact]
    public void LinkConfigsToMods()
    {
        var ud = @"C:\Game\UserData";
        var moreGuns = new ModInfo { FilePath = @"C:\Game\Mods\MoreGuns.dll", Location = ModLocation.Mods, Name = "MoreGuns" };
        var fast = new ModInfo { FilePath = @"C:\Game\Mods\FT.dll.disabled", Location = ModLocation.Mods, Name = "Fast Travel" };
        var tiny = new ModInfo { FilePath = @"C:\Game\Mods\AB.dll", Location = ModLocation.Mods, Name = "AB" };
        var mods = new List<ModInfo> { moreGuns, fast, tiny };
        moreGuns.RelatedConfigs.Add("stale");

        var c1 = Cfg(ud, "MoreGuns.cfg");
        var c2 = Cfg(ud, Path.Combine("FastTravel", "settings.json"));
        var c3 = Cfg(ud, "MelonPreferences.cfg");
        var c4 = Cfg(ud, "ab.cfg");
        var configs = new List<ConfigFileInfo> { c1, c2, c3, c4 };

        ConfigService.LinkConfigsToMods(mods, configs);

        Assert.Equal("MoreGuns", c1.OwnerModName);
        Assert.Equal(new[] { c1.FilePath }, moreGuns.RelatedConfigs);
        Assert.Equal("Fast Travel", c2.OwnerModName);
        Assert.Equal(new[] { c2.FilePath }, fast.RelatedConfigs);
        Assert.Null(c3.OwnerModName);
        Assert.Null(c4.OwnerModName); // names shorter than 3 chars never match
        Assert.Empty(tiny.RelatedConfigs);
    }

    [Fact]
    public void LinkConfigsToMods_uses_dll_file_name_too()
    {
        var mod = new ModInfo { FilePath = @"C:\Game\Mods\BetterLighting.dll", Location = ModLocation.Mods, Name = "Some Display Name" };
        var cfg = Cfg(@"C:\Game\UserData", "BetterLighting.json");
        ConfigService.LinkConfigsToMods(new List<ModInfo> { mod }, new List<ConfigFileInfo> { cfg });
        Assert.Equal("Some Display Name", cfg.OwnerModName);
    }

    [Fact]
    public void LinkConfigsToMods_does_not_link_melonloader_loader_cfg_by_substring()
    {
        // Observed on a real install: UserData/Loader.cfg (MelonLoader's own config) got linked to
        // "S1API.Mono.MelonLoader.dll" because "loader" is a substring of "s1apimonomelonloader".
        var mod = new ModInfo { FilePath = @"C:\Game\Mods\S1API.Mono.MelonLoader.dll", Location = ModLocation.Mods, Name = "S1API (Forked by Bars)" };
        var cfg = Cfg(@"C:\Game\UserData", "Loader.cfg");
        ConfigService.LinkConfigsToMods(new List<ModInfo> { mod }, new List<ConfigFileInfo> { cfg });
        Assert.Null(cfg.OwnerModName);
        Assert.Empty(mod.RelatedConfigs);
    }

    [Fact]
    public void Normalize() => Assert.Equal("moreguns2", ConfigService.Normalize("More-Guns_2 !"));
}
