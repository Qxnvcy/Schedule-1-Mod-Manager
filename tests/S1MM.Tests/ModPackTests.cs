using System.IO.Compression;
using S1MM.Core;

namespace S1MM.Tests;

/// <summary>
/// A [Fact] that is skipped (with the reason) when this process can't create file symlinks:
/// Windows needs Developer Mode or an elevated process for that.
/// </summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Unavailable = new(Probe);

    public SymlinkFactAttribute()
    {
        if (Unavailable.Value is { } reason) Skip = reason;
    }

    private static string? Probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "S1MM.Tests", "symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), target);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"This process can't create symbolic links (enable Windows Developer Mode or run elevated): {e.Message}";
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }
}

public class ModPackTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    private GameInstall MakeGame()
    {
        var root = FakeGame.Create(_tmp);
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        return GameLocator.Inspect(root);
    }

    private static string Write(GameInstall g, string rel, byte[] data)
    {
        var p = Path.Combine(g.RootPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, data);
        return p;
    }

    private static InstallRecord Record(string name, params string[] files) =>
        new() { Name = name, Version = "1.0.0", NexusModId = 1194, Files = files.ToList() };

    private string ZipPath() => _tmp.Combine("out", "pack.zip");

    private static Dictionary<string, byte[]> ReadZip(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        });
    }

    private (ModPackManifest Manifest, ModPackExportResult Result) BuildAndExport(GameInstall g, params InstallRecord[] records)
    {
        var manifest = ModPack.Build(g, records, ModScanner.Scan(g));
        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        return (manifest, ModPack.Export(g, manifest, ZipPath()));
    }

    [Fact]
    public void Export_skips_and_reports_a_record_file_that_is_missing_instead_of_failing()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(1000, 1);
        Write(g, @"Mods\S1API.Il2Cpp.MelonLoader.dll", data);
        // the record still lists a file that is no longer on disk under either name
        var rec = Record("S1API", @"Mods\S1API.Il2Cpp.MelonLoader.dll", @"Mods\S1API.Mono.MelonLoader.dll");

        var (_, result) = BuildAndExport(g, rec);

        Assert.Equal(1, result.Files);
        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("Mods/S1API.Mono.MelonLoader.dll", skipped.File);
        Assert.Equal("file not found", skipped.Reason);
        var zip = ReadZip(ZipPath());
        Assert.Equal(data, zip["Mods/S1API.Il2Cpp.MelonLoader.dll"]);
        var read = ModPack.ReadManifest(ZipPath())!;
        Assert.Equal(new[] { "Mods/S1API.Il2Cpp.MelonLoader.dll" }, read.Mods.Single().Files);
    }

    [Fact]
    public void Export_skips_a_file_that_vanished_between_build_and_export()
    {
        // the original crash: Build saw the file, Export's FileStream threw FileNotFoundException and aborted everything
        var g = MakeGame();
        Write(g, @"Mods\Keep.dll", FakeGame.RandomBytes(500, 2));
        var gone = Write(g, @"Mods\Gone.dll", FakeGame.RandomBytes(500, 3));
        var manifest = ModPack.Build(g, new[] { Record("Both", @"Mods\Keep.dll", @"Mods\Gone.dll") }, ModScanner.Scan(g));
        Assert.Contains("Mods/Gone.dll", manifest.Mods.Single().Files);
        File.Delete(gone);

        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        var result = ModPack.Export(g, manifest, ZipPath());

        Assert.Equal((1, 1), (result.Mods, result.Files));
        Assert.Equal("Mods/Gone.dll", Assert.Single(result.Skipped).File);
        Assert.Equal(new[] { "Mods/Keep.dll" }, ModPack.ReadManifest(ZipPath())!.Mods.Single().Files);
        Assert.False(File.Exists(ZipPath() + ".tmp"));
    }

    [Fact]
    public void Export_drops_a_mod_whose_files_are_all_missing_but_keeps_the_rest()
    {
        var g = MakeGame();
        Write(g, @"Mods\Good.dll", FakeGame.RandomBytes(300, 4));
        var bad = Write(g, @"Mods\Bad.dll", FakeGame.RandomBytes(300, 5));
        var manifest = ModPack.Build(g, new[] { Record("Good", @"Mods\Good.dll"), Record("Bad", @"Mods\Bad.dll") }, ModScanner.Scan(g));
        File.Delete(bad);

        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        var result = ModPack.Export(g, manifest, ZipPath());

        Assert.Equal(1, result.Mods);
        Assert.Equal("Good", ModPack.ReadManifest(ZipPath())!.Mods.Single().Name);
    }

    [Fact]
    public void Export_packs_a_disabled_mod_under_its_disabled_name()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(800, 6);
        Write(g, @"Mods\S1API.Mono.MelonLoader.dll.disabled", data);
        var rec = Record("S1API", @"Mods\S1API.Mono.MelonLoader.dll");

        var (_, result) = BuildAndExport(g, rec);

        Assert.Empty(result.Skipped);
        Assert.Equal(data, ReadZip(ZipPath())["Mods/S1API.Mono.MelonLoader.dll.disabled"]);
        Assert.Equal(new[] { "Mods/S1API.Mono.MelonLoader.dll.disabled" }, ModPack.ReadManifest(ZipPath())!.Mods.Single().Files);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Export_follows_a_mod_toggled_between_build_and_export(bool disableAfterBuild)
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(700, 7);
        var enabled = Path.Combine(g.RootPath, "Mods", "Toggle.dll");
        var disabled = enabled + GameConstants.DisabledSuffix;
        Write(g, disableAfterBuild ? @"Mods\Toggle.dll" : @"Mods\Toggle.dll.disabled", data);
        var manifest = ModPack.Build(g, new[] { Record("Toggle", @"Mods\Toggle.dll") }, ModScanner.Scan(g));
        if (disableAfterBuild) File.Move(enabled, disabled); else File.Move(disabled, enabled);

        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        var result = ModPack.Export(g, manifest, ZipPath());

        var expected = disableAfterBuild ? "Mods/Toggle.dll.disabled" : "Mods/Toggle.dll";
        Assert.Empty(result.Skipped);
        Assert.Equal(data, ReadZip(ZipPath())[expected]);
        Assert.Equal(new[] { expected }, ModPack.ReadManifest(ZipPath())!.Mods.Single().Files);
    }

    [Fact]
    public void Export_skips_a_locked_file_without_packing_its_stale_twin()
    {
        var g = MakeGame();
        Write(g, @"Mods\Locked.dll", FakeGame.RandomBytes(100, 8));
        Write(g, @"Mods\Other.dll", FakeGame.RandomBytes(100, 9));
        var manifest = ModPack.Build(g, new[] { Record("Locked", @"Mods\Locked.dll"), Record("Other", @"Mods\Other.dll") }, ModScanner.Scan(g));
        // a stale disabled copy appears; the locked enabled file must not be swapped for it
        Write(g, @"Mods\Locked.dll.disabled", FakeGame.RandomBytes(100, 10));

        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        ModPackExportResult result;
        using (new FileStream(Path.Combine(g.RootPath, "Mods", "Locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = ModPack.Export(g, manifest, ZipPath());

        Assert.Equal("Mods/Locked.dll", Assert.Single(result.Skipped).File);
        var zip = ReadZip(ZipPath());
        Assert.DoesNotContain("Mods/Locked.dll.disabled", zip.Keys);
        Assert.Contains("Mods/Other.dll", zip.Keys);
    }

    [Fact]
    public void Exported_disabled_mod_imports_as_disabled()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(600, 11);
        Write(g, @"Mods\Imp.dll.disabled", data);
        var (manifest, _) = BuildAndExport(g, Record("Imp", @"Mods\Imp.dll"));

        var targetRoot = FakeGame.Create(_tmp, "Other Game");
        Directory.CreateDirectory(Path.Combine(targetRoot, "Mods"));
        var target = GameLocator.Inspect(targetRoot);
        var registry = new InstallRegistry(_tmp.Combine("reg", "installs.json"));
        var installer = new ModInstaller(target, registry);
        var packDir = ModPack.Extract(ZipPath());
        try
        {
            var plan = installer.PlanPackEntry(packDir, ModPack.ReadManifest(ZipPath())!.Mods.Single());
            installer.Execute(plan, "Imp");
        }
        finally { Directory.Delete(packDir, true); }

        Assert.Equal(data, File.ReadAllBytes(Path.Combine(target.RootPath, "Mods", "Imp.dll.disabled")));
        Assert.False(File.Exists(Path.Combine(target.RootPath, "Mods", "Imp.dll")));
    }

    // ---- real symlinks (skipped when the process can't create them) ----

    private string VortexTarget(string name, byte[] data)
    {
        var p = _tmp.Combine("Vortex", "staging", "S1API Forked 3.2.0", "Mods", name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, data);
        return p;
    }

    private static string Link(GameInstall g, string rel, string target)
    {
        var p = Path.Combine(g.RootPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.CreateSymbolicLink(p, target);
        return p;
    }

    [SymlinkFact]
    public void Export_packs_the_target_content_of_a_symlinked_mod()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(1588, 12);
        Link(g, @"Mods\S1API.Mono.MelonLoader.dll", VortexTarget("S1API.Mono.MelonLoader.dll", data));

        var (_, result) = BuildAndExport(g, Record("S1API", @"Mods\S1API.Mono.MelonLoader.dll"));

        Assert.Empty(result.Skipped);
        Assert.Equal(data, ReadZip(ZipPath())["Mods/S1API.Mono.MelonLoader.dll"]);
    }

    [SymlinkFact]
    public void Export_packs_a_disabled_symlinked_mod()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(900, 13);
        Link(g, @"Mods\S1API.Mono.MelonLoader.dll.disabled", VortexTarget("S1API.Mono.MelonLoader.dll", data));

        var (_, result) = BuildAndExport(g, Record("S1API", @"Mods\S1API.Mono.MelonLoader.dll"));

        Assert.Empty(result.Skipped);
        Assert.Equal(data, ReadZip(ZipPath())["Mods/S1API.Mono.MelonLoader.dll.disabled"]);
    }

    [SymlinkFact]
    public void Export_skips_and_reports_a_broken_symlink()
    {
        var g = MakeGame();
        Write(g, @"Mods\Fine.dll", FakeGame.RandomBytes(200, 14));
        var target = VortexTarget("S1API.Mono.MelonLoader.dll", FakeGame.RandomBytes(200, 15));
        var link = Link(g, @"Mods\S1API.Mono.MelonLoader.dll", target);
        File.Delete(target);
        Assert.True(File.Exists(link)); // the trap: File.Exists describes the link, not its target

        var (_, result) = BuildAndExport(g, Record("S1API", @"Mods\S1API.Mono.MelonLoader.dll", @"Mods\Fine.dll"));

        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("Mods/S1API.Mono.MelonLoader.dll", skipped.File);
        Assert.Contains("broken link", skipped.Reason);
        Assert.Equal(new[] { "Mods/Fine.dll" }, ModPack.ReadManifest(ZipPath())!.Mods.Single().Files);
    }

    [SymlinkFact]
    public void Export_skips_a_symlink_whose_target_vanished_after_build()
    {
        var g = MakeGame();
        var target = VortexTarget("Late.dll", FakeGame.RandomBytes(200, 16));
        Link(g, @"Mods\Late.dll", target);
        Write(g, @"Mods\Fine.dll", FakeGame.RandomBytes(200, 17));
        var manifest = ModPack.Build(g, new[] { Record("Late", @"Mods\Late.dll"), Record("Fine", @"Mods\Fine.dll") }, ModScanner.Scan(g));
        File.Delete(target);

        Directory.CreateDirectory(Path.GetDirectoryName(ZipPath())!);
        var result = ModPack.Export(g, manifest, ZipPath());

        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("Mods/Late.dll", skipped.File);
        Assert.Contains("broken link", skipped.Reason);
        Assert.Equal("Fine", ModPack.ReadManifest(ZipPath())!.Mods.Single().Name);
    }

    [SymlinkFact]
    public void Scanner_reports_the_target_size_of_a_symlinked_mod()
    {
        var g = MakeGame();
        var data = FakeGame.RandomBytes(4321, 18);
        Link(g, @"Mods\Linked.dll", VortexTarget("Linked.dll", data));

        var mod = Assert.Single(ModScanner.Scan(g));

        Assert.Equal(data.Length, mod.SizeBytes);
    }

    [Fact]
    public void ContentLength_of_a_missing_file_is_zero()
    {
        Assert.Equal(0, FileLinks.ContentLength(_tmp.Combine("nope.dll")));
        Assert.Null(FileLinks.ResolveContent(_tmp.Combine("nope.dll"), out var why));
        Assert.Equal("file not found", why);
    }
}
