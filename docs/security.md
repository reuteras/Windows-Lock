# How the agent is secured

This page describes how the Windows agent protects the pairing, the messages from the Mac and its own updates. To
report a problem, see [SECURITY.md](../SECURITY.md). The protocol is specified in
[`docs/peer-lock.md`](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md) in the MacBook-lock
repository.

## What the agent can do

It can only lock: nothing it receives can unlock the PC or stop Windows from locking on its own. The Mac is the only
sensor: the PC needs no Bluetooth and never talks to your phone or watch.

- The agent runs as your user, not as a service and not as administrator.
- No network advertisement (no mDNS service). The agent opens one UDP port while paired or while its pairing window
  is open.
- Only .NET's built-in cryptography is used. Anyone who can run code as your user can read the key; they already have
  your session.

## Pairing

- Pairing is an ephemeral elliptic-curve key exchange (P-256 ECDH), authenticated by you comparing the 6-digit code
  on both screens, as in Bluetooth numeric comparison. The Mac commits to its key before it sees the PC's, so an
  attacker on the network has a one-in-a-million chance per attempt of making the codes match. No key is ever typed,
  copied or sent in the clear.
- The pairing window can only be opened on the PC itself. Outside it, the agent ignores pairing messages.
- The pairing window closes after 2 minutes, checked on every message and every answer, not only on a timer.
  Removing the Mac cancels a pairing in progress. Pairing again replaces the old pairing only when the new one
  completes.
- The key is stored in `peer.json`, encrypted with Windows DPAPI for your user account only.

## Messages

- Messages are encrypted and authenticated with AES-256-GCM. Messages without the key are dropped without a reply.
- Replayed and stale messages are rejected (sequence numbers per session and a ±30 s clock window). Both computers
  need roughly correct clocks (Windows and macOS sync them automatically). The agent saves what it has accepted (at
  most once a second) and restores it when it restarts or reloads its settings, so a captured message cannot be
  replayed then either. After a crash, messages from the last second before it are the exception.
- The agent replies only to authenticated messages (at most once a second, except to state changes) and to the one
  pairing exchange it accepted. A reply is never larger than the message it answers, except the pairing key reply (at
  most once a second, only while the pairing window is open).

## Log

The log (`%LOCALAPPDATA%\MacBookLockAgent\agent.log`) never contains keys or codes. Each message is written on one
line: line breaks and other control characters in it, for example in the Mac's name, are written as escapes, so text
from the network cannot add lines that look like the agent's own. The folder is in your user profile, which only you
(and administrators) can read.

## Updates

An update is installed only if its build provenance shows that this repository's release workflow built it.

1. The agent downloads the `.exe` for your PC (x64 or arm64) and `SHA256SUMS.txt` from this repository's GitHub
   releases page (with HTTPS redirects to GitHub's release download hosts), and checks that the `.exe` matches its
   checksum and has the expected version. Each request, including reading its response, has a five-minute deadline.
   A download larger than 300 MiB is stopped.
2. It checks the `.exe`'s build provenance (below): that this repository's release workflow built exactly this file.
3. It runs the new `.exe` in update mode: it stops the agent, replaces the installed copy and starts it again. The
   installer stages the replacement executable and swaps it in with a single replace, so the old version stays in
   place until the new one is complete.

If download or verification fails, the installed version stays in place and the agent shows the error. Update and
installation results are written to the log.

### Build provenance

- The agent fetches the attestations for the file's SHA-256 from `api.github.com` (no login needed).
- The attestation must be signed with a certificate from [Sigstore](https://www.sigstore.dev/)'s Fulcio CA that names
  this repository (by its ID, so a renamed or recreated repository does not match), the workflow
  `.github/workflows/release.yml` on `main` or a `v*` tag, and a GitHub-hosted runner.
- Sigstore's public transparency log (Rekor) must have recorded the signature, with its signed promise, while the
  certificate was valid.
- The signed statement must list the file's name and SHA-256.

The Fulcio CA and the Rekor key are built into the agent, from Sigstore's
[trust root](https://github.com/sigstore/root-signing). If Sigstore replaces them, or GitHub changes the attestation
format, updates are refused (nothing is installed) until you install a version that knows the new ones: download it
from [Releases](https://github.com/reuteras/Windows-Lock/releases) and check it yourself as described in
[SECURITY.md](../SECURITY.md#verifying-a-release).

What this does not cover: the first download (SmartScreen may still warn; check it with `gh attestation verify`),
updates from versions before this check existed, and changes to the release workflow by someone who can merge to
`main`.

## Release pipeline

- Every GitHub Action is pinned to a full commit SHA, and the repository requires that. Dependabot proposes updates
  after a 7-day cooldown.
- Workflows get a read-only token by default. Only the job that publishes a release can write, and it runs in the
  `release` environment, which only `main` and `v*` tags may use.
- Release tags cannot be moved or deleted, and releases are immutable once published.
- Changes reach `main` only through pull requests whose checks pass.
