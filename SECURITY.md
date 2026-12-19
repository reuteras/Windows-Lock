# Security policy

Windows Lock locks your PC when MacBook Lock locks your Mac, receives messages from the network and installs its
own updates. A flaw in any of these matters, so reports are very welcome. How the agent protects itself is described
in [docs/security.md](docs/security.md).

## Supported versions

Only the latest release gets security fixes. Prereleases and older versions do not: update to the latest release first
and check that the problem is still there.

## Reporting a vulnerability

Please report it privately, not in a public issue, a pull request or a discussion:

1. Open the [Security tab](https://github.com/reuteras/Windows-Lock/security) of this repository.
2. Click **Report a vulnerability** and describe the problem: what an attacker can do, what they need for it (for
   example the same network, or code running as another user on the PC), the steps to reproduce it, and the agent,
   Windows and MacBook Lock versions.

Only you and the maintainer can see the report. This is a project maintained by one person in their spare time, so
answers are best effort. You should get a first reply within a week. When a fix is released, the advisory is published
and credits you, unless you prefer not to be named.

A problem in the protocol itself (the part shared with the Mac) can be reported in either repository.

## Scope

In scope, for example:

- The PC does not lock when MacBook Lock asks it to, because of a flaw in the agent.
- Anything that makes the PC lock when it should not, or that someone on the network can do without the pairing key:
  replaying messages, forging them, or getting replies larger than what they sent.
- Breaking the pairing or the encryption described in
  [docs/peer-lock.md](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md), or pairing without the
  user opening the pairing window on the PC.
- The updater installing a file that this repository's release workflow did not build, or running code from elsewhere.
- The pairing key leaking out of DPAPI storage to another user.
- The release workflow publishing something other than what was built from `main`.

Out of scope:

- Keeping the PC from locking by stopping the Mac from sending (blocking the network, putting the Mac to sleep). The
  agent can only lock; it never unlocks, and it does not lock when the Mac goes quiet. This is by design, described in
  the README under [When the PC locks](README.md#when-the-pc-locks).
- Attacks that need code running as your user on the PC, or administrator rights. They already have your session.
- Problems in Windows, .NET, MacBook Lock or GitHub themselves. Report MacBook Lock problems in its
  [repository](https://github.com/reuteras/MacBook-lock/security).

## Verifying a release

Windows releases are not Authenticode-signed, so Windows SmartScreen may warn. Signing certificates cost money every
year; Windows Lock will be signed once it has enough users to qualify for free code signing for open-source projects.
Until then, each release carries `SHA256SUMS.txt` and a signed
[GitHub build provenance attestation](https://docs.github.com/en/actions/concepts/security/artifact-attestations).
Verify a first download or a manual update with GitHub CLI before running it (substitute the actual filename):

```powershell
gh attestation verify '.\Windows-Lock-<version>-win-x64.exe' --repo reuteras/Windows-Lock --signer-workflow reuteras/Windows-Lock/.github/workflows/release.yml --deny-self-hosted-runners
```

The built-in updater does the same check itself before it installs anything; see
[docs/security.md](docs/security.md#updates).
