#!/usr/bin/env bash
# Builds libyaparr_deepfilter.so for Linux (x64, arm64) and Android (arm64, x64), see README.md here, into src/Yaparr.Voice.DeepFilter/native/<runtime>/.
#   build.sh ANDROID_NDK_DIR [RUNTIME...]     (all four when none is named; to run several at once, give each a CARGO_TARGET_DIR of its own)
# Needs Rust with the targets below, gcc and gcc-aarch64-linux-gnu.
set -euo pipefail
[ $# -ge 1 ] || { echo "usage: build.sh ANDROID_NDK_DIR [RUNTIME...]" >&2; exit 1; }
ndk=$1/toolchains/llvm/prebuilt/linux-x86_64/bin
shift
wanted=" ${*:-linux-x64 linux-arm64 android-arm64 android-x64} "
here=$(cd "$(dirname "$0")" && pwd)
out=$here/../../src/Yaparr.Voice.DeepFilter/native
export CARGO_TARGET_DIR=${CARGO_TARGET_DIR:-/tmp/yaparr-deepfilter}
cargo_home=${CARGO_HOME:-$HOME/.cargo}
# The folders of the computer it is built on stay out of the libraries. Android 15 and newer can use 16 KB pages, which a library must be aligned for.
paths="--remap-path-prefix=$cargo_home=cargo --remap-path-prefix=$(rustc --print sysroot)=rust --remap-path-prefix=$here=deepfilter --remap-path-prefix=$CARGO_TARGET_DIR=target"

build() { # runtime, Rust target, linker, more flags
  [[ $wanted == *" $1 "* ]] || return 0
  local triple=${2//-/_}
  export "CC_$triple=$3" "CARGO_TARGET_$(echo "$triple" | tr a-z A-Z)_LINKER=$3"
  [ -z "${4:-}" ] || export "AR_$triple=$ndk/llvm-ar"
  (cd "$here" && RUSTFLAGS="$paths ${4:-}" cargo build --release --locked --target "$2")
  mkdir -p "$out/$1"
  cp "$CARGO_TARGET_DIR/$2/release/libyaparr_deepfilter.so" "$out/$1/"
  echo "Built $out/$1/libyaparr_deepfilter.so"
}

build linux-x64 x86_64-unknown-linux-gnu gcc
build linux-arm64 aarch64-unknown-linux-gnu aarch64-linux-gnu-gcc
build android-arm64 aarch64-linux-android "$ndk/aarch64-linux-android24-clang" "-C link-arg=-Wl,-z,max-page-size=16384"
build android-x64 x86_64-linux-android "$ndk/x86_64-linux-android24-clang" "-C link-arg=-Wl,-z,max-page-size=16384"
