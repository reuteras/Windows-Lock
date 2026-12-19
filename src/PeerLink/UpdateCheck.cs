using System.Globalization;
using System.Text.Json;

namespace PeerLink;

/// <summary>A release that can be installed: the exe for this PC and the release's checksum file.</summary>
public sealed record UpdateRelease(
    Version Version,
    string Tag,
    string Name,
    string Notes,
    Uri PageUrl,
    string AssetName,
    Uri AssetUrl,
    Uri ChecksumUrl);

/// <summary>
/// The parts of the update check that need no network: reading GitHub's answer, comparing
/// versions and reading the checksum file. Same rules as UpdateCheck.swift in MacBook-lock:
/// no drafts or prereleases, and downloads only from this repository's releases on github.com.
/// </summary>
public static class UpdateCheck
{
    public const string Repository = "reuteras/Windows-Lock";
    public const string LatestReleaseEndpoint = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    public const string ChecksumFileName = "SHA256SUMS.txt";

    /// <summary>The name the release workflow gives the exe for a runtime (win-x64, win-arm64).</summary>
    public static string AssetName(Version version, string runtime) =>
        $"Windows-Lock-{version.ToString(3)}-{runtime}.exe";

    /// <summary>
    /// <c>1.2.3</c> or <c>v1.2.3</c> (build metadata after <c>+</c> is ignored). Prereleases
    /// (<c>1.2.3-beta.1</c>) are never offered, so they do not parse.
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        var value = (text ?? "").Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }
        if (value.IndexOf('+', StringComparison.Ordinal) is var plus and >= 0)
        {
            value = value[..plus];
        }
        var parts = value.Split('.');
        if (parts.Length != 3 || value.Contains('-', StringComparison.Ordinal))
        {
            return false;
        }
        var numbers = new int[3];
        for (var index = 0; index < 3; index++)
        {
            if (parts[index].Length is 0 or > 9 || !parts[index].All(char.IsAsciiDigit))
            {
                return false;
            }
            numbers[index] = int.Parse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture);
        }
        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    /// <summary>
    /// Reads the answer from <see cref="LatestReleaseEndpoint"/> and picks the exe for
    /// <paramref name="runtime"/>. False with a reason for anything that is not an installable release.
    /// </summary>
    public static bool TryParseRelease(ReadOnlySpan<byte> json, string runtime, out UpdateRelease? release, out string error)
    {
        release = null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "GitHub's answer could not be read";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object
            || TextOf(root, "tag_name") is not { } tag
            || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            error = "GitHub's answer could not be read";
            return false;
        }
        if (IsTrue(root, "draft") || IsTrue(root, "prerelease"))
        {
            error = $"{tag} is a draft or prerelease";
            return false;
        }
        if (!TryParseVersion(tag, out var version))
        {
            error = $"{tag} is not a version number";
            return false;
        }
        var assetName = AssetName(version, runtime);
        if (!TryFindAsset(assets, assetName, out var assetUrl, out error)
            || !TryFindAsset(assets, ChecksumFileName, out var checksumUrl, out error))
        {
            return false;
        }
        var pageUrl = TrustedUrl(TextOf(root, "html_url"), $"/{Repository}/releases/") ?? new Uri(ReleasesPage);
        release = new UpdateRelease(
            version, tag, TextOf(root, "name") ?? $"Windows Lock {version.ToString(3)}", TextOf(root, "body") ?? "",
            pageUrl, assetName, assetUrl!, checksumUrl!);
        error = "";
        return true;
    }

    /// <summary>
    /// Reads a <c>sha256sum</c> file (<c>&lt;64 hex digits&gt;  &lt;file name&gt;</c> per line) and
    /// returns the lowercase digest for <paramref name="fileName"/>, or null.
    /// </summary>
    public static string? ChecksumFor(string text, string fileName)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space != 64)
            {
                continue;
            }
            var digest = line[..64].ToLowerInvariant();
            // sha256sum marks binary mode with "*" before the name.
            var name = line[space..].TrimStart(' ');
            if (name.StartsWith('*'))
            {
                name = name[1..];
            }
            if (name == fileName && digest.All(char.IsAsciiHexDigitLower))
            {
                return digest;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="release"/> should be offered to someone running <paramref name="current"/>.</summary>
    public static bool IsNewer(UpdateRelease release, Version current) =>
        release.Version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0));

    private static bool TryFindAsset(JsonElement assets, string name, out Uri? url, out string error)
    {
        url = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind == JsonValueKind.Object && TextOf(asset, "name") == name)
            {
                var text = TextOf(asset, "browser_download_url");
                url = TrustedUrl(text, $"/{Repository}/releases/download/");
                error = url is null ? $"Unexpected download address {text}" : "";
                return url is not null;
            }
        }
        error = $"The release has no {name}";
        return false;
    }

    /// <summary>Only https://github.com/ with the given path prefix, and no "..".</summary>
    private static Uri? TrustedUrl(string? text, string pathPrefix)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || !string.Equals(url.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !url.IsDefaultPort
            || !string.IsNullOrEmpty(url.UserInfo)
            || !url.AbsolutePath.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase)
            || url.AbsolutePath.Contains("..", StringComparison.Ordinal)
            || (text ?? "").Contains("..", StringComparison.Ordinal))
        {
            return null;
        }
        return url;
    }

    private static string? TextOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
