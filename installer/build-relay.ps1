param(
    [string]$Version = '1.0.0'
)
# Yaparr Relay's Windows installer (docs/headless.md): artifacts\YaparrRelay-<version>-x64.zip, holding the MSI.
# The MSI is zipped, and not named Yaparr-*, on purpose: the desktop app updates itself from a release's .msi (and Yaparr-*-setup.exe), and copies
# already installed would take this one for theirs.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'artifacts'
$publish = Join-Path $out 'relay'

Push-Location $root
try {
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    dotnet publish (Join-Path $root 'apps\Yaparr.Relay\Yaparr.Relay.csproj') -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=none -o $publish
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }

    dotnet tool restore | Out-Null
    $extensions = 'WixToolset.UI.wixext', 'WixToolset.Util.wixext', 'WixToolset.Firewall.wixext'
    foreach ($ext in $extensions) {
        dotnet wix extension add "$ext/5.0.2" | Out-Null
        if ($LASTEXITCODE) { throw "could not add WiX extension $ext" }
    }
    # In a folder of its own: the release takes every .msi directly under artifacts as the desktop app's.
    $msi = Join-Path $out "relay-msi\YaparrRelay-$Version-x64.msi"
    $with = $extensions | ForEach-Object { '-ext'; $_ }
    dotnet wix build (Join-Path $PSScriptRoot 'Relay.wxs') -arch x64 -d Version=$Version -d PublishDir=$publish @with -o $msi
    if ($LASTEXITCODE) { throw 'wix build failed' }

    $zip = Join-Path $out "YaparrRelay-$Version-x64.zip"
    Compress-Archive -Path $msi -DestinationPath $zip -Force
    Write-Host ("Created {0} ({1:N1} MB)" -f $zip, ((Get-Item $zip).Length / 1MB))
}
finally { Pop-Location }
