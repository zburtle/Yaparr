param(
    [string]$Version,
    [string]$Runtime = 'win-x64',
    [string]$Repository = $env:GITHUB_REPOSITORY
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'apps\Yaparr.Desktop\Yaparr.Desktop.csproj'
$out = Join-Path $root 'artifacts'
$publish = Join-Path $out 'publish'

if (-not $Version) { $Version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
if (-not $Version) { throw 'No version given and none found in the project file.' }
Write-Host "Building Yaparr $Version ($Runtime)"

Push-Location $root
try {
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    dotnet publish $project -c Release -r $Runtime --self-contained true -p:Version=$Version -p:UpdateRepository=$Repository -o $publish
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }

    # What the native packages ship next to their libraries and nothing at run time uses: the symbol files of SkiaSharp and HarfBuzz (about 100 MB) and
    # ONNX Runtime's import libraries (about 20 MB). The symbols of our own assemblies stay, for the line numbers in a crash report.
    Get-ChildItem $publish -Recurse -File | Where-Object { $_.Name -match '^(lib|onnxruntime).*\.pdb$' -or $_.Extension -eq '.lib' } | Remove-Item

    # Bundle FFmpeg's libraries that screen sharing is tested with, next to the app where FfmpegLibraries looks first. The pin (URL and hash)
    # lives in FfmpegPackage.Default; the demo tool downloads it through the same code the app uses and refuses a file that differs.
    $download = Join-Path $out 'ffmpeg-download'
    if (Test-Path $download) { Remove-Item $download -Recurse -Force }
    dotnet run --project (Join-Path $root 'tools\Yaparr.ScreenDemo') -c Release -- --install-ffmpeg $download
    if ($LASTEXITCODE) { throw 'could not download the pinned FFmpeg' }
    $ffmpegDir = Get-ChildItem $download -Directory | Where-Object { Get-ChildItem (Join-Path $_.FullName 'avcodec-*.dll') -ErrorAction SilentlyContinue } | Select-Object -First 1
    if (-not $ffmpegDir) { throw 'the pinned FFmpeg libraries were not installed' }
    Copy-Item $ffmpegDir.FullName (Join-Path $publish 'ffmpeg') -Recurse

    dotnet tool restore | Out-Null
    $wixVersion = '5.0.2'
    foreach ($ext in 'WixToolset.UI.wixext', 'WixToolset.Util.wixext') {
        dotnet wix extension add "$ext/$wixVersion" | Out-Null
        if ($LASTEXITCODE) { throw "could not add WiX extension $ext" }
    }
    $msi = Join-Path $out "Yaparr-$Version-$($Runtime -replace '^win-','')."
    $msi = $msi + 'msi'
    dotnet wix build (Join-Path $PSScriptRoot 'Package.wxs') -arch x64 -d Version=$Version -d PublishDir=$publish -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext -o $msi
    if ($LASTEXITCODE) { throw 'wix build failed' }

    Write-Host ("Created {0} ({1:N1} MB)" -f $msi, ((Get-Item $msi).Length / 1MB))

    # The same app as a Velopack release, which updates itself in place (docs/installer-and-updates.md): an installer that needs no clicks, the full
    # package an installed copy updates from, and Velopack's list of the release's packages. The id is not "Yaparr": Velopack's uninstall deletes
    # %LocalAppData%\<id> whole, and %LocalAppData%\Yaparr holds the person's chats and identity. Only the Start menu gets a shortcut, as with the
    # MSI. No delta packages yet: every update is the full package, checked against the signed manifest like the MSI.
    $arch = $Runtime -replace '^win-',''
    $velopack = Join-Path $out 'velopack'
    if (Test-Path $velopack) { Remove-Item $velopack -Recurse -Force }
    dotnet vpk pack --packId Yaparr.Desktop --packVersion $Version --packDir $publish --mainExe Yaparr.Desktop.exe --runtime $Runtime `
        --packTitle Yaparr --packAuthors Yaparr --icon (Join-Path $root 'assets\logo\yaparr.ico') --shortcuts StartMenuRoot --delta None --outputDir $velopack
    if ($LASTEXITCODE) { throw 'vpk pack failed' }
    # Named like the MSI. The package and the list keep Velopack's names, which the list refers to.
    $setup = Join-Path $out "Yaparr-$Version-$arch-setup.exe"
    Move-Item (Join-Path $velopack 'Yaparr.Desktop-win-Setup.exe') $setup
    $package = Join-Path $out "Yaparr.Desktop-$Version-full.nupkg"
    Move-Item (Join-Path $velopack "Yaparr.Desktop-$Version-full.nupkg") $package
    Move-Item (Join-Path $velopack 'releases.win.json') (Join-Path $out 'releases.win.json')
    foreach ($file in $setup, $package) { Write-Host ("Created {0} ({1:N1} MB)" -f $file, ((Get-Item $file).Length / 1MB)) }
}
finally { Pop-Location }
