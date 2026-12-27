#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DEPS_DIR="${ANDROID_DEPS_DIR:-$ROOT_DIR/.android-deps}"
JELLYFIN_WEB_VERSION="${JELLYFIN_WEB_VERSION:-v12.4}"
FFMPEG_VERSION="${FFMPEG_VERSION:-8.1.3}"
ANDROID_API="${ANDROID_API:-31}"
ANDROID_ABI="${ANDROID_ABI:-arm64-v8a}"

log() {
    printf '\n==> %s\n' "$*"
}

require_command() {
    command -v "$1" >/dev/null 2>&1 || {
        echo "Required command not found: $1" >&2
        exit 1
    }
}

require_command dotnet
require_command git
require_command npm
require_command java
require_command keytool
require_command curl
require_command tar
require_command make

if ! dotnet workload list 2>/dev/null | grep -q '^android '; then
    echo "The .NET Android workload is not installed. Run: dotnet workload install android" >&2
    exit 1
fi

if [[ -z "${ANDROID_HOME:-}" && -z "${ANDROID_SDK_ROOT:-}" ]]; then
    echo "ANDROID_HOME or ANDROID_SDK_ROOT must point to an Android SDK." >&2
    exit 1
fi
ANDROID_SDK_DIR="${ANDROID_HOME:-${ANDROID_SDK_ROOT}}"
ANDROID_NDK_HOME="${ANDROID_NDK_HOME:-$(find "$ANDROID_SDK_DIR/ndk" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort -V | tail -n 1)}"
if [[ -z "$ANDROID_NDK_HOME" || ! -d "$ANDROID_NDK_HOME" ]]; then
    echo "Android NDK not found. Set ANDROID_NDK_HOME or install an NDK through sdkmanager." >&2
    exit 1
fi

mkdir -p "$DEPS_DIR"

WEB_DIST="$DEPS_DIR/jellyfin-web/dist"
if [[ ! -f "$WEB_DIST/index.html" ]]; then
    log "Building Jellyfin Web $JELLYFIN_WEB_VERSION"
    WEB_SRC="$DEPS_DIR/jellyfin-web/src"
    if [[ ! -d "$WEB_SRC/.git" ]]; then
        rm -rf "$WEB_SRC"
        git clone --depth 1 --branch "$JELLYFIN_WEB_VERSION" https://github.com/jellyfin/jellyfin-web.git "$WEB_SRC"
    fi
    (
        cd "$WEB_SRC"
        npm ci --no-audit --no-fund
        npm run build:production
    )
    rm -rf "$WEB_DIST"
    mkdir -p "$WEB_DIST"
    cp -a "$WEB_SRC/dist/." "$WEB_DIST/"
fi

