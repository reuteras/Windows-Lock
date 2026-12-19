# Developing Windows-Lock

This page is for working on the agent itself. For installing and using it, see the [README](README.md). To report a
security problem, see [SECURITY.md](SECURITY.md), not a public issue.

## Requirements

The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (version in `global.json`) is the only
requirement; `global.json` does not roll forward, because the lockfile pins packs that come with that exact SDK.
Runtime dependencies: none. Tests use xUnit v3 (pinned exactly, with `packages.lock.json`). xUnit v3 brings
Microsoft.Testing.Platform, which sends usage telemetry unless you set `TESTINGPLATFORM_TELEMETRY_OPTOUT=1` (CI does,
along with `DOTNET_CLI_TELEMETRY_OPTOUT=1`).

## Build and test

```shell
dotnet run --project tests/PeerLink.Tests                                  # protocol tests (any OS)
dotnet build WindowsLock.slnx -c Release                                    # Windows only
dotnet restore WindowsLock.slnx && dotnet publish src/MacBookLockAgent/MacBookLockAgent.csproj -c Release -r win-x64 --no-restore -o artifacts/win-x64
```

A built exe started from anywhere but the install folder offers to install itself. Start it with `--run` to run it in
place instead, for example while developing.

## Linting

CI runs `dotnet format WindowsLock.slnx --verify-no-changes` on Windows, and
[Super-linter](https://github.com/super-linter/super-linter) for everything else (Markdown, YAML, JSON, shell, GitHub
Actions, secrets). Its settings are in `.github/workflows/lint.yml` and `.github/linters/`.

## Pull requests

- One change per pull request, with a description of what and why.
- Tests and linting pass. Changes to the protocol core come with tests.
- The README (users), this page (developers) or [docs/security.md](docs/security.md) is updated when behaviour
  changes.
- No new dependency without a reason in the description. The agent has no runtime dependencies, and that is on
  purpose.

## Specifications

The protocol is specified in [`docs/peer-lock.md`](https://github.com/reuteras/MacBook-lock/blob/main/docs/peer-lock.md)
in the MacBook-lock repository (draft v2). Section numbers (§) in the code refer to that document. The test vectors in
`tests/vectors` are generated there; `scripts/sync-vectors.sh` updates the copy and CI checks that it is current.

## Project layout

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

## Making a release

Actions → **Release** → **Run workflow** on `main`: pick a bump type (patch, minor, major) or type a version such as
`0.2.0` (a hyphen, as in `0.2.0-beta.1`, makes a prerelease). The workflow tests, builds both executables, tags the
commit and publishes a GitHub release with `SHA256SUMS.txt` and a build provenance attestation. Pushing a tag
(`git tag v0.2.0 && git push origin v0.2.0`) does the same.

The job that publishes runs in the `release` environment, which only `main` and `v*` tags may use (**Settings →
Environments → release → Deployment branches and tags**). It is the only job with a write token and the OIDC identity
that signs the attestation. Release tags cannot be moved or deleted (a tag ruleset).

The agent's updater accepts only files attested by `.github/workflows/release.yml` on `main` or a `v*` tag (see
[docs/security.md](docs/security.md#updates)). Renaming that workflow or dropping its attest step breaks updates.
