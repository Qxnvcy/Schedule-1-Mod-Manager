using System.Text.Json;
using S1MM.Core;

namespace S1MM.Tests;

public class ProfileSwitcherTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly string _saves;
    private readonly string _backups;
    private readonly ProfileStore _store;
    private readonly Profile _default;
    private readonly Profile _other;
    private readonly ProfileSwitcher _switcher;

    public ProfileSwitcherTests()
    {
        var root = FakeGame.Create(_tmp, "Game");
        TestAssemblies.EmitMod(Path.Combine(root, "Mods", "A.dll"), "A");
        TestAssemblies.EmitMod(Path.Combine(root, "Mods", "B.dll"), "B");
        _game = GameLocator.Inspect(root);
        _saves = _tmp.Combine("Saves");
        _tmp.File(Path.Combine("Saves", "7656", "SaveGame_1", "Game.json"), "A-save");
        _backups = _tmp.Combine("backups");
        _store = new ProfileStore(_tmp.Combine("profiles"));
        _default = _store.EnsureDefault(_game);
        _other = _store.Create("Other", new[] { Path.Combine("Mods", "B.dll") });
        _switcher = new ProfileSwitcher(_store, _game, _saves, _backups);
    }

    public void Dispose() => _tmp.Dispose();

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());
    private static string Slot(string savesDir, string steamId = "7656") => Path.Combine(savesDir, steamId, "SaveGame_1", "Game.json");
    private string Journal => ProfileSwitcher.JournalPath(_store);
    private static bool IsEmpty(string dir) => !Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any();

    private void StoreSavesFor(Profile p, string content)
    {
        var path = Slot(_store.SavesDirFor(p));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void Switch_moves_saves_out_and_applies_mods()
    {
        var result = _switcher.Switch(_other);

        Assert.True(Directory.Exists(_saves));
        Assert.True(IsEmpty(_saves));
        Assert.Equal("A-save", File.ReadAllText(Slot(_store.SavesDirFor(_default))));
        Assert.True(File.Exists(G("Mods", "A.dll.disabled")));
        Assert.True(File.Exists(G("Mods", "B.dll")));
        Assert.Same(_other, _store.Active);
        Assert.Same(_other, result.Active);
        Assert.Empty(result.MissingMods);
        var zip = Assert.Single(Directory.GetFiles(_backups, "*.zip"));
        Assert.Equal(Path.GetFileName(zip), Path.GetFileName(result.BackupZip));
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void Switching_back_restores_each_profiles_saves()
    {
        _switcher.Switch(_other);
        _tmp.File(Path.Combine("Saves", "7656", "SaveGame_1", "Game.json"), "B-save");

        _switcher.Switch(_default);

        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Equal("B-save", File.ReadAllText(Slot(_store.SavesDirFor(_other))));
        Assert.True(IsEmpty(_store.SavesDirFor(_default)));
        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.True(File.Exists(G("Mods", "B.dll")));
        Assert.Same(_default, _store.Active);
    }

    [Fact]
    public void Switch_saves_mod_changes_made_while_active()
    {
        File.Move(G("Mods", "B.dll"), G("Mods", "B.dll.disabled"));

        _switcher.Switch(_other);

        Assert.Equal(new[] { Path.Combine("Mods", "A.dll") }, _default.EnabledMods);
        var reloaded = new ProfileStore(_store.Dir).Profiles.Single(p => p.Id == _default.Id);
        Assert.Equal(new[] { Path.Combine("Mods", "A.dll") }, reloaded.EnabledMods);
        Assert.True(File.Exists(G("Mods", "B.dll"))); // on in "Other"
    }

    [Theory]
    [InlineData("backup")]
    [InlineData("saves-out")]
    [InlineData("saves-in")]
    [InlineData("mods")]
    [InlineData("commit")]
    public void Failure_mid_switch_rolls_everything_back(string failingStep)
    {
        StoreSavesFor(_other, "B-save");
        _switcher.StepHook = step => { if (step == failingStep) throw new IOException("boom"); };

        var ex = Assert.Throws<IOException>(() => _switcher.Switch(_other));

        Assert.Equal("boom", ex.Message);
        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Equal("B-save", File.ReadAllText(Slot(_store.SavesDirFor(_other))));
        Assert.True(IsEmpty(_store.SavesDirFor(_default)));
        Assert.Same(_default, _store.Active);
        Assert.Equal(_default.Id, new ProfileStore(_store.Dir).Active!.Id);
        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.True(File.Exists(G("Mods", "B.dll")));
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void Locked_save_file_rolls_everything_back()
    {
        // "9999" is moved after "7656", so the switch fails half-way through moving the saves out.
        var locked = _tmp.File(Path.Combine("Saves", "9999", "SaveGame_1", "Game.json"), "second account");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => _switcher.Switch(_other));
        }

        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Equal("second account", File.ReadAllText(Slot(_saves, "9999")));
        Assert.True(IsEmpty(_store.SavesDirFor(_default)));
        Assert.Same(_default, _store.Active);
        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void Switch_with_no_saves_folder_works()
    {
        Directory.Delete(_saves, true);

        var result = _switcher.Switch(_other);

        Assert.True(Directory.Exists(_saves));
        Assert.True(IsEmpty(_saves));
        Assert.Null(result.BackupZip);
        Assert.Same(_other, _store.Active);
    }

    [Fact]
    public void Switching_to_the_active_profile_does_nothing()
    {
        var result = _switcher.Switch(_default);

        Assert.Same(_default, result.Active);
        Assert.Null(result.BackupZip);
        Assert.False(Directory.Exists(_backups));
        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
    }

    [Fact]
    public void Switch_refuses_when_the_active_profile_already_has_stored_saves()
    {
        StoreSavesFor(_default, "stray");

        var refused = Assert.Throws<InvalidOperationException>(() => _switcher.Switch(_other));
        Assert.DoesNotContain("delete", refused.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Equal("stray", File.ReadAllText(Slot(_store.SavesDirFor(_default))));
        Assert.Same(_default, _store.Active);
        Assert.False(Directory.Exists(_backups));
    }

    [Fact]
    public void RecoverInterruptedSwitch_leaves_a_switch_that_is_still_running_alone()
    {
        string? message = "not called";
        _switcher.StepHook = step =>
        {
            // Picking a game folder mid-switch reloads the profiles and checks for an unfinished switch.
            if (step == "saves-in")
                message = new ProfileSwitcher(new ProfileStore(_store.Dir), _game, _saves, _backups).RecoverInterruptedSwitch();
        };

        _switcher.Switch(_other);

        Assert.Null(message);
        Assert.Same(_other, _store.Active);
        Assert.Equal("A-save", File.ReadAllText(Slot(_store.SavesDirFor(_default))));
        Assert.True(IsEmpty(_saves));
    }

    [Fact]
    public void Switch_refuses_while_an_earlier_switch_is_unfinished()
    {
        Directory.CreateDirectory(_store.Dir);
        File.WriteAllText(Journal, "{}");

        Assert.Throws<InvalidOperationException>(() => _switcher.Switch(_other));

        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Same(_default, _store.Active);
    }

    [Fact]
    public void Switch_without_an_active_profile_is_refused()
    {
        var store = new ProfileStore(_tmp.Combine("other-profiles"));
        var lonely = store.Create("Lonely", Array.Empty<string>());

        Assert.Throws<InvalidOperationException>(() => new ProfileSwitcher(store, _game, _saves, _backups).Switch(lonely));

        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
    }

    [Fact]
    public void A_rollback_that_fails_is_finished_at_the_next_start()
    {
        StoreSavesFor(_other, "B-save");
        FileStream? held = null;
        _switcher.StepHook = step =>
        {
            if (step != "commit") return;
            // Something else has the mod open, so turning it back on fails while undoing the switch.
            held = new FileStream(G("Mods", "A.dll.disabled"), FileMode.Open, FileAccess.Read, FileShare.Read);
            throw new IOException("boom");
        };

        IOException ex;
        try { ex = Assert.Throws<IOException>(() => _switcher.Switch(_other)); }
        finally { held?.Dispose(); }

        Assert.Equal("boom", ex.InnerException?.Message);
        Assert.True(File.Exists(Journal));

        var message = new ProfileSwitcher(new ProfileStore(_store.Dir), _game, _saves, _backups).RecoverInterruptedSwitch();

        Assert.NotNull(message);
        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.Equal("B-save", File.ReadAllText(Slot(_store.SavesDirFor(_other))));
        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.Equal(_default.Id, new ProfileStore(_store.Dir).Active!.Id);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void RecoverInterruptedSwitch_rolls_back_a_crashed_switch()
    {
        // The state a crash during "saves-in" leaves behind: saves moved out, a mod already turned off.
        SaveFolders.MoveContents(_saves, _store.SavesDirFor(_default));
        File.Move(G("Mods", "A.dll"), G("Mods", "A.dll.disabled"));
        File.WriteAllText(Journal, JsonSerializer.Serialize(new SwitchJournal(_default.Id, _other.Id, "saves-in")));

        var store = new ProfileStore(_store.Dir); // as after a restart
        var message = new ProfileSwitcher(store, _game, _saves, _backups).RecoverInterruptedSwitch();

        Assert.NotNull(message);
        Assert.Contains("\"Default\"", message);
        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
        Assert.True(IsEmpty(store.SavesDirFor(_default)));
        Assert.True(File.Exists(G("Mods", "A.dll")));
        Assert.Equal(_default.Id, store.Active!.Id);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void RecoverInterruptedSwitch_without_a_journal_returns_null()
    {
        Assert.Null(_switcher.RecoverInterruptedSwitch());
    }

    [Fact]
    public void RecoverInterruptedSwitch_with_unknown_profiles_keeps_the_journal_aside()
    {
        File.WriteAllText(Journal, JsonSerializer.Serialize(new SwitchJournal("gone", "also-gone", "saves-in")));

        var message = _switcher.RecoverInterruptedSwitch();

        Assert.NotNull(message);
        Assert.False(File.Exists(Journal));
        Assert.True(File.Exists(Journal + ".bad"));
        Assert.Equal("A-save", File.ReadAllText(Slot(_saves)));
    }
}
