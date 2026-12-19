using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>
/// The optional update check (§12, same model as MacBook Lock): asks GitHub for the latest
/// release, and on "Install and restart" downloads the exe for this PC, checks it against the
/// release's SHA256SUMS.txt, its file version and its build provenance, and runs it in update
/// mode: the installer stops this agent, replaces the installed copy and starts it again.
/// </summary>
/// <remarks>
/// The builds are not code-signed. The build provenance check (<see cref="Provenance"/>) is what
/// proves who built the download: this repository's release workflow on GitHub's runners, as
/// recorded by Sigstore. The checksum and version checks only catch incomplete or wrong files.
/// Runs on the UI thread; network calls are awaited and never block it.
/// </remarks>
internal sealed class Updater : IDisposable
{
    private const long AnswerLimit = 1 << 20;          // 1 MiB
    private const long ChecksumLimit = 64 << 10;       // 64 KiB
    private const long ExeLimit = 300L << 20;          // 300 MiB; a release is under 100 MB
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly AgentConfig _config;
    private readonly AgentLog _log;
    private readonly HttpClient _http;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 60 * 60 * 1000 };
    private bool _busy;
    private UpdateForm? _form;

    public Updater(AgentConfig config, AgentLog log)
    {
        _config = config;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        // GitHub requires a User-Agent; a generic one, with nothing about the user or this PC.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Windows-Lock-update-check", "1"));
        _timer.Tick += (_, _) => _ = CheckIfDueAsync();
        _timer.Start();
        Cleanup();
    }

    /// <summary>A newer release found by a check, until it is installed or skipped.</summary>
    public UpdateRelease? Available { get; private set; }

    /// <summary>Raised when <see cref="Available"/> changes, for the tray menu.</summary>
    public event Action? AvailableChanged;

    public static string Runtime => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

    private static string Folder => Path.Combine(AgentPaths.Directory, "update");

    /// <summary>The daily check, if turned on: shortly after start and then once a day.</summary>
    public Task CheckIfDueAsync()
    {
        if (!_config.CheckForUpdates || DateTimeOffset.UtcNow - (_config.LastUpdateCheck ?? DateTimeOffset.MinValue) < CheckInterval)
        {
            return Task.CompletedTask;
        }
        return CheckAsync(userInitiated: false);
    }

    /// <summary>
    /// Asks GitHub for the latest release. The daily check stays quiet about errors and skipped
    /// versions; a check the user started says what it found.
    /// </summary>
    public async Task CheckAsync(bool userInitiated)
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        try
        {
            UpdateRelease? release;
            string error;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, UpdateCheck.LatestReleaseEndpoint);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                var answer = await FetchAsync(request, AnswerLimit, "The update check");
                UpdateCheck.TryParseRelease(answer, Runtime, out release, out error);
            }
            catch (UpdateException exception)
            {
                release = null;
                error = exception.Message;
            }
            _config.LastUpdateCheck = DateTimeOffset.UtcNow;
            _config.Save();

            if (release is null)
            {
                _log.Warn($"update check: {error}");
                if (userInitiated)
                {
                    MessageBox.Show($"Could not check for updates: {error}", "Windows-Lock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }
            var current = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);
            if (!UpdateCheck.IsNewer(release, current))
            {
                _log.Info($"update check: {PeerAgent.AgentVersion} is the latest version");
                SetAvailable(null);
                if (userInitiated)
                {
                    MessageBox.Show($"You have the latest version ({PeerAgent.AgentVersion}).", "Windows-Lock",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }
            var version = release.Version.ToString(3);
            _log.Info($"update check: {version} is available");
            if (!userInitiated && _config.SkippedVersion == version)
            {
                return;
            }
            SetAvailable(release);
            Offer(release);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Shows the offer for <see cref="Available"/> again (the tray's "Update available" item).</summary>
    public void OfferAvailable()
    {
        if (Available is { } release)
        {
            Offer(release);
        }
    }

    private void Offer(UpdateRelease release)
    {
        if (_form is { IsDisposed: false })
        {
            _form.Activate();
            return;
        }
        _form = new UpdateForm(release, PeerAgent.AgentVersion);
        _form.Install += () => _ = InstallAsync(release);
        _form.Skip += () =>
        {
            _config.SkippedVersion = release.Version.ToString(3);
            _config.Save();
            _log.Info($"update {_config.SkippedVersion} skipped");
            SetAvailable(null);
        };
        _form.Show();
    }

    private void SetAvailable(UpdateRelease? release)
    {
        if (Available != release)
        {
            Available = release;
            AvailableChanged?.Invoke();
        }
    }

    /// <summary>"Install and restart": download, verify, and hand over to the installer.</summary>
    private async Task InstallAsync(UpdateRelease release)
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        var version = release.Version.ToString(3);
        try
        {
            if (!Installer.IsRunningInstalled)
            {
                throw new UpdateException($"This copy is not the installed one ({Installer.InstalledPath}). Download and run the new version instead.");
            }
            _log.Info($"update {version}: downloading {release.AssetUrl}");
            Directory.CreateDirectory(Folder);
            var sums = await FetchAsync(new HttpRequestMessage(HttpMethod.Get, release.ChecksumUrl), ChecksumLimit, "SHA256SUMS.txt");
            var expected = UpdateCheck.ChecksumFor(System.Text.Encoding.UTF8.GetString(sums), release.AssetName)
                ?? throw new UpdateException($"SHA256SUMS.txt has no checksum for {release.AssetName}.");

            var file = Path.Combine(Folder, release.AssetName);
            var actual = await DownloadAsync(release.AssetUrl, file);
            if (actual != expected)
            {
                File.Delete(file);
                throw new UpdateException($"The download does not match its checksum (expected {expected}, got {actual}).");
            }
            var info = FileVersionInfo.GetVersionInfo(file);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != release.Version)
            {
                File.Delete(file);
                throw new UpdateException($"The download is version {info.FileVersion}, not {version}.");
            }
            // Fail closed: without verified provenance nothing is installed, whatever the reason.
            using var attestations = new HttpRequestMessage(HttpMethod.Get, Provenance.AttestationsUrl(actual));
            attestations.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            byte[] answer;
            try
            {
                answer = await FetchAsync(attestations, AnswerLimit, "Fetching the build provenance");
            }
            catch (UpdateException)
            {
                File.Delete(file);
                throw;
            }
            if (!Provenance.TryVerify(answer, release.AssetName, actual, out var why))
            {
                File.Delete(file);
                throw new UpdateException(
                    $"It could not be verified that this repository's release workflow built the download: {why}. "
                    + $"If this persists, download the new version from {UpdateCheck.ReleasesPage} and check it with "
                    + "gh attestation verify (see the README).");
            }
            _log.Info($"update {version}: checksum, version and build provenance verified; starting the installer");
            // The installer asks this agent to exit, replaces the installed copy and starts it.
            Process.Start(new ProcessStartInfo(file, "--update") { UseShellExecute = false, WorkingDirectory = Folder })?.Dispose();
        }
        catch (Exception exception) when (exception is UpdateException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            _log.Error($"update {version} failed: {exception.Message}");
            MessageBox.Show($"The update was not installed: {exception.Message}\n\nThe installed version was not changed.",
                "Windows-Lock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Fetches a small answer, refusing anything larger than <paramref name="limit"/> bytes.</summary>
    private async Task<byte[]> FetchAsync(HttpRequestMessage request, long limit, string what)
    {
        using (request)
        {
            using var stream = new MemoryStream();
            await CopyLimitedAsync(request, stream, limit, what);
            return stream.ToArray();
        }
    }

    /// <summary>Downloads to <paramref name="file"/> and returns its SHA-256 in lowercase hex.</summary>
    private async Task<string> DownloadAsync(Uri url, string file)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await CopyLimitedAsync(request, new HashingStream(output, hash), ExeLimit, "The download");
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task CopyLimitedAsync(HttpRequestMessage request, Stream output, long limit, string what)
    {
        using var deadline = new CancellationTokenSource(RequestTimeout);
        var cancellation = deadline.Token;
        try
        {
            using var response = await SendAsync(request, cancellation);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new UpdateException($"{what} failed with HTTP {(int)response.StatusCode}.");
            }
            if (response.Content.Headers.ContentLength > limit)
            {
                throw new UpdateException($"{what} is larger than {limit / 1024} KiB and was stopped.");
            }
            await using var input = await response.Content.ReadAsStreamAsync(cancellation);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellation)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    throw new UpdateException($"{what} is larger than {limit / 1024} KiB and was stopped.");
                }
                await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new UpdateException($"{what} timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new UpdateException($"{what} failed: {exception.Message}");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        var source = request.RequestUri!;
        for (var redirects = 0; response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect; redirects++)
        {
            using var redirect = response;
            if (redirects >= 5 || request.RequestUri?.Host != "github.com"
                || redirect.Headers.Location is not { } location
                || !Uri.TryCreate(source, location, out var destination)
                || destination.Scheme != Uri.UriSchemeHttps || !destination.IsDefaultPort
                || destination.UserInfo.Length != 0
                || destination.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                throw new UpdateException("GitHub returned an unexpected update redirect.");
            }
            using var next = new HttpRequestMessage(HttpMethod.Get, destination);
            response = await _http.SendAsync(next, HttpCompletionOption.ResponseHeadersRead, cancellation);
            source = destination;
        }
        return response;
    }

    /// <summary>Removes a downloaded installer left from an earlier update.</summary>
    private void Cleanup()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"could not remove the old update folder: {exception.Message}");
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _http.Dispose();
        _form?.Dispose();
    }

    private sealed class UpdateException(string message) : Exception(message);

    /// <summary>Writes through to a file and feeds the same bytes to a hash.</summary>
    private sealed class HashingStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            hash.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hash.AppendData(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
