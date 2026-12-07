using S1MM.Core;

namespace S1MM.Tests;

public class AppSettingsTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void ApiKey_round_trips_and_is_not_plaintext()
    {
        var path = _tmp.Combine("cfg", "settings.json");
        const string key = "MySuperSecretNexusKey-1234567890==";
        var s = new AppSettings { GamePath = @"D:\Games\Schedule I", ApiKey = "  " + key + "  ", WindowWidth = 900 };
        Assert.Equal(key, s.ApiKey);
        s.Save(path);

        var json = File.ReadAllText(path);
        Assert.DoesNotContain(key, json);
        Assert.DoesNotContain("\"ApiKey\"", json);
        Assert.Contains("ApiKeyProtected", json);
        Assert.False(File.Exists(path + ".tmp"));

        var loaded = AppSettings.Load(path);
        Assert.Equal(key, loaded.ApiKey);
        Assert.Equal(@"D:\Games\Schedule I", loaded.GamePath);
        Assert.Equal(900, loaded.WindowWidth);
    }

    [Fact]
    public void Clearing_api_key()
    {
        var s = new AppSettings { ApiKey = "abc" };
        Assert.NotNull(s.ApiKeyProtected);
        s.ApiKey = "   ";
        Assert.Null(s.ApiKeyProtected);
        Assert.Null(s.ApiKey);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"WindowWidth\": \"wide\"}")]
    [InlineData("[1,2,3]")]
    public void Load_corrupt_returns_defaults(string content)
    {
        var path = _tmp.File("settings.json", content);
        var s = AppSettings.Load(path);
        Assert.NotNull(s);
        Assert.True(s.AutoInstallDownloads);
        Assert.Equal(1280, s.WindowWidth);
        Assert.Equal(800, s.WindowHeight);
        Assert.Null(s.ApiKey);
        Assert.Null(s.GamePath);
    }

    [Fact]
    public void Load_missing_returns_defaults()
    {
        var s = AppSettings.Load(_tmp.Combine("nope", "settings.json"));
        Assert.True(s.AutoInstallDownloads);
        Assert.False(s.DeleteArchiveAfterInstall);
    }

    [Fact]
    public void Garbage_protected_value_yields_null_key()
    {
        Assert.Null(new AppSettings { ApiKeyProtected = "not-base64!!" }.ApiKey);
        Assert.Null(new AppSettings { ApiKeyProtected = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) }.ApiKey);
    }

    [Fact]
    public void Protect_is_not_reversible_without_dpapi_entropy()
    {
        var b64 = AppSettings.Protect("hello");
        Assert.NotEqual("hello", b64);
        Assert.DoesNotContain("hello", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        Assert.Equal("hello", AppSettings.Unprotect(b64));
    }
}

public class VersionUtilTests
{
    [Theory]
    [InlineData("1.2.0", "1.1.9", true)]
    [InlineData("1.1.9", "1.2.0", false)]
    [InlineData("v2", "1.9", true)]
    [InlineData("1.9", "v2", false)]
    [InlineData("1.2.0", "1.2.0", false)]
    [InlineData("v1.2.0", "1.2.0", false)]
    [InlineData("1.0.0-beta", "1.0.0", false)]
    [InlineData("1.1.0-beta", "1.0.0", true)]
    [InlineData("1.0.10", "1.0.9", true)]
    [InlineData(null, "1.0", false)]
    [InlineData("1.0", null, false)]
    [InlineData(null, null, false)]
    [InlineData("", "1.0", false)]
    [InlineData("abc", "abc", false)]
    [InlineData("ABC", "abc", false)]
    public void IsNewer(string? remote, string? local, bool expected) =>
        Assert.Equal(expected, VersionUtil.IsNewer(remote, local));

    [Theory]
    [InlineData("1.0.0", "1.0")]
    [InlineData("1.2.0.0", "1.2.0")]
    [InlineData("1.0", "1.0.0")]
    public void Equivalent_versions_with_different_component_counts_are_not_newer(string remote, string local) =>
        Assert.False(VersionUtil.IsNewer(remote, local));

    [Theory]
    [InlineData("1.3.0", "1.2.1", 1)]
    [InlineData("1.2.1", "1.3.0", -1)]
    [InlineData("1.0", "1.0.0.0", 0)]
    [InlineData("v1.10.0", "1.9.9", 1)]
    [InlineData("abc", "1.0.0", null)] // unknown is not "older"
    [InlineData("abc", "abc", null)]
    [InlineData(null, "1.0", null)]
    [InlineData("1.0", " ", null)]
    public void Compare(string? a, string? b, int? expected) =>
        Assert.Equal(expected, VersionUtil.Compare(a, b) is int c ? (int?)Math.Sign(c) : null);
}
