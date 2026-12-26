#!/bin/sh
# Builds Axon with NativeAOT for each macOS architecture and writes to dist/:
#   axon-darwin-<arch>         the command line tool
#   axon.darwin-<arch>.node    the Node addon
# Pass architectures to build only those: ./build.sh arm64
set -eu
cd "$(dirname "$0")"
mkdir -p dist
for arch in ${@:-arm64 x64}; do
  dotnet publish src/Axon/Axon.csproj -c Release -r "osx-$arch" -o "build/$arch" --nologo -v quiet
  cp "build/$arch/libaxon.dylib" "dist/axon.darwin-$arch.node"
  dotnet publish src/Axon.Cli/Axon.Cli.csproj -c Release -r "osx-$arch" -o "build/cli-$arch" --nologo -v quiet
  cp "build/cli-$arch/axon" "dist/axon-darwin-$arch"
  for file in "axon.darwin-$arch.node" "axon-darwin-$arch"; do
    codesign --force --sign - "dist/$file"
    echo "built dist/$file ($(lipo -archs "dist/$file"))"
  done
done
(cd dist && shasum -a 256 axon-darwin-* axon.darwin-*.node > SHA256SUMS)
