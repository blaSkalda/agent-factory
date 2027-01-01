#!/bin/bash
# Builds AgentFactory-<version>-linux-<arch>.AppImage: one executable file that runs on any distribution with glibc
# (owner, 2026-12-28: "nemáme image pro linux"; of the formats offered: AppImage, x64 and arm64). Runs on Linux; the
# GitHub Actions workflow .github/workflows/linux.yml calls it for both architectures.
#
#   installer/linux/build.sh linux-x64|linux-arm64 [output folder]
#
# An AppImage is a small runtime (an ELF that mounts what follows it) with a squashfs image of the AppDir appended.
# The file is put together here from exactly those two parts instead of running appimagetool: the only download is
# the runtime, from a dated release of AppImage/type2-runtime, and it must match the sha256 below. That runtime is
# static and needs no libfuse2 on the user's machine (only fusermount, which desktop distributions ship); without
# FUSE at all the app still starts with `--appimage-extract-and-run`.
# Needs: dotnet SDK, curl, sha256sum, mksquashfs (squashfs-tools 4.4+ for zstd).
set -euo pipefail

rid="${1:?usage: build.sh linux-x64|linux-arm64 [output folder]}"
runtime_release=20251108
case "$rid" in
  linux-x64)   arch=x64;   runtime=runtime-x86_64;  runtime_sha=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d ;;
  linux-arm64) arch=arm64; runtime=runtime-aarch64; runtime_sha=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444 ;;
  *) echo "unknown runtime: $rid" >&2; exit 2 ;;
esac

root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${2:-$root/artifacts}"
project="$root/src/AgentFactory.App/AgentFactory.App.csproj"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$project" | head -1)"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "no version in $project" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
appdir="$work/AgentFactory.AppDir"
mkdir -p "$appdir/usr/bin" "$appdir/usr/share/applications" "$appdir/usr/share/icons/hicolor/256x256/apps" "$out"

echo "Publishing $version for $rid ..."
dotnet publish "$project" -c Release -r "$rid" --self-contained true -p:DebugType=None -o "$appdir/usr/bin"
# Debug symbols some packages ship: not needed to run.
rm -f "$appdir/usr/bin/"*.pdb
chmod +x "$appdir/usr/bin/AgentFactory"

# What the AppImage format asks for at the top of the AppDir: AppRun, one .desktop file and its icon (.DirIcon for
# file managers); the copies under usr/share are what desktop-integration tools install.
install -m 755 "$root/installer/linux/AppRun" "$appdir/AppRun"
sed -e "s/@VERSION@/$version/g" "$root/installer/linux/agent-factory.desktop" > "$appdir/agent-factory.desktop"
cp "$appdir/agent-factory.desktop" "$appdir/usr/share/applications/agent-factory.desktop"
png="$root/src/AgentFactory.App/Assets/agent-factory-icon.png"
cp "$png" "$appdir/agent-factory.png"
cp "$png" "$appdir/.DirIcon"
cp "$png" "$appdir/usr/share/icons/hicolor/256x256/apps/agent-factory.png"

echo "Fetching the AppImage runtime ($runtime, release $runtime_release) ..."
curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 \
  -o "$work/runtime" "https://github.com/AppImage/type2-runtime/releases/download/$runtime_release/$runtime"
echo "$runtime_sha  $work/runtime" | sha256sum --check --quiet || { echo "runtime checksum mismatch" >&2; exit 1; }

# Files owned by root with fixed times, so two builds of the same commit differ only in what dotnet itself varies.
mksquashfs "$appdir" "$work/app.squashfs" -root-owned -noappend -no-progress -comp zstd -Xcompression-level 19 \
  -mkfs-time 0 -all-time 0 >/dev/null

image="$out/AgentFactory-$version-linux-$arch.AppImage"
cat "$work/runtime" "$work/app.squashfs" > "$image"
chmod +x "$image"

echo "Done: $image"
