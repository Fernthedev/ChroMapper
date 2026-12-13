#!/usr/bin/env bash
# Builds the tracks-rs native library (this wrapper crate, which links the real
# tracks-rs at the commit pinned in Cargo.toml) and copies it into the Unity
# package in ./unity. Close the Unity Editor first: it keeps the library open.
#
# Usage:
#   ./build-native.sh                  # the host's own platform
#   ./build-native.sh macos win-x64    # selected targets
#
# Targets:
#   linux-x64  Linux x86_64
#   win-x64    Windows x86_64: MSVC on a Windows host (Git Bash/MSYS2),
#              mingw-w64 cross-compile elsewhere
#   macos      universal (arm64 + x86_64) dylib; needs a Mac
#   android    arm64-v8a, armeabi-v7a, x86_64; needs cargo-ndk and the NDK
#   managed    rebuilds TracksRs.dll from the upstream C# at the pinned commit;
#              needs git and the .NET SDK
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET_DIR="$HERE/target"
UNITY_ROOT="$HERE/unity"
UNITY_PLUGINS="$UNITY_ROOT/Runtime/Plugins"

# Keep in step with `rev` in Cargo.toml.
TRACKS_RS_REPO="https://github.com/bsq-ports/tracks-rs.git"
TRACKS_RS_REV="905db11ec697a7dffd8f743493585cec5e6789a8"

have_cmd() { command -v "$1" >/dev/null 2>&1; }

cargo_build() {
	cargo build --manifest-path "$HERE/Cargo.toml" --release "$@"
}

ensure_rust_target() {
	if ! rustup target list --installed | grep -qx "$1"; then
		rustup target add "$1"
	fi
}

install_plugin() {
	local source="$1" dest="$UNITY_PLUGINS/$2"
	mkdir -p "$(dirname "$dest")"
	cp "$source" "$dest"
	echo "  -> $dest"
}

# Unity .meta for a path relative to the package root. The GUID is the MD5 of
# that path, the same scheme as tracks-rs's generate-unity-metas.py, so a
# rebuilt meta never changes an existing GUID.
guid_for() {
	if have_cmd md5sum; then
		printf '%s' "$1" | md5sum | cut -d' ' -f1
	else
		printf '%s' "$1" | md5 -q
	fi
}

write_folder_meta() {
	local relative="$1" meta="$UNITY_ROOT/$1.meta"
	[ -f "$meta" ] && return
	cat >"$meta" <<EOF
fileFormatVersion: 2
guid: $(guid_for "$relative")
folderAsset: yes
DefaultImporter:
  externalObjects: {}
  userData:
  assetBundleName:
  assetBundleVariant:
EOF
}

write_macos_plugin_meta() {
	local relative="Runtime/Plugins/macOS/libtracks_rs.dylib" meta
	meta="$UNITY_ROOT/$relative.meta"
	write_folder_meta "Runtime/Plugins/macOS"
	[ -f "$meta" ] && return
	cat >"$meta" <<EOF
fileFormatVersion: 2
guid: $(guid_for "$relative")
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  iconMap: {}
  executionOrder: {}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        CPU: AnyCPU
        DefaultValueInitialized: true
        OS: OSX
  - first:
      Standalone: OSXUniversal
    second:
      enabled: 1
      settings:
        CPU: AnyCPU
  userData:
  assetBundleName:
  assetBundleVariant:
EOF
	echo "  -> $meta"
}

build_linux_x64() {
	echo "== linux-x64"
	local target=x86_64-unknown-linux-gnu
	ensure_rust_target "$target"
	cargo_build --target "$target"
	install_plugin "$TARGET_DIR/$target/release/libtracks_rs.so" Linux/x86_64/libtracks_rs.so
}

build_win_x64() {
	echo "== win-x64"
	local target
	case "$(uname -s)" in
		MINGW* | MSYS* | CYGWIN*) target=x86_64-pc-windows-msvc ;;
		*)
			target=x86_64-pc-windows-gnu
			if ! have_cmd x86_64-w64-mingw32-gcc; then
				echo "  skipping: install mingw-w64 (x86_64-w64-mingw32-gcc) to cross-compile" >&2
				return
			fi
			;;
	esac
	ensure_rust_target "$target"
	cargo_build --target "$target"
	install_plugin "$TARGET_DIR/$target/release/tracks_rs.dll" Windows/x86_64/tracks_rs.dll
}

