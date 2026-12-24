#!/usr/bin/env bash
# GameBench release installer (Linux x86_64).
# Downloads the published release tarball (Tauri gamebench binary + C# dotnet/ backend),
# verifies its SHA-256 against checksums.txt, installs into ~/.local/share/gamebench and
# links ~/.local/bin/gamebench. Works with curl or wget — no gh or other tooling needed.
set -euo pipefail

REPO="${GAMEBENCH_REPO:-patrikpop10/gamebench}"
VERSION="${GAMEBENCH_VERSION:-}"        # tag, with or without leading "v"; empty = latest
INSTALL_DIR="${GAMEBENCH_INSTALL_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/gamebench}"
BIN_DIR="${GAMEBENCH_BIN_DIR:-$HOME/.local/bin}"
RELEASE_URL="${GAMEBENCH_RELEASE_URL:-}" # optional mirror/base URL override (advanced)
DOWNLOADER="${GAMEBENCH_DOWNLOADER:-}"   # curl | wget override (default: curl, else wget)
TOKEN="${GAMEBENCH_TOKEN:-${GH_TOKEN:-${GITHUB_TOKEN:-}}}" # optional; public repo needs none
ADD_PATH=1
ACTION=install

die() { echo "gamebench-install: $*" >&2; exit 1; }
note() { echo "gamebench-install: $*"; }

usage() {
  cat <<'EOF'
usage: install.sh [options]
  --version TAG       release tag to install, e.g. v0.6.0 or 0.6.0 (default: latest)
  --dir DIR           app install dir for gamebench + dotnet/ (default: ~/.local/share/gamebench)
  --bin-dir DIR       where to place the gamebench symlink (default: ~/.local/bin)
  --no-path           don't add --bin-dir to PATH in your shell rc
  --downloader NAME   force download backend: curl or wget (default: curl, else wget)
  --release-url URL   override release download base URL (mirrors/testing; requires --version)
  --uninstall         remove the installed app and symlink
  -h, --help          show this help

env: GAMEBENCH_REPO, GAMEBENCH_VERSION, GAMEBENCH_INSTALL_DIR, GAMEBENCH_BIN_DIR,
     GAMEBENCH_DOWNLOADER, GAMEBENCH_RELEASE_URL, GAMEBENCH_TOKEN/GH_TOKEN/GITHUB_TOKEN

examples:
  curl -fsSL https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
  wget -qO- https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
  curl -fsSL .../install.sh | bash -s -- --version v0.6.0 --no-path
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --version)     [ $# -ge 2 ] || die "--version needs a value"; VERSION="$2"; shift 2 ;;
    --dir)         [ $# -ge 2 ] || die "--dir needs a value"; INSTALL_DIR="$2"; shift 2 ;;
    --bin-dir)     [ $# -ge 2 ] || die "--bin-dir needs a value"; BIN_DIR="$2"; shift 2 ;;
    --release-url) [ $# -ge 2 ] || die "--release-url needs a value"; RELEASE_URL="$2"; shift 2 ;;
    --downloader)  [ $# -ge 2 ] || die "--downloader needs a value"; DOWNLOADER="$2"; shift 2 ;;
    --no-path)     ADD_PATH=0; shift ;;
    --uninstall)   ACTION=uninstall; shift ;;
    -h|--help)     usage; exit 0 ;;
    *)             usage >&2; die "unknown option: $1" ;;
  esac
done

# ---- platform gate ----------------------------------------------------------
case "$(uname -s)" in
  Linux) ;;
  Darwin) die "no macOS release asset yet — build from source or use a Linux/container" ;;
  MINGW*|MSYS*|CYGWIN*) die "Windows is not supported by this shell installer (Linux release asset only)" ;;
  *) die "unsupported OS: $(uname -s) (published asset: Linux x86_64)" ;;
esac

