using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>Files under %LOCALAPPDATA%\MacBookLockAgent.</summary>
internal static class AgentPaths
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacBookLockAgent");

    public static string Config => Path.Combine(Directory, "config.json");
    public static string Peers => Path.Combine(Directory, "peers.json");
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

/// <summary>Policy and network settings (§10.1, §12), stored in config.json.</summary>
internal sealed class AgentConfig
{
    public const int DefaultPort = 47820;

    /// <summary>This agent's sender_id in ACKs. Not secret.</summary>
    public Guid AgentId { get; set; } = Guid.NewGuid();
    public int Port { get; set; } = DefaultPort;
    /// <summary>Optional local address to bind to; all interfaces when empty.</summary>
    public string? BindAddress { get; set; }
    public bool LockOnAway { get; set; } = true;
    public bool LockOnMacLocked { get; set; }
    public bool LockOnSleeping { get; set; }
    public bool LockOnTimeout { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
    public bool RespectDisabled { get; set; } = true;
    public int SkewWindowSeconds { get; set; } = 30;

    public LockPolicyOptions ToPolicyOptions() => new()
    {
        LockOnAway = LockOnAway,
        LockOnMacLocked = LockOnMacLocked,
        LockOnSleeping = LockOnSleeping,
        TimeoutMs = LockOnTimeout ? TimeoutSeconds * 1000L : null,
        RespectDisabled = RespectDisabled,
    };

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
        config.Clamp();
        if (!File.Exists(AgentPaths.Config))
        {
            config.Save();
        }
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
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 10, (int)(PeerTiming.MaxTimeoutMs / 1000));
        SkewWindowSeconds = Math.Clamp(
            SkewWindowSeconds, (int)(PeerTiming.MinSkewWindowMs / 1000), (int)(PeerTiming.MaxSkewWindowMs / 1000));
    }
}

/// <summary>A paired Mac as stored in peers.json. The key is DPAPI-protected (CurrentUser).</summary>
internal sealed record StoredPeer(Guid SenderId, string? Name, string ProtectedKey, DateTimeOffset PairedAt);

/// <summary>Paired Macs (§9.5). Keys never leave this class unprotected except to the receiver.</summary>
internal sealed class PeerStore
{
    private List<StoredPeer> _peers = [];

    public IReadOnlyList<StoredPeer> Peers => _peers;

    public static PeerStore Load()
    {
        var store = new PeerStore();
        try
        {
            if (File.Exists(AgentPaths.Peers))
            {
                store._peers = JsonSerializer.Deserialize<List<StoredPeer>>(
                    File.ReadAllBytes(AgentPaths.Peers), AgentPaths.Json) ?? [];
            }
        }
        catch (JsonException)
        {
            store._peers = [];
        }
        return store;
    }

    /// <summary>Adds a Mac, or replaces it (re-pairing) and its key.</summary>
    public void Add(PairingCode code)
    {
        var protectedKey = Convert.ToBase64String(Dpapi.Protect(code.Key));
        _peers.RemoveAll(p => p.SenderId == code.SenderId);
        _peers.Add(new StoredPeer(code.SenderId, null, protectedKey, DateTimeOffset.UtcNow));
        Save();
    }

    public void Remove(Guid senderId)
    {
        _peers.RemoveAll(p => p.SenderId == senderId);
        Save();
    }

    public void SetName(Guid senderId, string name)
    {
        var index = _peers.FindIndex(p => p.SenderId == senderId);
        if (index >= 0 && _peers[index].Name != name)
        {
            _peers[index] = _peers[index] with { Name = name };
            Save();
        }
    }

    /// <summary>The raw key. The caller hands it to the receiver and keeps no other copy.</summary>
    public static byte[] UnprotectKey(StoredPeer peer) => Dpapi.Unprotect(Convert.FromBase64String(peer.ProtectedKey));

    private void Save() =>
        AgentPaths.WriteAtomically(AgentPaths.Peers, JsonSerializer.SerializeToUtf8Bytes(_peers, AgentPaths.Json));
}

/// <summary>
/// DPAPI with CurrentUser scope through crypt32 directly, instead of the
/// System.Security.Cryptography.ProtectedData package: one dependency fewer.
/// </summary>
internal static class Dpapi
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MacBookLockAgent.peer.v1");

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

/// <summary>%LOCALAPPDATA%\MacBookLockAgent\agent.log, capped at 1 MB with one rollover (§12).</summary>
internal sealed class AgentLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly object _gate = new();

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {message}{Environment.NewLine}";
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
