using System.Text.Json;
using S1MM.Core;

namespace S1MM.Tests;

public class ModpackImportTests : IDisposable
{
    private static readonly byte[] FooDll = TestAssemblies.Bytes(p => TestAssemblies.Emit(p, "Foo", MelonKind.Mod, "Foo", "1.2.0"));
    private static readonly byte[] OtherDll = TestAssemblies.Bytes(p => TestAssemblies.Emit(p, "Foo", MelonKind.Mod, "Foo", "1.0.0"));
    private static readonly byte[] LibDll = TestAssemblies.Bytes(p => TestAssemblies.Emit(p, "FooLib"));
    private static readonly byte[] OtherLibDll = TestAssemblies.Bytes(p => TestAssemblies.Emit(p, "FooLib2"));

    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly InstallRegistry _registry;
    private readonly ModpackImporter _importer;
    private readonly List<ModpackPreview> _previews = new();

    public ModpackImportTests()
    {
        _game = GameLocator.Inspect(FakeGame.Create(_tmp, "Game"));
        _registry = new InstallRegistry(_tmp.Combine("registry", "installs.json"));
        _importer = new ModpackImporter(_game, new ModInstaller(_game, _registry));
    }

    public void Dispose()
    {
        foreach (var p in _previews) ModpackImporter.Cleanup(p);
        _tmp.Dispose();
    }

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());

    private void Put(byte[] data, params string[] parts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(G(parts))!);
        File.WriteAllBytes(G(parts), data);
    }

    private string[] GameFiles() =>
        Directory.EnumerateFiles(_game.RootPath, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static ModpackMod Mod(string name, params string[] files) =>
        new() { Name = name, Version = "1.2.0", NexusModId = 123, MainFile = files[0], Files = files.ToList() };

    /// <summary>A mod with no Nexus id, so the installer tells it apart from the pack's other mods by name.</summary>
    private static ModpackMod Local(string name, params string[] files)
    {
        var mod = Mod(name, files);
        mod.NexusModId = null;
        return mod;
    }

    private static ModpackManifest Manifest(params ModpackMod[] mods) =>
        new() { Name = "Friday", GameRuntime = "IL2CPP", Mods = mods.ToList(), EnabledFiles = mods.Select(m => m.MainFile).ToList() };

    private string Pack(ModpackManifest m, params (string entry, byte[] data)[] files) =>
        Zip.Create(_tmp.Combine("packs", Guid.NewGuid().ToString("N") + ModpackFile.Extension),
            files.Append((ModpackFile.ManifestName, Zip.Text(JsonSerializer.Serialize(m)))).ToArray());

    /// <summary>The usual pack: Foo 1.2.0 with its config.</summary>
    private string FooPack() =>
        Pack(Manifest(Mod("Foo", "Mods/Foo.dll", "UserData/Foo.json")), ("Mods/Foo.dll", FooDll), ("UserData/Foo.json", Zip.Text("from pack")));

    private ModpackPreview Read(string pack)
    {
        var preview = _importer.Read(pack);
        _previews.Add(preview);
        return preview;
    }

    [Theory]
    [InlineData("MelonLoader/net6/MelonLoader.dll")]
    [InlineData("version.dll")]
    [InlineData("Mods/../version.dll")]
    [InlineData("../evil.dll")]
    public void Read_rejects_packs_that_write_outside_mod_folders(string path)
    {
        var before = GameFiles();
        var pack = Pack(Manifest(Mod("Evil", "Mods/Evil.dll", path)), ("Mods/Evil.dll", FooDll), (path, FooDll));

        Assert.Throws<InvalidDataException>(() => Read(pack));

        Assert.Equal(before, GameFiles());
    }

    [Fact]
    public void Read_rejects_a_pack_without_a_manifest()
    {
        var pack = Zip.Create(_tmp.Combine("packs", "bare" + ModpackFile.Extension), ("Mods/Foo.dll", FooDll));

        Assert.Throws<InvalidDataException>(() => Read(pack));
    }

    [Fact]
    public void Read_rejects_a_file_that_isnt_a_zip_with_a_plain_message()
    {
        var notZip = _tmp.File(Path.Combine("packs", "renamed" + ModpackFile.Extension), "just text");

        var ex = Assert.Throws<InvalidDataException>(() => Read(notZip));

        Assert.Contains("isn't a modpack", ex.Message);
    }

    [Fact]
    public void Read_rejects_a_newer_format()
    {
        var m = Manifest(Mod("Foo", "Mods/Foo.dll"));
        m.Format = 2;

        var ex = Assert.Throws<InvalidDataException>(() => Read(Pack(m, ("Mods/Foo.dll", FooDll))));

        Assert.Contains("newer", ex.Message);
    }

    [Fact]
    public void Read_rejects_a_manifest_listing_a_missing_file()
    {
        var pack = Pack(Manifest(Mod("Foo", "Mods/Foo.dll", "Mods/Gone.dll")), ("Mods/Foo.dll", FooDll));

        Assert.Throws<InvalidDataException>(() => Read(pack));
    }

    [Fact]
    public void Read_reports_new_identical_and_different_mods()
    {
        Put(FooDll, "Mods", "Same.dll");
        Put(OtherDll, "Mods", "Diff.dll");
        var pack = Pack(Manifest(Mod("Same", "Mods/Same.dll"), Mod("Diff", "Mods/Diff.dll"), Mod("New", "Mods/New.dll")),
            ("Mods/Same.dll", FooDll), ("Mods/Diff.dll", FooDll), ("Mods/New.dll", FooDll));

        var preview = Read(pack);

        PackModPreview Named(string name) => preview.Mods.Single(m => m.Mod.Name == name);
        Assert.Equal(PackModStatus.Identical, Named("Same").Status);
        Assert.Equal(PackModStatus.Different, Named("Diff").Status);
        Assert.Equal("1.0.0", Named("Diff").InstalledVersion);
        Assert.Equal(PackModStatus.New, Named("New").Status);
        Assert.Null(Named("New").InstalledPath);
    }

    [Fact]
    public void Read_compares_against_a_disabled_copy()
    {
        Put(OtherDll, "Mods", "Foo.dll.disabled");

        var mod = Read(FooPack()).Mods.Single();

        Assert.Equal(PackModStatus.Different, mod.Status);
        Assert.EndsWith(".disabled", mod.InstalledPath);
    }

    [Fact]
    public void Read_warns_about_a_different_game_build()
    {
        var m = Manifest(Mod("Foo", "Mods/Foo.dll"));
        m.GameRuntime = "Mono";

        var preview = Read(Pack(m, ("Mods/Foo.dll", FooDll)));

        Assert.Single(preview.Warnings, w => w.Contains("Mono"));
    }

    [Fact]
    public void Read_lists_configs_you_already_have()
    {
        Put(Zip.Text("mine"), "UserData", "Foo.json");

        Assert.Equal(new[] { Path.Combine("UserData", "Foo.json") }, Read(FooPack()).ExistingConfigs);
    }

    [Fact]
    public void Install_creates_an_install_record_for_each_mod()
    {
        Put(OtherDll, "Mods", "Foo.dll.disabled");

        _importer.Install(Read(FooPack()), overwriteConfigs: false);

        var record = Assert.Single(_registry.Records);
        Assert.Equal("Foo", record.Name);
        Assert.Equal("1.2.0", record.Version);
        Assert.Equal(123, record.NexusModId);
        Assert.Contains(Path.Combine("Mods", "Foo.dll"), record.Files);
        // Foo was off in the profile you're on, so the pack's copy replaces it and stays off.
        Assert.Equal(FooDll, File.ReadAllBytes(G("Mods", "Foo.dll.disabled")));
        Assert.False(File.Exists(G("Mods", "Foo.dll")));
    }

    [Fact]
    public void Install_leaves_the_mods_of_the_profile_you_are_on_as_they_were()
    {
        // You have Mine on and Old off. The pack has a newer Mine that needs a new library, Old, and a mod you don't have.
        Put(OtherDll, "Mods", "Mine.dll");
        Put(OtherDll, "Mods", "Old.dll.disabled");
        var pack = Pack(Manifest(Local("Mine", "Mods/Mine.dll", "UserLibs/FooLib.dll"), Local("Old", "Mods/Old.dll"), Local("New", "Mods/New.dll")),
            ("Mods/Mine.dll", FooDll), ("UserLibs/FooLib.dll", LibDll), ("Mods/Old.dll", FooDll), ("Mods/New.dll", FooDll));

        _importer.Install(Read(pack), overwriteConfigs: false);

        // Mine stays on, with the library it needs now.
        Assert.Equal(FooDll, File.ReadAllBytes(G("Mods", "Mine.dll")));
        Assert.Equal(LibDll, File.ReadAllBytes(G("UserLibs", "FooLib.dll")));
        // The others are installed but stay off here: the pack's own profile turns them on.
        Assert.Equal(FooDll, File.ReadAllBytes(G("Mods", "Old.dll.disabled")));
        Assert.Equal(FooDll, File.ReadAllBytes(G("Mods", "New.dll.disabled")));
        Assert.False(File.Exists(G("Mods", "Old.dll")));
        Assert.False(File.Exists(G("Mods", "New.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_calls_a_mod_different_when_another_of_its_files_differs_or_is_missing(bool haveTheLibrary)
    {
        Put(FooDll, "Mods", "Foo.dll");
        if (haveTheLibrary) Put(OtherLibDll, "UserLibs", "FooLib.dll");
        var pack = Pack(Manifest(Mod("Foo", "Mods/Foo.dll", "UserLibs/FooLib.dll")), ("Mods/Foo.dll", FooDll), ("UserLibs/FooLib.dll", LibDll));

        Assert.Equal(PackModStatus.Different, Read(pack).Mods.Single().Status);
    }

    [Fact]
    public void Install_leaves_a_mod_you_already_have_alone_apart_from_its_configs()
    {
        // You installed Foo with a library this pack doesn't carry.
        Put(FooDll, "Mods", "Foo.dll");
        Put(LibDll, "UserLibs", "FooLib.dll");
        var mine = new InstallRecord { Name = "Foo", NexusModId = 123, Files = { Path.Combine("Mods", "Foo.dll"), Path.Combine("UserLibs", "FooLib.dll") } };
        _registry.Records.Add(mine);
        _registry.Save();
        Put(Zip.Text("mine"), "UserData", "Foo.json");
        var pack = Pack(Manifest(Mod("Foo", "Mods/Foo.dll", "UserData/Foo.json", "UserData/Foo/Extra.cfg")),
            ("Mods/Foo.dll", FooDll), ("UserData/Foo.json", Zip.Text("from pack")), ("UserData/Foo/Extra.cfg", Zip.Text("extra")));
        var preview = Read(pack);
        Assert.Equal(PackModStatus.Identical, preview.Mods.Single().Status);

        _importer.Install(preview, overwriteConfigs: true);

        Assert.Same(mine, Assert.Single(_registry.Records));
        Assert.Equal(LibDll, File.ReadAllBytes(G("UserLibs", "FooLib.dll")));
        // Its configs still follow the "use the pack's settings" box.
        Assert.Equal("from pack", File.ReadAllText(G("UserData", "Foo.json")));
        Assert.Equal("mine", File.ReadAllText(G("UserData", "Foo.json.bak")));
        Assert.Equal("extra", File.ReadAllText(G("UserData", "Foo", "Extra.cfg")));
    }

    [Fact]
    public void Install_skips_mods_you_keep_your_own_version_of()
    {
        Put(OtherDll, "Mods", "Foo.dll");
        var preview = Read(FooPack());
        preview.Mods.Single().Install = false;

        _importer.Install(preview, overwriteConfigs: false);

        Assert.Equal(OtherDll, File.ReadAllBytes(G("Mods", "Foo.dll")));
        Assert.Empty(_registry.Records);
    }

    [Fact]
    public void Install_keeps_your_configs_unless_asked()
    {
        Put(Zip.Text("mine"), "UserData", "Foo.json");

        _importer.Install(Read(FooPack()), overwriteConfigs: false);

        Assert.Equal("mine", File.ReadAllText(G("UserData", "Foo.json")));
        Assert.True(File.Exists(G("Mods", "Foo.dll.disabled")));
    }

    [Fact]
    public void Install_replaces_configs_with_a_bak_when_asked()
    {
        Put(Zip.Text("mine"), "UserData", "Foo.json");

        _importer.Install(Read(FooPack()), overwriteConfigs: true);

        Assert.Equal("from pack", File.ReadAllText(G("UserData", "Foo.json")));
        Assert.Equal("mine", File.ReadAllText(G("UserData", "Foo.json.bak")));
    }

    [Fact]
    public void ProfileEnabledMods_maps_pack_paths_to_game_paths()
    {
        var m = new ModpackManifest { EnabledFiles = { "Mods/Foo.dll" } };

        Assert.Equal(new[] { Path.Combine("Mods", "Foo.dll") }, ModpackImporter.ProfileEnabledMods(m));
    }

    [Fact]
    public void Cleanup_removes_the_unpacked_files()
    {
        var preview = Read(FooPack());
        Assert.True(Directory.Exists(preview.ExtractedDir));

        ModpackImporter.Cleanup(preview);

        Assert.False(Directory.Exists(preview.ExtractedDir));
    }
}
