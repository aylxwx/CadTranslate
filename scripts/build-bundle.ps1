param(
    [string]$Configuration = "Release",
    [string]$AutoCAD2025Dir = "C:\Program Files\Autodesk\AutoCAD 2025",
    [string]$AutoCAD2018Dir = "C:\Program Files\Autodesk\AutoCAD 2018",
    [switch]$SkipTests,
    [switch]$PackInstaller
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$version = "1.0.0"
Push-Location $root

try {
    $totalSteps = if ($PackInstaller) { 5 } else { 4 }

    if (-not $SkipTests) {
        Write-Host "==> [1/$totalSteps] Running unit tests..." -ForegroundColor Cyan
        dotnet test .\tests\CadTranslate.Tests\CadTranslate.Tests.csproj -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) { throw "Unit tests failed." }
    }

    Write-Host "==> [2/$totalSteps] Building AutoCAD 2025-2026 target (net8.0-windows)..." -ForegroundColor Cyan
    dotnet build .\CadTranslate.csproj -c $Configuration -p:AutoCADInstallDir="$AutoCAD2025Dir" --nologo
    if ($LASTEXITCODE -ne 0) { throw "AutoCAD 2025 build failed." }

    Write-Host "==> [3/$totalSteps] Building AutoCAD 2018-2024 Legacy target (net462 / AutoCAD 2018 API)..." -ForegroundColor Cyan
    dotnet build .\Legacy\CadTranslate.Legacy.csproj -c $Configuration -p:AutoCAD2018InstallDir="$AutoCAD2018Dir" --nologo
    if ($LASTEXITCODE -ne 0) { throw "AutoCAD Legacy build failed." }

    Write-Host "==> [4/$totalSteps] Syncing Bundle\CadTranslate.bundle..." -ForegroundColor Cyan
    $bundleRoot = Join-Path $root "Bundle\CadTranslate.bundle"
    $bundle2025 = Join-Path $bundleRoot "Contents\Windows\2025"
    $bundleLegacy = Join-Path $bundleRoot "Contents\Windows\Legacy"
    New-Item -ItemType Directory -Force -Path $bundle2025, $bundleLegacy | Out-Null

    Get-ChildItem $bundle2025 -File | Remove-Item -Force
    Get-ChildItem $bundleLegacy -File | Remove-Item -Force

    $out2025 = Join-Path $root "bin\$Configuration\net8.0-windows"
    foreach ($file in @("CadTranslate.dll", "CadTranslate.deps.json", "glossary.default.json", "glossary.sample.json", "settings.template.json")) {
        $src = Join-Path $out2025 $file
        if (Test-Path $src) { Copy-Item $src $bundle2025 -Force }
    }

    $outLegacy = Join-Path $root "Legacy\bin\$Configuration\net462"
    $excludedHostDlls = @("acmgd.dll", "acdbmgd.dll", "accoremgd.dll", "adwindows.dll", "acwindows.dll", "accui.dll", "acdx.dll", "acmr.dll", "acseamless.dll", "actcmgd.dll", "aduimgd.dll", "aduipalettes.dll", "acdbmgdbrep.dll")
    Get-ChildItem $outLegacy -File | Where-Object {
        $_.Extension -in @(".dll", ".json") -and
        $_.Name -notlike "*.pdb" -and
        ($excludedHostDlls -notcontains $_.Name.ToLowerInvariant())
    } | ForEach-Object {
        Copy-Item $_.FullName $bundleLegacy -Force
    }

    if ($PackInstaller) {
        Write-Host "==> [5/$totalSteps] Packaging standalone installer EXE..." -ForegroundColor Cyan
        Add-Type -AssemblyName System.IO.Compression.FileSystem

        $installerObj = Join-Path $root "Installer\obj"
        New-Item -ItemType Directory -Force -Path $installerObj | Out-Null
        $bundleZip = Join-Path $installerObj "CadTranslate.bundle.zip"
        if (Test-Path $bundleZip) { Remove-Item $bundleZip -Force }

        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $bundleRoot,
            $bundleZip,
            [System.IO.Compression.CompressionLevel]::Optimal,
            $true)

        dotnet build .\Installer\CadTranslate.Installer.csproj -c $Configuration -p:BundleZipPath="$bundleZip" --nologo
        if ($LASTEXITCODE -ne 0) { throw "Installer build failed." }

        $distDir = Join-Path $root "dist"
        New-Item -ItemType Directory -Force -Path $distDir | Out-Null
        $builtExe = Join-Path $root "Installer\bin\$Configuration\net45\TongYuan-CAD-Translate-Setup-$version.exe"
        $targetExe = Join-Path $distDir "TongYuan-CAD-Translate-Setup-$version.exe"
        Copy-Item $builtExe $targetExe -Force

        $sizeKB = [Math]::Round((Get-Item $targetExe).Length / 1KB, 1)
        Write-Host "==> Installer ready: $targetExe ($sizeKB KB)" -ForegroundColor Green
    }
    else {
        Write-Host "==> Done! Bundle ready at: $bundleRoot" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
