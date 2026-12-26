#!/bin/sh
# Builds Axon as a NativeAOT library for each macOS architecture and writes the Node addons to dist/:
# axon.darwin-arm64.node and axon.darwin-x64.node. Pass architectures to build only those: ./build.sh arm64
set -eu
cd "$(dirname "$0")"
mkdir -p dist
for arch in ${@:-arm64 x64}; do
  dotnet publish src/Axon/Axon.csproj -c Release -r "osx-$arch" -o "build/$arch" --nologo -v quiet
  cp "build/$arch/libaxon.dylib" "dist/axon.darwin-$arch.node"
  codesign --force --sign - "dist/axon.darwin-$arch.node"
  echo "built dist/axon.darwin-$arch.node ($(lipo -archs "dist/axon.darwin-$arch.node"))"
done
(cd dist && shasum -a 256 axon.darwin-*.node > SHA256SUMS)
