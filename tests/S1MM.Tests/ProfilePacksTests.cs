using System.IO.Compression;
using S1MM.Core;

namespace S1MM.Tests;

public class ProfilePacksTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _mine;
    private readonly GameInstall _friend;

    public ProfilePacksTests()
    {
        _mine = GameLocator.Inspect(FakeGame.Create(_tmp, "Mine"));
        _friend = GameLocator.Inspect(FakeGame.Create(_tmp, "Friend"));
    }

    public void Dispose() => _tmp.Dispose();

    private static string P(GameInstall game, params string[] parts) => Path.Combine(new[] { game.RootPath }.Concat(parts).ToArray());

    [Fact]
    public void A_pack_of_a_profile_holds_only_the_mods_that_are_on()
    {
        TestAssemblies.EmitMod(P(_mine, "Mods", "On.dll"), "On");
        TestAssemblies.EmitMod(P(_mine, "Mods", "Off.dll.disabled"), "Off");
        TestAssemblies.EmitPlugin(P(_mine, "Plugins", "Plug.dll"), "Plug");

        var files = ProfilePacks.Build(_mine, Array.Empty<InstallRecord>()).Mods.SelectMany(m => m.Files).ToList();

        Assert.Contains("Mods/On.dll", files);
        Assert.Contains("Plugins/Plug.dll", files);
        Assert.DoesNotContain(files, f => f.Contains("Off", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_pack_of_a_profile_holds_the_configs_of_the_mods_that_are_on()
    {
        TestAssemblies.EmitMod(P(_mine, "Mods", "Trucks.dll"), "Trucks");
        TestAssemblies.EmitMod(P(_mine, "Mods", "Weather.dll.disabled"), "Weather");
        Directory.CreateDirectory(P(_mine, "UserData"));
        File.WriteAllText(P(_mine, "UserData", "Trucks.json"), "{}");
        File.WriteAllText(P(_mine, "UserData", "Weather.json"), "{}");

        var files = ProfilePacks.Build(_mine, Array.Empty<InstallRecord>()).Mods.SelectMany(m => m.Files).ToList();

        Assert.Contains("UserData/Trucks.json", files);
        Assert.DoesNotContain("UserData/Weather.json", files);
    }

    [Fact]
    public void A_profile_made_from_a_pack_turns_its_mods_on_and_the_profile_you_are_on_keeps_its_own()
    {
        TestAssemblies.EmitMod(P(_mine, "Mods", "Trucks.dll"), "Trucks");
        var zip = _tmp.Combine("pack.zip");
        ModPack.Export(_mine, ProfilePacks.Build(_mine, Array.Empty<InstallRecord>()), zip);
        TestAssemblies.EmitMod(P(_friend, "Mods", "Theirs.dll"), "Theirs");
        var store = new ProfileStore(_tmp.Combine("profiles"));
        store.EnsureDefault(_friend);
        store.Create("Trucks pack", Array.Empty<string>());
        var onBefore = ProfileMods.ReadEnabled(_friend);
        ZipFile.ExtractToDirectory(zip, _friend.RootPath); // installing a pack turns its mods on

        var made = ProfilePacks.MakeProfile(store, _friend, onBefore, ModPack.ReadManifest(zip)!, "Trucks pack");

        Assert.Equal("Trucks pack (2)", made.Name);
        Assert.Equal(new[] { @"Mods\Trucks.dll" }, made.EnabledMods);
        Assert.Equal(new[] { @"Mods\Theirs.dll" }, ProfileMods.ReadEnabled(_friend));
        Assert.Equal("Default", store.Active!.Name);
    }

    [Fact]
    public void A_friend_who_installs_the_pack_gets_a_profile_with_the_same_mods_on()
    {
        // On.dll came in one download with a mod that's off and a helper dll that isn't a mod.
        TestAssemblies.EmitMod(P(_mine, "Mods", "On.dll"), "On");
        TestAssemblies.EmitMod(P(_mine, "Mods", "Off.dll.disabled"), "Off");
        TestAssemblies.EmitPlain(P(_mine, "Mods", "Sub", "helper.dll"));
        TestAssemblies.EmitMod(P(_mine, "Mods", "Sub", "Nested.dll"), "Nested");
        TestAssemblies.EmitPlugin(P(_mine, "Plugins", "Plug.dll"), "Plug");
        TestAssemblies.EmitPlain(P(_mine, "UserLibs", "Lib.dll"));
        var download = new InstallRecord { Name = "On", Files = { @"Mods\On.dll", @"Mods\Off.dll", @"Mods\Sub\helper.dll" } };
        var zip = _tmp.Combine("pack.zip");
        ModPack.Export(_mine, ProfilePacks.Build(_mine, new[] { download }), zip);

        // The friend has a mod of their own, then installs the pack, which mirrors the game folder.
        TestAssemblies.EmitMod(P(_friend, "Mods", "Theirs.dll"), "Theirs");
        ZipFile.ExtractToDirectory(zip, _friend.RootPath);
        var pack = ModPack.ReadManifest(zip)!;

        Assert.True(File.Exists(P(_friend, "Mods", "Off.dll.disabled")));
        Assert.Equal(ProfileMods.ReadEnabled(_mine).Order(StringComparer.OrdinalIgnoreCase),
            ProfilePacks.EnabledMods(_friend, pack).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_pack_of_a_profile_skips_and_reports_a_missing_file_instead_of_failing()
    {
        TestAssemblies.EmitMod(P(_mine, "Mods", "On.dll"), "On");
        // the download's record still lists a helper that is gone from disk
        var download = new InstallRecord { Name = "On", Files = { @"Mods\On.dll", @"Mods\Gone.dll" } };
        var zip = _tmp.Combine("pack.zip");

        var result = ModPack.Export(_mine, ProfilePacks.Build(_mine, new[] { download }), zip);

        Assert.Equal(1, result.Mods);
        Assert.Equal(1, result.Files);
        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("Mods/Gone.dll", skipped.File);
        Assert.Equal(new[] { "Mods/On.dll" }, ModPack.ReadManifest(zip)!.Mods.Single().Files);
    }

    [SymlinkFact]
    public void A_pack_of_a_profile_packs_a_linked_mod_and_skips_a_broken_link()
    {
        // Vortex deploys mods as links into its staging folder
        var staging = _tmp.Combine("vortex");
        Directory.CreateDirectory(staging);
        TestAssemblies.EmitMod(Path.Combine(staging, "Linked.dll"), "Linked");
        TestAssemblies.EmitMod(Path.Combine(staging, "Broken.dll"), "Broken");
        Directory.CreateDirectory(P(_mine, "Mods"));
        File.CreateSymbolicLink(P(_mine, "Mods", "Linked.dll"), Path.Combine(staging, "Linked.dll"));
        File.CreateSymbolicLink(P(_mine, "Mods", "Broken.dll"), Path.Combine(staging, "Broken.dll"));
        File.Delete(Path.Combine(staging, "Broken.dll")); // the link stays, its target is gone
        TestAssemblies.EmitMod(P(_mine, "Mods", "Plain.dll"), "Plain");
        var zip = _tmp.Combine("pack.zip");

        var result = ModPack.Export(_mine, ProfilePacks.Build(_mine, Array.Empty<InstallRecord>()), zip);

        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("Mods/Broken.dll", skipped.File);
        Assert.StartsWith("broken link", skipped.Reason);
        using (var archive = ZipFile.OpenRead(zip))
            Assert.Equal(new FileInfo(Path.Combine(staging, "Linked.dll")).Length, archive.GetEntry("Mods/Linked.dll")!.Length);

        // the friend's profile turns on what was packed, and not the mod whose link was broken
        ZipFile.ExtractToDirectory(zip, _friend.RootPath);
        Assert.Equal(new[] { @"Mods\Linked.dll", @"Mods\Plain.dll" },
            ProfilePacks.EnabledMods(_friend, ModPack.ReadManifest(zip)!).Order(StringComparer.OrdinalIgnoreCase));
    }
}
