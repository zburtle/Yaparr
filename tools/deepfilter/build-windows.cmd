@echo off
rem Builds yaparr_deepfilter.dll for Windows x64 (see README.md here). Needs Rust (rustup) and Visual Studio's C++ build tools.
rem The C runtime goes into the library, and the folders of the computer it is built on stay out of it.
setlocal
cd /d "%~dp0"
if "%CARGO_HOME%"=="" set CARGO_HOME=%USERPROFILE%\.cargo
for /f "delims=" %%i in ('rustc --print sysroot') do set SYSROOT=%%i
if "%CARGO_TARGET_DIR%"=="" set CARGO_TARGET_DIR=%TEMP%\yaparr-deepfilter
set OUT=%~dp0..\..\src\Yaparr.Voice.DeepFilter\native\win-x64
set RUSTFLAGS=-C target-feature=+crt-static --remap-path-prefix=%CARGO_HOME%=cargo --remap-path-prefix=%SYSROOT%=rust --remap-path-prefix=%~dp0=deepfilter\ --remap-path-prefix=%CARGO_TARGET_DIR%=target
cargo build --release --locked --target x86_64-pc-windows-msvc || exit /b 1
if not exist "%OUT%" mkdir "%OUT%"
copy /y "%CARGO_TARGET_DIR%\x86_64-pc-windows-msvc\release\yaparr_deepfilter.dll" "%OUT%\" >nul || exit /b 1
echo Built %OUT%\yaparr_deepfilter.dll
