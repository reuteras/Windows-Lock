# Windows-Lock

<img src="assets/AppIcon/AppIcon-256.png" alt="MacBook Lock Agent icon" width="128">

Companion app to [MacBook Lock](https://github.com/reuteras/MacBook-lock). When MacBook Lock decides you have
walked away from your Mac, it tells this agent on your Windows PC, and the PC locks too.

The Mac is the only sensor: the PC needs no Bluetooth and no Apple keys. The agent is a small tray app that
receives authenticated messages over the local network and calls `LockWorkStation()`. It can only lock: nothing
it receives can unlock the PC or stop Windows from locking on its own.

The protocol is specified in [`docs/peer-lock.md`](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md)
in the MacBook-lock repository. Section numbers (§) in the code refer to that document.

> **Status: work in progress.** The protocol core is tested in CI; the Windows app has not been tested on a real
> PC yet. The Mac side (sending) is not in a MacBook Lock release yet either.

## Requirements

- Windows 10 version 1903 or later, or Windows 11 (x64 or arm64). mDNS advertising needs 1903 or later.
- MacBook Lock with Peer Lock turned on (it is off by default), on the same local network.
- UDP port 47820 open for inbound traffic on the PC (see [Firewall](#firewall)).

## Install and pair

1. Download `MacBookLockAgent-<version>-win-x64.exe` (or `win-arm64` for Windows on Arm) from
   [Releases](https://github.com/reuteras/Windows-Lock/releases), rename it to `MacBookLockAgent.exe` if you like,
   and put it somewhere permanent, for example `%LOCALAPPDATA%\Programs\MacBookLockAgent\`.
   The executables are not code-signed: SmartScreen may ask you to confirm (**More info → Run anyway**).
2. Start it. A blue padlock icon appears in the notification area (click **^** if it is hidden).
3. On the Mac: **Settings → Linked computers → Add Windows PC**. Copy the pairing string (`mbl1:…`).
4. On the PC: right-click the padlock → **Pair with Mac…** → paste → **Pair**.
5. On the Mac: pick the PC from the list (it shows the Windows computer name), or enter `address:47820`.
   The PC shows "Linked to …" when the Mac confirms.
6. Right-click the padlock → **Start at logon** to start the agent automatically.

The agent opens no network port until at least one Mac is paired.

## Firewall

Allow inbound UDP on port 47820 for the agent, on private networks only. In an administrator PowerShell, with the
path to where you put the exe:

```powershell
New-NetFirewallRule -DisplayName "MacBook Lock Agent" -Direction Inbound -Protocol UDP -LocalPort 47820 `
  -Profile Private -Action Allow -Program "$env:LOCALAPPDATA\Programs\MacBookLockAgent\MacBookLockAgent.exe"
```

Add `-RemoteAddress <Mac IP>` to accept traffic only from your Mac.

## Settings

Right-click the padlock → **Status and settings…**:

| Setting                                     | Default | Effect                                                                |
| ------------------------------------------- | ------- | --------------------------------------------------------------------- |
| Lock when the Mac reports away              | On      | The core feature. Locks once per "away" period.                       |
| Lock when the Mac's screen locks            | Off     | Lock whenever the Mac locks, for any reason.                          |
| Lock when the Mac goes to sleep             | Off     | Lock when the Mac says it is about to sleep.                          |
| Lock when the Mac goes silent (fail closed) | Off     | Lock when no valid message arrives for the timeout (30 s by default). |
| Ignore away while detection is disabled     | On      | Honour the Mac's emergency override (`MacBookLock-disable`).          |
| UDP port                                    | 47820   | Must match the port the Mac sends to.                                 |

If you unlock the PC while the Mac still reports you as away, the agent does not lock it again until you have
come back to the Mac and left again.

## Files

All under `%LOCALAPPDATA%\MacBookLockAgent\`:

| File          | Contents                                                                       |
| ------------- | ------------------------------------------------------------------------------ |
| `config.json` | Settings and this agent's ID.                                                  |
| `peers.json`  | Paired Macs. Keys are encrypted with Windows DPAPI for your user account only. |
| `agent.log`   | Log, capped at 1 MB with one older file (`agent.log.1`). Never contains keys.  |

## Security

- Messages are encrypted and authenticated with AES-256-GCM using a 256-bit key that is created on the Mac and
  copied by you; it never crosses the network. Messages without the key are dropped without a reply.
- Replayed and stale messages are rejected (sequence numbers per session and a ±30 s clock window). Both
  computers need roughly correct clocks (Windows and macOS sync them automatically).
- The agent replies only to authenticated messages, at most once a second (except to state changes), and a reply
  is never larger than the message it answers.
- The agent runs as your user, not as a service and not as administrator.
- Anyone who can run code as your user can read the key; they already have your session.

## Building

The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (version in `global.json`) is the only
requirement; `global.json` does not roll forward, because the lockfile pins packs that come with that exact SDK.
Runtime dependencies: none. Tests use xUnit v3 (pinned exactly, with `packages.lock.json`). xUnit v3 brings
Microsoft.Testing.Platform, which sends usage telemetry unless you set `TESTINGPLATFORM_TELEMETRY_OPTOUT=1` (CI does,
along with `DOTNET_CLI_TELEMETRY_OPTOUT=1`).

```shell
dotnet run --project tests/PeerLink.Tests                                  # protocol tests (any OS)
dotnet build WindowsLock.slnx -c Release                                    # Windows only
dotnet restore WindowsLock.slnx && dotnet publish src/MacBookLockAgent/MacBookLockAgent.csproj -c Release -r win-x64 --no-restore -o artifacts/win-x64
```

### Releasing

Actions → **Release** → **Run workflow** on `main`: pick a bump type (patch, minor, major) or type a version such as
`0.2.0` (a hyphen, as in `0.2.0-beta.1`, makes a prerelease). The workflow tests, builds both executables, tags the
commit and publishes a GitHub release with `SHA256SUMS.txt` and a build provenance attestation. Pushing a tag
(`git tag v0.2.0 && git push origin v0.2.0`) does the same.

| Path                      | Contents                                                                           |
| ------------------------- | ---------------------------------------------------------------------------------- |
| `src/PeerLink`            | Protocol core: frames, payloads, replay guard, lock policy, pairing codes. Any OS. |
| `src/MacBookLockAgent`    | The tray app: UDP listener, locking, session events, mDNS, DPAPI, settings window. |
| `tests/PeerLink.Tests`    | Unit tests and the shared test vectors.                                            |
| `tests/vectors`           | Copy of the vectors generated in MacBook-lock; CI checks it is current.            |
| `scripts/sync-vectors.sh` | Updates the copy from MacBook-lock `main`.                                         |
| `assets/AppIcon`          | App icon: SVG sources (full and small art) and the `AppIcon.ico` the exe uses.     |
| `scripts/make_ico.py`     | Packs PNG renders of the SVGs into `AppIcon.ico`.                                  |
| `assets/social-preview.*` | GitHub social preview image; upload the PNG in **Settings → Social preview**.      |

## License

MIT, see [LICENSE](LICENSE).
