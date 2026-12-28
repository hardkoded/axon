#!/bin/sh
# Installs the axon command line tool for this Mac from the latest GitHub release, after checking its checksum.
# Set AXON_VERSION to install another release (v0.4.0) and AXON_BIN to choose the folder (default: ~/.local/bin).
set -eu
[ "$(uname -s)" = Darwin ] || { echo "axon runs on macOS only" >&2; exit 1; }
case "$(uname -m)" in
  arm64) arch=arm64 ;;
  x86_64) arch=x64 ;;
  *) echo "axon has no build for $(uname -m)" >&2; exit 1 ;;
esac
version="${AXON_VERSION:-latest}"
bin="${AXON_BIN:-$HOME/.local/bin}"
if [ "$version" = latest ]; then
  base="https://github.com/hardkoded/axon/releases/latest/download"
else
  base="https://github.com/hardkoded/axon/releases/download/$version"
fi
file="axon-darwin-$arch"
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
install -m 755 "$work/$file" "$bin/axon"
echo "installed axon $("$bin/axon" --version) to $bin/axon"
case ":$PATH:" in
  *":$bin:"*) ;;
  *) echo "$bin is not on your PATH: add it, or run $bin/axon" ;;
esac
