#!/bin/sh
# Installs the makomatic command line tool for this Mac from the latest GitHub release, after checking its checksum.
# Set MAKOMATIC_VERSION to install another release (v0.6.0 or later) and MAKOMATIC_BIN to choose the folder (default: ~/.local/bin).
set -eu
[ "$(uname -s)" = Darwin ] || { echo "makomatic runs on macOS only" >&2; exit 1; }
case "$(uname -m)" in
  arm64) arch=arm64 ;;
  x86_64) arch=x64 ;;
  *) echo "makomatic has no build for $(uname -m)" >&2; exit 1 ;;
esac
version="${MAKOMATIC_VERSION:-latest}"
bin="${MAKOMATIC_BIN:-$HOME/.local/bin}"
if [ "$version" = latest ]; then
  base="https://github.com/hardkoded/makomatic/releases/latest/download"
else
  base="https://github.com/hardkoded/makomatic/releases/download/$version"
fi
file="makomatic-darwin-$arch"
work="$(mktemp -d)"
trap 'rm -f "$work/$file" "$work/SHA256SUMS"; rmdir "$work"' EXIT
curl -fsSL "$base/$file" -o "$work/$file"
curl -fsSL "$base/SHA256SUMS" -o "$work/SHA256SUMS"
expected="$(awk -v file="$file" '$2 == file { print $1 }' "$work/SHA256SUMS")"
actual="$(shasum -a 256 "$work/$file" | awk '{ print $1 }')"
if [ -z "$expected" ] || [ "$expected" != "$actual" ]; then
  echo "the download does not match its checksum" >&2
  exit 1
fi
mkdir -p "$bin"
install -m 755 "$work/$file" "$bin/makomatic"
echo "installed makomatic $("$bin/makomatic" --version) to $bin/makomatic"
case ":$PATH:" in
  *":$bin:"*) ;;
  *) echo "$bin is not on your PATH: add it, or run $bin/makomatic" ;;
esac
