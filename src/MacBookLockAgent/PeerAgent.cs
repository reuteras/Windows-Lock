using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>Where a pairing attempt is (§9.2), for the pairing window.</summary>
internal enum PairingPhase
{
    /// <summary>The port is open; waiting for PAIR_HELLO and PAIR_REVEAL from the Mac.</summary>
    WaitingForMac,
    /// <summary>Both codes are known; the user compares them.</summary>
    CompareCodes,
    /// <summary>The user confirmed; waiting for PAIR_CONFIRM from the Mac.</summary>
    WaitingForConfirm,
    Paired,
    Failed,
}

/// <summary>A snapshot of the pairing attempt for the UI. <see cref="Code"/> is never logged.</summary>
internal sealed record PairingStatus(PairingPhase Phase, string? Code, string? Message, long RemainingMs);

/// <summary>
/// The network side of the agent: one UDP socket, open only while paired or while the pairing
/// window is open (G6); the §8.6 pipeline; the lock policy; ACKs; and the pairing exchange (§9).
/// Everything runs on the UI thread: the receive loop awaits on the WinForms synchronization
/// context, so no locking is needed.
/// </summary>
internal sealed class PeerAgent : IDisposable
{
    private const int AckIntervalMs = 1_000;
    private const int PairKeyIntervalMs = 1_000;
    private const int RetryBindMs = 5_000;
    private const int RejectionLogIntervalMs = 60_000;
    /// <summary>The replay guard is saved at most this often; the 1 s tick writes what is left over.</summary>
    private const int ReplaySaveIntervalMs = 1_000;
    // Windows reports an ICMP "port unreachable" from an earlier send as a receive error unless
    // this is turned off (SIO_UDP_CONNRESET).
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const byte StateType = (byte)PeerMessageType.State;
    private const byte PairConfirmType = (byte)PeerMessageType.PairConfirm;
    private const byte HelloType = (byte)PairingMessageType.Hello;
    private const byte RevealType = (byte)PairingMessageType.Reveal;

    /// <summary>One pairing window: at most one exchange (§9.3).</summary>
    private sealed class PairingAttempt(PairingResponder responder, long deadlineMs) : IDisposable
    {
        public PairingResponder Responder { get; } = responder;
        public long DeadlineMs { get; } = deadlineMs;
        public PairingPhase Phase { get; set; } = PairingPhase.WaitingForMac;
        public string? Message { get; set; }
        /// <summary>The source of the accepted PAIR_HELLO; the attempt is bound to it.</summary>
        public EndPoint? Source { get; set; }
        public long LastPairKeyMs { get; set; } = long.MinValue / 2;
        /// <summary>Opens PAIR_CONFIRM with the pending key, once the user confirmed the code.</summary>
        public PeerReceiver? Confirm { get; set; }

        public bool IsOpen => Phase is PairingPhase.WaitingForMac or PairingPhase.CompareCodes or PairingPhase.WaitingForConfirm;

        public void Dispose()
        {
            Confirm?.Dispose();
            Responder.Dispose();
        }
    }

