#!/usr/bin/env bash
# Builds librnnoise.dylib for macOS (Apple silicon and Intel) from the RNNoise release (see README.md here), into
# src/Yaparr.Voice.Rnnoise/native/<runtime>/. Run on a Mac (the clang that comes with the Xcode command line tools builds both):
#   build-macos.sh RNNOISE_SOURCE_DIR [OUTPUT_DIR]
set -euo pipefail

src=$(cd "$1" && pwd)
out=${2:-"$(cd "$(dirname "$0")/../../src/Yaparr.Voice.Rnnoise" && pwd)/native"}
mkdir -p "$out"
out=$(cd "$out" && pwd)

common=(denoise.c rnn.c pitch.c kiss_fft.c celt_lpc.c nnet.c nnet_default.c parse_lpcnet_weights.c rnnoise_data.c rnnoise_tables.c)
# The arm (NEON) code includes os_support.h, from Opus and not shipped with RNNoise, for OPUS_CLEAR alone.
shim=$(mktemp -d)
trap 'rm -rf "${shim:?}"' EXIT
printf '#include <string.h>\n#define OPUS_CLEAR(dst, n) (memset((dst), 0, (n)*sizeof(*(dst))))\n' > "$shim/os_support.h"
printf '#ifndef OPUS_DEFINES_H\n#define OPUS_DEFINES_H\n#endif\n' > "$shim/opus_defines.h"
flags=(-O2 -fPIC -fvisibility=hidden -DRNNOISE_BUILD -DNDEBUG -mmacosx-version-min=12.0 -I"$src/include" -I"$src/src" -I"$shim")

# One library: $1 the runtime, $2 clang's -arch name, $3 "x86" for the run-time choice of SSE4.1 or AVX2 code.
build() {
  local rid=$1 arch=$2 kind=$3
  local obj; obj=$(mktemp -d)
  local defs=(-DNDEBUG)   # never empty: the Mac's bash 3.2 calls an empty array unset
  [ "$kind" = x86 ] && defs=(-DRNN_ENABLE_X86_RTCD -DCPU_INFO_BY_C)
  for f in "${common[@]}"; do clang -arch "$arch" "${flags[@]}" "${defs[@]}" -c "$src/src/$f" -o "$obj/${f%.c}.o"; done
  if [ "$kind" = x86 ]; then
    for f in x86_dnn_map.c x86cpu.c; do clang -arch "$arch" "${flags[@]}" "${defs[@]}" -c "$src/src/x86/$f" -o "$obj/${f%.c}.o"; done
    clang -arch "$arch" "${flags[@]}" "${defs[@]}" -msse4.1 -c "$src/src/x86/nnet_sse4_1.c" -o "$obj/nnet_sse4_1.o"
    clang -arch "$arch" "${flags[@]}" "${defs[@]}" -mavx -mfma -mavx2 -c "$src/src/x86/nnet_avx2.c" -o "$obj/nnet_avx2.o"
  fi
  mkdir -p "$out/$rid"
  clang -arch "$arch" -dynamiclib -mmacosx-version-min=12.0 -o "$out/$rid/librnnoise.dylib" "$obj"/*.o -lm -install_name @rpath/librnnoise.dylib -Wl,-x
  codesign --force --sign - "$out/$rid/librnnoise.dylib"
  rm -rf "${obj:?}"
  echo "Built $out/$rid/librnnoise.dylib"
}

build osx-arm64 arm64 arm
build osx-x64 x86_64 x86
