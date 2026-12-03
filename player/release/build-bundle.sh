#!/usr/bin/env bash
# Builds the unsigned player release bundle (player-spec.md §9, issue #146) on an x86 or arm64
# workstation: python-build-standalone CPython 3.13 for aarch64, the locked dependencies for
# aarch64 from uv.lock, the three workspace packages, the launchers and VERSION.
#
#   player/release/build-bundle.sh <version> [output-dir]      (output-dir defaults to player/dist)
#
# Writes signora-player-<version>-linux-aarch64.tar.zst and a .sha256 next to it. The result is
# reproducible for one commit and one toolchain (same uv, tar and zstd): sorted entries, fixed
# mtimes (SOURCE_DATE_EPOCH, default the HEAD commit time), numeric owner 0/0, bytecode compiled
# with unchecked-hash (no timestamps). <version> must equal the version of the three workspace
# packages (pyproject.toml), which is what the agent and renderer report: bump them, commit, build.
# Needs: bash, GNU tar (--sort=name), GNU sed, sha256sum, zstd, curl, git and uv.
# Signing is M6 (the CI release workflow); this bundle is the image's bootstrap release.
#
# Environment:
#   SOURCE_DATE_EPOCH       mtime of every entry
#   SIGNORA_BUNDLE_STUB     test hook: a directory used as python/, and no dependency install
#                           (player/tests/test_release_bundle.py); never for a real release
set -euo pipefail
umask 022

# python-build-standalone, pinned by release, file and SHA-256 (the digest GitHub lists for the
# asset). Bump all three together.
PBS_RELEASE=20261123
PBS_FILE=cpython-3.13.18+20261123-aarch64-unknown-linux-gnu-install_only.tar.gz
PBS_SHA256=2645fd33e83f3251ebc33c1bb8c6c3f80094d68ef22238f0b27bdd061ea60aea
# Wheel platform for the third-party dependencies: aarch64 glibc >= 2.34 (Debian 13 has 2.41).
WHEEL_PLATFORM=aarch64-manylinux_2_34

die() {
  echo "build-bundle: $*" >&2
  exit 1
}

