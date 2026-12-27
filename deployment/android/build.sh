#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DEPS_DIR="${ANDROID_DEPS_DIR:-$ROOT_DIR/.android-deps}"
JELLYFIN_WEB_VERSION="${JELLYFIN_WEB_VERSION:-v12.4}"
FFMPEG_VERSION="${FFMPEG_VERSION:-8.1.3}"
X264_COMMIT="${X264_COMMIT:-b35605ace3ddf7c1a5d67a2eb553f034aef41d55}"
FREETYPE_VERSION="${FREETYPE_VERSION:-2.13.3}"
FRIBIDI_VERSION="${FRIBIDI_VERSION:-1.0.16}"
HARFBUZZ_VERSION="${HARFBUZZ_VERSION:-10.4.0}"
EXPAT_VERSION="${EXPAT_VERSION:-2.6.4}"
FONTCONFIG_VERSION="${FONTCONFIG_VERSION:-2.15.0}"
LIBASS_VERSION="${LIBASS_VERSION:-0.17.4}"
ANDROID_API="${ANDROID_API:-31}"
ANDROID_ABI="${ANDROID_ABI:-arm64-v8a}"
JOBS="${JOBS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)}"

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
require_command pkg-config
require_command meson
require_command ninja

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

case "$ANDROID_ABI" in
    arm64-v8a|x86_64|universal) ;;
    *)
        echo "Unsupported ANDROID_ABI: $ANDROID_ABI (use arm64-v8a, x86_64, or universal)" >&2
        exit 1
        ;;
esac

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
FFMPEG_FEATURES_MARKER=".x264-libass-v2"
TOOLCHAIN="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64"
FFMPEG_SRC="$DEPS_DIR/src/ffmpeg"

fetch_source() {
    local name="$1"
    local url="$2"
    local target="$DEPS_DIR/src/$name"
    if [[ -f "$target/.fetched" ]]; then
        return
    fi

    log "Downloading $name"
    rm -rf "$target" "$DEPS_DIR/src/.tmp-$name"
    mkdir -p "$DEPS_DIR/src/.tmp-$name"
    local archive="$DEPS_DIR/src/.$name.tar"
    curl -fsSL --max-time 600 "$url" -o "$archive"
    tar -xf "$archive" --strip-components=1 -C "$DEPS_DIR/src/.tmp-$name"
    rm -f "$archive"
    mv "$DEPS_DIR/src/.tmp-$name" "$target"
    touch "$target/.fetched"
}

build_native_dependencies() {
    local abi="$1"
    local arch host meson_cpu ffmpeg_cpu
    local x264_extra=()
    local ffmpeg_extra=()
    case "$abi" in
        arm64-v8a)
            arch=aarch64
            host=aarch64-linux-android
            meson_cpu=aarch64
            ffmpeg_cpu=armv8-a
            ;;
        x86_64)
            arch=x86_64
            host=x86_64-linux-android
            meson_cpu=x86_64
            ffmpeg_cpu=x86-64
            x264_extra+=(--disable-asm)
            ffmpeg_extra+=(--disable-x86asm)
            ;;
        *)
            echo "Unsupported ABI: $abi" >&2
            exit 1
            ;;
    esac

    local prefix="$DEPS_DIR/native/$abi"
    local build_root="$DEPS_DIR/native-build/$abi"
    local cross_file="$build_root/meson-cross.ini"
    local cc="$TOOLCHAIN/bin/${arch}-linux-android${ANDROID_API}-clang"
    local cxx="$TOOLCHAIN/bin/${arch}-linux-android${ANDROID_API}-clang++"
    local ar="$TOOLCHAIN/bin/llvm-ar"
    local ranlib="$TOOLCHAIN/bin/llvm-ranlib"
    local strip="$TOOLCHAIN/bin/llvm-strip"
    local nm="$TOOLCHAIN/bin/llvm-nm"
    mkdir -p "$prefix" "$build_root" "$DEPS_DIR/src"

    cat > "$cross_file" <<EOF
[binaries]
c = '$cc'
cpp = '$cxx'
ar = '$ar'
strip = '$strip'
pkgconfig = '/usr/bin/pkg-config'

