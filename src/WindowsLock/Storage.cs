using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeerLink;

namespace WindowsLock;

/// <summary>Files under %LOCALAPPDATA%\WindowsLock.</summary>
internal static class AgentPaths
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsLock");

    public static string Config => Path.Combine(Directory, "config.json");
    public static string Peer => Path.Combine(Directory, "peer.json");
    /// <summary>The paired Mac's replay guard (§8.7), kept apart so peer.json is not rewritten every few seconds.</summary>
    public static string Replay => Path.Combine(Directory, "replay.json");
    /// <summary>Draft v1 kept several Macs here, with keys from the copied pairing string.</summary>
    public static string LegacyPeers => Path.Combine(Directory, "peers.json");
    public static string Log => Path.Combine(Directory, "agent.log");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Writes through a temporary file so a crash never leaves half a file behind.</summary>
    public static void WriteAtomically(string path, byte[] contents)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Settings (§10.1, §12), stored in config.json. There is no lock option: the agent always locks
/// on a new away episode and on lock_now once paired (G3).
/// </summary>
internal sealed class AgentConfig
{
    public const int DefaultPort = 47820;

    /// <summary>This agent's sender_id, kept across re-pairing. Not secret.</summary>
    public Guid AgentId { get; set; } = Guid.NewGuid();
    public int Port { get; set; } = DefaultPort;
    public int SkewWindowSeconds { get; set; } = 30;
    /// <summary>The one-time offer to add the firewall rule has been made (§12).</summary>
    public bool FirewallOffered { get; set; }
    /// <summary>Check GitHub for a new release once a day. Off by default, as in MacBook Lock.</summary>
    public bool CheckForUpdates { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>A version the user chose to skip; the daily check does not offer it again.</summary>
    public string? SkippedVersion { get; set; }

    public long SkewWindowMs => SkewWindowSeconds * 1000L;

    public static AgentConfig Load()
    {
        AgentConfig config;
        try
        {
            config = File.Exists(AgentPaths.Config)
                ? JsonSerializer.Deserialize<AgentConfig>(File.ReadAllBytes(AgentPaths.Config), AgentPaths.Json) ?? new()
                : new();
        }
        catch (JsonException)
        {
            config = new();
        }
        config.Save();
        return config;
    }

    public void Save()
    {
        Clamp();
        AgentPaths.WriteAtomically(AgentPaths.Config, JsonSerializer.SerializeToUtf8Bytes(this, AgentPaths.Json));
    }

    private void Clamp()
    {
        if (AgentId == Guid.Empty)
        {
            AgentId = Guid.NewGuid();
        }
        Port = Math.Clamp(Port, 1024, 65535);
        SkewWindowSeconds = Math.Clamp(
            SkewWindowSeconds, (int)(PeerTiming.MinSkewWindowMs / 1000), (int)(PeerTiming.MaxSkewWindowMs / 1000));
    }
}

/// <summary>The paired Mac as stored in peer.json. The key is DPAPI-protected (CurrentUser).</summary>
internal sealed record StoredPeer(Guid SenderId, string Name, string ProtectedKey, DateTimeOffset PairedAt);

/// <summary>A replay guard on disk, bound to one pairing: the Mac keeps its sender_id when it pairs again.</summary>
internal sealed record StoredReplay(Guid SenderId, DateTimeOffset PairedAt, ReplayState State);

/// <summary>The one paired Mac (§9.7). The key never leaves this class unprotected except to the receiver.</summary>
internal sealed class PeerStore
{
    public StoredPeer? Peer { get; private set; }

    public static PeerStore Load(AgentLog log)
    {
        var store = new PeerStore();
        try
        {
            if (File.Exists(AgentPaths.Peer))
            {
                store.Peer = JsonSerializer.Deserialize<StoredPeer>(File.ReadAllBytes(AgentPaths.Peer), AgentPaths.Json);
            }
        }
        catch (JsonException)
        {
            log.Warn("peer.json is not valid; pair again");
        }
        // Keys from draft v1 pairing strings are never used by v2: delete them rather than keep them on disk.
        if (File.Exists(AgentPaths.LegacyPeers))
        {
            try
            {
                File.Delete(AgentPaths.LegacyPeers);
                log.Info("removed peers.json from draft v1; pair again with the Mac");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log.Warn($"could not remove peers.json from draft v1: {exception.Message}");
            }
        }
        return store;
    }

