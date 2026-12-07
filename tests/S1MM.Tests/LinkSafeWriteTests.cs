using S1MM.Core;

namespace S1MM.Tests;

/// <summary>
/// Game folders partly deployed by Vortex hold links into Vortex's staging folder. Installing and saving configs
/// must replace such links with real files and never write through them into the staging folder.
/// </summary>
public class LinkSafeWriteTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly GameInstall _game;
    private readonly InstallRegistry _registry;
    private readonly ModInstaller _installer;
    private readonly List<InstallPlan> _plans = new();

    public LinkSafeWriteTests()
    {
        var root = FakeGame.Create(_tmp, "Game");
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        Directory.CreateDirectory(Path.Combine(root, "UserData"));
        _game = GameLocator.Inspect(root);
        _registry = new InstallRegistry(_tmp.Combine("registry", "installs.json"));
        _installer = new ModInstaller(_game, _registry);
    }

    public void Dispose()
    {
        foreach (var p in _plans) ModInstaller.Cleanup(p);
        _tmp.Dispose();
    }

    private string G(params string[] parts) => Path.Combine(new[] { _game.RootPath }.Concat(parts).ToArray());

    /// <summary>A file in the fake Vortex staging folder, outside the game.</summary>
    private string Staged(string name, byte[] data) => _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Some Mod-1-0", name), data);

    private InstallPlan PlanZip(string name, params (string, byte[])[] entries)
    {
        var plan = _installer.Plan(Zip.Create(_tmp.Combine("archives", name), entries));
        _plans.Add(plan);
        return plan;
    }

    private static byte[] ModDll(string asm, string name, string version = "1.0.0") =>
        TestAssemblies.Bytes(p => TestAssemblies.Emit(p, asm, MelonKind.Mod, name, version, "Tester", null, null));

    [SymlinkTestFact]
    public void Installing_over_a_file_symlink_replaces_the_link_and_leaves_its_target_alone()
    {
        var vortexBytes = FakeGame.RandomBytes(1588, 3);
        var staged = Staged("CoolMod.dll", vortexBytes);
        File.CreateSymbolicLink(G("Mods", "CoolMod.dll"), staged);
        var newBytes = ModDll("CoolMod", "Cool Mod", "2.0.0");

        var plan = PlanZip("CoolMod.zip", ("Mods/CoolMod.dll", newBytes));
        Assert.Contains(plan.Warnings, w => w.Contains(@"Mods\CoolMod.dll") && w.Contains(staged) && w.Contains("replaced with a real file"));
        _installer.Execute(plan);

        var installed = new FileInfo(G("Mods", "CoolMod.dll"));
        Assert.Null(installed.LinkTarget);
        Assert.Equal(newBytes, File.ReadAllBytes(installed.FullName));
        Assert.Equal(vortexBytes, File.ReadAllBytes(staged));
        var line = Assert.Single(plan.ReplacedLinks);
        Assert.Contains(@"Mods\CoolMod.dll", line);
        Assert.Contains(staged, line);
        Assert.Empty(Directory.GetFiles(G("Mods"), "*.s1mm-tmp", SearchOption.AllDirectories));
    }

    [SymlinkTestFact]
    public void Installing_over_a_broken_symlink_writes_a_real_file_and_nothing_at_the_missing_target()
    {
        var missing = _tmp.Combine("Vortex", "schedule1", "mods", "Gone-1-0", "CoolMod.dll");
        File.CreateSymbolicLink(G("Mods", "CoolMod.dll"), missing);
        var newBytes = ModDll("CoolMod", "Cool Mod");

        var plan = PlanZip("CoolMod.zip", ("Mods/CoolMod.dll", newBytes));
        _installer.Execute(plan);

        var installed = new FileInfo(G("Mods", "CoolMod.dll"));
        Assert.Null(installed.LinkTarget);
        Assert.Equal(newBytes, File.ReadAllBytes(installed.FullName));
        Assert.False(File.Exists(missing));
        Assert.Single(plan.ReplacedLinks);
    }

    [SymlinkTestFact]
    public void Removing_a_linked_disabled_copy_deletes_the_link_only()
    {
        var staged = Staged("CoolMod.dll", FakeGame.RandomBytes(300, 4));
        File.CreateSymbolicLink(G("Mods", "CoolMod.dll.disabled"), staged);

        var plan = PlanZip("CoolMod.zip", ("Mods/CoolMod.dll", ModDll("CoolMod", "Cool Mod")));
        Assert.Contains(Path.Combine("Mods", "CoolMod.dll.disabled"), plan.Removals);
        _installer.Execute(plan);

        Assert.False(File.Exists(G("Mods", "CoolMod.dll.disabled")));
        Assert.True(File.Exists(staged));
    }

    [Fact]
    public void Installing_over_a_hard_link_leaves_the_other_name_unchanged()
    {
        var vortexBytes = FakeGame.RandomBytes(700, 5);
        var staged = Staged("CoolMod.dll", vortexBytes);
        Symlinks.CreateHardLink(G("Mods", "CoolMod.dll"), staged);
        var newBytes = ModDll("CoolMod", "Cool Mod", "2.0.0");

        _installer.Execute(PlanZip("CoolMod.zip", ("Mods/CoolMod.dll", newBytes)));

        Assert.Equal(newBytes, File.ReadAllBytes(G("Mods", "CoolMod.dll")));
        Assert.Equal(vortexBytes, File.ReadAllBytes(staged));
    }

    [Fact]
    public void Installing_into_a_junctioned_folder_is_refused_before_anything_is_written()
    {
        var vortexDir = _tmp.Combine("Vortex", "schedule1", "mods", "Folder Mod-1-0");
        var stagedBytes = FakeGame.RandomBytes(400, 6);
        _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Folder Mod-1-0", "Asset.bundle"), stagedBytes);
        Symlinks.CreateJunction(G("Mods", "FolderMod"), vortexDir);

        var plan = PlanZip("FolderMod.zip",
            ("Mods/Other.dll", ModDll("Other", "Other")),
            ("Mods/FolderMod/Asset.bundle", Zip.Text("new")),
            ("Mods/FolderMod/Extra.bundle", Zip.Text("extra")));
        Assert.Contains(plan.Warnings, w => w.StartsWith("Can't install") && w.Contains(@"Mods\FolderMod") && w.Contains(vortexDir));

        var ex = Assert.Throws<IOException>(() => _installer.Execute(plan));
        Assert.Contains(@"Mods\FolderMod", ex.Message);
        Assert.Equal(stagedBytes, File.ReadAllBytes(Path.Combine(vortexDir, "Asset.bundle")));
        Assert.False(File.Exists(Path.Combine(vortexDir, "Extra.bundle")));
        Assert.False(File.Exists(G("Mods", "Other.dll"))); // nothing of the mod went in
        Assert.Empty(_registry.Records);
    }

    [SymlinkTestFact]
    public void Installing_into_a_symlinked_folder_is_refused()
    {
        var vortexDir = _tmp.Combine("Vortex", "schedule1", "mods", "Folder Mod-1-0");
        Directory.CreateDirectory(vortexDir);
        Directory.CreateSymbolicLink(G("Mods", "FolderMod"), vortexDir);

        var plan = PlanZip("FolderMod.zip", ("Mods/FolderMod/Asset.bundle", Zip.Text("new")));

        Assert.Throws<IOException>(() => _installer.Execute(plan));
        Assert.Empty(Directory.GetFileSystemEntries(vortexDir));
    }

    [Fact]
    public void Uninstall_does_not_delete_inside_a_junctioned_folder()
    {
        var vortexDir = _tmp.Combine("Vortex", "schedule1", "mods", "Folder Mod-1-0");
        var staged = _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Folder Mod-1-0", "Asset.bundle"), "vortex");
        Symlinks.CreateJunction(G("Mods", "FolderMod"), vortexDir);
        var record = new InstallRecord { Name = "FolderMod", Files = { Path.Combine("Mods", "FolderMod", "Asset.bundle") } };
        _registry.Records.Add(record);

        _installer.Uninstall(record);

        Assert.Equal("vortex", File.ReadAllText(staged));
    }

    [SymlinkTestFact]
    public void Saving_a_linked_config_replaces_the_link_and_backs_up_the_linked_content()
    {
        var staged = _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Cfg Mod-1-0", "CoolMod.cfg"), "x = 1");
        var path = G("UserData", "CoolMod.cfg");
        File.CreateSymbolicLink(path, staged);

        var note = ConfigService.Save(path, "x = 2", _game.RootPath);

        Assert.NotNull(note);
        Assert.Contains(staged, note);
        Assert.Equal("x = 1", File.ReadAllText(staged));
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Equal("x = 2", File.ReadAllText(path));
        Assert.Null(new FileInfo(path + ".bak").LinkTarget);
        Assert.Equal("x = 1", File.ReadAllText(path + ".bak"));
    }

    [SymlinkTestFact]
    public void Restoring_a_backup_over_a_linked_config_leaves_the_link_target_alone()
    {
        var staged = _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Cfg Mod-1-0", "CoolMod.cfg"), "vortex");
        var path = G("UserData", "CoolMod.cfg");
        File.WriteAllText(path + ".bak", "backup");
        File.CreateSymbolicLink(path, staged);

        Assert.True(ConfigService.RestoreBackup(path, _game.RootPath));

        Assert.Equal("vortex", File.ReadAllText(staged));
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Equal("backup", File.ReadAllText(path));
    }

    [Fact]
    public void Saving_a_config_in_a_junctioned_folder_is_refused()
    {
        var vortexDir = _tmp.Combine("Vortex", "schedule1", "mods", "Cfg Mod-1-0");
        var staged = _tmp.File(Path.Combine("Vortex", "schedule1", "mods", "Cfg Mod-1-0", "CoolMod.cfg"), "x = 1");
        File.WriteAllText(staged + ".bak", "x = 0");
        Symlinks.CreateJunction(G("UserData", "CoolMod"), vortexDir);
        var path = G("UserData", "CoolMod", "CoolMod.cfg");

        Assert.Throws<IOException>(() => ConfigService.Save(path, "x = 2", _game.RootPath));
        Assert.Throws<IOException>(() => ConfigService.RestoreBackup(path, _game.RootPath));

        Assert.Equal("x = 1", File.ReadAllText(staged));
        Assert.Equal("x = 0", File.ReadAllText(staged + ".bak"));
    }

    [Fact]
    public void Plain_saves_still_return_no_note_and_keep_a_backup()
    {
        var path = _tmp.File(Path.Combine("Game", "UserData", "Plain.cfg"), "a = 1");

        Assert.Null(ConfigService.Save(path, "a = 2", _game.RootPath));

        Assert.Equal("a = 2", File.ReadAllText(path));
        Assert.Equal("a = 1", File.ReadAllText(path + ".bak"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.s1mm-tmp"));
    }

    [Fact]
    public void FindLinkedFolder_ignores_the_root_and_plain_folders()
    {
        var junctionedRoot = _tmp.Combine("LinkedGame");
        Symlinks.CreateJunction(junctionedRoot, _game.RootPath);

        Assert.Null(LinkSafeFile.FindLinkedFolder(_game.RootPath, G("Mods", "Sub", "x.dll")));
        Assert.Null(LinkSafeFile.FindLinkedFolder(junctionedRoot, Path.Combine(junctionedRoot, "Mods", "x.dll")));
    }
}