if [ "$ACTION" = uninstall ]; then
  if [ -L "$BIN_DIR/gamebench" ]; then
    LINK=$(readlink "$BIN_DIR/gamebench" || true)
    case "$LINK" in
      "$INSTALL_DIR"/*) rm -f "$BIN_DIR/gamebench"; note "removed $BIN_DIR/gamebench" ;;
      *) note "leaving $BIN_DIR/gamebench (symlink does not point into $INSTALL_DIR)" ;;
    esac
  fi
  if [ -d "$INSTALL_DIR" ]; then
    rm -rf "$INSTALL_DIR"
    note "removed $INSTALL_DIR"
  fi
  exit 0
fi

case "$(uname -m)" in
  x86_64|amd64) RID=linux-x64 ;;
  *) die "unsupported arch: $(uname -m) (current release publishes linux-x64 only)" ;;
esac
command -v tar >/dev/null 2>&1 || die "tar is required"
command -v awk >/dev/null 2>&1 || die "awk is required"
if command -v sha256sum >/dev/null 2>&1; then SHA=(sha256sum)
elif command -v shasum >/dev/null 2>&1; then SHA=(shasum -a 256)
else die "sha256sum (or shasum) is required to verify the release checksum"; fi

# ---- downloader (curl or wget; no gh needed) --------------------------------
if [ -n "$DOWNLOADER" ]; then
  case "$DOWNLOADER" in curl|wget) ;; *) die "--downloader must be curl or wget";; esac
else
  if command -v curl >/dev/null 2>&1; then DOWNLOADER=curl
  elif command -v wget >/dev/null 2>&1; then DOWNLOADER=wget
  else die "need curl or wget on PATH"; fi
fi
if [ "$DOWNLOADER" = curl ] && ! command -v curl >/dev/null 2>&1; then die "curl not found on PATH"; fi
if [ "$DOWNLOADER" = wget ] && ! command -v wget >/dev/null 2>&1; then die "wget not found on PATH"; fi

if [ "$DOWNLOADER" = curl ]; then
  if [ -n "$TOKEN" ]; then
    CURL_AUTH=(-H "Authorization: Bearer $TOKEN")
  else
    CURL_AUTH=()
  fi
  fetch_file() { curl -fsSL --retry 3 --connect-timeout 20 "${CURL_AUTH[@]}" -o "$2" "$1"; }
  fetch_stdout() { curl -fsSL --retry 3 --connect-timeout 20 "${CURL_AUTH[@]}" "$1"; }
else
  if [ -n "$TOKEN" ]; then
    WGET_AUTH=(--header="Authorization: Bearer $TOKEN")
  else
    WGET_AUTH=()
  fi
  fetch_file() { wget -q --timeout=30 --tries=3 "${WGET_AUTH[@]}" -O "$2" "$1"; }
  fetch_stdout() { wget -qO- --timeout=30 --tries=3 "${WGET_AUTH[@]}" "$1"; }
fi

# ---- resolve version --------------------------------------------------------
if [ -n "$RELEASE_URL" ] && [ -z "$VERSION" ]; then
  die "--release-url requires --version"
fi
if [ -z "$VERSION" ]; then
  # Use the public releases Atom feed (no API rate limit and no auth required), identical
  # for curl and wget downloads; first entry's /releases/tag/<tag> link is the latest.
  FEED=$(fetch_stdout "https://github.com/$REPO/releases.atom" 2>/dev/null) \
    || die "could not query latest release for $REPO (pass --version or check network)"
  VERSION=$(printf '%s' "$FEED" | sed -n 's/.*releases\/tag\/\([^"]*\).*/\1/p' | head -n1)
  [ -n "$VERSION" ] || die "could not resolve latest release tag for $REPO — pass --version"
fi
VERSION="${VERSION#v}"
[ -n "$VERSION" ] || die "invalid --version"
TAG="v$VERSION"
if [ -n "$RELEASE_URL" ]; then
  BASE="${RELEASE_URL%/}"
else
  BASE="https://github.com/$REPO/releases/download/$TAG"
fi
ASSET="gamebench-$VERSION-$RID.tar.gz"

if ! command -v dotnet >/dev/null 2>&1 || ! dotnet --list-runtimes 2>/dev/null | grep -q 'Microsoft.NETCore.App 11\.'; then
  note "warning: .NET 11 runtime not detected — GameBench's C# backend needs Microsoft.NETCore.App 11.x"
fi

# ---- download + verify ------------------------------------------------------
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
note "downloading $ASSET (tag $TAG) via $DOWNLOADER"
fetch_file "$BASE/$ASSET" "$TMP/$ASSET" || die "download failed: $BASE/$ASSET"
fetch_file "$BASE/checksums.txt" "$TMP/checksums.txt" || die "download failed: $BASE/checksums.txt"

