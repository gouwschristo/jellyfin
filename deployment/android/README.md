# Jellyfin Server for Android

`Jellyfin.Server.Android` embeds the Jellyfin server inside a native Android app. It runs Kestrel on Android 12+ using .NET 11's Android CoreCLR runtime and a foreground service. No root, Termux, or proot is required.

## Included components

- The Jellyfin server and its dependencies from this repository, built for `net11.0` and bundled into the APK.
- Kestrel/ASP.NET Core managed assemblies. .NET does not ship an Android ASP.NET Core runtime pack, so the build packages the managed runtime assemblies and uses Android's native runtime for the rest.
- Jellyfin Web (`v12.4` by default), served from `/web`.
- Static FFmpeg and FFprobe (`8.1.3` by default), built from source with the Android NDK, including x264 and libass/libfontconfig so software transcoding and subtitle burn-in work.
- SkiaSharp, HarfBuzzSharp, SQLite, and PDFium native libraries for `arm64-v8a` and `x86_64`.

## Prerequisites

- .NET 11 SDK with the Android workload: `dotnet workload install android`
- Android SDK and NDK (`ANDROID_HOME` or `ANDROID_SDK_ROOT`; `ANDROID_NDK_HOME` is optional when the NDK is under `$ANDROID_HOME/ndk`)
- JDK 17 or 21
- Node.js and npm (to build Jellyfin Web)
- Build tools: `git`, `make`, `curl`, `tar`, `pkg-config`, `meson`, `ninja`

## Build

```bash
deployment/android/build.sh
```

The script downloads and builds Jellyfin Web and static Android FFmpeg into the gitignored `.android-deps/` directory, then publishes a signed APK:

```text
Jellyfin.Server.Android/bin/Release/net11.0-android/publish/org.jellyfin.server.android-Signed.apk
```

By default, a local signing key is generated at `.android-deps/signing/jellyfin.keystore`. For a release deployment, provide your own key:

```bash
ANDROID_KEYSTORE_PATH=/path/to/release.keystore \
ANDROID_KEYSTORE_PASS=... \
ANDROID_KEY_ALIAS=... \
ANDROID_KEY_PASS=... \
deployment/android/build.sh
```

The build produces an `arm64-v8a` APK by default. Use `ANDROID_ABI=universal` to include `x86_64` for emulators as well, or `ANDROID_ABI=x86_64` for an emulator-only build. The build script compiles x264, FreeType, FriBidi, HarfBuzz, Expat, Fontconfig, libass, and FFmpeg for each selected ABI, so the first build takes several minutes.

Set `JELLYFIN_WEB_VERSION`, `FFMPEG_VERSION`, or `ANDROID_ABI` to override the pinned defaults. Passing extra arguments is forwarded to `dotnet publish`.

## First run

1. Install the APK and open **Jellyfin Server**.
2. Tap **Grant storage access** and enable **All files access**. This lets the server read media under `/storage/emulated/0/...` and attached shared storage.
3. On Android 17 and newer, allow the **Local network access** permission (or tap **Grant local network access**). Without it, SMB shares and LAN playback are blocked by Android.
4. Tap **Battery optimization settings** and allow unrestricted background use so the foreground service keeps running when the screen is off.
5. Tap **Start server**. The server listens on `0.0.0.0:8096` by default; the port can be changed while the server is stopped.
6. Tap **Open web UI** (or use the displayed LAN URL from another device) and complete the Jellyfin setup wizard.
7. Add libraries using device paths such as `/storage/emulated/0/Movies`.

A persistent notification keeps the server in the foreground and provides a **Stop** action. **Stop server** performs a graceful Jellyfin shutdown and database close.

## SMB shares

A native Android app cannot mount CIFS/SMB shares into the global filesystem without root. Instead, the app includes an SMB2/3 gateway:

1. Open **SMB / network shares** and add one or more shares (host, share name, optional domain, username, and password).
2. The app starts a local HTTP gateway on port `8097` (or the next free port) and writes one `.strm` file per media file under its private `smb-library` folder. The URL in each `.strm` uses an unguessable per-install token.
3. In the Jellyfin web UI, add library folders from the directory browser. It starts in **Internal storage** (`/storage/emulated/0`) and also lists **SMB library** (`/data/user/0/org.jellyfin.server.android/files/jellyfin/data/smb-library`) when that folder exists. You can also copy the path from the SMB dialog.
4. Each share is written under `smb-library/<share-id>/<original folder>`. Add one Jellyfin library per media type and point it at the matching folder. For a share named `Media`, for example:
   - **Movies** library → `.../smb-library/<share-id>/Movies`
   - **Shows** library → `.../smb-library/<share-id>/Series` (and `.../smb-library/<share-id>/Anime` as an additional folder)
   - **Music** library → `.../smb-library/<share-id>/Music`

   Use separate library types rather than a mixed-content library, because a `.strm` file is identified as video or audio from the library type. Mixing music and video in one library makes the music entries resolve as videos. Image files in the share (cover art, thumbnails, etc.) are not converted to `.strm` files.
5. Enable real-time monitoring on the Jellyfin library so changes are picked up automatically.

Jellyfin probes the `.strm` URLs through the gateway, so SMB media gets normal media information, thumbnails, and direct-play support with HTTP range requests. Large shares can produce thousands of `.strm` files and take a minute or more to finish scanning; wait for **Scan Media Library** to complete instead of interrupting it. SMB share credentials are stored in the app's private configuration directory (`smb-shares.json`). Adding, removing, or changing shares while the server is running triggers a resync; the gateway restarts with the server. The gateway is reachable from the LAN so remote clients can direct-play SMB media; keep the Jellyfin server on a trusted network.

## Scope and limitations

- Direct play and software transcoding are supported. Subtitle burn-in uses the bundled libass with Android system fonts (`/system/fonts`, `/product/fonts`, `/system_ext/fonts`) and fonts embedded in media files.
- In the Jellyfin Android app, enable **Allow SSA/ASS subtitles in direct play** (avatar menu → **Client Settings** → **Video player**) to prevent ASS subtitle burn-in from forcing a video transcode. Complex ASS styling is reduced to basic styling in that mode.
- Software transcoding is CPU-bound and has no hardware acceleration. High-bitrate 4K HEVC transcodes may not keep up on slower devices; direct play or lower transcode resolution works better.
- Hardware transcoding (MediaCodec/QSV/NVENC/VAAPI) is not available.
- If upgrading an existing installation that scanned media with an older FFmpeg build, refresh library metadata once (e.g. **Refresh metadata → Replace all metadata** on the library/series) so stored codec profile values are re-probed for direct-play matching.
- Plugins can be installed through Jellyfin into the app's private plugin directory. Native plugins that ship Linux-only native libraries will not load.
- Scheduled tasks, remote LAN access, and the Jellyfin web client run normally.
- The build targets Android 12 (API 31) and newer. Release builds default to `arm64-v8a`; `x86_64` can be included for the Android emulator.
- Android may stop foreground services if the user force-stops the app or aggressively restricts background activity. Keep battery optimization unrestricted for reliable 24/7 operation.