build_macos() {
	echo "== macos"
	if ! have_cmd lipo; then
		echo "  skipping: lipo not found (needs a Mac with the Xcode command line tools)" >&2
		return
	fi
	local target
	for target in aarch64-apple-darwin x86_64-apple-darwin; do
		ensure_rust_target "$target"
		cargo_build --target "$target"
	done
	# One universal dylib, so it loads in Apple Silicon and Intel Editors and players.
	local universal="$TARGET_DIR/universal-apple-darwin/release/libtracks_rs.dylib"
	mkdir -p "$(dirname "$universal")"
	lipo -create \
		"$TARGET_DIR/aarch64-apple-darwin/release/libtracks_rs.dylib" \
		"$TARGET_DIR/x86_64-apple-darwin/release/libtracks_rs.dylib" \
		-output "$universal"
	install_plugin "$universal" macOS/libtracks_rs.dylib
	write_macos_plugin_meta
}

build_android() {
	echo "== android"
	if ! have_cmd cargo-ndk; then
		echo "  skipping: cargo-ndk is not installed (cargo install cargo-ndk)" >&2
		return
	fi
	if [ -z "${ANDROID_NDK_HOME:-}" ]; then
		echo "  skipping: set ANDROID_NDK_HOME to your Android NDK" >&2
		return
	fi
	local out="$TARGET_DIR/android-jni" abi
	cargo ndk -t arm64-v8a -t armeabi-v7a -t x86_64 -o "$out" \
		build --manifest-path "$HERE/Cargo.toml" --release
	for abi in arm64-v8a armeabi-v7a x86_64; do
		install_plugin "$out/$abi/libtracks_rs.so" "Android/$abi/libtracks_rs.so"
	done
}

build_managed() {
	echo "== managed"
	if ! have_cmd dotnet || ! have_cmd git; then
		echo "  skipping: needs git and the .NET SDK" >&2
		return
	fi
	local src="$TARGET_DIR/tracks-rs-src"
	if [ ! -d "$src/.git" ]; then
		git clone --quiet "$TRACKS_RS_REPO" "$src"
	fi
	git -C "$src" fetch --quiet origin "$TRACKS_RS_REV"
	git -C "$src" checkout --quiet --detach "$TRACKS_RS_REV"
	local project="$src/bindings/dotnet/src/TracksRs"
	dotnet build "$project/TracksRs.csproj" -c Release -f netstandard2.1
	mkdir -p "$UNITY_ROOT/Runtime/Managed"
	cp "$project/bin/Release/netstandard2.1/TracksRs.dll" "$UNITY_ROOT/Runtime/Managed/TracksRs.dll"
	if [ -f "$project/bin/Release/netstandard2.1/TracksRs.xml" ]; then
		cp "$project/bin/Release/netstandard2.1/TracksRs.xml" "$UNITY_ROOT/Runtime/Managed/TracksRs.xml"
	fi
	echo "  -> $UNITY_ROOT/Runtime/Managed/TracksRs.dll"
}

if [ "$#" -gt 0 ]; then
	TARGETS=("$@")
else
	case "$(uname -s)" in
		Linux) TARGETS=(linux-x64) ;;
		Darwin) TARGETS=(macos) ;;
		MINGW* | MSYS* | CYGWIN*) TARGETS=(win-x64) ;;
		*)
			echo "unknown host $(uname -s); name the targets to build" >&2
			exit 2
			;;
	esac
fi

for target in "${TARGETS[@]}"; do
	case "$target" in
		linux-x64) build_linux_x64 ;;
		win-x64) build_win_x64 ;;
		macos) build_macos ;;
		android) build_android ;;
		managed) build_managed ;;
		*)
			echo "unknown target: $target" >&2
			exit 2
			;;
	esac
done
