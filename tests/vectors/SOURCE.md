# Test vector source

`vectors.json` is a copy of
[`Tests/PeerLinkVectors/vectors.json`](https://github.com/reuteras/MacBook-lock/blob/main/Tests/PeerLinkVectors/vectors.json)
in MacBook-lock, where it is generated. Do not edit it here.

Copied from MacBook-lock commit `c62bf76f934da55524fb2b2b2acd2bd7cd15741b` (branch `feat/peer-lock-mac`, vectors v2;
not on `main` until that branch merges, so the `vectors` CI job fails until then).

The `vectors` job in `.github/workflows/build.yml` fails when this copy differs from MacBook-lock `main`.
To update, run `scripts/sync-vectors.sh` and commit the result together with any code changes it needs.
