using System.IO.Compression;
using System.Text.Json;
using S1MM.Core;

namespace S1MM.Tests;

public class ModpackExportTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly ModInstaller _installer;
    private readonly string[] _enabled = { Path.Combine("Mods", "Foo.dll"), Path.Combine("UserLibs", "Shared.dll"), Path.Combine("Mods", "Bar.dll") };

    public ModpackExportTests()
    {
        var root = FakeGame.Create(_tmp, "Game");
        _game = GameLocator.Inspect(root);
        _installer = new ModInstaller(_game, new InstallRegistry(_tmp.Combine("registry", "installs.json")));

        var zip = Zip.Create(_tmp.Combine("archives", "Foo.zip"),
            ("Mods/Foo.dll", TestAssemblies.Bytes(p => TestAssemblies.Emit(p, "Foo", MelonKind.Mod, "Foo", "1.2.0"))),
            ("Mods/Foo/assets.bundle", Zip.Text("bundle")),
            ("UserLibs/Shared.dll", TestAssemblies.Bytes(TestAssemblies.EmitPlain)),
            ("UserData/Foo.json", Zip.Text("{\"foo\":1}")));
        _installer.Execute(_installer.Plan(zip), "Foo", nexusModId: 123);

        File.WriteAllText(G("Mods", "Foo.s1mm-version"), "1.2.0");
        File.WriteAllText(G("UserData", "Foo.json.bak"), "old");
        File.WriteAllText(G("UserData", "MelonPreferences.cfg"), "[Loader]\n");
        File.WriteAllText(G("Foo.txt"), "outside the mod folders");
        // A record can track files that must never go into a pack.
        _installer.Records.Single().Files.AddRange(new[]
        {
            Path.Combine("Mods", "Foo.s1mm-version"), Path.Combine("UserData", "Foo.json.bak"),
            Path.Combine("UserData", "MelonPreferences.cfg"), "Foo.txt",
        });

        TestAssemblies.Emit(G("Mods", "Bar.dll.disabled"), "Bar", MelonKind.Mod, "Bar", "2.0.0");
        File.WriteAllText(G("UserData", "Bar.cfg"), "[Bar]\nx = 1\n");
        File.WriteAllText(G("UserData", "Bar.cfg.bak"), "old");
    }

    public void Dispose() => _tmp.Dispose();

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());
    private ModpackManifest Build() => ModpackExporter.BuildManifest(_game, _installer, _enabled, "Friday Night", "1.3.0");
    private static HashSet<string> Set(IEnumerable<string> items) => new(items, StringComparer.Ordinal);

    [Fact]
    public void BuildManifest_collects_record_files_and_linked_configs()
    {
        var m = Build();

        Assert.Equal(2, m.Mods.Count); // Shared.dll comes with Foo
        var foo = m.Mods.Single(x => x.MainFile == "Mods/Foo.dll");
        Assert.Equal(Set(new[] { "Mods/Foo.dll", "Mods/Foo/assets.bundle", "UserLibs/Shared.dll", "UserData/Foo.json" }), Set(foo.Files));
        Assert.Equal(123, foo.NexusModId);
        Assert.Equal(NexusLinks.ModPage(123), foo.NexusUrl);
        Assert.Equal("1.2.0", foo.Version);
        var bar = m.Mods.Single(x => x.MainFile == "Mods/Bar.dll");
        Assert.Equal(Set(new[] { "Mods/Bar.dll", "UserData/Bar.cfg" }), Set(bar.Files));
        Assert.Equal("2.0.0", bar.Version);
        Assert.Null(bar.NexusUrl);
        Assert.Equal(Set(new[] { "Mods/Foo.dll", "UserLibs/Shared.dll", "Mods/Bar.dll" }), Set(m.EnabledFiles));
        Assert.Equal("IL2CPP", m.GameRuntime);
        Assert.Equal("Friday Night", m.Name);
        Assert.Equal("S1MM 1.3.0", m.CreatedWith);
        Assert.Equal(1, m.Format);
    }

    [Fact]
    public void BuildManifest_never_includes_loader_configs_stamps_or_backups()
    {
        var files = Build().Mods.SelectMany(x => x.Files).ToList();

        Assert.DoesNotContain(files, f => f.EndsWith(".s1mm-version", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, f => f.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("UserData/MelonPreferences.cfg", files);
        Assert.All(files, f => Assert.Contains(f.Split('/')[0], ModpackFile.AllowedRoots));
    }

    [Fact]
    public void TotalBytes_adds_up_every_file_in_the_pack()
    {
        long expected = new[]
        {
            G("Mods", "Foo.dll"), G("Mods", "Foo", "assets.bundle"), G("UserLibs", "Shared.dll"), G("UserData", "Foo.json"),
            G("Mods", "Bar.dll.disabled"), G("UserData", "Bar.cfg"),
        }.Sum(f => new FileInfo(f).Length);

        Assert.Equal(expected, ModpackExporter.TotalBytes(_game, Build()));
    }

    [Fact]
    public void Write_lays_the_pack_out_like_the_game_folder()
    {
        var m = Build();
        var output = _tmp.Combine("out", "Friday Night" + ModpackFile.Extension);

        ModpackExporter.Write(_game, m, output);

        Assert.False(File.Exists(output + ".tmp"));
        using var zip = ZipFile.OpenRead(output);
        Assert.Equal(Set(m.Mods.SelectMany(x => x.Files).Append(ModpackFile.ManifestName)), Set(zip.Entries.Select(e => e.FullName)));
        using (var entry = zip.GetEntry("Mods/Bar.dll")!.Open())
        using (var copy = new MemoryStream())
        {
            entry.CopyTo(copy);
            Assert.Equal(File.ReadAllBytes(G("Mods", "Bar.dll.disabled")), copy.ToArray());
        }
        using var reader = new StreamReader(zip.GetEntry(ModpackFile.ManifestName)!.Open());
        Assert.Equal("Friday Night", JsonSerializer.Deserialize<ModpackManifest>(reader.ReadToEnd())!.Name);
    }

    [Fact]
    public void Pack_paths_round_trip_and_the_extension_is_recognised()
    {
        Assert.Equal("Mods/Foo/a.bundle", ModpackFile.ToPackPath(Path.Combine("Mods", "Foo", "a.bundle")));
        Assert.Equal(Path.Combine("Mods", "Foo", "a.bundle"), ModpackFile.ToGameRelative("Mods/Foo/a.bundle"));
        Assert.True(ModpackFile.IsModpack(@"C:\x\Friday.S1PACK"));
        Assert.False(ModpackFile.IsModpack(@"C:\x\Friday.zip"));
    }
}