    private readonly AgentConfig _config;
    private readonly PeerStore _store;
    private readonly Locker _locker;
    private readonly AgentLog _log;
    private readonly Action<string, string> _notify;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1_000 };
    private readonly System.Windows.Forms.Timer _retryBind = new() { Interval = RetryBindMs };
    private readonly Dictionary<string, long> _dropped = new(StringComparer.Ordinal);
    private PeerReceiver? _receiver;
    private LockPolicy _policy = new();
    private PairingAttempt? _pairing;
    private Socket? _socket;
    private CancellationTokenSource? _cancel;
    private bool _sessionActive = true;
    private long _lastRejectionLogMs;
    private long _lastAckMs = long.MinValue / 2;
    private long? _lastSeenMs;
    private int _senderIntervalMs = PeerTiming.DefaultHeartbeatIntervalMs;
    private PeerFlags? _lastFlags;
    private long _acksTooLarge;
    private bool _replayDirty;
    private long _lastReplaySaveMs = long.MinValue / 2;
    private long _lastReplayErrorLogMs = long.MinValue / 2;
    /// <summary>End of the user's lock pause, ms since the Unix epoch. Memory only: a restart ends it.</summary>
    private long? _pausedUntilMs;

    public PeerAgent(AgentConfig config, PeerStore store, Locker locker, AgentLog log, Action<string, string> notify)
    {
        _config = config;
        _store = store;
        _locker = locker;
        _log = log;
        _notify = notify;
        _tick.Tick += (_, _) => Tick();
        _retryBind.Tick += (_, _) => UpdateSocket();
        _tick.Start();
    }

    /// <summary>At most 16 characters (§8.3), so the largest ACK stays within the budget (§13.3).</summary>
    public static string AgentVersion { get; } = Truncate(
        typeof(PeerAgent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0", PcStatus.MaxAgentVersionLength);

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>Raised on every change of the pairing attempt, and once a second while it is open.</summary>
    public event Action? PairingChanged;

    /// <summary>Raised when a pause starts or ends, for the tray menu and tooltip.</summary>
    public event Action? PauseChanged;

    /// <summary>The end of the current pause, or null when locking is not paused.</summary>
    public DateTimeOffset? PausedUntil =>
        _pausedUntilMs is { } until && until > NowMs() ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null;

    /// <summary>
    /// Pauses locking on new away episodes (§10.1). The episodes are still consumed, so the PC
    /// does not lock as soon as the pause ends. Lock Now from the Mac still locks.
    /// </summary>
    public void Pause(TimeSpan duration)
    {
        _pausedUntilMs = NowMs() + (long)duration.TotalMilliseconds;
        _log.Info($"locking paused until {PausedUntil?.ToLocalTime():HH:mm}");
        PauseChanged?.Invoke();
    }

    public void Resume()
    {
        if (_pausedUntilMs is null)
        {
            return;
        }
        _pausedUntilMs = null;
        _log.Info("locking resumed");
        PauseChanged?.Invoke();
    }

    public bool IsListening => _socket is not null;

    public bool IsPaired => _receiver is not null;

    /// <summary>Loads the paired Mac from the store, then opens or closes the port.</summary>
    public void Reload()
    {
        // The replay guard outlives the receiver (§8.7): saved here, restored below if the pairing is the same.
        SaveReplay(NowMs());
        _receiver?.Dispose();
        _receiver = null;
        _policy = new LockPolicy();
        _lastSeenMs = null;
        _lastFlags = null;
        if (_store.Peer is { } stored)
        {
            try
            {
                var key = PeerStore.UnprotectKey(stored);
                _receiver = new PeerReceiver(PeerMessageType.State, stored.SenderId, key, _config.SkewWindowMs, RestoreReplay());
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or FormatException)
            {
                _log.Error($"could not read the key for {stored.Name}: {exception.Message}; pair again");
            }
        }
        StopSocket();
        UpdateSocket();
    }

    /// <summary>Fast user switching: only the active session's agent holds the port (§12).</summary>
    public void SetSessionActive(bool active)
    {
        _sessionActive = active;
        if (!active)
        {
            _log.Info("session is no longer active; releasing the port");
            StopSocket();
        }
        UpdateSocket();
    }

    // Pairing ------------------------------------------------------------------------------

    /// <summary>
    /// Opens the pairing window (§9.2 step 1): binds the port if needed and accepts one exchange
    /// for up to 120 s. Only the local user can do this; there is no remote way to open it.
    /// </summary>
    public void StartPairing()
    {
        EndPairing();
        _pairing = new PairingAttempt(new PairingResponder(_config.AgentId), Environment.TickCount64 + PeerTiming.PairingWindowMs);
        _log.Info("pairing window opened");
        UpdateSocket();
        if (_socket is null)
        {
            Fail($"Cannot open UDP port {_config.Port}. Is another program using it?");
        }
        PairingChanged?.Invoke();
    }

    /// <summary>The user clicked "Codes match" (§9.2 step 3).</summary>
    public void ConfirmCode()
    {
        ExpirePairing();
        if (_pairing is not { Phase: PairingPhase.CompareCodes } attempt || attempt.Responder.Result is not { } result)
        {
            return;
        }
        attempt.Confirm = new PeerReceiver(PeerMessageType.PairConfirm, result.PeerId, result.Key, _config.SkewWindowMs);
        attempt.Phase = PairingPhase.WaitingForConfirm;
        _log.Info("pairing: the user confirmed the code; waiting for the Mac");
        PairingChanged?.Invoke();
    }

    /// <summary>The user clicked "Codes differ": abort, keep any old pairing (§9.2 step 3).</summary>
    public void RejectCode()
    {
        if (_pairing is not { IsOpen: true })
        {
            return;
        }
        _log.Warn("pairing: the user reported that the codes differ; aborted");
        Fail("The codes did not match, so nothing was paired. Someone may be interfering with your network. Try again.");
    }

    /// <summary>The pairing window was closed: end the attempt and close the port if not paired.</summary>
    public void EndPairing()
    {
        if (_pairing is null)
        {
            return;
        }
        if (_pairing.IsOpen)
        {
            _log.Info("pairing window closed");
        }
        _pairing.Dispose();
        _pairing = null;
        UpdateSocket();
        PairingChanged?.Invoke();
    }

    public PairingStatus? Pairing => _pairing is { } attempt
        ? new PairingStatus(
            attempt.Phase,
            attempt.Phase is PairingPhase.CompareCodes or PairingPhase.WaitingForConfirm ? attempt.Responder.Result?.DisplayCode : null,
            attempt.Message,
            Math.Max(0, attempt.DeadlineMs - Environment.TickCount64))
        : null;

    /// <summary>Removes the paired Mac and its key (§9.6).</summary>
    public void Unpair()
    {
        EndPairing();
        if (_store.Peer is { } peer)
        {
            _log.Info($"unpaired from {peer.Name}");
        }
        _store.Remove();
        Reload();
    }

    private void Fail(string message)
    {
        if (_pairing is not { } attempt)
        {
            return;
        }
        attempt.Phase = PairingPhase.Failed;
        attempt.Message = message;
        attempt.Confirm?.Dispose();
        attempt.Confirm = null;
        UpdateSocket();
        PairingChanged?.Invoke();
    }

    // Socket -------------------------------------------------------------------------------

    /// <summary>Binds while paired or while a pairing attempt is open (§13.3), and only in the active session.</summary>
    private bool ShouldListen => _sessionActive && (_receiver is not null || _pairing is { IsOpen: true });

    private void UpdateSocket()
    {
        _retryBind.Stop();
        if (!ShouldListen)
        {
            StopSocket();
            return;
        }
        if (_socket is not null)
        {
            return;
        }
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
            {
                // No other process (or user) can bind the same port and read our traffic.
                ExclusiveAddressUse = true,
                DualMode = true,
            };
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, _config.Port));
        }
        catch (SocketException exception)
        {
            socket?.Dispose();
            _log.Warn($"cannot listen on UDP {_config.Port}: {exception.Message}; retrying in {RetryBindMs / 1000} s");
            _retryBind.Start();
            return;
        }
        _socket = socket;
        _cancel = new CancellationTokenSource();
        _log.Info($"listening on UDP {_config.Port}");
        _ = ReceiveLoopAsync(socket, _cancel.Token);
    }

    private void StopSocket()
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
        _log.Info($"closed UDP {_config.Port}");
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken cancel)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.IPv6Any, 0);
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
                StopSocket();
                _retryBind.Start();
                return;
            }
            if (!ReferenceEquals(socket, _socket))
            {
                return;
            }
            try
            {
                Dispatch(socket, buffer.AsSpan(0, result.ReceivedBytes), result.RemoteEndPoint);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Saving the peer failed; the message itself was handled.
                _log.Error($"while handling a message: {exception.Message}");
            }
        }
    }

    // Dispatch -----------------------------------------------------------------------------

    /// <summary>
    /// By msg_type (§8.4): STATE to the paired receiver, PAIR_CONFIRM to the pending pairing, the
    /// cleartext pairing types to the open pairing window. Everything else is dropped and counted.
    /// </summary>
    private void Dispatch(Socket socket, ReadOnlySpan<byte> datagram, EndPoint remote)
    {
        var now = NowMs();
        var type = datagram.Length > 5 ? datagram[5] : (byte)0;
        if (type is HelloType or RevealType or PairConfirmType)
        {
            ExpirePairing();
        }
        switch (type)
        {
            case HelloType or RevealType when _pairing is { IsOpen: true } attempt:
                HandlePairing(socket, attempt, datagram, remote, now);
                return;
            case PairConfirmType when _pairing?.Confirm is { } confirm:
                HandleConfirm(socket, confirm, datagram, remote, now);
                return;
            case StateType when _receiver is { } receiver:
                HandleState(socket, receiver, datagram, remote, now);
                return;
        }
        // Not accepted in the current state: a frame-level check would fail first for garbage.
        Count(PeerFrame.TryParseHeader(datagram, out _, out var rejection) ? PeerRejection.UnknownType.WireName() : rejection.WireName(), now);
    }

    private void HandlePairing(Socket socket, PairingAttempt attempt, ReadOnlySpan<byte> datagram, EndPoint remote, long now)
    {
        var isHello = datagram[5] == HelloType;
        // The attempt is bound to the source of the first PAIR_HELLO. A pairing message from
        // anywhere else aborts it (§9.3 step 2); stray malformed datagrams are only dropped.
        if (attempt.Source is { } source && !source.Equals(remote)
            && PairingWire.TryParse(datagram, isHello ? PairingMessageType.Hello : PairingMessageType.Reveal, out _, out _))
        {
            AbortPairing(PairingRejection.Conflict, now);
            return;
        }
        if (isHello)
        {
            // A repeat of the accepted PAIR_HELLO gets the same PAIR_KEY again.
            if (!attempt.Responder.TryReceiveHello(datagram, out var pairKey, out var rejection))
            {
                Reject(rejection, now);
                return;
            }
            attempt.Source ??= remote;
            // §13.3: PAIR_KEY is the one reply larger than its request: at most once a second.
            if (now - attempt.LastPairKeyMs >= PairKeyIntervalMs)
            {
                attempt.LastPairKeyMs = now;
                Send(socket, pairKey, remote);
            }
            return;
        }
        // Repeats of the accepted PAIR_REVEAL are ignored; a different one aborts.
        if (!attempt.Responder.TryReceiveReveal(datagram, out var result, out var revealRejection) || result is null)
        {
            Reject(revealRejection, now);
            return;
        }
        if (attempt.Phase == PairingPhase.WaitingForMac)
        {
            attempt.Phase = PairingPhase.CompareCodes;
            _log.Info($"pairing: key exchange with {result.PeerId} done; the user compares the codes");
            PairingChanged?.Invoke();
        }
    }

    /// <summary>A pairing rejection: drop it, or abort the attempt if it may be an attack.</summary>
    private void Reject(PairingRejection rejection, long now)
    {
        if (rejection.AbortsAttempt())
        {
            AbortPairing(rejection, now);
        }
        else
        {
            Count($"pairing_{rejection.WireName()}", now);
        }
    }

    private void AbortPairing(PairingRejection rejection, long now)
    {
        Count($"pairing_{rejection.WireName()}", now);
        _log.Warn($"pairing aborted: {rejection.WireName()}");
        Fail(rejection is PairingRejection.Conflict or PairingRejection.Sender
            ? "Another device tried to pair at the same time. Try again."
            : "The pairing was aborted because a message did not fit the exchange. Someone may be interfering with your network. Try again.");
    }

    /// <summary>
    /// PAIR_CONFIRM under the pending key (§9.2 step 4): store the Mac, replace the old pairing,
    /// reset the lock policy so the next STATE is the baseline (§10.3), and ACK. Repeats within
    /// the window are ACKed again, in case an ACK was lost.
    /// </summary>
    private void HandleConfirm(Socket socket, PeerReceiver confirm, ReadOnlySpan<byte> datagram, EndPoint remote, long now)
    {
        if (!confirm.TryReceive(datagram, now, out var accepted, out var rejection) || accepted is null)
        {
            Count(rejection.WireName(), now);
            return;
        }
        if (_pairing is { Phase: PairingPhase.WaitingForConfirm } attempt)
        {
            var name = SanitizeName(accepted.Payload.PeerName);
            _store.Set(accepted.SenderId, name, confirm.Key);
            _receiver?.Dispose();
            _receiver = confirm.PromotedToState();
            _policy = new LockPolicy();
            _lastSeenMs = now;
            _lastFlags = null;
            attempt.Phase = PairingPhase.Paired;
            attempt.Message = $"Paired with {name}.";
            _log.Info($"paired with {name} ({accepted.SenderId})");
            _notify("Paired", $"Paired with {name}. This PC now locks when MacBook Lock locks the Mac.");
            PairingChanged?.Invoke();
        }
        SendAck(socket, confirm.Key, accepted.Payload, now, datagram.Length, remote);
        // Once paired, the confirm receiver shares its guard with _receiver (PromotedToState).
        NoteAccepted(now);
    }

    private void HandleState(Socket socket, PeerReceiver receiver, ReadOnlySpan<byte> datagram, EndPoint remote, long now)
    {
        if (!receiver.TryReceive(datagram, now, out var accepted, out var rejection) || accepted is null)
        {
            Count(rejection.WireName(), now);
            return;
        }
        var payload = accepted.Payload;
        var name = _store.Peer?.Name ?? "Mac";
        _lastSeenMs = now;
        _senderIntervalMs = payload.IntervalMs;

        // Lock and ACK first: nothing below (logging, notifications) may delay or skip them.
        if (_policy.Receive(payload) is { } lockReason)
        {
            // §10.2: a pause skips away (the policy has consumed the episode); lock_now always locks.
            if (lockReason == LockReason.Away && PausedUntil is { } until)
            {
                _log.Info($"pause: not locking for away from {name} (paused until {until.ToLocalTime():HH:mm})");
            }
            else
            {
                _locker.Lock(lockReason, name, new LockRequest { Session = payload.Session, Seq = payload.Seq });
            }
        }
        if (payload.Reason.AlwaysAcknowledged() || now - _lastAckMs >= AckIntervalMs)
        {
            _lastAckMs = now;
            SendAck(socket, receiver.Key, payload, now, datagram.Length, remote);
        }
        NoteAccepted(now);

        var flags = payload.State;
        if (payload.Reason == PeerReason.Test)
        {
            _log.Info($"test message from {name}");
            _notify("Test from Mac", $"{name} can reach this PC. Nothing was locked.");
        }
        else if (_lastFlags != flags || payload.Reason is PeerReason.LockNow or PeerReason.Goodbye)
        {
            _log.Info($"{name}: {payload.ReasonName} away={flags.Away} sleeping={flags.Sleeping} "
                + $"disabled={flags.Disabled} episode={payload.Episode}");
        }
        _lastFlags = flags;
    }

    private void SendAck(Socket socket, ReadOnlySpan<byte> key, StatePayload payload, long now, int requestLength, EndPoint remote)
    {
        var ack = new AckPayload
        {
            AckSession = payload.Session,
            AckSeq = payload.Seq,
            Timestamp = now,
            Pc = new PcStatus
            {
                Locked = _locker.IsLocked,
                Lock = _locker.Result.Outcome?.WireName(),
                LockReq = _locker.Result.Request,
                LastLockReason = _locker.LastLockReason,
                PausedUntil = PausedUntil?.ToUnixTimeMilliseconds(),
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
        Send(socket, frame, remote);
    }

    private void Send(Socket socket, byte[] datagram, EndPoint remote)
    {
        try
        {
            socket.SendTo(datagram, remote);
        }
        catch (SocketException exception)
        {
            _log.Warn($"could not send a reply: {exception.SocketErrorCode}");
        }
    }

    // Replay guard on disk (§8.7) -------------------------------------------------------------

    /// <summary>
    /// The saved guard of the current pairing, if a message it accepted could still be fresh.
    /// Checked against the largest skew window, so lowering the setting cannot drop it early.
    /// </summary>
    private ReplayState? RestoreReplay()
    {
        var state = _store.LoadReplay();
        if (state is null || !state.CanStillMatter(NowMs(), PeerTiming.MaxSkewWindowMs))
        {
            return null;
        }
        _log.Info($"replay guard restored (last message accepted {(NowMs() - state.AcceptedAtMs) / 1000} s ago)");
        return state;
    }

    private void NoteAccepted(long now)
    {
        _replayDirty = true;
        if (now - _lastReplaySaveMs >= ReplaySaveIntervalMs)
        {
            SaveReplay(now);
        }
    }

    private void SaveReplay(long now)
    {
        if (!_replayDirty || _receiver?.ReplayState is not { } state)
        {
            return;
        }
        _replayDirty = false;
        _lastReplaySaveMs = now;
        try
        {
            _store.SaveReplay(state);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the guard in memory still protects until the next restart.
            if (now - _lastReplayErrorLogMs >= RejectionLogIntervalMs)
            {
                _lastReplayErrorLogMs = now;
                _log.Warn($"could not save the replay guard: {exception.Message}");
            }
        }
    }

    // Housekeeping -------------------------------------------------------------------------

    private void Tick()
    {
        SaveReplay(NowMs());
        if (_pausedUntilMs is { } until && until <= NowMs())
        {
            _pausedUntilMs = null;
            _log.Info("pause ended; locking resumed");
            _notify("Locking resumed", "The pause has ended. This PC locks again when MacBook Lock locks the Mac.");
            PauseChanged?.Invoke();
        }
        ExpirePairing();
        if (_pairing is { IsOpen: true })
        {
            PairingChanged?.Invoke();
        }
    }

    private void ExpirePairing()
    {
        if (_pairing is not { } attempt || Environment.TickCount64 < attempt.DeadlineMs)
        {
            return;
        }
        if (attempt.IsOpen)
        {
            _log.Info("pairing window timed out");
            Fail("Time is up (2 minutes). Nothing was paired. Try again.");
        }
        else if (attempt.Phase == PairingPhase.Paired && attempt.Confirm is { } confirm)
        {
            // The window is over: PAIR_CONFIRM is no longer accepted (§9.2 step 5).
            confirm.Dispose();
            attempt.Confirm = null;
        }
    }

    private void Count(string name, long now)
    {
        _dropped[name] = _dropped.GetValueOrDefault(name) + 1;
        if (now - _lastRejectionLogMs < RejectionLogIntervalMs)
        {
            return;
        }
        _lastRejectionLogMs = now;
        _log.Warn($"dropped a datagram ({name}); totals: {FormatCounters()}");
    }

    private string FormatCounters() =>
        _dropped.Count == 0
            ? "none"
            : string.Join(", ", _dropped.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));

    /// <summary>The Mac's name for display: printable characters only, at most 64.</summary>
    private static string SanitizeName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return clean.Length == 0 ? "Mac" : clean;
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Text for the status window.</summary>
    public string Describe()
    {
        var now = NowMs();
        var text = new StringBuilder();
        text.AppendLine($"MacBook Lock Agent {AgentVersion}");
        text.AppendLine(IsListening
            ? $"Listening on UDP {_config.Port}"
            : ShouldListen ? $"Not listening on UDP {_config.Port} (retrying)" : "Not listening: no Mac paired");
        if (PausedUntil is { } pausedUntil)
        {
            text.AppendLine($"Locking PAUSED until {pausedUntil.ToLocalTime():HH:mm} (Lock Now from the Mac still locks)");
        }
        text.AppendLine($"This PC: {(_locker.IsLocked ? "locked" : "unlocked")}"
            + (_locker.LastLockFailed ? " (last lock FAILED)" : "")
            + (_locker.LastLockReason is { } reason ? $", last lock reason: {reason}" : ""));
        if (Locker.IsLockDisabledByPolicy())
        {
            text.AppendLine("WARNING: Group Policy disables locking (DisableLockWorkstation).");
        }
        text.AppendLine();
        if (_store.Peer is { } peer)
        {
            text.AppendLine($"Paired with {peer.Name}  [{peer.SenderId}], since {peer.PairedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            if (_lastSeenMs is { } last)
            {
                var silent = now - last;
                text.AppendLine($"  last valid message: {silent / 1000} s ago"
                    + (silent > PeerTiming.NotRespondingMs(_senderIntervalMs) ? " (not responding)" : ""));
            }
            else
            {
                text.AppendLine("  last valid message: none since the agent started");
            }
            if (_lastFlags is { } flags)
            {
                var state = flags.Sleeping ? "Mac asleep" : flags.Away ? "away" : flags.Disabled ? "automatic locking off" : "near";
                text.AppendLine($"  Mac: {state} (away={flags.Away} sleeping={flags.Sleeping} disabled={flags.Disabled})");
            }
        }
        else
        {
            text.AppendLine("Not paired. Right-click the padlock and choose \"Pair with Mac…\".");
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
        SaveReplay(NowMs());
        StopSocket();
        _pairing?.Dispose();
        _receiver?.Dispose();
        _tick.Dispose();
        _retryBind.Dispose();
    }
}
