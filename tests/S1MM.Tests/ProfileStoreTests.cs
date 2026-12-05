using S1MM.Core;

namespace S1MM.Tests;

public class ProfileStoreTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly string _storeDir;

    public ProfileStoreTests()
    {
        var root = FakeGame.Create(_tmp, "Game");
        TestAssemblies.EmitMod(Path.Combine(root, "Mods", "A.dll"), "A");
        TestAssemblies.EmitMod(Path.Combine(root, "Mods", "B.dll.disabled"), "B");
        TestAssemblies.EmitPlugin(Path.Combine(root, "Plugins", "P.dll"), "P");
        TestAssemblies.EmitPlain(Path.Combine(root, "UserLibs", "L.dll"));
        _game = GameLocator.Inspect(root);
        _storeDir = _tmp.Combine("profiles");
    }

    public void Dispose() => _tmp.Dispose();

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());
    private static string R(params string[] parts) => Path.Combine(parts);
    private static IEnumerable<string> Sorted(IEnumerable<string> paths) => paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ReadEnabled_lists_enabled_mod_files_relative_to_the_game()
    {
        var enabled = ProfileMods.ReadEnabled(_game);

        Assert.Equal(Sorted(new[] { R("Mods", "A.dll"), R("Plugins", "P.dll"), R("UserLibs", "L.dll") }), Sorted(enabled));
    }

    [Fact]
    public void Apply_turns_listed_mods_on_and_others_off_and_reports_missing()
    {
        // Lower-case on purpose: paths match case-insensitively.
        var result = ProfileMods.Apply(_game, new[] { R("mods", "b.dll"), R("Mods", "Gone.dll") });

        Assert.True(File.Exists(G("Mods", "A.dll.disabled")));
        Assert.False(File.Exists(G("Mods", "A.dll")));
        Assert.True(File.Exists(G("Mods", "B.dll")));
        Assert.False(File.Exists(G("Mods", "B.dll.disabled")));
        Assert.True(File.Exists(G("Plugins", "P.dll.disabled")));
        Assert.True(File.Exists(G("UserLibs", "L.dll.disabled")));
        Assert.Equal(new[] { R("Mods", "Gone.dll") }, result.Missing);
        Assert.Equal(1, result.TurnedOn);
        Assert.Equal(3, result.TurnedOff);
    }

    [Fact]
    public void Apply_leaves_a_disabled_duplicate_alone_when_the_mod_is_on()
    {
        TestAssemblies.EmitMod(G("Mods", "A.dll.disabled"), "A old copy");

        var result = ProfileMods.Apply(_game, new[] { R("Mods", "A.dll") });

        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.True(File.Exists(G("Mods", "A.dll.disabled")));
        Assert.Equal(0, result.TurnedOn);
    }

    [Fact]
    public void EnsureDefault_creates_Default_from_disk_once()
    {
        var store = new ProfileStore(_storeDir);

        var first = store.EnsureDefault(_game);

        Assert.Equal("Default", first.Name);
        Assert.Equal(Sorted(ProfileMods.ReadEnabled(_game)), Sorted(first.EnabledMods));
        Assert.Same(first, store.Active);
        Assert.True(File.Exists(Path.Combine(_storeDir, "profiles.json")));

        Assert.Equal(first.Id, store.EnsureDefault(_game).Id);
        var reloaded = new ProfileStore(_storeDir);
        Assert.Equal(first.Id, reloaded.EnsureDefault(_game).Id);
        Assert.Single(reloaded.Profiles);
    }

    [Fact]
    public void Store_round_trips_through_disk()
    {
        var store = new ProfileStore(_storeDir);
        var def = store.EnsureDefault(_game);
        var friday = store.Create("Friday", new[] { R("Mods", "A.dll") });
        store.Rename(friday, "Weekend");

        var reloaded = new ProfileStore(_storeDir);

        Assert.Equal(new[] { "Default", "Weekend" }, reloaded.Profiles.Select(p => p.Name));
        Assert.Equal(def.Id, reloaded.Active!.Id);
        Assert.Equal(new[] { R("Mods", "A.dll") }, reloaded.Profiles[1].EnabledMods);
        Assert.Equal(Path.Combine(_storeDir, friday.Id, "Saves"), reloaded.SavesDirFor(reloaded.Profiles[1]));
    }

    [Fact]
    public void SetActive_is_remembered()
    {
        var store = new ProfileStore(_storeDir);
        store.EnsureDefault(_game);
        var other = store.Create("Other", Array.Empty<string>());

        store.SetActive(other);

        Assert.Equal(other.Id, new ProfileStore(_storeDir).Active!.Id);
    }

    [Fact]
    public void UniqueName_appends_a_number()
    {
        var store = new ProfileStore(_storeDir);
        store.EnsureDefault(_game);
        store.Create("Pack", Array.Empty<string>());
        store.Create("Pack (2)", Array.Empty<string>());

        Assert.Equal("Pack (3)", store.UniqueName("Pack"));
        Assert.Equal("Fresh", store.UniqueName("Fresh"));
    }

    [Fact]
    public void Remove_refuses_the_active_profile()
    {
        var store = new ProfileStore(_storeDir);
        var def = store.EnsureDefault(_game);
        var other = store.Create("Other", Array.Empty<string>());

        Assert.Throws<InvalidOperationException>(() => store.Remove(def));

        store.Remove(other);
        Assert.Equal(new[] { "Default" }, new ProfileStore(_storeDir).Profiles.Select(p => p.Name));
    }

    [Fact]
    public void Create_rejects_blank_names()
    {
        var store = new ProfileStore(_storeDir);
        store.EnsureDefault(_game);

        Assert.Throws<ArgumentException>(() => store.Create(" ", Array.Empty<string>()));
    }

    [Fact]
    public void A_corrupt_profiles_file_is_kept_as_bad_and_reported()
    {
        _tmp.File(Path.Combine("profiles", "profiles.json"), "{ not json");

        var store = new ProfileStore(_storeDir);
        store.EnsureDefault(_game);

        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(_storeDir, "profiles.json.bad")));
        Assert.Contains(Path.Combine(_storeDir, "profiles.json.bad"), store.LoadProblem);
    }

    [Fact]
    public void A_profiles_file_that_cant_be_read_is_never_replaced()
    {
        var path = Path.Combine(_storeDir, "profiles.json");
        new ProfileStore(_storeDir).EnsureDefault(_game);
        var before = File.ReadAllText(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => new ProfileStore(_storeDir));

        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void Profiles_with_bad_or_repeated_ids_get_ids_of_their_own()
    {
        var id = Guid.NewGuid().ToString("N");
        _tmp.File(Path.Combine("profiles", "profiles.json"),
            $$"""{"ActiveId":"{{id}}","Profiles":[{"Id":"{{id}}","Name":"A"},{"Id":"{{id}}","Name":"Copy of A"},{"Id":".","Name":"Dot"},{"Id":"..","Name":"Up"}]}""");

        var store = new ProfileStore(_storeDir);

        Assert.Equal(id, store.Profiles[0].Id);
        Assert.Equal("A", store.Active!.Name);
        Assert.Equal(4, store.Profiles.Select(p => p.Id).Distinct().Count());
        Assert.All(store.Profiles, p => Assert.True(Guid.TryParseExact(p.Id, "N", out _), p.Id));
    }
}
