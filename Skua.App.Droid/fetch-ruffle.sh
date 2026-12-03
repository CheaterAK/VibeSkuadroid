#!/usr/bin/env bash
# Puts the game view's Ruffle web build (our own build: upstream Ruffle 0.7.1 plus ruffle-patches/, see build-ruffle.sh)
# into Skua.App.Droid/GameView/web/ruffle-*/ and verifies every shipped file against ruffle-build.sha256.
# Idempotent: does nothing when all files are present and match. The build is not in git (.gitignore); build-droid.sh
# and the CI workflow run this before building.
#
# Where the files come from, in order:
#   1. already present and matching: nothing to do;
#   2. RUFFLE_ARTIFACT_URL set: a .tar.gz of the web directory's build folder (for example one a CI job made with
#      build-ruffle.sh), downloaded and verified file by file against the pins (an artifact cannot change what ships);
#   3. otherwise built from source with build-ruffle.sh (toolchain needs: see that script), then verified.
set -euo pipefail
cd "$(dirname "$0")"
SUMS=ruffle-build.sha256
WEB=Skua.App.Droid/GameView/web

verify() { # 0 when every listed file exists and matches
  local sum rel n=0
  while read -r sum rel _; do
    case "$sum" in '' | \#*) continue ;; esac
    n=$((n + 1))
    [ -f "$WEB/$rel" ] || return 1
    [ "$(sha256sum "$WEB/$rel" | cut -d' ' -f1)" = "$sum" ] || return 1
  done < "$SUMS"
  [ "$n" -gt 0 ]
}

if verify; then echo "Ruffle build present and verified."; exit 0; fi

if [ -n "${RUFFLE_ARTIFACT_URL:-}" ]; then
  TMP="$(mktemp -d)"
  trap 'rm -rf "$TMP"' EXIT
  echo "Fetching $RUFFLE_ARTIFACT_URL"
  curl -fsSL --retry 3 -o "$TMP/ruffle.tgz" "$RUFFLE_ARTIFACT_URL"
  mkdir -p "$TMP/x"
  tar -xzf "$TMP/ruffle.tgz" -C "$TMP/x"
  # Copy exactly the pinned files (nothing else from the archive ships).
  for dir in $(grep -vE '^#|^$' "$SUMS" | awk '{print $2}' | cut -d/ -f1 | sort -u); do
    rm -rf "${WEB:?}/$dir"
    mkdir -p "$WEB/$dir"
  done
  grep -vE '^#|^$' "$SUMS" | while read -r _ rel; do
    [ -f "$TMP/x/$rel" ] || { echo "Artifact lacks $rel" >&2; exit 1; }
    cp "$TMP/x/$rel" "$WEB/$rel"
  done
else
  echo "Building Ruffle from source (build-ruffle.sh)"
  ./build-ruffle.sh
fi

if verify; then echo "Ruffle build ready and verified."; else echo "Checksum mismatch: the Ruffle build does not match ruffle-build.sha256" >&2; exit 1; fi
