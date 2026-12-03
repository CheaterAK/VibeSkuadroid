#!/usr/bin/env bash
# Builds the game view's Ruffle web build from source: upstream Ruffle at the pinned tag plus this repo's patch series
# (ruffle-patches/*.patch, applied in order), into Skua.App.Droid/GameView/web/$OUT_DIR/. The result is checked against
# ruffle-build.sha256 (fetch-ruffle.sh calls this script when the pinned files are missing).
#
#   build-ruffle.sh                  build and verify against the pins (fails on any difference)
#   build-ruffle.sh --update-pins    build and rewrite the file lines of ruffle-build.sha256 (after changing a patch)
#
# Reproducible: the same source, patches, toolchain versions and flags give the same bytes on any Linux x86_64 machine.
# Pinned: Ruffle's commit, rustc, wasm-bindgen-cli (Ruffle's Cargo.lock version), binaryen's wasm-opt (release tarball
# SHA-256), the npm packages (Ruffle's package-lock.json, `npm ci`), and the version information (a fixed version
# seal instead of the build date). Absolute paths are kept out of the wasm with --remap-path-prefix.
#
# Needs: git, curl, rustup (installs the pinned toolchain and the wasm32 target if missing), Node.js >= 22.18 with npm,
# about 2.5 GB of disk in the work directory ($RUFFLE_WORK, default ~/.cache/vibeskua-ruffle). Takes 4-10 minutes on
# 4 cores. The work directory is kept for incremental rebuilds; delete it to free the space.
set -euo pipefail
cd "$(dirname "$0")"
HERE="$PWD"

RUFFLE_REPO=https://github.com/ruffle-rs/ruffle.git
RUFFLE_TAG=v0.7.1
RUFFLE_COMMIT=89a7049965f3090e706265670df309a5128233ac
RUST_VERSION=1.97.0
WASM_BINDGEN_VERSION=0.2.127
BINARYEN_VERSION=version_129
BINARYEN_SHA256=50b9fa62b9abea752da92ec57e0c555fee578760cd237c40107957715d2976ba # binaryen-version_129-x86_64-linux.tar.gz
# Renderers built in: webgl (the game view's default) and canvas (its fallback option). No wgpu/WebGPU: the game view
# measured wgpu-webgl as its worst renderer (2.7 GB in 20 s) and leaving it out makes the wasm and the build smaller.
CARGO_FEATURES=canvas,webgl,console_error_panic_hook,lzma
OUT_DIR=ruffle-0.7.1-vs
SUMS="$HERE/ruffle-build.sha256"
WEB="$HERE/Skua.App.Droid/GameView/web"
UPDATE_PINS=0
[ "${1:-}" = "--update-pins" ] && UPDATE_PINS=1

WORK="${RUFFLE_WORK:-$HOME/.cache/vibeskua-ruffle}"
SRC="$WORK/ruffle"
TOOLS="$WORK/tools"
mkdir -p "$WORK" "$TOOLS/bin"
export PATH="$TOOLS/bin:$PATH"
CARGO_HOME="${CARGO_HOME:-$HOME/.cargo}"

say() { echo "build-ruffle: $*"; }

# ---- Toolchain ----
node_ok() { node -e 'const [a,b]=process.versions.node.split(".").map(Number);process.exit(a>22||(a===22&&b>=18)?0:1)'; }
command -v node > /dev/null && node_ok || { echo "Node.js >= 22.18 is required (Ruffle's build scripts are TypeScript run by node)." >&2; exit 1; }

if [ "$(rustc --version 2>/dev/null | cut -d' ' -f2)" = "$RUST_VERSION" ]; then
  RUSTUP_TC=""
else
  say "installing Rust $RUST_VERSION"
  rustup toolchain install "$RUST_VERSION" --profile minimal --target wasm32-unknown-unknown
  RUSTUP_TC="$RUST_VERSION"
fi
cargo_() { if [ -n "$RUSTUP_TC" ]; then cargo "+$RUSTUP_TC" "$@"; else cargo "$@"; fi; }
if [ -z "$RUSTUP_TC" ] && ! rustup target list --installed 2>/dev/null | grep -qx wasm32-unknown-unknown; then
  rustup target add wasm32-unknown-unknown
fi

if [ "$(wasm-bindgen --version 2>/dev/null | cut -d' ' -f2)" != "$WASM_BINDGEN_VERSION" ]; then
  say "installing wasm-bindgen-cli $WASM_BINDGEN_VERSION"
  CARGO_TARGET_DIR="$WORK/wasm-bindgen-target" cargo_ install --locked wasm-bindgen-cli --version "$WASM_BINDGEN_VERSION" --root "$TOOLS"
  rm -rf "$WORK/wasm-bindgen-target"
fi

if ! wasm-opt --version 2>/dev/null | grep -qF "($BINARYEN_VERSION)"; then
  [ "$(uname -sm)" = "Linux x86_64" ] || { echo "wasm-opt $BINARYEN_VERSION is needed on PATH (prebuilt download is Linux x86_64 only)." >&2; exit 1; }
  say "fetching binaryen $BINARYEN_VERSION (wasm-opt)"
  T="$(mktemp -d)"
  curl -fsSL --retry 3 -o "$T/b.tgz" "https://github.com/WebAssembly/binaryen/releases/download/$BINARYEN_VERSION/binaryen-$BINARYEN_VERSION-x86_64-linux.tar.gz"
  echo "$BINARYEN_SHA256  $T/b.tgz" | sha256sum -c --quiet -
  tar -xzf "$T/b.tgz" -C "$T" "binaryen-$BINARYEN_VERSION/bin/wasm-opt"
  mv "$T/binaryen-$BINARYEN_VERSION/bin/wasm-opt" "$TOOLS/bin/wasm-opt"
  rm -rf "$T"
