#!/usr/bin/env bash
# Copies the shared test vectors from MacBook-lock main and records the commit they came from.
set -euo pipefail

repo="reuteras/MacBook-lock"
path="Tests/PeerLinkVectors/vectors.json"
root="$(cd "$(dirname "$0")/.." && pwd)"

commit="$(gh api "repos/${repo}/commits/main" --jq .sha)"
curl -fsSL "https://raw.githubusercontent.com/${repo}/${commit}/${path}" -o "${root}/tests/vectors/vectors.json"
sed -i.bak -E "s/commit \`[0-9a-f]{40}\`/commit \`${commit}\`/" "${root}/tests/vectors/SOURCE.md"
rm -f "${root}/tests/vectors/SOURCE.md.bak"
echo "vectors.json updated from ${repo}@${commit}"