[host_machine]
system = 'android'
cpu_family = '$meson_cpu'
cpu = '$meson_cpu'
endian = 'little'

[properties]
pkg_config_libdir = '$prefix/lib/pkgconfig'

[built-in options]
c_args = ['-O2', '-fPIC', '-I$prefix/include']
cpp_args = ['-O2', '-fPIC', '-I$prefix/include']
c_link_args = ['-L$prefix/lib', '-Wl,-z,max-page-size=16384']
cpp_link_args = ['-L$prefix/lib', '-Wl,-z,max-page-size=16384']
EOF

    (
        export CC="$cc"
        export CXX="$cxx"
        export AR="$ar"
        export RANLIB="$ranlib"
        export STRIP="$strip"
        export NM="$nm"
        export PKG_CONFIG_PATH="$prefix/lib/pkgconfig"
        export PKG_CONFIG_LIBDIR="$prefix/lib/pkgconfig"
        export CFLAGS="-O2 -fPIC -I$prefix/include"
        export LDFLAGS="-L$prefix/lib -Wl,-z,max-page-size=16384"

        if [[ ! -f "$prefix/lib/libx264.a" ]]; then
            log "[$abi] Building x264"
            local work="$build_root/x264"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/x264" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --sysroot="$TOOLCHAIN/sysroot" \
                    --enable-static --disable-cli --enable-pic \
                    --disable-opencl --disable-avs --disable-swscale --disable-lavf --disable-ffms --disable-gpac --disable-lsmash \
                    "${x264_extra[@]}" \
                    --extra-cflags="-O2 -fPIC -I$prefix/include" \
                    --extra-ldflags="-L$prefix/lib -Wl,-z,max-page-size=16384"
                make -j"$JOBS"
                make install
            )
        fi

        if [[ ! -f "$prefix/lib/libfreetype.a" ]]; then
            log "[$abi] Building FreeType"
            local work="$build_root/freetype"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/freetype" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --without-zlib --without-bzip2 --without-png --without-harfbuzz --without-brotli
                make -j"$JOBS"
                make install
            )
        fi

        if [[ ! -f "$prefix/lib/libfribidi.a" ]]; then
            log "[$abi] Building FriBidi"
            local work="$build_root/fribidi"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/fribidi" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --disable-docs --disable-debug
                make -j"$JOBS"
                make install
            )
        fi

        if [[ ! -f "$prefix/lib/libexpat.a" ]]; then
            log "[$abi] Building Expat"
            local work="$build_root/expat"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/expat" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --without-docbook --without-xmlwf --without-examples --without-tests
                make -j"$JOBS"
                make install
            )
        fi

        if [[ ! -f "$prefix/lib/libharfbuzz.a" ]]; then
            log "[$abi] Building HarfBuzz"
            local hb_build="$build_root/harfbuzz"
            rm -rf "$hb_build"
            meson setup "$hb_build" "$DEPS_DIR/src/harfbuzz" \
                --cross-file "$cross_file" \
                --prefix "$prefix" \
                --default-library static \
                --buildtype release \
                -Dglib=disabled -Dgobject=disabled -Dcairo=disabled -Dchafa=disabled -Dicu=disabled -Dfreetype=disabled \
                -Dgraphite=disabled -Dgraphite2=disabled -Dtests=disabled -Ddocs=disabled -Dutilities=disabled -Dintrospection=disabled -Dbenchmark=disabled
            ninja -C "$hb_build"
            meson install -C "$hb_build"
        fi

        if [[ ! -f "$prefix/lib/libfontconfig.a" ]]; then
            log "[$abi] Building Fontconfig"
            local fc_build="$build_root/fontconfig"
            rm -rf "$fc_build"
            meson setup "$fc_build" "$DEPS_DIR/src/fontconfig" \
                --cross-file "$cross_file" \
                --prefix "$prefix" \
                --default-library static \
                --buildtype release \
                -Ddoc=disabled -Dnls=disabled -Dtests=disabled -Dtools=disabled -Dcache-build=disabled
            ninja -C "$fc_build"
            meson install -C "$fc_build"
        fi

        if [[ ! -f "$prefix/lib/libass.a" ]]; then
            log "[$abi] Building libass"
            local work="$build_root/libass"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/libass" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --disable-libunibreak --disable-test --disable-compare
                make -j"$JOBS"
                make install
            )
        fi

        log "[$abi] Building FFmpeg $FFMPEG_VERSION with x264 and libass"
        local ff_build="$DEPS_DIR/ffmpeg-build/$abi"
        rm -rf "$ff_build"
        mkdir -p "$ff_build" "$FFMPEG_OUT/$abi"
        (
            cd "$ff_build"
            # --enable-small removes codec profile names (e.g. HEVC "Main 10"), which breaks Jellyfin direct-play matching.
            "$FFMPEG_SRC/configure" \
                --prefix="$FFMPEG_OUT/$abi" \
                --target-os=android --arch="$arch" --cpu="$ffmpeg_cpu" --enable-cross-compile \
                --sysroot="$TOOLCHAIN/sysroot" \
                --cc="${cc}" \
                --cxx="${cxx}" \
                --ar="${ar}" \
                --nm="${nm}" \
                --ranlib="${ranlib}" \
                --strip="${strip}" \
                --pkg-config=/usr/bin/pkg-config \
                --pkg-config-flags=--static \
                --enable-static --disable-shared --enable-pic \
                --disable-doc --disable-htmlpages --disable-manpages --disable-podpages --disable-txtpages \
                --disable-debug --disable-symver --disable-autodetect --disable-ffplay \
                --enable-ffmpeg --enable-ffprobe \
                --enable-gpl --enable-libx264 --enable-libass \
                --enable-protocol=file,http,tcp,pipe \
                --extra-cflags="-O2 -I$prefix/include" \
                --extra-ldflags="-L$prefix/lib -Wl,-z,max-page-size=16384" \
                "${ffmpeg_extra[@]}"
            make -j"$JOBS"
            "$strip" ffmpeg ffprobe
            cp ffmpeg ffprobe "$FFMPEG_OUT/$abi/"
        )
        touch "$FFMPEG_OUT/$abi/$FFMPEG_FEATURES_MARKER"
    )
}