fi
wasm-opt --version | grep -qF "($BINARYEN_VERSION)" || { echo "wasm-opt is not $BINARYEN_VERSION" >&2; exit 1; }

# ---- Source: the pinned commit, clean, plus our patches ----
if [ ! -d "$SRC/.git" ]; then
  say "cloning Ruffle $RUFFLE_TAG"
  # Blobless and without the test SWFs (about 1 GB); the build needs none of them.
  git clone -q --depth 1 --branch "$RUFFLE_TAG" --filter=blob:none --no-checkout "$RUFFLE_REPO" "$SRC"
  git -C "$SRC" sparse-checkout set --no-cone '/*' '!/tests/swfs/' '!/tests/tests/swfs/'
fi
git -C "$SRC" checkout -q --force "$RUFFLE_COMMIT"
[ "$(git -C "$SRC" rev-parse HEAD)" = "$RUFFLE_COMMIT" ] || { echo "Ruffle checkout is not $RUFFLE_COMMIT" >&2; exit 1; }
# Back to the pristine commit (keeps the ignored target/ and node_modules/ for incremental builds).
git -C "$SRC" reset -q --hard "$RUFFLE_COMMIT"
git -C "$SRC" clean -q -fd
for p in "$HERE"/ruffle-patches/*.patch; do
  say "applying $(basename "$p")"
  git -C "$SRC" apply --whitespace=nowarn "$p"
done

# ---- Rust -> wasm (the "extensions" module only: Android WebView has every feature it needs) ----
say "cargo build (features $CARGO_FEATURES)"
(
  cd "$SRC/web"
  export RUSTFLAGS="--cfg=web_sys_unstable_apis --cfg=getrandom_backend=\"wasm_js\" -Aunknown_lints \
-C target-feature=+bulk-memory,+simd128,+nontrapping-fptoint,+sign-ext,+reference-types \
--remap-path-prefix=$CARGO_HOME=/cargo --remap-path-prefix=$SRC=/ruffle"
  export CARGO_TARGET_DIR="$SRC/target" RUSTC_BOOTSTRAP=0 SOURCE_DATE_EPOCH=0
  cargo_ build --locked --target wasm32-unknown-unknown --profile web-wasm-extensions \
    --no-default-features --features "$CARGO_FEATURES"
)
mkdir -p "$SRC/web/dist"
cp "$SRC/target/wasm32-unknown-unknown/web-wasm-extensions/ruffle_web.wasm" "$SRC/web/dist/ruffle_web.wasm"

# ---- JS packages (core: wasm-bindgen + wasm-opt on the module above, then TypeScript; selfhosted: webpack) ----
cat > "$SRC/web/version_seal.json" <<EOF
{"version_number":"0.7.1","version_name":"0.7.1-vibeskua","version_channel":"stable","build_date":"2026-10-07T00:00:00.000Z","commitHash":"$RUFFLE_COMMIT","version4":"0.7.1.0","firefox_extension_id":"ruffle@ruffle.rs"}
EOF
(
  cd "$SRC/web"
  say "npm ci"
  npm ci --ignore-scripts --no-audit --no-fund --loglevel=error
  export WASM_SOURCE=existing ENABLE_VERSION_SEAL=true CFG_RELEASE_CHANNEL=stable NODE_ENV=production SOURCE_DATE_EPOCH=0
  say "building ruffle-core"
  npm run build --workspace=ruffle-core --silent
  say "building ruffle-selfhosted"
  npm run build --workspace=ruffle-selfhosted --silent
)

# ---- Output: the files the game view serves (no source maps) ----
DIST="$SRC/web/packages/selfhosted/dist"
rm -rf "${WEB:?}/$OUT_DIR"
mkdir -p "$WEB/$OUT_DIR"
for f in "$DIST"/ruffle.js "$DIST"/core.ruffle.*.js "$DIST"/*.wasm "$DIST"/LICENSE_MIT "$DIST"/LICENSE_APACHE; do
  cp "$f" "$WEB/$OUT_DIR/"
done
# Nothing in the shipped JavaScript may evaluate code (the page's CSP has no 'unsafe-eval'); the only `new Function`
# left is webpack's unreachable globalThis fallback in ruffle.js (inside try/catch, after `typeof globalThis`).
for f in "$WEB/$OUT_DIR"/core.ruffle.*.js; do
  if grep -q 'new Function' "$f"; then echo "$f still contains new Function" >&2; exit 1; fi
done

LIST="$(cd "$WEB" && find "$OUT_DIR" -type f | LC_ALL=C sort)"
if [ "$UPDATE_PINS" = 1 ]; then
  { grep -E '^#' "$SUMS"; (cd "$WEB" && echo "$LIST" | xargs sha256sum); } > "$SUMS.new"
  mv "$SUMS.new" "$SUMS"
  say "pins updated in $(basename "$SUMS")"
else
  PINNED="$(grep -vE '^#|^$' "$SUMS" | awk '{print $2}' | LC_ALL=C sort)"
  [ "$PINNED" = "$LIST" ] || { echo "build-ruffle: the built file set differs from ruffle-build.sha256:" >&2; diff <(echo "$PINNED") <(echo "$LIST") >&2 || true; exit 1; }
  (cd "$WEB" && grep -vE '^#|^$' "$SUMS" | sha256sum -c --quiet -) || { echo "build-ruffle: the build does not match the pinned SHA-256 (toolchain or patch drift?)" >&2; exit 1; }
  say "built and verified against $(basename "$SUMS")"
fi
