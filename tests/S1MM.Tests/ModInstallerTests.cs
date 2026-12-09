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

    // Every test class that plans an install unpacks into the same %TEMP%\S1MM\staging, and xUnit runs classes in
    // parallel. A new folder there during a test can belong to another class (and be in use), so a test must not
    // diff the folder or delete what it didn't create. Its archive carries a marker file nobody else has instead;
    // the staging folder holding the marker is the one this test left behind.
    private static string StagingParent => Path.Combine(Path.GetTempPath(), "S1MM", "staging");

    private static string NewMarker() => $"marker-{Guid.NewGuid():N}.txt";

    /// <summary>Deletes the staging folders <paramref name="marker"/> was unpacked into, and returns them.</summary>
    private static List<string> RemoveStagingFoldersHolding(string marker)
    {
        var found = new List<string>();
        try { found.AddRange(Directory.EnumerateDirectories(StagingParent).Where(d => File.Exists(Path.Combine(d, marker)))); }
        catch (DirectoryNotFoundException) { /* no staging root, so nothing was left in it */ }
        foreach (var d in found) { try { Directory.Delete(d, true); } catch { } }
        return found;
    }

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
    public void Thunderstore_package_files_at_archive_root_are_not_installed()
    {
        // The layout Wood Studios ships: the package files sit beside the Mods folder.
        var zip = MakeZip("Arsenal 3202 1.4.9.zip",
            ("manifest.json", Zip.Text(ThunderstoreManifest)),
            ("icon.png", FakeGame.RandomBytes()),
            ("README.md", Zip.Text("r")),
            ("CHANGELOG.md", Zip.Text("c")),
            ("Mods/WoodStudios.Arsenal.dll", ModDll("WoodStudios.Arsenal", "Arsenal")));
        var plan = Plan(zip);

        // Only the mod is left. The manifest and icon.png are dropped like the docs: not planned at all (not even
        // as a skipped entry) and with no warning, which would open the install dialog on every one-click install.
        var planned = Assert.Single(plan.Files);
        Assert.Equal(Rel("Mods", "WoodStudios.Arsenal.dll"), planned.TargetRelative);
        Assert.Empty(plan.Warnings);

        var rec = _installer.Execute(plan);
        Assert.False(File.Exists(G("UserData", "manifest.json")));
        Assert.False(File.Exists(G("Mods", "icon.png")));
        Assert.Empty(Directory.GetFiles(G("Mods"), "*.png")); // and it wasn't turned into the mod's own picture either
        Assert.Equal(new[] { Rel("Mods", "WoodStudios.Arsenal.dll") }, rec.Files);
    }

    [Theory]
    [InlineData("A.dll", "manifest.json", "icon.png")]                               // loose dll, no Mods folder
    [InlineData("Wrapped/Mods/A.dll", "Wrapped/manifest.json", "Wrapped/icon.png")]  // everything inside one wrapper folder
    public void Thunderstore_package_files_are_dropped_in_any_archive_layout(string dll, string manifest, string icon)
    {
        var zip = MakeZip("Layout.zip",
            (manifest, Zip.Text(ThunderstoreManifest)), (icon, FakeGame.RandomBytes()), (dll, ModDll("A", "A")));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "A.dll") }, Targets(plan));
        Assert.Empty(plan.Warnings);
        ModInstaller.Cleanup(plan);
    }

    [Theory]
    [InlineData(null)]                       // no manifest.json at all
    [InlineData("""{"entries":[1,2,3]}""")]  // a manifest.json that isn't a Thunderstore one
    public void Root_icon_png_without_a_package_manifest_still_installs(string? manifest)
    {
        var entries = new List<(string, byte[])> { ("Mods/A.dll", ModDll("A", "A")), ("icon.png", FakeGame.RandomBytes()) };
        if (manifest != null) entries.Add(("manifest.json", Zip.Text(manifest)));
        var plan = Plan(MakeZip("Icon.zip", entries.ToArray()));
        Assert.Contains(Rel("Mods", "icon.png"), Targets(plan));
        Assert.Empty(plan.Warnings);

        _installer.Execute(plan);
        Assert.True(File.Exists(G("Mods", "icon.png")));
    }

    [Fact]
    public void Icon_in_the_mods_own_folder_is_kept_when_the_package_icon_is_dropped()
    {
        // Mods/<name>/icon.png is where the mod list and the in-game menu look for a mod's picture, so it stays.
        var zip = MakeZip("Pic.zip",
            ("manifest.json", Zip.Text(ThunderstoreManifest)),
            ("icon.png", FakeGame.RandomBytes(seed: 1)),
            ("Mods/A.dll", ModDll("A", "A")),
            ("Mods/A/icon.png", FakeGame.RandomBytes(seed: 2)));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "A.dll"), Rel("Mods", "A", "icon.png") }, Targets(plan));

        _installer.Execute(plan);
        Assert.Equal(Path.GetFullPath(G("Mods", "A", "icon.png")), S1MM.InGame.ModCatalog.FindIcon(G("Mods"), "A.dll"));
    }

    [Fact]
    public void Root_json_that_is_not_a_package_manifest_still_goes_to_userdata()
    {
        var zip = MakeZip("Cfg.zip",
            ("Mods/A.dll", ModDll("A", "A")),
            ("manifest.json", Zip.Text("""{"entries":[1,2,3]}""")),  // somebody else's manifest.json
            ("ModA.json", Zip.Text(ThunderstoreManifest)));          // only a file called manifest.json is package metadata
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "A.dll"), Rel("UserData", "ModA.json"), Rel("UserData", "manifest.json") }, Targets(plan));
        Assert.Empty(plan.Warnings);

        _installer.Execute(plan);
        Assert.Equal("""{"entries":[1,2,3]}""", File.ReadAllText(G("UserData", "manifest.json")));
        Assert.Equal(ThunderstoreManifest, File.ReadAllText(G("UserData", "ModA.json")));
    }

    [Fact]
    public void Json_inside_userdata_folder_still_installs()
    {
        // Only loose files beside the mod folders are package metadata; what the author put in UserData/ is theirs.
        var zip = MakeZip("Ud.zip",
            ("Mods/A.dll", ModDll("A", "A")),
            ("UserData/SomeMod/settings.json", Zip.Text("""{"volume":5}""")),
            ("UserData/manifest.json", Zip.Text(ThunderstoreManifest)));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "A.dll"), Rel("UserData", "SomeMod", "settings.json"), Rel("UserData", "manifest.json") }, Targets(plan));

        _installer.Execute(plan);
        Assert.Equal("""{"volume":5}""", File.ReadAllText(G("UserData", "SomeMod", "settings.json")));
        Assert.Equal(ThunderstoreManifest, File.ReadAllText(G("UserData", "manifest.json")));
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
        Assert.False(plan.IsMelonLoaderInstaller);
        ModInstaller.Cleanup(plan);
    }

    [Theory]
    [InlineData("MelonLoader.Installer.exe")]                         // the Nexus "MelonLoader" download (mod 1196)
    [InlineData("MelonLoader Installer/MelonLoader.Installer.exe")]   // wrapped in a folder
    [InlineData("MelonLoader/MelonLoader.Installer.exe")]             // in a folder named like the loader's own
    public void MelonLoader_installer_archive_installs_nothing(string entry)
    {
        var zip = MakeZip("MelonLoader-1196-4-2-0-1757823752.zip", (entry, FakeGame.RandomBytes()), ("README.md", Zip.Text("r")));
        var plan = Plan(zip);
        Assert.True(plan.IsMelonLoaderInstaller);
        Assert.False(plan.IsMelonLoader);
        Assert.Empty(Targets(plan));
        Assert.Contains(plan.Warnings, w => w.Contains("MelonLoader installer"));

        // Even if it were executed, nothing lands in the game folder.
        var record = _installer.Execute(plan);
        Assert.Empty(record.Files);
        Assert.False(File.Exists(G("Mods", "MelonLoader.Installer.exe")));
        Assert.False(File.Exists(G("MelonLoader", "MelonLoader.Installer.exe")));
    }

    [Fact]
    public void Stray_program_in_mod_archive_is_skipped_and_reported()
    {
        var zip = MakeZip("ModWithExe.zip",
            ("CoolMod.dll", ModDll("CoolMod", "Cool Mod")),
            ("Setup.exe", FakeGame.RandomBytes()),
            ("run.bat", Zip.Text("@echo off")),
            ("Mods/Other.dll", ModDll("Other", "Other")),
            ("Mods/Updater.exe", FakeGame.RandomBytes(seed: 2)),
            ("MelonLoader.Installer.exe", FakeGame.RandomBytes(seed: 3)));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "CoolMod.dll"), Rel("Mods", "Other.dll") }, Targets(plan));
        Assert.False(plan.IsMelonLoaderInstaller); // the mod inside still installs
        Assert.Contains(plan.Warnings, w => w.Contains("Setup.exe"));
        Assert.Contains(plan.Warnings, w => w.Contains("run.bat"));
        Assert.Contains(plan.Warnings, w => w.Contains("Updater.exe"));
        Assert.Contains(plan.Warnings, w => w.Contains("MelonLoader.Installer.exe") && w.Contains("MelonLoader installer"));

        var record = _installer.Execute(plan);
        Assert.True(File.Exists(G("Mods", "CoolMod.dll")));
        Assert.DoesNotContain(record.Files, f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(G("Mods"), "*.exe"));
    }

    [Fact]
    public void Program_inside_a_mods_own_folder_is_kept()
    {
        var zip = MakeZip("Helper.zip",
            ("Mods/ModA.dll", ModDll("ModA", "Mod A")),
            ("Mods/ModA/tools/helper.exe", FakeGame.RandomBytes()));
        var plan = Plan(zip);
        Assert.Equal(new[] { Rel("Mods", "ModA.dll"), Rel("Mods", "ModA", "tools", "helper.exe") }, Targets(plan));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Archive_with_only_other_programs_is_not_the_melonloader_installer()
    {
        var zip = MakeZip("Tool.zip", ("SaveEditor.exe", FakeGame.RandomBytes()));
        var plan = Plan(zip);
        Assert.Empty(Targets(plan));
        Assert.False(plan.IsMelonLoaderInstaller);
        Assert.Contains(plan.Warnings, w => w.Contains("Nothing installable"));
        Assert.Contains(plan.Warnings, w => w.Contains("SaveEditor.exe"));
    }

    [Theory]
    [InlineData("MelonLoader.Installer.exe", true)]
    [InlineData("melonloader.installer.EXE", true)]
    [InlineData("MelonLoader.Installer.dll", false)]
    [InlineData("MelonLoader.dll", false)]
    [InlineData("Setup.exe", false)]
    public void IsMelonLoaderInstallerFile(string name, bool expected) =>
        Assert.Equal(expected, ModInstaller.IsMelonLoaderInstallerFile(name));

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
        var marker = NewMarker();
        var zip = MakeZip("Evil.zip", (marker, Zip.Text("x")), ("Mods/ok.dll", ModDll("ok", "ok")), (entry, Zip.Text("pwned")));
        var outside = Path.Combine(StagingParent, "evil.dll");
        var outside2 = Path.Combine(Path.GetTempPath(), "S1MM", "evil.dll");
        var before = File.Exists(outside) || File.Exists(outside2);

        Assert.Throws<InvalidDataException>(() => _installer.Plan(zip));

        // Clean up this plan's staging folder if it was left behind (the leak is asserted separately).
        RemoveStagingFoldersHolding(marker);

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
        var marker = NewMarker();
        var zip = MakeZip("Evil.zip", (marker, Zip.Text("x")), ("Mods/ok.dll", ModDll("ok", "ok")), ("../evil.dll", Zip.Text("pwned")));

        // The check below only means something if the marker is already on disk when the slip entry throws.
        var probe = _tmp.Combine("probe");
        Directory.CreateDirectory(probe);
        Assert.Throws<InvalidDataException>(() => ModInstaller.ExtractArchive(zip, probe));
        Assert.True(File.Exists(Path.Combine(probe, marker)));

        Assert.Throws<InvalidDataException>(() => _installer.Plan(zip));

        Assert.Empty(RemoveStagingFoldersHolding(marker));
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

    // A Wood Studios style package for one mod: manifest.json and icon.png beside its Mods folder.
    private string PackageZip(string mod) => MakeZip($"{mod} 1.5.0.zip",
        ("manifest.json", Zip.Text(ThunderstoreManifest)),
        ("icon.png", FakeGame.RandomBytes()),
        ($"Mods/WoodStudios.{mod}.dll", ModDll($"WoodStudios.{mod}", mod)));

    // What the old planner left behind: an install record that lists the given files, which are on disk.
    private void SeedOldInstall(string mod, int nexusModId, params string[] extraFiles)
    {
        var files = new List<string> { Rel("Mods", $"WoodStudios.{mod}.dll") };
        files.AddRange(extraFiles);
        foreach (var rel in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(G(rel))!);
            File.WriteAllText(G(rel), "old");
        }
        _registry.Records.Add(new InstallRecord { Name = mod, NexusModId = nexusModId, Files = files });
    }

    [Fact]
    public void Update_removes_the_manifest_an_earlier_install_wrote_to_userdata()
    {
        // The first Wood Studios mod installed owns UserData/manifest.json.
        SeedOldInstall("Arsenal", 3202, Rel("UserData", "manifest.json"));

        var rec = _installer.Execute(Plan(PackageZip("Arsenal")), nexusModId: 3202);

        // The new version no longer ships it, so the usual "delete what the update dropped" step takes it away.
        Assert.False(File.Exists(G("UserData", "manifest.json")));
        Assert.Equal(new[] { Rel("Mods", "WoodStudios.Arsenal.dll") }, rec.Files);
        Assert.Same(rec, Assert.Single(_registry.Records));
    }

    [Fact]
    public void Update_removes_the_icon_an_earlier_install_wrote_to_mods()
    {
        SeedOldInstall("Arsenal", 3202, Rel("Mods", "icon.png"));

        var rec = _installer.Execute(Plan(PackageZip("Arsenal")), nexusModId: 3202);

        Assert.False(File.Exists(G("Mods", "icon.png")));
        Assert.Equal(new[] { Rel("Mods", "WoodStudios.Arsenal.dll") }, rec.Files);
    }

    [Fact]
    public void Update_keeps_the_shared_icon_until_the_last_install_that_lists_it_is_updated()
    {
        // Every package installed by the old planner wrote (and recorded) the same Mods/icon.png.
        SeedOldInstall("Arsenal", 3202, Rel("Mods", "icon.png"));
        SeedOldInstall("Backpacks", 3195, Rel("Mods", "icon.png"));

        var arsenal = _installer.Execute(Plan(PackageZip("Arsenal")), nexusModId: 3202);
        Assert.True(File.Exists(G("Mods", "icon.png")), "Backpacks still lists it");
        Assert.DoesNotContain(Rel("Mods", "icon.png"), arsenal.Files);
        Assert.Contains(Rel("Mods", "icon.png"), _registry.Records.Single(r => r.Name == "Backpacks").Files);

        var backpacks = _installer.Execute(Plan(PackageZip("Backpacks")), nexusModId: 3195);
        Assert.False(File.Exists(G("Mods", "icon.png")), "nothing lists it any more");
        Assert.DoesNotContain(Rel("Mods", "icon.png"), backpacks.Files);
        Assert.Equal(2, _registry.Records.Count);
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

    // ---- helpers bundled with several mods (Wood Studios mods each ship Mods/WoodStudios.Look.dll etc.) ----

    private static byte[] Look(string version) => ModDll("WoodStudios.Look", "Wood Studios Look", version: version);

    /// <summary>A Wood Studios style archive: the mod's own dll plus the shared helper.</summary>
    private string WoodZip(string mod, string version, byte[] look) =>
        MakeZip($"{mod} {version}.zip",
            ("Mods/WoodStudios.Look.dll", look),
            ($"Mods/WoodStudios.{mod}.dll", ModDll("WoodStudios." + mod, mod, version: version)));

    [Fact]
    public void Shared_helper_is_not_downgraded_by_a_mod_bundling_an_older_copy()
    {
        var newer = Look("1.3.0");
        var tobacco = _installer.Execute(Plan(WoodZip("TobaccoBarn", "1.3.14", newer)), "Tobacco Barn", nexusModId: 3239);

        var plan = Plan(WoodZip("EdiblesKitchen", "1.7.2", Look("1.2.0")));
        var edibles = _installer.Execute(plan, "Edibles Kitchen", nexusModId: 3210);

        Assert.Equal(newer, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.True(File.Exists(G("Mods", "WoodStudios.EdiblesKitchen.dll")));
        Assert.Contains(plan.Warnings, w => w.StartsWith("Kept the newer WoodStudios.Look.dll (1.3.0) already installed") && w.Contains("1.2.0"));
        // still listed by both, so uninstalling either keeps it for the other
        Assert.Contains(Rel("Mods", "WoodStudios.Look.dll"), edibles.Files);
        Assert.Contains(Rel("Mods", "WoodStudios.Look.dll"), new InstallRegistry(_regPath).Records.Single(r => r.Name == "Edibles Kitchen").Files);
        _installer.Uninstall(tobacco);
        Assert.Equal(newer, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        _installer.Uninstall(edibles);
        Assert.False(File.Exists(G("Mods", "WoodStudios.Look.dll")));
    }

    [Fact]
    public void Updating_a_mod_does_not_downgrade_a_helper_another_mod_shares()
    {
        // Edibles Kitchen lists the helper itself, but so does Tobacco Barn: still shared.
        _installer.Execute(Plan(WoodZip("EdiblesKitchen", "1.7.5", Look("1.3.0"))), "Edibles Kitchen", nexusModId: 3210);
        _installer.Execute(Plan(WoodZip("TobaccoBarn", "1.3.14", Look("1.3.0"))), "Tobacco Barn", nexusModId: 3239);
        var kept = File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll"));

        var plan = Plan(WoodZip("EdiblesKitchen", "1.7.3", Look("1.2.0")));
        _installer.Execute(plan, "Edibles Kitchen", nexusModId: 3210);

        Assert.Equal(kept, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.Contains(plan.Warnings, w => w.Contains("WoodStudios.Look.dll (1.3.0)"));
        Assert.Equal(2, _installer.FindOwners(G("Mods", "WoodStudios.Look.dll")).Count);
    }

    [Fact]
    public void Shared_older_helper_is_replaced_by_a_newer_copy()
    {
        _installer.Execute(Plan(WoodZip("Backpacks", "1.0.8", Look("1.2.0"))), "Backpacks", nexusModId: 3195);
        var newer = Look("1.3.0");
        var plan = Plan(WoodZip("Arsenal", "1.4.9", newer));
        _installer.Execute(plan, "Arsenal", nexusModId: 3202);

        Assert.Equal(newer, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Shared_helper_of_the_same_version_is_left_alone()
    {
        var first = Look("1.3.0");
        _installer.Execute(Plan(WoodZip("Backpacks", "1.0.11", first)), "Backpacks", nexusModId: 3195);
        var stamp = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(G("Mods", "WoodStudios.Look.dll"), stamp);

        var plan = Plan(WoodZip("Arsenal", "1.4.9", Look("1.3.0")));
        var arsenal = _installer.Execute(plan, "Arsenal", nexusModId: 3202);

        Assert.Equal(first, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(G("Mods", "WoodStudios.Look.dll"))); // not rewritten
        Assert.Empty(plan.Warnings);
        Assert.Contains(Rel("Mods", "WoodStudios.Look.dll"), arsenal.Files);
    }

    [Fact]
    public void A_mods_own_files_are_replaced_even_by_an_older_version()
    {
        // Only Backpacks lists the helper: downgrading Backpacks is the user's choice and takes it along.
        _installer.Execute(Plan(WoodZip("Backpacks", "1.0.11", Look("1.3.0"))), "Backpacks", nexusModId: 3195);
        var older = Look("1.2.0");
        var plan = Plan(WoodZip("Backpacks", "1.0.8", older));
        _installer.Execute(plan, "Backpacks", nexusModId: 3195);

        Assert.Equal(older, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.Equal("1.2.0", MelonInfoReader.Read(G("Mods", "WoodStudios.Look.dll")).Version);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void A_newer_dll_no_install_lists_is_replaced_as_before()
    {
        File.WriteAllBytes(G("Mods", "WoodStudios.Look.dll"), Look("1.3.0")); // placed by hand
        var older = Look("1.2.0");
        _installer.Execute(Plan(WoodZip("Arsenal", "1.4.9", older)), "Arsenal", nexusModId: 3202);
        Assert.Equal(older, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
    }

    [Theory]
    [InlineData(false)] // neither copy has a readable version
    [InlineData(true)]  // the installed copy has one, the incoming one doesn't
    public void Shared_helper_whose_versions_cant_be_compared_is_overwritten(bool installedReadable)
    {
        var installed = installedReadable ? Look("1.3.0") : FakeGame.RandomBytes(2048, seed: 1);
        _installer.Execute(Plan(WoodZip("Backpacks", "1.0.11", installed)), "Backpacks", nexusModId: 3195);
        var incoming = FakeGame.RandomBytes(2048, seed: 2);
        var plan = Plan(WoodZip("Arsenal", "1.4.9", incoming));
        var arsenal = _installer.Execute(plan, "Arsenal", nexusModId: 3202);

        Assert.Equal(incoming, File.ReadAllBytes(G("Mods", "WoodStudios.Look.dll")));
        Assert.Contains(Rel("Mods", "WoodStudios.Look.dll"), arsenal.Files);
        Assert.DoesNotContain(plan.Warnings, w => w.StartsWith("Kept"));
    }

    [Fact]
    public void FindOwner_reports_a_file_listed_by_two_installs_as_shared()
    {
        var backpacks = _installer.Execute(Plan(WoodZip("Backpacks", "1.0.11", Look("1.3.0"))), "Backpacks", nexusModId: 3195);
        var arsenal = _installer.Execute(Plan(WoodZip("Arsenal", "1.4.9", Look("1.3.0"))), "Arsenal", nexusModId: 3202);

        // the helper: no single owner, so it never gets Backpacks' Nexus ID
        Assert.Null(_installer.FindOwner(G("Mods", "WoodStudios.Look.dll")));
        Assert.Null(_installer.FindOwner(G("Mods", "WoodStudios.Look.dll.disabled")));
        var owners = _installer.FindOwners(G("Mods", "WoodStudios.Look.dll"));
        Assert.Equal(2, owners.Count);
        Assert.Contains(backpacks, owners);
        Assert.Contains(arsenal, owners);

        // each mod's own dll is unchanged
        Assert.Same(backpacks, _installer.FindOwner(G("Mods", "WoodStudios.Backpacks.dll")));
        Assert.Same(arsenal, _installer.FindOwner(G("Mods", "WoodStudios.Arsenal.dll")));
        Assert.Same(arsenal, Assert.Single(_installer.FindOwners(G("Mods", "WoodStudios.Arsenal.dll"))));
        Assert.Empty(_installer.FindOwners(G("Mods", "Other.dll")));

        // once only one install lists it, it's that mod's file again
        _installer.Uninstall(backpacks);
        Assert.Same(arsenal, _installer.FindOwner(G("Mods", "WoodStudios.Look.dll")));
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
    // the old Nexus form "<name>-<mod id>-<version>-<unix time>", as found in real downloads folders
    [InlineData("MelonLoader-1196-4-2-0-1757823752", "MelonLoader")]
    [InlineData("POLICE OVERHAUL HYLAND ENFORCEMENT SYSTEM-1891-1-1777252075", "POLICE OVERHAUL HYLAND ENFORCEMENT SYSTEM")]
    [InlineData("Auto Clear Completed Deals-302-1-4-3-1746865458", "Auto Clear Completed Deals")]
    [InlineData("MelonLoader x64-702-0-6-2-1715603856", "MelonLoader x64")]
    [InlineData("manor-380-1-1744072058", "manor")]
    [InlineData("CartelInfluenceEnhanced-0.3.0-1225-0-30-1760633229", "CartelInfluenceEnhanced-0.3.0")]
    [InlineData("DealsGoneWrong.IL2CPP 1.2-869-1-2-1772941291", "DealsGoneWrong.IL2CPP 1.2")]
    [InlineData("NoKitchenInBungalow Il2Cpp 1.2.0-864-1-2-0-1767874345", "NoKitchenInBungalow Il2Cpp 1.2.0")]
    public void CleanArchiveName(string input, string expected) => Assert.Equal(expected, ModInstaller.CleanArchiveName(input));

    // The form Nexus and Vortex name downloads in now: "<name> <mod id> <version> <upload time> <random id>".
    [Theory]
    // real names from a downloads folder
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh", "Split Wallets")]
    [InlineData("S1API Forked 3.2.0 1194 3.2.0 2026-08-16T10-24Z KXeTeCe6i", "S1API Forked")]
    [InlineData("S1API Forked 3.2.5 1194 3.2.5 2026-12-04T02-06Z DwYKYVENB", "S1API Forked")]
    [InlineData("Backpacks 3195 1.0.11 2026-12-07T09-50Z Lgs3st8AA", "Backpacks")]
    [InlineData("Edibles Kitchen 3210 1.7.5 2026-12-07T09-58Z 3y4l4hOdr", "Edibles Kitchen")]
    [InlineData("Fortify Your Base 3088 9.6.5 2026-12-07T17-55Z QZg7gIHgO", "Fortify Your Base")]
    [InlineData("Arsenal (with Blow Dart) 3202 1.4.9 2026-12-07T09-15Z 98KZK45pB", "Arsenal (with Blow Dart)")]
    [InlineData("Health with Settings (Requires MelonLoader) 3174 0.3.16 2026-12-01T10-37Z 98KZK4Kwc", "Health with Settings (Requires MelonLoader)")]
    [InlineData("Prize Fighter - Boxing Career 3242 1.1.12 2026-12-07T17-33Z FR5M5OQ5R", "Prize Fighter - Boxing Career")]
    [InlineData("Mod Manager - Phone App 397 2.2.4 2026-08-01T00-21Z EkF6FW9uC", "Mod Manager - Phone App")]
    [InlineData("Warehouse Always Open 189 1.0.2.6b 2026-08-25T09-18Z JlIYILIxk", "Warehouse Always Open")] // a letter in the version
    [InlineData("Drones 1653 1.2.0a 2026-08-09T10-18Z pH8W8y8Qf", "Drones")]
    [InlineData("HylandPulse 3369 1 2026-12-04T17-29Z hKGgG0Uj1", "HylandPulse")] // a version that is a single number
    [InlineData("PlayerHUDPlus 2642 6 2026-09-24T21-39Z JlIYILIce", "PlayerHUDPlus")]
    [InlineData("MyPhone (Fix for v0.4.8) 2117 1.3.0 2026-12-05T23-04Z QZg7gIH87", "MyPhone (Fix for v0.4.8)")] // another version, so part of the name
    // the file name repeats the file's version: that is not part of the mod's name
    [InlineData("Corner Map 1.2.0 3257 1.2.0 2026-11-26T02-57Z gTnynDnAE", "Corner Map")]
    [InlineData("Enhanced Storage - Backpack 0.1.6 2734 0.1.6 2026-09-27T12-30Z Yp9e9398g", "Enhanced Storage - Backpack")]
    [InlineData("Northtown Island - MapExpansion 1.0.5 3310 1.0.5 2026-11-26T02-14Z cGjsjMjlW", "Northtown Island - MapExpansion")]
    [InlineData("FirstShadyNational 1.0.0 2725 1 2026-09-26T03-10Z OoS2SUScS", "FirstShadyNational")] // 1.0.0 is 1
    // a version in the middle of the name stays
    [InlineData("DealerPlus 1.0.0 IL2CPP Vortex 3113 1 2026-11-11T15-39Z snV4VmVup", "DealerPlus 1.0.0 IL2CPP Vortex")]
    [InlineData("More Guns Forked 1.6.6 IL2CPP 2528 1.6.6 2026-09-09T18-14Z GeQnQJQHg", "More Guns Forked 1.6.6 IL2CPP")]
    [InlineData("Agent47Hitman V5.0.2 IL2CPP 3375 1 2026-12-04T18-03Z lBupug2Dq", "Agent47Hitman V5.0.2 IL2CPP")]
    [InlineData("InventoryStackOverhaul V1.0.6 - IL2CPP 2586 1.0.6 2026-09-14T19-11Z pH8W8y8Zs", "InventoryStackOverhaul V1.0.6 - IL2CPP")]
    [InlineData("PhoneScroll V1.4 NexusRelease 1638 1.4.0 2026-07-12T14-27Z ZOTvTu06o", "PhoneScroll V1.4 NexusRelease")]
    // variants: no random id, underscores for spaces, ":" saved as "_", seconds in the time
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10-28Z", "Split Wallets")]
    [InlineData("Split_Wallets_3318_1.1.2_2026-12-07T10-28Z_60MtMinZh", "Split_Wallets")]
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10_28Z 60MtMinZh", "Split Wallets")]
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10-28-05Z 60MtMinZh", "Split Wallets")]
    [InlineData("Mod_2_Reloaded 123 1.0 2026-12-07T10-28Z abc", "Mod_2_Reloaded")]
    // the version in the name: "v" in front, a dash in front, another version, a bare number
    [InlineData("Corner Map v1.2.0 3257 1.2.0 2026-11-26T02-57Z gTnynDnAE", "Corner Map")]
    [InlineData("Corner Map - 1.2.0 3257 1.2.0 2026-11-26T02-57Z gTnynDnAE", "Corner Map")]
    [InlineData("Corner Map 1.2.0 3257 1.3.0 2026-11-26T02-57Z gTnynDnAE", "Corner Map 1.2.0")]
    [InlineData("Northtown Island 2 3310 2 2026-11-26T02-14Z cGjsjMjlW", "Northtown Island 2")]
    [InlineData("Mod 3000 3310 1.0.5 2026-11-26T02-14Z cGjsjMjlW", "Mod 3000")]
    [InlineData("1.2.0 3257 1.2.0 2026-11-26T02-57Z gTnynDnAE", "1.2.0")] // never leaves nothing
    public void CleanArchiveName_strips_the_newer_nexus_download_suffix(string input, string expected) =>
        Assert.Equal(expected, ModInstaller.CleanArchiveName(input));

    [Theory]
    // names people give a download themselves, and two Vortex folder names made from archives like that
    [InlineData("Mod Name v1.2")]
    [InlineData("ModName_1.0.0")]
    [InlineData("MelonLoader.x64")]
    [InlineData("MelonLoader.x64.1.1")]
    // trailing numbers that belong to the name
    [InlineData("Northtown Island 2")]
    [InlineData("Mod 3000")]
    [InlineData("Mod 3000 1.0.0")]
    // nearly the newer form, but the upload time is not all there
    [InlineData("Split Wallets 3318 1.1.2")]
    [InlineData("Split Wallets 3318 1.1.2 60MtMinZh")]
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07 60MtMinZh")]
    [InlineData("Split Wallets 3318 1.1.2 2026-12-07T10-28 60MtMinZh")]
    // nearly the newer form, but a part is missing
    [InlineData("Split Wallets 1.1.2 2026-12-07T10-28Z 60MtMinZh")]
    [InlineData("Mod 2026-12-07T10-28Z")]
    [InlineData("collection_p6h09p_184_2026-09-09T19-19-40Z")]
    [InlineData("3318 1.1.2 2026-12-07T10-28Z 60MtMinZh")]
    public void CleanArchiveName_keeps_names_that_are_not_nexus_downloads(string name) =>
        Assert.Equal(name, ModInstaller.CleanArchiveName(name));

    [Fact]
    public void Archive_without_a_melon_name_is_named_after_its_cleaned_file_name()
    {
        var zip = MakeZip("Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh.zip", ("Mods/SplitWallets.dll", PlainDll("SplitWallets")));
        var plan = Plan(zip);
        Assert.Equal("Split Wallets", plan.SuggestedName);
        ModInstaller.Cleanup(plan);
    }

    [Fact]
    public void Newer_download_of_a_mod_without_a_melon_name_replaces_the_older_one()
    {
        // only the version, the upload time and the random id differ between the two file names
        var v1 = MakeZip("Split Wallets 3318 1.1.0 2026-11-28T01-41Z 2LfRfqfPx.zip", ("Mods/SplitWallets.dll", PlainDll("SplitWallets")));
        _installer.Execute(Plan(v1));
        var v2 = MakeZip("Split Wallets 3318 1.1.2 2026-12-07T10-28Z 60MtMinZh.zip", ("Mods/SplitWallets.dll", PlainDll("SplitWallets")));
        var r2 = _installer.Execute(Plan(v2));

        var rec = Assert.Single(_registry.Records);
        Assert.Equal("Split Wallets", rec.Name);
        Assert.Equal(r2.Id, rec.Id);
    }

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
    [InlineData("manifest.json", ThunderstoreManifest, true)]
    [InlineData("Manifest.JSON", ThunderstoreManifest, true)]
    [InlineData("manifest.json", """{"name":"X","version_number":"1.0.0","dependencies":[]}""", true)]
    [InlineData("manifest.json", """{"name":"X","version_number":"1.0.0","website_url":""}""", true)]
    [InlineData("manifest.json", """{ /* hand edited */ "name":"X","version_number":"1.0.0","dependencies":[], }""", true)]
    [InlineData("manifest.json", """{"name":"X","version_number":"1.0.0"}""", false)]                        // nothing else Thunderstore-specific
    [InlineData("manifest.json", """{"name":"X","version":"1.0.0","dependencies":[]}""", false)]             // "version", not "version_number"
    [InlineData("manifest.json", """{"version_number":"1.0.0","dependencies":[]}""", false)]                 // no name
    [InlineData("manifest.json", """{"name":"X","version_number":1,"dependencies":[]}""", false)]            // version isn't text
    [InlineData("manifest.json", """{"name":"X","version_number":"1.0.0","dependencies":"none"}""", false)]  // dependencies isn't a list
    [InlineData("manifest.json", """[{"name":"X","version_number":"1.0.0","dependencies":[]}]""", false)]    // not an object
    [InlineData("manifest.json", """{"entries":[1,2,3]}""", false)]
    [InlineData("manifest.json", "{ not json", false)]
    [InlineData("manifest.json", "", false)]
    [InlineData("settings.json", ThunderstoreManifest, false)]                                               // only manifest.json counts
    public void IsPackageManifest(string fileName, string content, bool expected) =>
        Assert.Equal(expected, ModInstaller.IsPackageManifest(_tmp.File(Path.Combine("pm", fileName), content)));

    [Fact]
    public void IsPackageManifest_reads_a_file_with_a_byte_order_mark()
    {
        var path = _tmp.Combine("bom", "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ThunderstoreManifest, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.True(ModInstaller.IsPackageManifest(path));
    }

    [Fact]
    public void IsPackageManifest_is_false_for_a_missing_or_huge_file()
    {
        Assert.False(ModInstaller.IsPackageManifest(_tmp.Combine("none", "manifest.json")));
        // A real manifest is a few hundred bytes; a huge file isn't read just because of its name.
        var huge = ThunderstoreManifest.Replace("Fifteen new guns at Stan's", new string('x', 100_000));
        Assert.False(ModInstaller.IsPackageManifest(_tmp.File("huge/manifest.json", huge)));
    }

    [Theory]
    [InlineData("icon.png", "manifest.json", ThunderstoreManifest, true)]
    [InlineData("Icon.PNG", "Manifest.JSON", ThunderstoreManifest, true)]
    [InlineData("icon.png", "manifest.json", """{"entries":[1,2,3]}""", false)]  // that manifest.json isn't a Thunderstore one
    [InlineData("icon.png", "settings.json", ThunderstoreManifest, false)]       // no manifest.json beside it
    [InlineData("icon.jpg", "manifest.json", ThunderstoreManifest, false)]       // Thunderstore icons are always icon.png
    [InlineData("logo.png", "manifest.json", ThunderstoreManifest, false)]
    public void IsPackageIcon(string icon, string manifest, string content, bool expected)
    {
        _tmp.File(Path.Combine("pi", manifest), content);
        Assert.Equal(expected, ModInstaller.IsPackageIcon(_tmp.File(Path.Combine("pi", icon), FakeGame.RandomBytes())));
    }

    [Fact]
    public void IsPackageIcon_needs_the_manifest_in_its_own_folder()
    {
        _tmp.File("pi/manifest.json", ThunderstoreManifest);
        Assert.False(ModInstaller.IsPackageIcon(_tmp.File("pi/Mods/A/icon.png", FakeGame.RandomBytes()))); // a mod's own picture, deeper down
        Assert.False(ModInstaller.IsPackageIcon(_tmp.File("alone/icon.png", FakeGame.RandomBytes())));      // no manifest at all
        Assert.False(ModInstaller.IsPackageIcon(_tmp.Combine("missing", "icon.png")));                      // no such folder
    }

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
