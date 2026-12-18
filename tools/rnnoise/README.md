# RNNoise libraries

The RNNoise libraries in `src/Yaparr.Voice.Rnnoise/native/` are built here from the RNNoise 0.2 release, with its model compiled in:

- Source: `rnnoise-0.2.tar.gz` from https://github.com/xiph/rnnoise/releases/tag/v0.2
  (SHA-256 `90fce4b00b9ff24c08dbfe31b82ffd43bae383d85c5535676d28b0a2b11c0d37`). The release carries the model (`src/rnnoise_data.c`), so nothing
  else is downloaded.
- License: BSD-3-Clause (the release's `COPYING`; see `THIRD-PARTY-NOTICES.txt`).

| Runtime | File | Built with |
|---|---|---|
| win-x64 | `rnnoise.dll` | `build-windows.cmd`, Visual Studio 2022's compiler (x64 Native Tools prompt) |
| linux-x64 | `librnnoise.so` | `build.sh`, gcc 13 on Ubuntu 24.04 (needs glibc 2.14 or newer) |
| linux-arm64 | `librnnoise.so` | `build.sh`, `gcc-aarch64-linux-gnu` (needs glibc 2.17 or newer) |
| osx-arm64, osx-x64 | `librnnoise.dylib` | `build-macos.sh` with the Xcode command line tools' clang, for macOS 12 and up (the `RNNoise for macOS` workflow builds them on a Mac runner), ad hoc signed |
| android-arm64, android-x64 | `librnnoise.so` | `build.sh` with the Android NDK r27c, for Android 7.0 (API 24) and up, aligned for 16 KB pages |

On x64 the libraries carry SSE4.1 and AVX2 versions of the network and pick one when they start, as the release's own build does with
`--enable-x86-rtcd`; arm64 uses NEON.

To build them again:

```
tar xzf rnnoise-0.2.tar.gz
tools/rnnoise/build.sh path/to/rnnoise-0.2 path/to/android-ndk-r27c      # on Linux or WSL
tools\rnnoise\build-windows.cmd path\to\rnnoise-0.2                       # in an x64 Native Tools Command Prompt
tools/rnnoise/build-macos.sh path/to/rnnoise-0.2                          # on a Mac
```

The release leaves out two small headers that come from Opus (`opus_defines.h`, which the x86 code includes, and `os_support.h`, which the arm code
includes); the scripts write the one line of each that RNNoise uses. Only the four functions Yaparr calls are needed (`rnnoise_create`,
`rnnoise_destroy`, `rnnoise_process_frame`, `rnnoise_get_frame_size`), but the libraries export RNNoise's whole API.
