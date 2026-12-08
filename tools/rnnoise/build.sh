#!/usr/bin/env bash
# Builds librnnoise.so for Linux (x64, arm64) and Android (arm64, x64) from the RNNoise release (see README.md here), into
# src/Yaparr.Voice.Rnnoise/native/<runtime>/. Run on Linux (WSL works):
#   build.sh RNNOISE_SOURCE_DIR [ANDROID_NDK_DIR]
# Linux arm64 needs gcc-aarch64-linux-gnu; Android needs the NDK (r27c was used), and is skipped without it.
set -euo pipefail

src=$(cd "$1" && pwd)
ndk=${2:-}
out=$(cd "$(dirname "$0")/../../src/Yaparr.Voice.Rnnoise" && pwd)/native

common=(denoise.c rnn.c pitch.c kiss_fft.c celt_lpc.c nnet.c nnet_default.c parse_lpcnet_weights.c rnnoise_data.c rnnoise_tables.c)
# The arm (NEON) code includes os_support.h, from Opus and not shipped with RNNoise, for OPUS_CLEAR alone.
shim=$(mktemp -d)
trap 'rm -rf "$shim"' EXIT
printf '#include <string.h>\n#define OPUS_CLEAR(dst, n) (memset((dst), 0, (n)*sizeof(*(dst))))\n' > "$shim/os_support.h"
flags=(-O2 -fPIC -fvisibility=hidden -DRNNOISE_BUILD -DNDEBUG -I"$src/include" -I"$src/src" -I"$shim")

# One library: $1 the runtime, $2 the compiler, $3 "x86" for the run-time choice of SSE4.1 or AVX2 code, then any extra linker flags.
build() {
  local rid=$1 cc=$2 arch=$3; shift 3
  local obj; obj=$(mktemp -d)
  local defs=()
  [ "$arch" = x86 ] && defs=(-DRNN_ENABLE_X86_RTCD -DCPU_INFO_BY_C)
  for f in "${common[@]}"; do "$cc" "${flags[@]}" "${defs[@]}" -c "$src/src/$f" -o "$obj/${f%.c}.o"; done
  if [ "$arch" = x86 ]; then
    for f in x86_dnn_map.c x86cpu.c; do "$cc" "${flags[@]}" "${defs[@]}" -c "$src/src/x86/$f" -o "$obj/${f%.c}.o"; done
    "$cc" "${flags[@]}" "${defs[@]}" -msse4.1 -c "$src/src/x86/nnet_sse4_1.c" -o "$obj/nnet_sse4_1.o"
    "$cc" "${flags[@]}" "${defs[@]}" -mavx -mfma -mavx2 -c "$src/src/x86/nnet_avx2.c" -o "$obj/nnet_avx2.o"
  fi
  mkdir -p "$out/$rid"
  "$cc" -shared -o "$out/$rid/librnnoise.so" "$obj"/*.o -lm -Wl,-soname,librnnoise.so -Wl,-s "$@"
  rm -rf "$obj"
  echo "Built $out/$rid/librnnoise.so"
}

build linux-x64 gcc x86
if command -v aarch64-linux-gnu-gcc >/dev/null; then build linux-arm64 aarch64-linux-gnu-gcc arm; else echo "No aarch64-linux-gnu-gcc: linux-arm64 skipped"; fi

if [ -n "$ndk" ]; then
  bin="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin"
  # 16 KB pages: Android 15 devices can use them, and Google Play asks for libraries that load on them.
  build android-arm64 "$bin/aarch64-linux-android24-clang" arm -Wl,-z,max-page-size=16384
  build android-x64 "$bin/x86_64-linux-android24-clang" x86 -Wl,-z,max-page-size=16384
else
  echo "No NDK given: Android skipped"
fi
