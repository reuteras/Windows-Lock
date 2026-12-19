# Windows-Lock

<img src="assets/AppIcon/AppIcon-256.png" alt="MacBook Lock Agent icon" width="128">

Companion app to [MacBook Lock](https://github.com/reuteras/MacBook-lock). When MacBook Lock locks your Mac because you
walked away (or you pick **Lock Now**), it tells this agent on your Windows PC, and the PC locks too.

The Mac is the only sensor: the PC needs no Bluetooth and never talks to your phone or watch. The agent is a small
tray app that receives authenticated messages over the local network and calls `LockWorkStation()`. It can only
lock: nothing it receives can unlock the PC or stop Windows from locking on its own.

The protocol is specified in [`docs/peer-lock.md`](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md)
in the MacBook-lock repository (draft v2). Section numbers (§) in the code refer to that document.

Works with [MacBook Lock 0.4.0](https://github.com/reuteras/MacBook-lock/releases) or later, the first release with
Peer Lock. For a new Mac installation, choose the current Developer ID-signed and Apple-notarized release and follow
[the Mac installation instructions](https://github.com/reuteras/MacBook-lock#install). Developer ID signing requires no change to the Windows pairing procedure. Tested on a real Windows PC paired with a Mac running MacBook Lock. The protocol core is also tested in CI,
on Windows and Linux, against test vectors shared with MacBook Lock.

## When the PC locks

Only when MacBook Lock locks the Mac:

- MacBook Lock decides you have walked away (a new "away" period), or
- you pick **Lock Now** in MacBook Lock's menu.

The PC does **not** lock when you lock the Mac some other way (⌃⌘Q, hot corner, screensaver), when the Mac
sleeps, or when the Mac stops sending. Locking is on as soon as you have paired. Each away period locks the PC
once: if you unlock the PC while you are still "away" from the Mac, it stays unlocked until you come back to the
Mac and leave again. Starting the agent (for example at logon) never locks
the PC for an away period that is already going on.

When you unlock a PC that the agent locked, a Windows notification says when it locked and why, for example
"This PC was locked at 14:32 because you walked away from Peter's MacBook". If Windows does not lock, the agent turns
the display off and shows a warning instead.

The agent tells the Mac how each lock request ended: pending, locked or failed, and which request from the Mac it
belongs to. A MacBook Lock version that knows about this warns on the Mac when the PC did not lock, or did not confirm
the lock in time.

### Pause

Right-click the padlock → **Pause locking** → **15 minutes**, **1 hour** or **4 hours**, as in MacBook Lock. While
paused, walking away from the Mac does not lock the PC (and the PC does not lock as soon as the pause ends either);
**Lock Now** on the Mac still locks it. The menu shows **Resume locking (paused until …)** to end the pause early, and
a MacBook Lock version that knows about it shows that the PC is paused. A pause ends when the agent restarts, for example after a reboot. Pausing
MacBook Lock on the Mac pauses the PC too.

## Requirements

- Windows 10 or 11 (x64 or arm64).
- MacBook Lock 0.4.0 or later with Peer Lock turned on (it is off by default), on the same local network.
- One Mac per PC, and one PC per Mac.

## Install and pair

1. Download `Windows-Lock-<version>-win-x64.exe` (or `win-arm64` for Windows on Arm) from
   [Releases](https://github.com/reuteras/Windows-Lock/releases). Verify its [build provenance](#build-provenance)
   before running it. Windows executables are unsigned, so SmartScreen may ask you to confirm
   (**More info → Run anyway**).
2. Click **Yes** to install. The file installs itself for your user account, with no administrator rights: it copies
   itself to `%LOCALAPPDATA%\Programs\MacBookLockAgent\`, starts at every logon from there, and adds **MacBook Lock
   Agent** under **Settings → Apps**. You can delete the downloaded file afterwards.
3. The installer offers to add the firewall rule (see [Firewall](#firewall)); this asks for administrator rights once.
4. The installed agent starts: a blue padlock appears in the notification area (click **^** if it is hidden), and the
   pairing window opens. It shows this PC's name, its addresses and the port, and stays open for 2 minutes. To open
   it again later, right-click the padlock → **Pair with Mac…**.
5. On the Mac, open **MacBook Lock → Settings → Windows PC** and turn on **Lock my Windows PC when MacBook Lock
   locks this Mac**. Allow local network access when macOS asks. Choose **Pair with a Windows PC…** and enter the
   PC's name or one of its addresses.
6. Both screens show a 6-digit code. Check that they are **exactly the same**, then click **Codes match** on both.
   If they differ, click **Codes differ**: someone may be interfering, and nothing is paired.
7. The PC shows "Paired with …" when the Mac confirms. Use **Send test** on the Mac to check that the PC
   receives a message without locking.

Pairing again replaces the old pairing, but only when the new one completes.

## Update and uninstall

- **Update:** download the newer `.exe` and run it. It stops the running agent, replaces the installed copy and
  starts it again. Your pairing and settings are kept. It asks before replacing a newer version with an older one.
  Or let the agent look for updates (below).
- **Uninstall:** **Settings → Apps → MacBook Lock Agent → Uninstall**, or right-click the padlock → **Uninstall…**.
  This removes start at logon, the firewall rule (one administrator prompt), the pairing key, the settings, the log
  and the program.

### Automatic update check

The agent can look for new versions on GitHub. It is off by default, as in MacBook Lock.

1. Right-click the padlock → **Status and settings…** and turn on **Check for new versions once a day**. Or choose
   **Check for updates…** in the tray menu (or **Check now** in the status window) whenever you like.
2. When there is a newer release, a window shows its version and release notes, with three choices:
   - **Install and restart** downloads and installs it (see below).
   - **Later** does nothing now. The tray menu shows **Update available: …** so you can install it from there.
   - **Skip this version** stops the daily check offering that version. A check you start yourself still shows it.

The check asks `api.github.com` for the latest release of this repository. It sends no personal data and downloads
nothing until you click **Install and restart**. Prereleases are never offered.

What **Install and restart** does:

1. Downloads the `.exe` for your PC (x64 or arm64) and `SHA256SUMS.txt` from this repository's GitHub releases page
   (with HTTPS redirects to GitHub's release download hosts), and checks that the `.exe` matches its checksum and
   has the expected version. Each request, including reading its response, has a five-minute deadline. A download
   larger than 300 MiB is stopped.
2. Checks the `.exe`'s build provenance (below): that this repository's release workflow built exactly this file.
3. Runs the new `.exe` in update mode: it stops the agent, replaces the installed copy and starts it again, as when
   you run a downloaded `.exe` yourself. Your pairing and settings are kept.

If download or verification fails, the installed version stays in place and the agent shows the error. The installer
stages the replacement executable before swapping it in. Update and installation results are written to the log.

#### Build provenance

Apple Developer ID signing and notarization apply to the Mac app. Windows releases use signed
[GitHub build provenance attestations](https://docs.github.com/en/actions/concepts/security/artifact-attestations).
Verify a first download or a manual update with GitHub CLI before running it (substitute the actual filename).

```powershell
gh attestation verify '.\Windows-Lock-<version>-win-x64.exe' --repo reuteras/Windows-Lock --signer-workflow reuteras/Windows-Lock/.github/workflows/release.yml --deny-self-hosted-runners
```

The built-in updater performs its own verification before launching the installer.

- It fetches the attestations for the file's SHA-256 from `api.github.com` (no login needed).
- The attestation must be signed with a certificate from [Sigstore](https://www.sigstore.dev/)'s Fulcio CA that names
  this repository (by its ID, so a renamed or recreated repository does not match), the workflow
  `.github/workflows/release.yml` on `main` or a `v*` tag, and a GitHub-hosted runner.
- Sigstore's public transparency log (Rekor) must have recorded the signature, with its signed promise, while the
  certificate was valid.
- The signed statement must list the file's name and SHA-256.

The Fulcio CA and the Rekor key are built into the agent, from Sigstore's
[trust root](https://github.com/sigstore/root-signing). If Sigstore replaces them, or GitHub changes the attestation
format, updates are refused (nothing is installed) until you install a version that knows the new ones: download it
from [Releases](https://github.com/reuteras/Windows-Lock/releases) and check it yourself with
`gh attestation verify`.

What this does not cover: the first download (SmartScreen may still warn; check it with `gh attestation verify`),
updates from versions before this check existed, and changes to the release workflow by someone who can merge to
`main`.

## Firewall

The agent listens on UDP port 47820, and only while it is paired or its pairing window is open. Windows Firewall
must allow that port for the agent, on private networks only. The installer offers to add this rule, and the tray
menu has **Add firewall rule…**; both ask for administrator rights. To add it yourself, in an administrator
PowerShell:

```powershell
New-NetFirewallRule -DisplayName "MacBook Lock Agent" -Direction Inbound -Protocol UDP -LocalPort 47820 `
  -Profile Private -Action Allow -Program "$env:LOCALAPPDATA\Programs\MacBookLockAgent\MacBookLockAgent.exe"
```

Add `-RemoteAddress <Mac IP>` to accept traffic only from your Mac. If you change the port, add the rule again.

## Settings

Right-click the padlock → **Status and settings…** shows the paired Mac, whether it is responding, its state
(near, away, asleep) and counters of dropped messages. The only settings are:

| Setting        | Default | Effect                                                                    |
| -------------- | ------- | ------------------------------------------------------------------------- |
| UDP port       | 47820   | Must match the port the Mac sends to.                                     |
| Clock skew     | 30 s    | Messages whose timestamp is further off than this are rejected (5–300 s). |
| Start at logon | On      | In the tray menu.                                                         |
| **Remove Mac** |         | Deletes the pairing key; the agent closes its port.                       |

## Files

All under `%LOCALAPPDATA%\MacBookLockAgent\`:

| File          | Contents                                                                                            |
| ------------- | --------------------------------------------------------------------------------------------------- |
| `config.json` | Settings and this agent's ID.                                                                       |
| `peer.json`   | The paired Mac. The key is encrypted with Windows DPAPI for your user account only.                 |
| `replay.json` | The last message accepted from the paired Mac (session and sequence number), for replay protection. |
| `agent.log`   | Log, capped at 1 MB with one older file (`agent.log.1`). Never contains keys or codes.              |

An older `peers.json` from the first draft is deleted at startup; pair again with the Mac.

## Security

- Pairing is an ephemeral elliptic-curve key exchange (P-256 ECDH), authenticated by you comparing the 6-digit code
  on both screens, as in Bluetooth numeric comparison. The Mac commits to its key before it sees the PC's, so an
  attacker on the network has a one-in-a-million chance per attempt of making the codes match. No key is ever
  typed, copied or sent in the clear.
- The pairing window can only be opened on the PC itself. Outside it, the agent ignores pairing messages.
- Messages are encrypted and authenticated with AES-256-GCM. Messages without the key are dropped without a reply.
- Replayed and stale messages are rejected (sequence numbers per session and a ±30 s clock window). Both
  computers need roughly correct clocks (Windows and macOS sync them automatically). The agent saves what it has
  accepted (at most once a second) and restores it when it restarts or reloads its settings, so a captured message
  cannot be replayed then either. After a crash, messages from the last second before it are the exception.
- The agent replies only to authenticated messages (at most once a second, except to state changes) and to the one
  pairing exchange it accepted. A reply is never larger than the message it answers, except the pairing key reply
  (at most once a second, only while the pairing window is open).
- No network advertisement (no mDNS service). The agent opens one UDP port while paired or while its pairing
  window is open.
- The agent runs as your user, not as a service and not as administrator.
- An update is installed only if its build provenance shows that this repository's release workflow built it (see
  [Build provenance](#build-provenance)).
- Only .NET's built-in cryptography is used. Anyone who can run code as your user can read the key; they already
  have your session.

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

A built exe started from anywhere but the install folder offers to install itself. Start it with `--run` to run it in
place instead, for example while developing.

### Releasing

Actions → **Release** → **Run workflow** on `main`: pick a bump type (patch, minor, major) or type a version such as
`0.2.0` (a hyphen, as in `0.2.0-beta.1`, makes a prerelease). The workflow tests, builds both executables, tags the
commit and publishes a GitHub release with `SHA256SUMS.txt` and a build provenance attestation. Pushing a tag
(`git tag v0.2.0 && git push origin v0.2.0`) does the same.

| Path                      | Contents                                                                       |
| ------------------------- | ------------------------------------------------------------------------------ |
| `src/PeerLink`            | Protocol core: frames, payloads, replay guard, lock policy, pairing. Any OS.   |
| `src/MacBookLockAgent`    | The tray app: UDP listener, pairing window, locking, session events, DPAPI.    |
| `tests/PeerLink.Tests`    | Unit tests and the shared test vectors.                                        |
| `tests/vectors`           | Copy of the vectors generated in MacBook-lock; CI checks it is current.        |
| `scripts/sync-vectors.sh` | Updates the copy from MacBook-lock `main` (or another branch).                 |
| `assets/AppIcon`          | App icon: SVG sources (full and small art) and the `AppIcon.ico` the exe uses. |
| `scripts/make_ico.py`     | Packs PNG renders of the SVGs into `AppIcon.ico`.                              |
| `assets/social-preview.*` | GitHub social preview image; upload the PNG in **Settings → Social preview**.  |

## License

MIT, see [LICENSE](LICENSE).
