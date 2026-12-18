# Test vector source

`vectors.json` is a copy of
[`Tests/PeerLinkVectors/vectors.json`](https://github.com/reuteras/MacBook-lock/blob/main/Tests/PeerLinkVectors/vectors.json)
in MacBook-lock, where it is generated. Do not edit it here.

Copied from MacBook-lock commit `16fb4c23f54bc207c8ab1daf0160fcda09a04081`.

The `vectors` job in `.github/workflows/build.yml` fails when this copy differs from MacBook-lock `main`.
To update, run `scripts/sync-vectors.sh` and commit the result together with any code changes it needs.
