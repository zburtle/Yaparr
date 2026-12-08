@echo off
rem Builds rnnoise.dll for Windows x64 from the RNNoise release (see README.md here) with Visual Studio's compiler.
rem Run from a "x64 Native Tools Command Prompt" (or after vcvars64.bat):  build-windows.cmd C:\path\to\rnnoise-0.2
setlocal
if "%~1"=="" (echo usage: build-windows.cmd RNNOISE_SOURCE_DIR & exit /b 1)
set SRC=%~1\src
set OUT=%~dp0..\..\src\Yaparr.Voice.Rnnoise\native\win-x64
set OBJ=%TEMP%\rnnoise-obj
if exist "%OBJ%" rmdir /s /q "%OBJ%"
mkdir "%OBJ%" || exit /b 1
if not exist "%OUT%" mkdir "%OUT%"

rem The same defines the release's own build uses, with the x86 run-time choice of SSE4.1 or AVX2 code. MSVC does not say which SSE it
rem may use, so that is said here (every x64 processor has SSE2; SSE4.1 only in the file that is chosen when the processor has it).
set DEFS=/DRNNOISE_BUILD /DDLL_EXPORT /DWIN32 /DRNN_ENABLE_X86_RTCD /DNDEBUG /DOPUS_X86_MAY_HAVE_SSE /DOPUS_X86_MAY_HAVE_SSE2
rem The x86 code includes opus_defines.h (from Opus, not shipped with RNNoise) only for OPUS_GNUC_PREREQ, which means nothing to MSVC.
> "%OBJ%\opus_defines.h" echo #define OPUS_GNUC_PREREQ(major, minor) 0
set INC=/I"%~1\include" /I"%SRC%" /I"%OBJ%"
set FLAGS=/nologo /O2 /fp:fast /MT /c %DEFS% %INC% /Fo"%OBJ%\\"

cl %FLAGS% "%SRC%\denoise.c" "%SRC%\rnn.c" "%SRC%\pitch.c" "%SRC%\kiss_fft.c" "%SRC%\celt_lpc.c" "%SRC%\nnet.c" "%SRC%\nnet_default.c" "%SRC%\parse_lpcnet_weights.c" "%SRC%\rnnoise_data.c" "%SRC%\rnnoise_tables.c" "%SRC%\x86\x86_dnn_map.c" "%SRC%\x86\x86cpu.c" || exit /b 1
cl %FLAGS% /DOPUS_X86_MAY_HAVE_SSE4_1 "%SRC%\x86\nnet_sse4_1.c" || exit /b 1
cl %FLAGS% /arch:AVX2 "%SRC%\x86\nnet_avx2.c" || exit /b 1
link /nologo /DLL /OUT:"%OUT%\rnnoise.dll" "%OBJ%\*.obj" || exit /b 1
del "%OUT%\rnnoise.lib" "%OUT%\rnnoise.exp" 2>nul
echo Built %OUT%\rnnoise.dll