    /// <summary>Replaces the paired Mac and its key. Called only when a pairing completes (§9.2).</summary>
    public void Set(Guid senderId, string name, ReadOnlySpan<byte> key)
    {
        var raw = key.ToArray();
        try
        {
            Peer = new StoredPeer(senderId, name, Convert.ToBase64String(Dpapi.Protect(raw)), DateTimeOffset.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
        AgentPaths.WriteAtomically(AgentPaths.Peer, JsonSerializer.SerializeToUtf8Bytes(Peer, AgentPaths.Json));
        // The old pairing's guard says nothing about the new key; the agent saves the new one next.
        File.Delete(AgentPaths.Replay);
    }

    /// <summary>Unpairs: deletes the key (§9.6) and its replay guard.</summary>
    public void Remove()
    {
        Peer = null;
        File.Delete(AgentPaths.Peer);
        File.Delete(AgentPaths.Replay);
    }

    /// <summary>The saved replay guard of the current pairing, or null if there is none or it is for another pairing.</summary>
    public ReplayState? LoadReplay()
    {
        if (Peer is not { } peer || !File.Exists(AgentPaths.Replay))
        {
            return null;
        }
        try
        {
            var stored = JsonSerializer.Deserialize<StoredReplay>(File.ReadAllBytes(AgentPaths.Replay), AgentPaths.Json);
            return stored is { State.IsValid: true } && stored.SenderId == peer.SenderId && stored.PairedAt == peer.PairedAt
                ? stored.State
                : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Saves the replay guard for the current pairing.</summary>
    public void SaveReplay(ReplayState state)
    {
        if (Peer is not { } peer)
        {
            return;
        }
        AgentPaths.WriteAtomically(
            AgentPaths.Replay, JsonSerializer.SerializeToUtf8Bytes(new StoredReplay(peer.SenderId, peer.PairedAt, state), AgentPaths.Json));
    }

    /// <summary>The raw key. The caller hands it to the receiver and zeroes this copy.</summary>
    public static byte[] UnprotectKey(StoredPeer peer) => Dpapi.Unprotect(Convert.FromBase64String(peer.ProtectedKey));
}

/// <summary>
/// DPAPI with CurrentUser scope through crypt32 directly, instead of the
/// System.Security.Cryptography.ProtectedData package: one dependency fewer.
/// </summary>
internal static class Dpapi
{
    // The old name on purpose: keys stored by MacBook Lock Agent (0.4.x) must still decrypt.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MacBookLockAgent.peer.v2");

    public static byte[] Protect(byte[] data) => Transform(data, protect: true);

    public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var input = new NativeMethods.DataBlob { Size = data.Length, Data = dataHandle.AddrOfPinnedObject() };
            var entropy = new NativeMethods.DataBlob { Size = Entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            NativeMethods.DataBlob output;
            var ok = protect
                ? NativeMethods.CryptProtectData(
                    ref input, "MacBook Lock peer key", ref entropy, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.CryptProtectUiForbidden, out output)
                : NativeMethods.CryptUnprotectData(
                    ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.CryptProtectUiForbidden, out output);
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                // Zero the native copy (it may hold the plain key) before freeing it.
                Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                NativeMethods.LocalFree(output.Data);
            }
        }
        finally
        {
            dataHandle.Free();
            entropyHandle.Free();
        }
    }
}

/// <summary>
/// %LOCALAPPDATA%\WindowsLock\agent.log, capped at 1 MB with one rollover (§12). One line per message:
/// line breaks in a message (for example in the Mac's name) are escaped, see <see cref="LogText.OneLine"/>.
/// </summary>
internal sealed class AgentLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly object _gate = new();

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {LogText.OneLine(message)}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AgentPaths.Directory);
                var info = new FileInfo(AgentPaths.Log);
                if (info.Exists && info.Length > MaxBytes)
                {
                    File.Move(AgentPaths.Log, AgentPaths.Log + ".1", overwrite: true);
                }
                File.AppendAllText(AgentPaths.Log, line);
            }
            catch (IOException)
            {
                // Logging must never take the agent down.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
