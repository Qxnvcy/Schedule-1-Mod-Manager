using System.Text.Json;
using S1MM.Core;

namespace S1MM.Tests;

public class ModInstallerTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly string _regPath;
    private readonly InstallRegistry _registry;
    private readonly ModInstaller _installer;

    public ModInstallerTests()
    {
        var root = FakeGame.Create(_tmp, "Game");
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        _game = GameLocator.Inspect(root);
        _regPath = _tmp.Combine("registry", "installs.json");
        _registry = new InstallRegistry(_regPath);
        _installer = new ModInstaller(_game, _registry);
    }

    public void Dispose()
    {
        foreach (var p in _plans) ModInstaller.Cleanup(p);
        _tmp.Dispose();
    }

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());

    private static byte[] ModDll(string asm, string name, int? domain = null, string version = "1.0.0") =>
        TestAssemblies.Bytes(p => TestAssemblies.Emit(p, asm, MelonKind.Mod, name, version, "Tester", null, domain));

    private static byte[] PluginDll(string asm, string name) =>
        TestAssemblies.Bytes(p => TestAssemblies.Emit(p, asm, MelonKind.Plugin, name));

    private static byte[] PlainDll(string asm) => TestAssemblies.Bytes(p => TestAssemblies.Emit(p, asm));

    private string MakeZip(string name, params (string, byte[])[] entries) => Zip.Create(_tmp.Combine("archives", name), entries);

    private InstallPlan Plan(string src)
    {
        var plan = _installer.Plan(src);
        _plans.Add(plan);
        return plan;
    }
    private readonly List<InstallPlan> _plans = new();

    private static string Rel(params string[] parts) => Path.Combine(parts);

    private static IEnumerable<string> Targets(InstallPlan p) => p.Files.Where(f => !f.Skipped).Select(f => f.TargetRelative).OrderBy(x => x, StringComparer.Ordinal);

    [Fact]
    public void Archive_with_mods_and_userdata_folders()
    {
        var zip = MakeZip("Cool Mod-123-1-0-0-1712345678.zip",
            ("Mods/CoolMod.dll", ModDll("CoolMod", "Cool Mod Real", version: "1.0.0")),
            ("UserData/CoolMod.cfg", Zip.Text("[CoolMod]\nx = 1\n")),
            ("README.md", Zip.Text("readme")));

        var plan = Plan(zip);
        try
        {
            Assert.Equal(new[] { Rel("Mods", "CoolMod.dll"), Rel("UserData", "CoolMod.cfg") }, Targets(plan));
            Assert.Equal("Cool Mod Real", plan.SuggestedName);
            Assert.Equal("1.0.0", plan.SuggestedVersion);
            Assert.False(plan.IsMelonLoader);
            Assert.All(plan.Files, f => Assert.False(f.Overwrites));
            Assert.False(File.Exists(G("Mods", "CoolMod.dll"))); // Plan must not touch the game
        }
        finally { /* staging cleaned by Execute below */ }

        var rec = _installer.Execute(plan, nexusModId: 123, nexusFileId: 9, sourceArchive: zip);

        Assert.True(File.Exists(G("Mods", "CoolMod.dll")));
        Assert.Equal("[CoolMod]\nx = 1\n", File.ReadAllText(G("UserData", "CoolMod.cfg")));
        Assert.False(File.Exists(G("README.md")));
        Assert.Equal("Cool Mod Real", rec.Name);
        Assert.Equal(123, rec.NexusModId);
        Assert.Equal(new[] { Rel("Mods", "CoolMod.dll"), Rel("UserData", "CoolMod.cfg") }, rec.Files.OrderBy(x => x, StringComparer.Ordinal));
        Assert.False(Directory.Exists(plan.StagingDir));

        // Persisted to disk
        var reloaded = new InstallRegistry(_regPath);
        var r = Assert.Single(reloaded.Records);
        Assert.Equal(rec.Id, r.Id);
        Assert.Equal(rec.Files, r.Files);
        Assert.Equal(9, r.NexusFileId);
    }

    [Fact]
    public void Archive_wrapped_in_single_top_level_folder()
    {
        var zip = MakeZip("Wrapped.zip",
            ("Wrapped/readme.txt", Zip.Text("hi")),
            ("Wrapped/Inner/Mods/W.dll", ModDll("W", "W")),
            ("Wrapped/Inner/Plugins/P.dll", PluginDll("P", "P")));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "W.dll"), Rel("Plugins", "P.dll") }, Targets(plan));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Wrapped_folder_with_loose_dll()
    {
        var zip = MakeZip("Loose.zip", ("LooseMod-1.0/LooseMod.dll", ModDll("LooseMod", "Loose Mod")));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "LooseMod.dll") }, Targets(plan));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Loose_dlls_are_classified()
    {
        var zip = MakeZip("Loose.zip",
            ("Plain.dll", PlainDll("Plain")),
            ("Native.dll", FakeGame.RandomBytes()),
            ("ModA.dll", ModDll("ModA", "Mod A")),
            ("PluginB.dll", PluginDll("PluginB", "Plugin B")),
            ("ModA.json", Zip.Text("{}")),
            ("README.md", Zip.Text("r")),
            ("LICENSE.txt", Zip.Text("l")),
            ("Changelog.txt", Zip.Text("c")),
            ("readme.html", Zip.Text("h")),
            ("Install Instructions.pdf", Zip.Text("p")));
        var plan = Plan(zip);
        Assert.Equal(new[]
        {
            Rel("Mods", "ModA.dll"),
            Rel("Plugins", "PluginB.dll"),
            Rel("UserData", "ModA.json"),
            Rel("UserLibs", "Native.dll"),
            Rel("UserLibs", "Plain.dll"),
        }, Targets(plan));
        Assert.Equal("Mod A", plan.SuggestedName);
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Extensionless_license_file_is_ignored()
    {
        var zip = MakeZip("Lic.zip",
            ("Mods/A.dll", ModDll("A", "A")),
            ("LICENSE", Zip.Text("MIT")));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "A.dll") }, Targets(plan));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Loose_asset_folder_goes_under_mods()
    {
        var zip = MakeZip("Assets.zip",
            ("ModA.dll", ModDll("ModA", "Mod A")),
            ("ModA/Assets/bundle.bin", new byte[] { 1, 2, 3 }),
            ("ModA/notes.md", Zip.Text("n")));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "ModA.dll"), Rel("Mods", "ModA", "Assets", "bundle.bin") }, Targets(plan));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Runtime_variant_folders_pick_matching_runtime()
    {
        var zip = MakeZip("Variants.zip",
            ("IL2CPP/ModA.dll", ModDll("ModA", "Mod A", domain: 2)),
            ("Mono/ModA.dll", ModDll("ModA", "Mod A", domain: 1)));
        var plan = Plan(zip);
        var f = Assert.Single(plan.Files);
        Assert.Equal(Rel("Mods", "ModA.dll"), f.TargetRelative);
        Assert.Contains(Path.Combine("IL2CPP", "ModA.dll"), f.SourcePath);
        Assert.Contains(plan.Warnings, w => w.Contains("Mono"));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Runtime_mismatch_produces_warning()
    {
        var zip = MakeZip("Mono.zip", ("Mods/MonoOnly.dll", ModDll("MonoOnly", "Mono Only", domain: 1)));
        var plan = Plan(zip);
        Assert.Contains(plan.Warnings, w => w.Contains("targets Mono"));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Empty_archive_warns()
    {
        var zip = MakeZip("Docs.zip", ("README.md", Zip.Text("r")));
        var plan = Plan(zip);
        Assert.Empty(Targets(plan));
        Assert.Contains(plan.Warnings, w => w.Contains("Nothing installable"));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Existing_userdata_config_is_not_overwritten()
    {
        Directory.CreateDirectory(G("UserData"));
        File.WriteAllText(G("UserData", "CoolMod.cfg"), "mine");
        var zip = MakeZip("Cool.zip",
            ("Mods/CoolMod.dll", ModDll("CoolMod", "Cool")),
            ("UserData/CoolMod.cfg", Zip.Text("theirs")));
        var plan = Plan(zip);
        var cfg = plan.Files.Single(f => f.TargetRelative == Rel("UserData", "CoolMod.cfg"));
        Assert.True(cfg.Skipped);
        Assert.True(cfg.Overwrites);

        var rec = _installer.Execute(plan);
        Assert.Equal("mine", File.ReadAllText(G("UserData", "CoolMod.cfg")));
        Assert.DoesNotContain(Rel("UserData", "CoolMod.cfg"), rec.Files);
    }

    [Fact]
    public void Existing_mod_dll_is_marked_overwrite_and_replaced()
    {
        File.WriteAllText(G("Mods", "CoolMod.dll"), "old");
        var zip = MakeZip("Cool.zip", ("Mods/CoolMod.dll", ModDll("CoolMod", "Cool")));
        var plan = Plan(zip);
        var f = Assert.Single(plan.Files);
        Assert.True(f.Overwrites);
        Assert.False(f.Skipped);
        _installer.Execute(plan);
        Assert.NotEqual("old", File.ReadAllText(G("Mods", "CoolMod.dll")));
    }

    [Fact]
    public void Stale_disabled_copy_is_removed()
    {
        File.WriteAllText(G("Mods", "X.dll.disabled"), "old");
        var zip = MakeZip("X.zip", ("Mods/X.dll", ModDll("X", "X")));
        var plan = Plan(zip);
        Assert.Contains(Rel("Mods", "X.dll.disabled"), plan.Removals);
        Assert.True(File.Exists(G("Mods", "X.dll.disabled"))); // not yet

        _installer.Execute(plan);
        Assert.True(File.Exists(G("Mods", "X.dll")));
        Assert.False(File.Exists(G("Mods", "X.dll.disabled")));
    }

    [Fact]
    public void MelonLoader_archive_goes_to_game_root()
    {
        var zip = MakeZip("MelonLoader.x64.zip",
            ("version.dll", FakeGame.RandomBytes()),
            ("MelonLoader/net6/MelonLoader.dll", PlainDll("MelonLoader")),
            ("MelonLoader/Dependencies/Il2CppAssemblyGenerator/Cpp2IL.dll", PlainDll("Cpp2IL")),
            ("NOTICE.txt", Zip.Text("n")));
        var plan = Plan(zip);
        Assert.True(plan.IsMelonLoader);
        Assert.Equal("MelonLoader", plan.SuggestedName);
        Assert.Contains("version.dll", Targets(plan));
        Assert.Contains(Rel("MelonLoader", "net6", "MelonLoader.dll"), Targets(plan));
        Assert.DoesNotContain(Targets(plan), t => t.StartsWith("Mods") || t.StartsWith("UserLibs"));

        _installer.Execute(plan);
        Assert.True(File.Exists(G("version.dll")));
        Assert.True(File.Exists(G("MelonLoader", "net6", "MelonLoader.dll")));
        Assert.True(File.Exists(G("MelonLoader", "Dependencies", "Il2CppAssemblyGenerator", "Cpp2IL.dll")));
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("..\\evil.dll")]
    [InlineData("Mods/../../evil.dll")]
    public void Zip_slip_is_rejected(string entry)
    {
        var zip = MakeZip("Evil.zip", ("Mods/ok.dll", ModDll("ok", "ok")), (entry, Zip.Text("pwned")));
        var stagingParent = Path.Combine(Path.GetTempPath(), "S1MM", "staging");
        var outside = Path.Combine(stagingParent, "evil.dll");
        var outside2 = Path.Combine(Path.GetTempPath(), "S1MM", "evil.dll");
        var before = File.Exists(outside) || File.Exists(outside2);
        Directory.CreateDirectory(stagingParent);
        var dirsBefore = Directory.GetDirectories(stagingParent).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Throws<InvalidDataException>(() => _installer.Plan(zip));

        // Clean up any staging folder left behind (leak is asserted separately).
        foreach (var d in Directory.GetDirectories(stagingParent).Where(d => !dirsBefore.Contains(d)))
            try { Directory.Delete(d, true); } catch { }

        if (!before)
        {
            Assert.False(File.Exists(outside));
            Assert.False(File.Exists(outside2));
        }
        Assert.False(File.Exists(G("Mods", "ok.dll")));
        Assert.Empty(_registry.Records);
    }

    [Fact]
    public void Failed_plan_does_not_leak_staging_folder()
    {
        var zip = MakeZip("Evil.zip", ("Mods/ok.dll", ModDll("ok", "ok")), ("../evil.dll", Zip.Text("pwned")));
        var stagingParent = Path.Combine(Path.GetTempPath(), "S1MM", "staging");
        Directory.CreateDirectory(stagingParent);
        var before = Directory.GetDirectories(stagingParent).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Throws<InvalidDataException>(() => _installer.Plan(zip));

        var leaked = Directory.GetDirectories(stagingParent).Where(d => !before.Contains(d)).ToList();
        foreach (var d in leaked) { try { Directory.Delete(d, true); } catch { } }
        Assert.Empty(leaked);
    }

    [Fact]
    public void Uninstall_refuses_paths_outside_game_root()
    {
        var outside = _tmp.File("outside.txt", "keep me");
        var rec = new InstallRecord { Name = "Evil", Files = { Path.Combine("..", "outside.txt") } };
        _registry.Records.Add(rec);
        Assert.Equal(0, _installer.Uninstall(rec));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void ExtractArchive_rejects_slip_directly()
    {
        var zip = MakeZip("Evil2.zip", ("../../evil2.dll", Zip.Text("pwned")));
        var dest = _tmp.Combine("x", "y", "dest");
        Directory.CreateDirectory(dest);
        Assert.Throws<InvalidDataException>(() => ModInstaller.ExtractArchive(zip, dest));
        Assert.False(File.Exists(_tmp.Combine("x", "evil2.dll")));
        Assert.False(File.Exists(_tmp.Combine("evil2.dll")));
    }

    [Fact]
    public void ExtractArchive_rejects_sibling_prefix_dir()
    {
        // "dest" vs "dest-evil" share a string prefix; must still be rejected.
        var zip = MakeZip("Evil3.zip", ("../dest-evil/x.dll", Zip.Text("pwned")));
        var dest = _tmp.Combine("dest");
        Directory.CreateDirectory(dest);
        Assert.Throws<InvalidDataException>(() => ModInstaller.ExtractArchive(zip, dest));
        Assert.False(File.Exists(_tmp.Combine("dest-evil", "x.dll")));
    }

    [Fact]
    public void Reinstall_same_name_replaces_record_and_deletes_stale_files()
    {
        var v1 = MakeZip("MyMod-v1.zip",
            ("Mods/A.dll", ModDll("A", "A", version: "1.0.0")),
            ("Mods/MyMod/asset.bin", new byte[] { 1 }),
            ("Mods/Old.dll", PlainDll("Old")));
        var r1 = _installer.Execute(Plan(v1), name: "MyMod");
        Assert.True(File.Exists(G("Mods", "MyMod", "asset.bin")));
        Assert.True(File.Exists(G("Mods", "Old.dll")));

        var v2 = MakeZip("MyMod-v2.zip", ("Mods/A.dll", ModDll("A", "A", version: "2.0.0")));
        var r2 = _installer.Execute(Plan(v2), name: "mymod");

        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.False(File.Exists(G("Mods", "MyMod", "asset.bin")));
        Assert.False(Directory.Exists(G("Mods", "MyMod")));
        Assert.False(File.Exists(G("Mods", "Old.dll")));
        Assert.True(Directory.Exists(G("Mods")));
        var rec = Assert.Single(_registry.Records);
        Assert.Equal(r2.Id, rec.Id);
        Assert.NotEqual(r1.Id, r2.Id);
        Assert.Equal("2.0.0", rec.Version);
        Assert.Single(new InstallRegistry(_regPath).Records);
    }

    [Fact]
    public void Reinstall_same_nexus_id_replaces_record()
    {
        var v1 = MakeZip("a.zip", ("Mods/A.dll", ModDll("A", "Name One")));
        _installer.Execute(Plan(v1), nexusModId: 77);
        var v2 = MakeZip("b.zip", ("Mods/A.dll", ModDll("A", "Name Two")));
        _installer.Execute(Plan(v2), nexusModId: 77);
        var rec = Assert.Single(_registry.Records);
        Assert.Equal("Name Two", rec.Name);
        Assert.True(File.Exists(G("Mods", "A.dll")));
    }

    // Wood Studios archives bundle shared helper mods next to the real one, and "WoodStudios.Look.dll" sorts first.
    private string WoodStudiosZip(string archive, string dll, string name, string version) =>
        MakeZip(archive,
            ("Mods/WoodStudios.Look.dll", ModDll("WoodStudios.Look", "Wood Studios Look", version: "1.3.0")),
            ("Mods/WoodStudios.NpcFix.dll", ModDll("WoodStudios.NpcFix", "Wood Studios NPC Fix", version: "1.0.0")),
            ($"Mods/{dll}.dll", ModDll(dll, name, version: version)),
            ("manifest.json", Zip.Text("{}")),
            ("icon.png", new byte[] { 1 }));

    [Theory]
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh.zip", "WoodStudios.SplitWallets", "Split Wallets", "1.1.0")]
    [InlineData("Street Talk-3241-1-0-6-1765102080.zip", "WoodStudios.StreetTalk", "Street Talk", "1.0.4")]
    [InlineData("Tobacco Barn 3239 1.3.14 2026-12-07T10-32Z cGjsjMwBy.zip", "WoodStudios.TobaccoBarn", "Tobacco Barn", "1.3.12")]
    // [MelonInfo] name differs from the archive name; the dll file name still matches
    [InlineData("Prize Fighter - Boxing Career 3242 1.1.12 2026-12-07T17-33Z FR5M5OQ5R.zip", "WoodStudios.PrizeFighter", "Prize Fighter - Boxing Career (Become a Boxer)", "1.1.11")]
    // dll name matches nothing, but the [MelonInfo] name does
    [InlineData("Fortify Your Base 3088 9.6.5 2026-12-07T17-55Z QZg7gIHgO.7z", "HoldTheFort", "Fortify Your Base", "9.6.4")]
    public void Archive_is_named_after_its_main_mod_not_a_bundled_helper(string archive, string dll, string name, string version)
    {
        var plan = Plan(WoodStudiosZip(archive, dll, name, version));
        Assert.Equal(name, plan.SuggestedName);
        Assert.Equal(version, plan.SuggestedVersion);
        var rec = _installer.Execute(plan, nexusModId: 1, sourceArchive: archive);
        Assert.Equal(name, rec.Name);
    }

    [Fact]
    public void Earliest_name_in_the_archive_name_wins()
    {
        // "Arsenal (with Blow Dart)": both mods are named in it, the first is the one the archive is for.
        var zip = MakeZip("Arsenal (with Blow Dart) 3202 1.4.9 2026-12-07T09-15Z 98KZK45pB.zip",
            ("Mods/WoodStudios.Arsenal.dll", ModDll("WoodStudios.Arsenal", "Arsenal")),
            ("Mods/WoodStudios.BlowDart.dll", ModDll("WoodStudios.BlowDart", "Blow Dart")),
            ("Mods/WoodStudios.Look.dll", ModDll("WoodStudios.Look", "Wood Studios Look")));
        Assert.Equal("Arsenal", Plan(zip).SuggestedName);
    }

    [Fact]
    public void Archive_name_matching_no_dll_falls_back_to_the_largest_mod()
    {
        var dir = _tmp.Combine("dlls");
        var small = TestAssemblies.EmitMod(Path.Combine(dir, "A.Helper.dll"), "Helper");
        var big = TestAssemblies.EmitMod(Path.Combine(dir, "Z.Main.dll"), "Main");
        File.AppendAllBytes(big, new byte[4096]); // trailing bytes don't stop the metadata being read
        var plugin = TestAssemblies.EmitPlugin(Path.Combine(dir, "Loader.dll"), "Loader");
        File.AppendAllBytes(plugin, new byte[8192]);

        var main = ModInstaller.PickMainDll("renamed by the user",
            new[] { (small, Rel("Mods", "A.Helper.dll")), (big, Rel("Mods", "Z.Main.dll")), (plugin, Rel("Plugins", "Loader.dll")) });

        Assert.NotNull(main);
        Assert.Equal("Main", main!.Meta.Name); // a mod beats a bigger plugin
        Assert.False(main.MatchesArchive);
    }

    [Fact]
    public void Shared_bundled_dll_survives_uninstalling_one_of_the_mods_that_ship_it()
    {
        var wallets = _installer.Execute(Plan(WoodStudiosZip("Split Wallets 3318 1.1.2.zip", "WoodStudios.SplitWallets", "Split Wallets", "1.1.0")),
            nexusModId: 3318);
        var talk = _installer.Execute(Plan(WoodStudiosZip("Street Talk 3241 1.0.6.zip", "WoodStudios.StreetTalk", "Street Talk", "1.0.4")),
            nexusModId: 3241);
        Assert.Equal(2, _registry.Records.Count); // distinct names, so neither replaced the other

        _installer.Uninstall(wallets);
        Assert.False(File.Exists(G("Mods", "WoodStudios.SplitWallets.dll")));
        Assert.True(File.Exists(G("Mods", "WoodStudios.Look.dll")));
        Assert.True(File.Exists(G("Mods", "WoodStudios.NpcFix.dll")));
        Assert.True(File.Exists(G("Mods", "WoodStudios.StreetTalk.dll")));

        _installer.Uninstall(talk);
        Assert.False(File.Exists(G("Mods", "WoodStudios.Look.dll"))); // the last owner takes it with it
        Assert.False(File.Exists(G("Mods", "WoodStudios.NpcFix.dll")));
    }

    [Fact]
    public void Local_install_of_one_bundling_mod_does_not_replace_another()
    {
        // With both named "Wood Studios Look", the second (no Nexus ID) was taken for an update of the first
        // and Split Wallets' own dll was deleted.
        _installer.Execute(Plan(WoodStudiosZip("Split Wallets 3318 1.1.2.zip", "WoodStudios.SplitWallets", "Split Wallets", "1.1.0")));
        _installer.Execute(Plan(WoodStudiosZip("Street Talk 3241 1.0.6.zip", "WoodStudios.StreetTalk", "Street Talk", "1.0.4")));
        Assert.Equal(2, _registry.Records.Count);
        Assert.True(File.Exists(G("Mods", "WoodStudios.SplitWallets.dll")));
    }

    [Fact]
    public void RepairRecordNames_renames_records_named_after_a_bundled_helper()
    {
        var wallets = _installer.Execute(Plan(WoodStudiosZip("Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh.zip",
            "WoodStudios.SplitWallets", "Split Wallets", "1.1.0")), nexusModId: 3318,
            sourceArchive: @"C:\S1MM\downloads\Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh.zip");
        var local = _installer.Execute(Plan(WoodStudiosZip("Street Talk 3241 1.0.6.zip",
            "WoodStudios.StreetTalk", "Street Talk", "1.0.4")), sourceArchive: @"C:\mods\Street Talk 3241 1.0.6.zip");
        var typed = _installer.Execute(Plan(WoodStudiosZip("Tobacco Barn 3239 1.3.14.zip",
            "WoodStudios.TobaccoBarn", "Tobacco Barn", "1.3.12")), name: "My Barn", nexusModId: 3239,
            sourceArchive: @"C:\mods\Tobacco Barn 3239 1.3.14.zip");
        // what older versions wrote
        wallets.Name = "Wood Studios Look"; wallets.Version = "1.1.2";
        local.Name = "Wood Studios Look"; local.Version = "1.3.0";
        File.Move(G("Mods", "WoodStudios.StreetTalk.dll"), G("Mods", "WoodStudios.StreetTalk.dll.disabled"));

        Assert.Equal(2, _installer.RepairRecordNames());

        Assert.Equal("Split Wallets", wallets.Name);
        Assert.Equal("1.1.2", wallets.Version); // the Nexus file version stays
        Assert.Equal("Street Talk", local.Name);
        Assert.Equal("1.0.4", local.Version); // was the helper's version
        Assert.Equal("My Barn", typed.Name);
        Assert.Equal(new[] { "My Barn", "Split Wallets", "Street Talk" },
            new InstallRegistry(_regPath).Records.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(0, _installer.RepairRecordNames());
    }

    [Fact]
    public void RepairRecordNames_leaves_records_alone_when_the_archive_name_says_nothing()
    {
        var rec = _installer.Execute(Plan(WoodStudiosZip("download.zip", "WoodStudios.SplitWallets", "Split Wallets", "1.1.0")),
            sourceArchive: @"C:\mods\download.zip");
        rec.Name = "Wood Studios Look";
        Assert.Equal(0, _installer.RepairRecordNames());
        Assert.Equal("Wood Studios Look", rec.Name);
    }

    [Fact]
    public void Uninstall_removes_files_including_disabled_and_prunes_folders()
    {
        var zip = MakeZip("U.zip",
            ("Mods/A.dll", ModDll("A", "A")),
            ("Mods/Sub/Deep/b.bin", new byte[] { 1 }),
            ("UserLibs/Lib.dll", PlainDll("Lib")));
        var rec = _installer.Execute(Plan(zip), name: "U");
        File.Move(G("Mods", "A.dll"), G("Mods", "A.dll.disabled"));
        File.WriteAllText(G("Mods", "Other.dll"), "someone else's");

        var n = _installer.Uninstall(rec);

        Assert.Equal(3, n);
        Assert.False(File.Exists(G("Mods", "A.dll.disabled")));
        Assert.False(File.Exists(G("Mods", "A.dll")));
        Assert.False(Directory.Exists(G("Mods", "Sub")));
        Assert.True(File.Exists(G("Mods", "Other.dll")));
        Assert.True(Directory.Exists(G("Mods")));
        Assert.True(Directory.Exists(G("UserLibs")), "UserLibs folder must not be deleted even when empty");
        Assert.Empty(_registry.Records);
        Assert.Empty(new InstallRegistry(_regPath).Records);
    }

    [Fact]
    public void Uninstall_never_deletes_empty_mods_folder()
    {
        var zip = MakeZip("Only.zip", ("Mods/Only.dll", ModDll("Only", "Only")));
        var rec = _installer.Execute(Plan(zip));
        Assert.Equal(1, _installer.Uninstall(rec));
        Assert.True(Directory.Exists(G("Mods")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(G("Mods")));
        Assert.True(File.Exists(G(GameConstants.ExeName)));
    }

    [Fact]
    public void Uninstall_with_lowercase_mods_folder()
    {
        using var t = new TempDir();
        var root = FakeGame.Create(t);
        Directory.CreateDirectory(Path.Combine(root, "mods"));
        var game = GameLocator.Inspect(root);
        var reg = new InstallRegistry(t.Combine("reg.json"));
        var inst = new ModInstaller(game, reg);
        var zip = Zip.Create(t.Combine("z.zip"), ("Mods/Sub/A.dll", ModDll("A", "A")));
        var plan = inst.Plan(zip);
        var rec = inst.Execute(plan);
        Assert.True(File.Exists(Path.Combine(root, "mods", "Sub", "A.dll")));
        Assert.Equal(new[] { "mods" }, Directory.GetDirectories(root).Select(Path.GetFileName).Where(n => n!.Equals("mods", StringComparison.OrdinalIgnoreCase)));

        inst.Uninstall(rec);
        Assert.False(Directory.Exists(Path.Combine(root, "mods", "Sub")));
        Assert.True(Directory.Exists(Path.Combine(root, "mods")));
    }

    [Fact]
    public void FindOwner_works_for_enabled_and_disabled_paths()
    {
        var zip = MakeZip("F.zip", ("Mods/F.dll", ModDll("F", "F")));
        var rec = _installer.Execute(Plan(zip));
        Assert.Same(rec, _installer.FindOwner(G("Mods", "F.dll")));
        Assert.Same(rec, _installer.FindOwner(G("Mods", "F.dll.disabled")));
        Assert.Same(rec, _installer.FindOwner(G("mods", "f.DLL")));
        Assert.Null(_installer.FindOwner(G("Mods", "Other.dll")));
    }

    [Fact]
    public void Installing_a_bare_dll_works()
    {
        var src = _tmp.Combine("downloads", "Bare Mod-55-1-0-1712345678.dll");
        TestAssemblies.Emit(src, "BareMod", MelonKind.Mod, "Bare Mod", "3.1.0");
        var plan = Plan(src);
        Assert.Equal(new[] { Rel("Mods", "Bare Mod-55-1-0-1712345678.dll") }, Targets(plan));
        Assert.Equal("Bare Mod", plan.SuggestedName);
        Assert.Equal("3.1.0", plan.SuggestedVersion);
        var rec = _installer.Execute(plan);
        Assert.True(File.Exists(G("Mods", "Bare Mod-55-1-0-1712345678.dll")));
        Assert.True(File.Exists(src)); // source untouched
        Assert.Single(rec.Files);
    }

    [Fact]
    public void Bare_plain_dll_goes_to_userlibs()
    {
        var src = TestAssemblies.EmitPlain(_tmp.Combine("downloads", "Helper.dll"));
        var plan = Plan(src);
        Assert.Equal(new[] { Rel("UserLibs", "Helper.dll") }, Targets(plan));
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Plan_missing_file_throws()
    {
        Assert.Throws<FileNotFoundException>(() => _installer.Plan(_tmp.Combine("nope.zip")));
    }

    [Theory]
    [InlineData("Cool Mod-123-1-2-0-1712345678", "Cool Mod")]
    [InlineData("Cool-Mod-123-1-0", "Cool-Mod")]
    [InlineData("SimpleName", "SimpleName")]
    [InlineData("12345", "12345")]
    public void CleanArchiveName(string input, string expected) => Assert.Equal(expected, ModInstaller.CleanArchiveName(input));

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("readme.txt", true)]
    [InlineData("License.txt", true)]
    [InlineData("changelog.txt", true)]
    [InlineData("config.txt", false)]
    [InlineData("ModConfig.txt", false)]
    [InlineData("Mod.dll", false)]
    [InlineData("settings.json", false)]
    [InlineData("credits.png", true)]
    public void IsDocFile(string name, bool expected) => Assert.Equal(expected, ModInstaller.IsDocFile(name));

    [Theory]
    [InlineData("a.zip", true)]
    [InlineData("a.7Z", true)]
    [InlineData("a.rar", true)]
    [InlineData("a.dll", true)]
    [InlineData("a.exe", false)]
    public void IsSupportedFile(string name, bool expected) => Assert.Equal(expected, ModInstaller.IsSupportedFile(name));

    [Fact]
    public void Registry_with_corrupt_json_starts_empty()
    {
        var p = _tmp.File("bad.json", "{not json");
        Assert.Empty(new InstallRegistry(p).Records);
    }

    [Fact]
    public void Registry_ForGame_uses_given_dir_and_is_stable()
    {
        var a = InstallRegistry.ForGame(_game, _tmp.Combine("appdata"));
        a.Records.Add(new InstallRecord { Name = "x" });
        a.Save();
        var b = InstallRegistry.ForGame(_game with { }, _tmp.Combine("appdata"));
        Assert.Single(b.Records);
        Assert.Single(Directory.GetFiles(_tmp.Combine("appdata", "installs"), "*.json"));
    }
}
