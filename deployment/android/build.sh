#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DEPS_DIR="${ANDROID_DEPS_DIR:-$ROOT_DIR/.android-deps}"
JELLYFIN_WEB_VERSION="${JELLYFIN_WEB_VERSION:-v12.4}"
# A tag of https://github.com/jellyfin/jellyfin-ffmpeg, without the leading "v".
FFMPEG_VERSION="${FFMPEG_VERSION:-8.1.3-2}"
X264_COMMIT="${X264_COMMIT:-b35605ace3ddf7c1a5d67a2eb553f034aef41d55}"
FREETYPE_VERSION="${FREETYPE_VERSION:-2.13.3}"
FRIBIDI_VERSION="${FRIBIDI_VERSION:-1.0.16}"
HARFBUZZ_VERSION="${HARFBUZZ_VERSION:-10.4.0}"
EXPAT_VERSION="${EXPAT_VERSION:-2.6.4}"
FONTCONFIG_VERSION="${FONTCONFIG_VERSION:-2.15.0}"
LIBASS_VERSION="${LIBASS_VERSION:-0.17.4}"
OPENSSL_VERSION="${OPENSSL_VERSION:-3.6.5}"
DAV1D_VERSION="${DAV1D_VERSION:-1.5.5}"
LAME_VERSION="${LAME_VERSION:-3.100}"
OPUS_VERSION="${OPUS_VERSION:-1.6.1}"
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
require_command perl
require_command patch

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
FFMPEG_BUILD_MARKER=".build-id"
TOOLCHAIN="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64"
FFMPEG_SRC="$DEPS_DIR/src/ffmpeg"

# Anything built with another NDK, API level or version is rebuilt. Raise the revision when build options change.
BUILD_REVISION=1
BUILD_ENV_ID="r$BUILD_REVISION ndk-$(basename "$ANDROID_NDK_HOME") api-$ANDROID_API"
FFMPEG_BUILD_ID="$BUILD_ENV_ID ffmpeg-$FFMPEG_VERSION x264-$X264_COMMIT freetype-$FREETYPE_VERSION fribidi-$FRIBIDI_VERSION harfbuzz-$HARFBUZZ_VERSION expat-$EXPAT_VERSION fontconfig-$FONTCONFIG_VERSION libass-$LIBASS_VERSION openssl-$OPENSSL_VERSION dav1d-$DAV1D_VERSION lame-$LAME_VERSION opus-$OPUS_VERSION"

fetch_source() {
    local name="$1"
    local url="$2"
    local target="$DEPS_DIR/src/$name"
    if [[ -f "$target/.fetched" && "$(< "$target/.fetched")" == "$url" ]]; then
        return
    fi

    log "Downloading $name"
    rm -rf "$target" "$DEPS_DIR/src/.tmp-$name"
    mkdir -p "$DEPS_DIR/src/.tmp-$name"
    local archive="$DEPS_DIR/src/.$name.tar"
    curl -fsSL --connect-timeout 20 --retry 3 --max-time 600 "$url" -o "$archive"
    tar -xf "$archive" --strip-components=1 -C "$DEPS_DIR/src/.tmp-$name"
    rm -f "$archive"
    if [[ "$name" == "ffmpeg" ]]; then
        apply_jellyfin_patches "$DEPS_DIR/src/.tmp-$name"
    fi
    mv "$DEPS_DIR/src/.tmp-$name" "$target"
    printf '%s\n' "$url" > "$target/.fetched"
}

