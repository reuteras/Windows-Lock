using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>
/// The network side of the agent: one UDP socket, the §8.6 pipeline, one <see cref="LockPolicy"/>
/// per paired Mac, and ACKs. Everything runs on the UI thread: the receive loop awaits on the
/// WinForms synchronization context, so no locking is needed.
/// </summary>
internal sealed class PeerAgent : IDisposable
{
    private const int AckIntervalMs = 1_000;
    private const int RetryBindMs = 5_000;
    private const int RejectionLogIntervalMs = 60_000;
    // Windows reports an ICMP "port unreachable" from an earlier send as a receive error unless
    // this is turned off (SIO_UDP_CONNRESET).
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    private sealed class PeerState(StoredPeer stored, LockPolicyOptions options)
    {
        public StoredPeer Stored { get; set; } = stored;
        public LockPolicy Policy { get; } = new(options);
        public long LastAckMs { get; set; } = long.MinValue / 2;
        public long? LastSeenMs { get; set; }
        public PeerFlags? LastFlags { get; set; }
        public string DisplayName => Stored.Name ?? Stored.SenderId.ToString("D")[..8];
    }

    private readonly AgentConfig _config;
    private readonly PeerStore _store;
    private readonly Locker _locker;
    private readonly AgentLog _log;
    private readonly Action<string, string> _notify;
    private readonly Dictionary<Guid, PeerState> _peers = new();
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1_000 };
    private readonly System.Windows.Forms.Timer _retryBind = new() { Interval = RetryBindMs };
    private PeerReceiver _receiver;
    private Socket? _socket;
    private CancellationTokenSource? _cancel;
    private bool _sessionActive = true;
    private long _lastRejectionLogMs;
    private long _acksTooLarge;

    public PeerAgent(AgentConfig config, PeerStore store, Locker locker, AgentLog log, Action<string, string> notify)
    {
        _config = config;
        _store = store;
        _locker = locker;
        _log = log;
        _notify = notify;
        _receiver = new PeerReceiver(config.SkewWindowMs);
        _tick.Tick += (_, _) => Tick();
        _retryBind.Tick += (_, _) => Start();
        _tick.Start();
    }

    public static string AgentVersion { get; } =
        typeof(PeerAgent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    /// <summary>Raised when the socket opens (true) or closes (false), to start or stop mDNS.</summary>
    public event Action<bool>? ListeningChanged;

    public bool IsListening => _socket is not null;

    /// <summary>Rebuilds peers and policies from the store and config, then starts or stops listening.</summary>
    public void Reload()
    {
        Stop();
        _receiver = new PeerReceiver(_config.SkewWindowMs);
        _peers.Clear();
        foreach (var stored in _store.Peers)
        {
            try
            {
                var key = PeerStore.UnprotectKey(stored);
                _receiver.Pair(stored.SenderId, key);
                Array.Clear(key);
                _peers[stored.SenderId] = new PeerState(stored, _config.ToPolicyOptions());
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or FormatException)
            {
                _log.Error($"could not read the key for {stored.SenderId}: {exception.Message}; pair it again");
            }
        }
        Start();
    }

    /// <summary>Fast user switching: only the active session's agent holds the port (§12).</summary>
    public void SetSessionActive(bool active)
    {
        _sessionActive = active;
        if (active)
        {
            Start();
        }
        else
        {
            _log.Info("session is no longer active; releasing the port");
            Stop();
        }
    }

    private void Start()
    {
        _retryBind.Stop();
        // §13.3: never bind a port until at least one Mac is paired.
        if (_socket is not null || _peers.Count == 0 || !_sessionActive)
        {
            return;
        }
        Socket? socket = null;
        try
        {
            var address = string.IsNullOrWhiteSpace(_config.BindAddress) ? IPAddress.IPv6Any : IPAddress.Parse(_config.BindAddress);
            socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            {
                // No other process (or user) can bind the same port and read our traffic.
                ExclusiveAddressUse = true,
            };
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = true;
            }
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            socket.Bind(new IPEndPoint(address, _config.Port));
        }
        catch (Exception exception) when (exception is SocketException or FormatException)
        {
            socket?.Dispose();
            _log.Warn($"cannot listen on UDP {_config.Port}: {exception.Message}; retrying in {RetryBindMs / 1000} s");
            _retryBind.Start();
            return;
        }
        _socket = socket;
        _cancel = new CancellationTokenSource();
        _log.Info($"listening on UDP {_config.Port} for {_peers.Count} paired Mac(s)");
        ListeningChanged?.Invoke(true);
        _ = ReceiveLoopAsync(socket, _cancel.Token);
    }

    private void Stop()
    {
        _retryBind.Stop();
        if (_socket is null)
        {
            return;
        }
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        _socket.Dispose();
        _socket = null;
        ListeningChanged?.Invoke(false);
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken cancel)
    {
        var buffer = new byte[2048];
        EndPoint any = socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        while (!cancel.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, cancel);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
            {
                continue;
            }
            catch (SocketException exception)
            {
                _log.Error($"receive failed: {exception.Message}");
                Stop();
                _retryBind.Start();
                return;
            }
            try
            {
                Handle(socket, buffer.AsSpan(0, result.ReceivedBytes), result.RemoteEndPoint);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Saving a peer name failed; the message itself was handled.
                _log.Error($"while handling a message: {exception.Message}");
            }
        }
    }

    private void Handle(Socket socket, ReadOnlySpan<byte> datagram, EndPoint remote)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!_receiver.TryReceive(datagram, now, out var accepted, out var rejection) || accepted is null)
        {
            LogRejections(now, rejection);
            return;
        }
        if (!_peers.TryGetValue(accepted.SenderId, out var peer))
        {
            return;
        }
        var payload = accepted.Payload;
        peer.LastSeenMs = now;
        peer.LastFlags = payload.State;

        // Lock and ACK first: nothing below (logging, saving the name, notifications) may delay or skip them.
        if (peer.Policy.Receive(payload, now) is { } lockReason)
        {
            _locker.Lock(lockReason, peer.DisplayName);
        }

        if (payload.Reason.AlwaysAcknowledged() || now - peer.LastAckMs >= AckIntervalMs)
        {
            peer.LastAckMs = now;
            SendAck(socket, peer, payload, now, datagram.Length, remote);
        }

        switch (payload.Reason)
        {
            case PeerReason.PairConfirm:
                var name = payload.PeerName ?? "Mac";
                _store.SetName(peer.Stored.SenderId, name);
                peer.Stored = peer.Stored with { Name = name };
                _log.Info($"linked to {name}");
                _notify("Linked", $"Linked to {name}.");
                break;
            case PeerReason.Test:
                _log.Info($"test message from {peer.DisplayName}");
                _notify("Test from Mac", $"{peer.DisplayName} can reach this PC. Nothing was locked.");
                break;
            case PeerReason.StateChange or PeerReason.LockNow or PeerReason.Sleeping or PeerReason.Goodbye:
                var flags = payload.State;
                _log.Info($"{peer.DisplayName}: {payload.ReasonName} away={flags.Away} mac_locked={flags.MacLocked} "
                    + $"sleeping={flags.Sleeping} disabled={flags.Disabled} episode={payload.Episode}");
                break;
        }
    }

    private void SendAck(Socket socket, PeerState peer, StatePayload payload, long now, int requestLength, EndPoint remote)
    {
        if (!_receiver.TryGetKey(peer.Stored.SenderId, out var key))
        {
            return;
        }
        var ack = new AckPayload
        {
            AckSession = payload.Session,
            AckSeq = payload.Seq,
            Timestamp = now,
            Pc = new PcStatus
            {
                Locked = _locker.ReportedLocked,
                LastLockReason = _locker.LastLockReason,
                AgentVersion = AgentVersion,
            },
        };
        var frame = PeerFrame.Seal(PeerMessageType.Ack, _config.AgentId, PeerJson.Encode(ack), key);
        // §13.3: no amplification. An ACK is never larger than the message it answers.
        if (frame.Length > requestLength)
        {
            _acksTooLarge++;
            return;
        }
        try
        {
            socket.SendTo(frame, remote);
        }
        catch (SocketException exception)
        {
            _log.Warn($"could not send ACK: {exception.SocketErrorCode}");
        }
    }

    private void Tick()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var peer in _peers.Values)
        {
            if (peer.Policy.Tick(now) is { } lockReason)
            {
                _log.Warn($"no valid message from {peer.DisplayName} within the timeout");
                _locker.Lock(lockReason, peer.DisplayName);
            }
        }
    }

    private void LogRejections(long now, PeerRejection latest)
    {
        if (now - _lastRejectionLogMs < RejectionLogIntervalMs)
        {
            return;
        }
        _lastRejectionLogMs = now;
        _log.Warn($"dropped a datagram ({latest.WireName()}); totals: {FormatCounters()}");
    }

    private string FormatCounters() =>
        _receiver.Counters.Count == 0
            ? "none"
            : string.Join(", ", _receiver.Counters.OrderBy(c => c.Key).Select(c => $"{c.Key.WireName()}={c.Value}"));

    /// <summary>Text for the status window.</summary>
    public string Describe()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var text = new StringBuilder();
        text.AppendLine($"MacBook Lock Agent {AgentVersion}");
        text.AppendLine(IsListening
            ? $"Listening on UDP {_config.Port}"
            : _peers.Count == 0 ? "Not listening: no Mac paired" : $"Not listening on UDP {_config.Port} (retrying)");
        text.AppendLine($"This PC: {(_locker.IsLocked ? "locked" : "unlocked")}"
            + (_locker.LastLockFailed ? " (last lock FAILED)" : "")
            + (_locker.LastLockReason is { } reason ? $", last lock reason: {reason}" : ""));
        if (Locker.IsLockDisabledByPolicy())
        {
            text.AppendLine("WARNING: Group Policy disables locking (DisableLockWorkstation).");
        }
        text.AppendLine();
        foreach (var peer in _peers.Values)
        {
            var seen = peer.LastSeenMs is { } last ? $"{(now - last) / 1000} s ago" : "never";
            text.AppendLine($"{peer.DisplayName}  [{peer.Stored.SenderId}]");
            text.AppendLine($"  last valid message: {seen}");
            if (peer.LastFlags is { } flags)
            {
                text.AppendLine($"  away={flags.Away} mac_locked={flags.MacLocked} sleeping={flags.Sleeping} disabled={flags.Disabled}");
            }
        }
        text.AppendLine();
        text.AppendLine($"Dropped datagrams: {FormatCounters()}");
        if (_acksTooLarge > 0)
        {
            text.AppendLine($"ACKs not sent (larger than request): {_acksTooLarge}");
        }
        return text.ToString();
    }

    public void Dispose()
    {
        Stop();
        _tick.Dispose();
        _retryBind.Dispose();
    }
}
