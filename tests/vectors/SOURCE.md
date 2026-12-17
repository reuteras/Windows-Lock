# Test vector source

`vectors.json` is a copy of
[`Tests/PeerLinkVectors/vectors.json`](https://github.com/reuteras/MacBook-lock/blob/main/Tests/PeerLinkVectors/vectors.json)
in MacBook-lock, where it is generated. Do not edit it here.

Copied from MacBook-lock commit `66e33bb86bfdebb7df2ef739aea5c868d03a65c8`.

The `vectors` job in `.github/workflows/build.yml` fails when this copy differs from MacBook-lock `main`.
To update, run `scripts/sync-vectors.sh` and commit the result together with any code changes it needs.
