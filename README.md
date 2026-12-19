# Windows Lock

<img src="assets/AppIcon/AppIcon-256.png" alt="Windows Lock icon" width="128">

Windows Lock locks your Windows PC when [MacBook Lock](https://github.com/reuteras/MacBook-lock) locks your Mac. When
MacBook Lock locks the Mac because you walked away (or you pick **Lock Now**), it tells Windows Lock on your PC, and the
PC locks too.

**Windows Lock requires MacBook Lock, installed on a Mac on the same network.** It does nothing on its own: the Mac
decides when you have walked away.

Versions up to 0.4.x were called MacBook Lock Agent. Updating to a newer version renames it and moves it to its new
folder; the pairing with your Mac and the settings are kept. If you used the firewall rule, the update asks once to
replace it.

## What it does

- Locks the PC when MacBook Lock locks the Mac, and tells the Mac whether the lock worked.
- Runs as a small tray app for your user account: no administrator rights, no service, no Bluetooth on the PC.
- Can only lock: nothing it receives can unlock the PC or stop Windows from locking on its own.
- Talks only to the one Mac you paired with, over the local network, with encrypted and authenticated messages.
- Can look for and install its own updates, which it checks were built by this repository's release workflow.

Works with [MacBook Lock 0.4.0](https://github.com/reuteras/MacBook-lock/releases) or later, the first release with
Peer Lock. Tested on a real Windows PC paired with a Mac running MacBook Lock. The protocol core is also tested in CI,
on Windows and Linux, against test vectors shared with MacBook Lock.

## Requirements

- A Mac with [MacBook Lock](https://github.com/reuteras/MacBook-lock) 0.4.0 or later, with Peer Lock turned on (it
  is off by default), on the same local network as the PC.
- Windows 10 or 11 (x64 or arm64).
- One Mac per PC, and one PC per Mac.

## Install and pair

1. Download `Windows-Lock-<version>-win-x64.exe` (or `win-arm64` for Windows on Arm) from
   [Releases](https://github.com/reuteras/Windows-Lock/releases). Verify it as described in
   [SECURITY.md](SECURITY.md#verifying-a-release) before running it. Windows executables are unsigned, so SmartScreen
   may ask you to confirm (**More info → Run anyway**).
2. Click **Yes** to install. The file installs itself for your user account, with no administrator rights: it copies
   itself to `%LOCALAPPDATA%\Programs\WindowsLock\`, starts at every logon from there, and adds **Windows Lock**
   under **Settings → Apps**. You can delete the downloaded file afterwards.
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

## When the PC locks

Only when MacBook Lock locks the Mac:

- MacBook Lock decides you have walked away (a new "away" period), or
- you pick **Lock Now** in MacBook Lock's menu.

The PC does **not** lock when you lock the Mac some other way (⌃⌘Q, hot corner, screensaver), when the Mac
sleeps, or when the Mac stops sending. Locking is on as soon as you have paired. Each away period locks the PC
once: if you unlock the PC while you are still "away" from the Mac, it stays unlocked until you come back to the
Mac and leave again. Starting the agent (for example at logon) never locks the PC for an away period that is already
going on.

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
a MacBook Lock version that knows about it shows that the PC is paused. A pause ends when the agent restarts, for
example after a reboot. Pausing MacBook Lock on the Mac pauses the PC too.

## Updates

- **By hand:** download the newer `.exe` and run it. It stops the running agent, replaces the installed copy and
  starts it again. Your pairing and settings are kept. It asks before replacing a newer version with an older one.
- **From the agent:** let it look for updates (below).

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

**Install and restart** downloads the new version, checks its checksum and that this repository's release workflow
built it, and then replaces the installed copy and restarts the agent. Your pairing and settings are kept. If anything
fails, the installed version stays in place and the agent shows the error. The checks are described in
[docs/security.md](docs/security.md#updates).

## Firewall

The agent listens on UDP port 47820, and only while it is paired or its pairing window is open. Windows Firewall
must allow that port for the agent, on private networks only. The installer offers to add this rule, and the tray
menu has **Add firewall rule…**; both ask for administrator rights. To add it yourself, in an administrator
PowerShell:

```powershell
New-NetFirewallRule -DisplayName "Windows Lock" -Direction Inbound -Protocol UDP -LocalPort 47820 `
  -Profile Private -Action Allow -Program "$env:LOCALAPPDATA\Programs\WindowsLock\WindowsLock.exe"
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

All under `%LOCALAPPDATA%\WindowsLock\` (`%LOCALAPPDATA%\MacBookLockAgent\` up to 0.4.x):

| File          | Contents                                                                                            |
| ------------- | --------------------------------------------------------------------------------------------------- |
| `config.json` | Settings and this agent's ID.                                                                       |
| `peer.json`   | The paired Mac. The key is encrypted with Windows DPAPI for your user account only.                 |
| `replay.json` | The last message accepted from the paired Mac (session and sequence number), for replay protection. |
| `agent.log`   | Log, capped at 1 MB with one older file (`agent.log.1`). Never contains keys or codes.              |

An older `peers.json` from the first draft is deleted at startup; pair again with the Mac.

## Privacy and security

- The agent sends nothing to anyone but the paired Mac, except the optional update check (off by default), which asks
  `api.github.com` for the latest release and sends no personal data.
- Pairing uses a key exchange you confirm by comparing a 6-digit code on both screens. No key is typed or sent in the
  clear, and the key is stored encrypted for your Windows account only.
- Messages from the Mac are encrypted and authenticated; forged, replayed and stale ones are dropped.

How this works in detail: [docs/security.md](docs/security.md). To report a vulnerability, see
[SECURITY.md](SECURITY.md).

## Troubleshooting

- **The Mac says the PC is not responding:** check that the padlock is in the notification area, that the PC and the
  Mac are on the same network, and that the [firewall rule](#firewall) exists and the network is set to **Private**.
- **The codes do not appear when pairing:** the pairing window is open for 2 minutes; open it again (right-click the
  padlock → **Pair with Mac…**) and enter the name or address it shows on the Mac.
- **Messages are dropped:** **Status and settings…** shows counters of dropped messages by reason. `clock_skew`
  means the clocks differ by more than the clock skew setting: let Windows and macOS sync their clocks. `auth` or
  `unknown_sender` usually means the Mac was paired again elsewhere or reset: pair again.
- **Something else:** the log, `%LOCALAPPDATA%\WindowsLock\agent.log`, says what the agent received and did.
  Attach the relevant lines to a [bug report](https://github.com/reuteras/Windows-Lock/issues/new/choose).

## Uninstall

**Settings → Apps → Windows Lock → Uninstall**, or right-click the padlock → **Uninstall…**. This removes start
at logon, the firewall rule (one administrator prompt), the pairing key, the settings, the log and the program.

## For developers

Building from source, tests, the project layout and making a release are described in
[CONTRIBUTING.md](CONTRIBUTING.md). The protocol is specified in
[`docs/peer-lock.md`](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md) in the MacBook-lock
repository.

## License

MIT, see [LICENSE](LICENSE).