apply_jellyfin_patches() {
    local source_dir="$1"
    local patch_name
    while read -r patch_name; do
        if [[ -z "$patch_name" || "$patch_name" == \#* ]]; then
            continue
        fi
        patch -d "$source_dir" -p1 -s -f < "$source_dir/debian/patches/$patch_name"
    done < "$source_dir/debian/patches/series"
}

build_native_dependencies() {
    local abi="$1"
    local arch host meson_cpu ffmpeg_cpu
    local x264_extra=()
    local ffmpeg_extra=()
    local dav1d_extra=()
    local openssl_target
    case "$abi" in
        arm64-v8a)
            arch=aarch64
            host=aarch64-linux-android
            meson_cpu=aarch64
            ffmpeg_cpu=armv8-a
            openssl_target=android-arm64
            ;;
        x86_64)
            arch=x86_64
            host=x86_64-linux-android
            meson_cpu=x86_64
            ffmpeg_cpu=x86-64
            openssl_target=android-x86_64
            dav1d_extra+=(-Denable_asm=false)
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

    is_built() {
        [[ -f "$prefix/.built-$1" && "$(< "$prefix/.built-$1")" == "$BUILD_ENV_ID $2" ]]
    }

    mark_built() {
        printf '%s\n' "$BUILD_ENV_ID $2" > "$prefix/.built-$1"
    }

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

        if ! is_built x264 "$X264_COMMIT"; then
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
            mark_built x264 "$X264_COMMIT"
        fi

        if ! is_built freetype "$FREETYPE_VERSION"; then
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
            mark_built freetype "$FREETYPE_VERSION"
        fi

        if ! is_built fribidi "$FRIBIDI_VERSION"; then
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
            mark_built fribidi "$FRIBIDI_VERSION"
        fi

        if ! is_built expat "$EXPAT_VERSION"; then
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
            mark_built expat "$EXPAT_VERSION"
        fi

        if ! is_built harfbuzz "$HARFBUZZ_VERSION"; then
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
            mark_built harfbuzz "$HARFBUZZ_VERSION"
        fi

        if ! is_built fontconfig "$FONTCONFIG_VERSION"; then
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
            mark_built fontconfig "$FONTCONFIG_VERSION"
        fi

        if ! is_built libass "$LIBASS_VERSION"; then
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
            mark_built libass "$LIBASS_VERSION"
        fi

        if ! is_built openssl "$OPENSSL_VERSION"; then
            log "[$abi] Building OpenSSL"
            local work="$build_root/openssl"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/openssl" "$work"
            (
                cd "$work"
                # OpenSSL finds the NDK compiler by itself and rejects a full path in CC.
                unset CC CXX AR RANLIB STRIP NM CFLAGS LDFLAGS
                export ANDROID_NDK_ROOT="$ANDROID_NDK_HOME"
                export PATH="$TOOLCHAIN/bin:$PATH"
                ./Configure "$openssl_target" \
                    --prefix="$prefix" --libdir=lib --openssldir=/system/etc/security \
                    no-shared no-tests no-apps no-docs no-module \
                    -D__ANDROID_API__="$ANDROID_API" -fPIC
                make -j"$JOBS" build_libs
                make install_dev
            )
            mark_built openssl "$OPENSSL_VERSION"
        fi

        if ! is_built dav1d "$DAV1D_VERSION"; then
            log "[$abi] Building dav1d"
            local dav1d_build="$build_root/dav1d"
            rm -rf "$dav1d_build"
            meson setup "$dav1d_build" "$DEPS_DIR/src/dav1d" \
                --cross-file "$cross_file" \
                --prefix "$prefix" \
                --libdir lib \
                --default-library static \
                --buildtype release \
                -Denable_tools=false -Denable_tests=false "${dav1d_extra[@]}"
            ninja -C "$dav1d_build"
            meson install -C "$dav1d_build"
            mark_built dav1d "$DAV1D_VERSION"
        fi

        if ! is_built lame "$LAME_VERSION"; then
            log "[$abi] Building LAME"
            local work="$build_root/lame"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/lame" "$work"
            # The bundled scripts predate the Android target names.
            cp "$DEPS_DIR/src/opus/config.sub" "$DEPS_DIR/src/opus/config.guess" "$work/"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --disable-frontend --disable-decoder --disable-gtktest
                make -j"$JOBS"
                make install
            )
            mark_built lame "$LAME_VERSION"
        fi

        if ! is_built opus "$OPUS_VERSION"; then
            log "[$abi] Building Opus"
            local work="$build_root/opus"
            rm -rf "$work"
            cp -a "$DEPS_DIR/src/opus" "$work"
            (
                cd "$work"
                ./configure \
                    --prefix="$prefix" \
                    --host="$host" \
                    --enable-static --disable-shared --with-pic \
                    --disable-doc --disable-extra-programs
                make -j"$JOBS"
                make install
            )
            mark_built opus "$OPUS_VERSION"
        fi

        log "[$abi] Building Jellyfin FFmpeg $FFMPEG_VERSION"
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
                --enable-gpl --enable-version3 --enable-zlib --enable-iconv --enable-openssl \
                --enable-libx264 --enable-libass --enable-libdav1d --enable-libmp3lame --enable-libopus \
                --extra-cflags="-O2 -I$prefix/include" \
                --extra-ldflags="-L$prefix/lib -Wl,-z,max-page-size=16384" \
                "${ffmpeg_extra[@]}"
            make -j"$JOBS"
            "$strip" ffmpeg ffprobe
            cp ffmpeg ffprobe "$FFMPEG_OUT/$abi/"
        )
        printf '%s\n' "$FFMPEG_BUILD_ID" > "$FFMPEG_OUT/$abi/$FFMPEG_BUILD_MARKER"
    )
}

