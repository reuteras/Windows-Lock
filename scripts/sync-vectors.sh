#!/usr/bin/env bash
# Copies the shared test vectors from MacBook-lock and records the commit they came from.
# Usage: scripts/sync-vectors.sh [ref]   (default: main; CI compares against main)
set -euo pipefail

repo="reuteras/MacBook-lock"
path="Tests/PeerLinkVectors/vectors.json"
ref="${1:-main}"
root="$(cd "$(dirname "$0")/.." && pwd)"

commit="$(gh api "repos/${repo}/commits/${ref}" --jq .sha)"
curl -fsSL "https://raw.githubusercontent.com/${repo}/${commit}/${path}" -o "${root}/tests/vectors/vectors.json"
sed -i.bak -E "s/commit \`[0-9a-f]{40}\`/commit \`${commit}\`/" "${root}/tests/vectors/SOURCE.md"
rm -f "${root}/tests/vectors/SOURCE.md.bak"
echo "vectors.json updated from ${repo}@${commit} (${ref})"