need_ffmpeg=false
for abi in $(case "$ANDROID_ABI" in universal) echo "arm64-v8a x86_64" ;; *) echo "$ANDROID_ABI" ;; esac); do
    if [[ ! -x "$FFMPEG_OUT/$abi/ffmpeg" || ! -x "$FFMPEG_OUT/$abi/ffprobe" || ! -f "$FFMPEG_OUT/$abi/$FFMPEG_FEATURES_MARKER" ]]; then
        need_ffmpeg=true
    fi
done

if [[ "$need_ffmpeg" == "true" ]]; then
    log "Preparing static FFmpeg $FFMPEG_VERSION dependencies for Android"
    fetch_source x264 "https://code.videolan.org/videolan/x264/-/archive/${X264_COMMIT}/x264-${X264_COMMIT}.tar.gz"
    fetch_source freetype "https://download.savannah.gnu.org/releases/freetype/freetype-${FREETYPE_VERSION}.tar.xz"
    fetch_source fribidi "https://github.com/fribidi/fribidi/releases/download/v${FRIBIDI_VERSION}/fribidi-${FRIBIDI_VERSION}.tar.xz"
    fetch_source harfbuzz "https://github.com/harfbuzz/harfbuzz/releases/download/${HARFBUZZ_VERSION}/harfbuzz-${HARFBUZZ_VERSION}.tar.xz"
    fetch_source expat "https://github.com/libexpat/libexpat/releases/download/R_${EXPAT_VERSION//./_}/expat-${EXPAT_VERSION}.tar.xz"
    fetch_source fontconfig "https://www.freedesktop.org/software/fontconfig/release/fontconfig-${FONTCONFIG_VERSION}.tar.xz"
    fetch_source libass "https://github.com/libass/libass/releases/download/${LIBASS_VERSION}/libass-${LIBASS_VERSION}.tar.xz"
    fetch_source ffmpeg "https://ffmpeg.org/releases/ffmpeg-${FFMPEG_VERSION}.tar.xz"

    for abi in $(case "$ANDROID_ABI" in universal) echo "arm64-v8a x86_64" ;; *) echo "$ANDROID_ABI" ;; esac); do
        build_native_dependencies "$abi"
    done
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