if [ $# -lt 1 ] || [ $# -gt 2 ]; then
  sed -n '2,10p' "$0" >&2
  exit 2
fi
version=$1
# Used in file names, a path and a signed message (§9): MAJOR.MINOR.PATCH without leading zeros.
[[ $version =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] ||
  die "invalid version '$version' (expected MAJOR.MINOR.PATCH)"

player=$(cd "$(dirname "$0")/.." && pwd)
tar --version 2>/dev/null | grep -q 'GNU tar' || die "needs GNU tar"
sed --version 2>/dev/null | grep -q 'GNU sed' || die "needs GNU sed"
# The packages report their pyproject version (importlib.metadata), so it is the only version.
for pkg in common agent renderer; do
  declared=$(sed -n 's/^version = "\(.*\)"$/\1/p' "$player/$pkg/pyproject.toml" | head -n 1)
  [ "$declared" = "$version" ] ||
    die "player/$pkg/pyproject.toml has version '$declared', not '$version': bump the three packages, relock and commit first"
done
out=${2:-$player/dist}
if [ -z "${SIGNORA_BUNDLE_STUB:-}" ] &&
  [ -n "$(git -C "$player" status --porcelain -- . ':!dist')" ]; then
  die "player/ has uncommitted changes; commit or stash them (a release is built from a commit)"
fi
mkdir -p "$out"
out=$(cd "$out" && pwd)
epoch=${SOURCE_DATE_EPOCH:-$(git -C "$player" log -1 --format=%ct 2>/dev/null || true)}
[ -n "$epoch" ] || die "set SOURCE_DATE_EPOCH (no git history to take it from)"
name=signora-player-$version-linux-aarch64

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
root=$work/bundle
mkdir "$root"

# Interpreter.
if [ -n "${SIGNORA_BUNDLE_STUB:-}" ]; then
  cp -a "$SIGNORA_BUNDLE_STUB" "$root/python"
else
  cache=${XDG_CACHE_HOME:-$HOME/.cache}/signora
  mkdir -p "$cache"
  archive=$cache/$PBS_FILE
  if ! { [ -f "$archive" ] && echo "$PBS_SHA256  $archive" | sha256sum -c --quiet 2>/dev/null; }; then
    # Downloaded into the private work directory, so concurrent builds never share a partial
    # file; the cache gets it only after the checksum passed. The '+' in the name is %2B in the URL.
    curl -fsSL -o "$work/$PBS_FILE" \
      "https://github.com/astral-sh/python-build-standalone/releases/download/$PBS_RELEASE/${PBS_FILE//+/%2B}"
    echo "$PBS_SHA256  $work/$PBS_FILE" | sha256sum -c --quiet ||
      die "checksum mismatch for the downloaded $PBS_FILE"
    cp "$work/$PBS_FILE" "$archive.$$" && mv -f "$archive.$$" "$archive"
  fi
  tar -xzf "$archive" -C "$root" --no-same-owner # extracts python/
fi

# Dependencies and packages.
site=$root/site-packages
mkdir "$site"
if [ -z "${SIGNORA_BUNDLE_STUB:-}" ]; then
  (cd "$player" && uv export --locked --no-dev --all-packages --no-emit-workspace -q \
    -o "$work/requirements.txt")
  # Wheels only (an sdist would build for this machine), checked against the lock's hashes.
  (cd "$player" && uv pip install -q --target "$site" --python-platform "$WHEEL_PLATFORM" \
    --python-version 3.13 --only-binary :all: --require-hashes --no-deps --no-cache \
    -r "$work/requirements.txt") ||
    die "installing the locked dependencies for $WHEEL_PLATFORM failed, see above"
  # The workspace packages, non-editable so that package data (profiles, assets) is included.
  (cd "$player" && uv build --all-packages --wheel -o "$work/wheels" -q)
  (cd "$player" && uv pip install -q --target "$site" --python-platform "$WHEEL_PLATFORM" \
    --python-version 3.13 --only-binary :all: --no-deps --no-index --no-cache \
    "$work"/wheels/*.whl)
fi
# The launchers run `python -I`, which ignores PYTHONPATH, so the interpreter finds the bundle's
# site-packages through a .pth file in its own one (the path is relative to that directory).
pylib=$(echo "$root"/python/lib/python3.*/site-packages)
[ -d "$pylib" ] || die "the interpreter has no lib/python3.x/site-packages"
echo "../../../../site-packages" >"$pylib/signora.pth"
# No uv install records (they carry build paths or cache state).
find "$site" \( -name direct_url.json -o -name uv_cache.json \) -delete
find "$site" -name RECORD -exec sed -i -E '/\/(direct_url|uv_cache)\.json,/d' {} +
# Console scripts of the dependencies and ours: their shebangs name the build machine's Python.
rm -rf "$site/bin"
# Bytecode, so that neither the agent (the data partition) nor the renderer (every start) compiles
# at run time and nothing is written into a verified release. PBS's own caches go (they hold
# timestamps); ours are unchecked-hash, so deterministic. Any 3.13 interpreter makes the same
# bytecode; the embedded paths are made relative to the bundle root (-s).
find "$site" "$root/python" -name __pycache__ -type d -prune -exec rm -rf {} +
if [ -z "${SIGNORA_BUNDLE_STUB:-}" ]; then
  host_python=$(cd "$player" && uv python find 3.13) || die "no host Python 3.13 (uv python install 3.13)"
  "$host_python" -I -m compileall -q -j 1 --invalidation-mode unchecked-hash -s "$root" \
    -x 'bad_coding|badsyntax|site-packages' "$(dirname "$pylib")" >/dev/null ||
    die "compiling the standard library failed"
  "$host_python" -I -m compileall -q -j 1 --invalidation-mode unchecked-hash -s "$root" \
    "$site" >/dev/null || die "compiling the dependencies failed"
fi

# Launchers and VERSION.
mkdir "$root/bin"
for m in agent renderer; do
  printf '#!/bin/sh\nexec "$(dirname "$0")/../python/bin/python3" -B -I -m signora_%s "$@"\n' \
    "$m" >"$root/bin/signora-$m"
  chmod 755 "$root/bin/signora-$m"
done
printf '%s\n' "$version" >"$root/VERSION"
# The source commit (a full SHA): sign-release.sh checks it against the release tag. The tree is
# clean (above), so HEAD is what was built; a test build with a stub interpreter skips the check.
git -C "$player" rev-parse HEAD >"$root/COMMIT" || die "cannot read the HEAD commit"

# Pack: sorted, fixed mtime, numeric owner 0/0, one zstd thread so the stream is stable.
tar -C "$root" --sort=name --mtime="@$epoch" --owner=0 --group=0 --numeric-owner \
  --format=gnu -cf "$work/$name.tar" .
zstd -q -19 -T1 -f -o "$out/$name.tar.zst" "$work/$name.tar"
(cd "$out" && sha256sum "$name.tar.zst" >"$name.tar.zst.sha256")
echo "$out/$name.tar.zst ($(du -h "$out/$name.tar.zst" | cut -f1))"
cat "$out/$name.tar.zst.sha256"