ffmpeg_is_current() {
    local out="$FFMPEG_OUT/$1"
    [[ -x "$out/ffmpeg" && -x "$out/ffprobe" && -f "$out/$FFMPEG_BUILD_MARKER" \
        && "$(< "$out/$FFMPEG_BUILD_MARKER")" == "$FFMPEG_BUILD_ID" ]]
}

need_ffmpeg=false
for abi in $(case "$ANDROID_ABI" in universal) echo "arm64-v8a x86_64" ;; *) echo "$ANDROID_ABI" ;; esac); do
    if ! ffmpeg_is_current "$abi"; then
        need_ffmpeg=true
    fi
done

if [[ "$need_ffmpeg" == "true" ]]; then
    log "Preparing static FFmpeg $FFMPEG_VERSION dependencies for Android"
    fetch_source x264 "https://code.videolan.org/videolan/x264/-/archive/${X264_COMMIT}/x264-${X264_COMMIT}.tar.gz"
    fetch_source freetype "https://downloads.sourceforge.net/project/freetype/freetype2/${FREETYPE_VERSION}/freetype-${FREETYPE_VERSION}.tar.xz"
    fetch_source fribidi "https://github.com/fribidi/fribidi/releases/download/v${FRIBIDI_VERSION}/fribidi-${FRIBIDI_VERSION}.tar.xz"
    fetch_source harfbuzz "https://github.com/harfbuzz/harfbuzz/releases/download/${HARFBUZZ_VERSION}/harfbuzz-${HARFBUZZ_VERSION}.tar.xz"
    fetch_source expat "https://github.com/libexpat/libexpat/releases/download/R_${EXPAT_VERSION//./_}/expat-${EXPAT_VERSION}.tar.xz"
    fetch_source fontconfig "https://www.freedesktop.org/software/fontconfig/release/fontconfig-${FONTCONFIG_VERSION}.tar.xz"
    fetch_source libass "https://github.com/libass/libass/releases/download/${LIBASS_VERSION}/libass-${LIBASS_VERSION}.tar.xz"
    fetch_source openssl "https://github.com/openssl/openssl/releases/download/openssl-${OPENSSL_VERSION}/openssl-${OPENSSL_VERSION}.tar.gz"
    fetch_source dav1d "https://downloads.videolan.org/pub/videolan/dav1d/${DAV1D_VERSION}/dav1d-${DAV1D_VERSION}.tar.xz"
    fetch_source lame "https://downloads.sourceforge.net/project/lame/lame/${LAME_VERSION}/lame-${LAME_VERSION}.tar.gz"
    fetch_source opus "https://downloads.xiph.org/releases/opus/opus-${OPUS_VERSION}.tar.gz"
    fetch_source ffmpeg "https://github.com/jellyfin/jellyfin-ffmpeg/archive/refs/tags/v${FFMPEG_VERSION}.tar.gz"

    for abi in $(case "$ANDROID_ABI" in universal) echo "arm64-v8a x86_64" ;; *) echo "$ANDROID_ABI" ;; esac); do
        if ! ffmpeg_is_current "$abi"; then
            build_native_dependencies "$abi"
        fi
    done
fi

if [[ "${NATIVE_ONLY:-false}" == "true" ]]; then
    log "Done. FFmpeg output: $FFMPEG_OUT"
    exit 0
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