EXPECTED=$(awk -v asset="$ASSET" '$2 == asset { print $1; exit }' "$TMP/checksums.txt")
[ -n "$EXPECTED" ] || die "checksums.txt has no entry for $ASSET (asset missing from release $TAG?)"
ACTUAL=$("${SHA[@]}" "$TMP/$ASSET" | awk '{print $1}')
[ "$EXPECTED" = "$ACTUAL" ] || die "checksum mismatch for $ASSET: expected $EXPECTED, got $ACTUAL"
note "checksum verified"

mkdir -p "$TMP/extract"
tar -xzf "$TMP/$ASSET" -C "$TMP/extract"
SRC="$TMP/extract"
[ -f "$SRC/gamebench" ] || die "tarball is missing the gamebench binary"
[ -f "$SRC/dotnet/GameBench.Backend.dll" ] || die "tarball is missing dotnet/GameBench.Backend.dll"
[ -f "$SRC/dotnet/GameBench.Backend.runtimeconfig.json" ] || die "tarball is missing GameBench.Backend.runtimeconfig.json"

# ---- install ----------------------------------------------------------------
mkdir -p "$INSTALL_DIR" || die "cannot create install dir $INSTALL_DIR (use --dir)"
mkdir -p "$BIN_DIR" || die "cannot create bin dir $BIN_DIR (use --bin-dir)"
rm -rf "$INSTALL_DIR/dotnet"
cp -a "$SRC/dotnet" "$INSTALL_DIR/dotnet"
install -m 0755 "$SRC/gamebench" "$INSTALL_DIR/gamebench"
for extra in README.md LICENSE; do
  [ -f "$SRC/$extra" ] && cp "$SRC/$extra" "$INSTALL_DIR/$extra"
done
ln -sf "$INSTALL_DIR/gamebench" "$BIN_DIR/gamebench"

# ---- PATH (opt-out with --no-path) -----------------------------------------
case ":$PATH:" in
  *":$BIN_DIR:"*) ;;
  *)
    if [ "$ADD_PATH" = 1 ]; then
      case "$(basename "${SHELL:-sh}")" in
        zsh) RC="$HOME/.zshrc" ;;
        bash) RC="$HOME/.bashrc" ;;
        *)    RC="$HOME/.profile" ;;
      esac
      LINE="export PATH=\"$BIN_DIR:\$PATH\" # gamebench"
      grep -qxF "$LINE" "$RC" 2>/dev/null || echo "$LINE" >> "$RC"
      note "added $BIN_DIR to PATH in $RC — open a new shell (or: source $RC)"
    else
      note "$BIN_DIR is not on PATH — export PATH=\"$BIN_DIR:\$PATH\""
    fi
    ;;
esac

# ---- smoke: --version validates the artifact + runtime libs ----------------
if ! VER_OUT=$("$INSTALL_DIR/gamebench" --version 2>&1); then
  echo "$VER_OUT" >&2
  die "installed to $INSTALL_DIR, but the binary failed to start. GameBench needs a .NET 11 runtime (Microsoft.NETCore.App 11.x) and WebKitGTK 4.1 (Ubuntu/Debian: libwebkit2gtk-4.1-0; Arch/Manjaro: webkit2gtk-4.1)."
fi
case "$VER_OUT" in
  *"$VERSION"*) ;;
  *) die "version check failed after install: expected $VERSION, got '$VER_OUT'" ;;
esac

note "installed gamebench $VERSION ($RID) -> $BIN_DIR/gamebench (files in $INSTALL_DIR)"
if [ -r /proc/sys/kernel/yama/ptrace_scope ]; then
  PTRACE_SCOPE=$(cat /proc/sys/kernel/yama/ptrace_scope 2>/dev/null || true)
  if [ -n "$PTRACE_SCOPE" ] && [ "$PTRACE_SCOPE" != "0" ]; then
    note "note: kernel.yama.ptrace_scope=$PTRACE_SCOPE — scanning non-child game processes needs: sudo sysctl kernel.yama.ptrace_scope=0 (or grant CAP_SYS_PTRACE)."
  fi
fi
