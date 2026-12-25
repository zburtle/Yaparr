# DeepFilterNet3 libraries

"Advanced noise suppression" is DeepFilterNet3 (https://github.com/Rikorose/DeepFilterNet, MIT or Apache 2.0, the model included). Two parts go into the apps:

- **The model**, `src/Yaparr.Voice.DeepFilter/model/DeepFilterNet3_ll_onnx.tar.gz`: the low-delay one, as it is in DeepFilterNet's repository at commit
  `7b14b895fe7fc42cab72b4a4c1e49c982bd6404b` (`models/`; SHA-256 `5998e58e8ba0e09bb76986ef97b84afa065a571ef282d4a1222f341e3251cf3a`). It goes next
  to the program, and among the assets of the Android app.
- **A native library** per system, in `src/Yaparr.Voice.DeepFilter/native/`, from the small Rust package here. It puts four C functions in front of DeepFilterNet at that
  same commit. DeepFilterNet's own C interface is not used because it ends the program when a model cannot be read. `Cargo.lock` fixes every package it is built from.

| Runtime | Built with |
|---|---|
| win-x64 | `build-windows.cmd`: Rust and Visual Studio's C++ build tools |
| linux-x64, linux-arm64, android-arm64, android-x64 | `build.sh ANDROID_NDK_DIR` on Linux or WSL: Rust with those targets, `gcc`, `gcc-aarch64-linux-gnu` and the Android NDK (r27c) |

There is none for macOS and iOS yet. Where there is no library, the setting is not offered (greyed out on the computer, left out on the phone) and RNNoise is used.

An update of `Cargo.lock` does nothing for the apps until the libraries are built again, so do not merge one (from Dependabot, say) without that.

The `tract` packages stay at 0.21.4: from 0.21.7 they need a version of `ndarray` that DeepFilterNet does not compile with. What was fixed in them since
(GHSA-h668-6x6g-f8r5, GHSA-x5mv-8wgw-29hg) takes a harmful model, and the apps read only the one that comes with them.

After changing a package version, run `python notices.py`, which writes `THIRD-PARTY-NOTICES-DeepFilterNet.txt`.
