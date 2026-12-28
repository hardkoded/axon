#!/bin/sh
# Builds Makomatic with NativeAOT for each macOS architecture and writes to dist/:
#   makomatic-darwin-<arch>         the command line tool
#   makomatic.darwin-<arch>.node    the Node addon
# Pass architectures to build only those: ./build.sh arm64
set -eu
cd "$(dirname "$0")"
mkdir -p dist
for arch in ${@:-arm64 x64}; do
  dotnet publish src/Makomatic.Node/Makomatic.Node.csproj -c Release -r "osx-$arch" -o "build/$arch" --nologo -v quiet
  cp "build/$arch/libmakomatic.dylib" "dist/makomatic.darwin-$arch.node"
  dotnet publish src/Makomatic.Cli/Makomatic.Cli.csproj -c Release -r "osx-$arch" -o "build/cli-$arch" --nologo -v quiet
  cp "build/cli-$arch/makomatic" "dist/makomatic-darwin-$arch"
  for file in "makomatic.darwin-$arch.node" "makomatic-darwin-$arch"; do
    codesign --force --sign - "dist/$file"
    echo "built dist/$file ($(lipo -archs "dist/$file"))"
  done
done
(cd dist && shasum -a 256 makomatic-darwin-* makomatic.darwin-*.node > SHA256SUMS)