FFMPEG_OUT="$DEPS_DIR/ffmpeg"
if [[ ! -x "$FFMPEG_OUT/arm64-v8a/ffmpeg" || ! -x "$FFMPEG_OUT/x86_64/ffmpeg" ]]; then
    log "Building static FFmpeg $FFMPEG_VERSION for Android"
    FFMPEG_SRC="$DEPS_DIR/ffmpeg-src/$FFMPEG_VERSION"
    if [[ ! -f "$FFMPEG_SRC/configure" ]]; then
        rm -rf "$FFMPEG_SRC"
        mkdir -p "$FFMPEG_SRC"
        curl -fsSL --max-time 300 "https://ffmpeg.org/releases/ffmpeg-${FFMPEG_VERSION}.tar.xz" \
            | tar -xJ --strip-components=1 -C "$FFMPEG_SRC"
    fi

    TOOLCHAIN="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64"
    build_ffmpeg_arch() {
        local arch="$1"
        local cpu="$2"
        local abi="$3"
        local build_dir="$DEPS_DIR/ffmpeg-build-$arch"
        local extra_flags=()
        if [[ "$arch" == "x86_64" ]]; then
            extra_flags+=(--disable-x86asm)
        fi

        rm -rf "$build_dir"
        mkdir -p "$build_dir" "$FFMPEG_OUT/$abi"
        (
            cd "$build_dir"
            "$FFMPEG_SRC/configure" \
                --prefix="$FFMPEG_OUT/$abi" \
                --target-os=android --arch="$arch" --cpu="$cpu" --enable-cross-compile \
                --sysroot="$TOOLCHAIN/sysroot" \
                --cc="$TOOLCHAIN/bin/${arch}-linux-android${ANDROID_API}-clang" \
                --cxx="$TOOLCHAIN/bin/${arch}-linux-android${ANDROID_API}-clang++" \
                --ar="$TOOLCHAIN/bin/llvm-ar" \
                --nm="$TOOLCHAIN/bin/llvm-nm" \
                --ranlib="$TOOLCHAIN/bin/llvm-ranlib" \
                --strip="$TOOLCHAIN/bin/llvm-strip" \
                --pkg-config=/bin/false \
                --enable-static --disable-shared --enable-pic --enable-small \
                --disable-doc --disable-htmlpages --disable-manpages --disable-podpages --disable-txtpages \
                --disable-debug --disable-symver --disable-autodetect --disable-ffplay \
                --enable-ffmpeg --enable-ffprobe \
                --enable-protocol=file,http,tcp,pipe \
                --extra-cflags="-O2" \
                --extra-ldflags="-Wl,-z,max-page-size=16384" \
                "${extra_flags[@]}"
            make -j"$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)"
            "$TOOLCHAIN/bin/llvm-strip" ffmpeg ffprobe
            cp ffmpeg ffprobe "$FFMPEG_OUT/$abi/"
        )
    }

    build_ffmpeg_arch aarch64 armv8-a arm64-v8a
    build_ffmpeg_arch x86_64 x86-64 x86_64
fi

SIGNING_DIR="$DEPS_DIR/signing"
KEYSTORE="${ANDROID_KEYSTORE_PATH:-$SIGNING_DIR/jellyfin.keystore}"
KEY_ALIAS="${ANDROID_KEY_ALIAS:-jellyfin}"
STORE_PASSWORD="${ANDROID_KEYSTORE_PASS:-jellyfin-android-local}"
KEY_PASSWORD="${ANDROID_KEY_PASS:-$STORE_PASSWORD}"
if [[ ! -f "$KEYSTORE" ]]; then
    log "Creating local APK signing key at $KEYSTORE"
    mkdir -p "$(dirname "$KEYSTORE")"
    keytool -genkeypair -noprompt \
        -keystore "$KEYSTORE" \
        -storepass "$STORE_PASSWORD" \
        -keypass "$KEY_PASSWORD" \
        -alias "$KEY_ALIAS" \
        -keyalg RSA \
        -keysize 4096 \
        -validity 10000 \
        -dname "CN=Jellyfin Server, O=Jellyfin"
fi

log "Publishing Jellyfin Server for Android"
cd "$ROOT_DIR/Jellyfin.Server.Android"
dotnet publish -c Release \
    -p:JellyfinAndroidAbi="$ANDROID_ABI" \
    -p:EmbedAssembliesIntoApk=true \
    -p:AndroidPackageFormat=apk \
    -p:JellyfinWebDist="$WEB_DIST" \
    -p:JellyfinFfmpegOutput="$FFMPEG_OUT" \
    -p:AndroidKeyStore=true \
    -p:AndroidSigningKeyStore="$KEYSTORE" \
    -p:AndroidSigningStorePass="$STORE_PASSWORD" \
    -p:AndroidSigningKeyAlias="$KEY_ALIAS" \
    -p:AndroidSigningKeyPass="$KEY_PASSWORD" \
    "$@"

log "Done. APK output:"
find "$ROOT_DIR/Jellyfin.Server.Android/bin/Release" -maxdepth 3 -name '*-Signed.apk' -print
