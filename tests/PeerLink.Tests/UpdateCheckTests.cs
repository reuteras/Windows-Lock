using System.Text;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>The update check's rules (same as UpdateCheckTests.swift in MacBook-lock, for Windows assets).</summary>
public sealed class UpdateCheckTests
{
    private const string Download = "https://github.com/reuteras/Windows-Lock/releases/download/v0.3.0/";

    private static string Answer(
        string tag = "v0.3.0",
        bool draft = false,
        bool prerelease = false,
        string? exeUrl = null,
        string? sumsUrl = null,
        string exeName = "Windows-Lock-0.3.0-win-x64.exe") =>
        "{\"tag_name\":\"" + tag + "\",\"name\":\"Windows-Lock 0.3.0\",\"body\":\"Notes\","
        + "\"html_url\":\"https://github.com/reuteras/Windows-Lock/releases/tag/v0.3.0\","
        + $"\"draft\":{(draft ? "true" : "false")},\"prerelease\":{(prerelease ? "true" : "false")},"
        + "\"assets\":["
        + $"{{\"name\":\"{exeName}\",\"browser_download_url\":\"{exeUrl ?? Download + exeName}\"}},"
        + "{\"name\":\"Windows-Lock-0.3.0-win-arm64.exe\",\"browser_download_url\":\"" + Download + "Windows-Lock-0.3.0-win-arm64.exe\"},"
        + $"{{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"{sumsUrl ?? Download + "SHA256SUMS.txt"}\"}}"
        + "]}";

    private static (bool Ok, UpdateRelease? Release, string Error) Parse(string json, string runtime = "win-x64")
    {
        var ok = UpdateCheck.TryParseRelease(Encoding.UTF8.GetBytes(json), runtime, out var release, out var error);
        return (ok, release, error);
    }

    [Fact]
    public void ParsesARelease()
    {
        var (ok, release, _) = Parse(Answer());
        Assert.True(ok);
        Assert.Equal(new Version(0, 3, 0), release!.Version);
        Assert.Equal("Windows-Lock-0.3.0-win-x64.exe", release.AssetName);
        Assert.Equal(new Uri(Download + "Windows-Lock-0.3.0-win-x64.exe"), release.AssetUrl);
        Assert.Equal(new Uri(Download + "SHA256SUMS.txt"), release.ChecksumUrl);
        Assert.Equal("Notes", release.Notes);

        var (armOk, arm, _) = Parse(Answer(), "win-arm64");
        Assert.True(armOk);
        Assert.Equal("Windows-Lock-0.3.0-win-arm64.exe", arm!.AssetName);
    }

    [Theory]
    [InlineData("0.3.0", 0, 3, 0)]
    [InlineData("v1.20.300", 1, 20, 300)]
    [InlineData("V2.0.1+build.7", 2, 0, 1)]
    public void ParsesVersions(string text, int major, int minor, int patch)
    {
        Assert.True(UpdateCheck.TryParseVersion(text, out var version));
        Assert.Equal(new Version(major, minor, patch), version);
    }

    [Theory]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.2.3-beta.1")]
    [InlineData("1.2.x")]
    [InlineData("1..3")]
    [InlineData("")]
    [InlineData("1.2.+3")]
    [InlineData("1.2.1234567890")]
    public void RejectsOtherVersions(string text) => Assert.False(UpdateCheck.TryParseVersion(text, out _));

    [Fact]
    public void RefusesDraftsAndPrereleases()
    {
        Assert.False(Parse(Answer(draft: true)).Ok);
        Assert.False(Parse(Answer(prerelease: true)).Ok);
        Assert.False(Parse(Answer(tag: "v0.3.0-rc.1")).Ok);
    }

    [Theory]
    [InlineData("http://github.com/reuteras/Windows-Lock/releases/download/v0.3.0/x.exe")]
    [InlineData("https://evil.example/reuteras/Windows-Lock/releases/download/v0.3.0/x.exe")]
    [InlineData("https://github.com.evil.example/reuteras/Windows-Lock/releases/download/v0.3.0/x.exe")]
    [InlineData("https://github.com/someone/Windows-Lock/releases/download/v0.3.0/x.exe")]
    [InlineData("https://github.com/reuteras/Windows-Lock/releases/download/../../../someone/x.exe")]
    [InlineData("https://github.com:8443/reuteras/Windows-Lock/releases/download/v0.3.0/x.exe")]
    [InlineData("https://user@github.com/reuteras/Windows-Lock/releases/download/v0.3.0/x.exe")]
    public void RefusesUntrustedDownloads(string url)
    {
        var (ok, _, error) = Parse(Answer(exeUrl: url));
        Assert.False(ok);
        Assert.Contains("Unexpected download address", error, StringComparison.Ordinal);
        Assert.False(Parse(Answer(sumsUrl: url)).Ok);
    }

    [Fact]
    public void NeedsTheExeAndChecksums()
    {
        var (ok, _, error) = Parse(Answer(exeName: "Windows-Lock-0.3.0-win-x86.exe"));
        Assert.False(ok);
        Assert.Contains("Windows-Lock-0.3.0-win-x64.exe", error, StringComparison.Ordinal);
        Assert.False(Parse("{\"tag_name\":\"v0.3.0\",\"draft\":false,\"prerelease\":false,\"assets\":[]}").Ok);
        Assert.False(Parse("not json").Ok);
        Assert.False(Parse("[]").Ok);
    }

    [Fact]
    public void ReadsChecksums()
    {
        var x64 = new string('a', 64);
        var arm = new string('B', 64);
        var text = $"{x64}  Windows-Lock-0.3.0-win-x64.exe\r\n{arm} *Windows-Lock-0.3.0-win-arm64.exe\n";
        Assert.Equal(x64, UpdateCheck.ChecksumFor(text, "Windows-Lock-0.3.0-win-x64.exe"));
        Assert.Equal(arm.ToLowerInvariant(), UpdateCheck.ChecksumFor(text, "Windows-Lock-0.3.0-win-arm64.exe"));
        Assert.Null(UpdateCheck.ChecksumFor(text, "Windows-Lock-0.3.0-win-x86.exe"));
        Assert.Null(UpdateCheck.ChecksumFor($"{new string('g', 64)}  a.exe", "a.exe"));
        Assert.Null(UpdateCheck.ChecksumFor($"{new string('a', 63)}  a.exe", "a.exe"));
    }

    [Fact]
    public void ComparesVersions()
    {
        var release = Parse(Answer()).Release!;
        Assert.True(UpdateCheck.IsNewer(release, new Version(0, 2, 9, 0)));
        Assert.True(UpdateCheck.IsNewer(release, new Version(0, 2)));
        Assert.False(UpdateCheck.IsNewer(release, new Version(0, 3, 0, 0)));
        Assert.False(UpdateCheck.IsNewer(release, new Version(1, 0, 0, 0)));
    }
}
