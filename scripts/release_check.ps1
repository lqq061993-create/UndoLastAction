param(
    [string]$GameInstallDir = "D:\Steam\steamapps\common\Cities Skylines II",
    [switch]$SkipUiBuild
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $repoRoot "dist"
$uiDir = Join-Path $repoRoot "ui"
$uiStage = Join-Path $distDir "_ui_stage"
$dllPath = Join-Path $distDir "UndoLastAction.dll"
$verificationPath = Join-Path $repoRoot "verification.json"
$modJsonPath = Join-Path $repoRoot "mod.json"

Write-Host "=== UndoLastAction Release Gate ===" -ForegroundColor Cyan
Write-Host "Repo: $repoRoot"
Write-Host "Game: $GameInstallDir"

# 1. C# build
Write-Host "`n[1/5] Building C# mod assembly..." -ForegroundColor Yellow
& pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot "build.ps1") -GameInstallDir $GameInstallDir
if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed with exit code $LASTEXITCODE" }
if (-not (Test-Path $dllPath)) { throw "Built DLL not found at $dllPath" }

# 2. React UI build
if (-not $SkipUiBuild) {
    Write-Host "`n[2/5] Building React HUD bundle..." -ForegroundColor Yellow
    $prevUserData = $env:CSII_USERDATAPATH
    try {
        $env:CSII_USERDATAPATH = $uiStage
        Push-Location $uiDir
        npm run build
        if ($LASTEXITCODE -ne 0) { throw "UI npm run build failed with exit code $LASTEXITCODE" }
    }
    finally {
        Pop-Location
        if ($null -eq $prevUserData) {
            Remove-Item Env:\CSII_USERDATAPATH -ErrorAction SilentlyContinue
        } else {
            $env:CSII_USERDATAPATH = $prevUserData
        }
    }

    $mjs = Get-ChildItem -Path $uiStage -Recurse -Filter "UndoLastAction.mjs" -ErrorAction SilentlyContinue | Select-Object -First 1
    $css = Get-ChildItem -Path $uiStage -Recurse -Filter "UndoLastAction.css" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $mjs -or -not $css) {
        throw "UI build succeeded but UndoLastAction.mjs or UndoLastAction.css was not found under $uiStage"
    }
    Write-Host ("UI artifacts OK: {0} ({1:N1} KiB), {2} ({3:N1} KiB)" -f $mjs.Name, ($mjs.Length / 1KB), $css.Name, ($css.Length / 1KB)) -ForegroundColor Green
} else {
    Write-Host "`n[2/5] Skipping React UI build (-SkipUiBuild)." -ForegroundColor DarkGray
}

# 3. Cecil symbol & zero-Harmony verification
Write-Host "`n[3/5] Running Mono.Cecil compatibility & zero-Harmony verification..." -ForegroundColor Yellow
& pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot "tests\verify_cecil.ps1") -GameInstallDir $GameInstallDir
if ($LASTEXITCODE -ne 0) { throw "verify_cecil.ps1 failed with exit code $LASTEXITCODE" }

# 4. Offline PolicyTests + ECS Simulation Harness
Write-Host "`n[4/5] Running PolicyTests and ECS simulation harness..." -ForegroundColor Yellow
& pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot "tests\run_tests.ps1") -GameInstallDir $GameInstallDir
if ($LASTEXITCODE -ne 0) { throw "run_tests.ps1 failed with exit code $LASTEXITCODE" }

# 5. Manifest & Verification Hash Consistency Check
Write-Host "`n[5/5] Verifying mod.json and verification.json hash consistency..." -ForegroundColor Yellow
if (-not (Test-Path $modJsonPath)) { throw "mod.json missing at $modJsonPath" }
if (-not (Test-Path $verificationPath)) { throw "verification.json missing at $verificationPath" }

$modJson = Get-Content $modJsonPath -Raw | ConvertFrom-Json
$verJson = Get-Content $verificationPath -Raw | ConvertFrom-Json
$actualHash = (Get-FileHash -Path $dllPath -Algorithm SHA256).Hash.ToUpperInvariant()

if ([string]::IsNullOrWhiteSpace($modJson.id) -or [string]::IsNullOrWhiteSpace($modJson.version)) {
    throw "mod.json is missing required id or version fields."
}
$assembly = [Reflection.AssemblyName]::GetAssemblyName($dllPath)
if ($assembly.Name -cne $modJson.id -or $assembly.Version.ToString(3) -cne $modJson.version) {
    throw "DLL identity $($assembly.FullName) does not match mod.json."
}
if ($verJson.ModHash -ne $actualHash) {
    throw "Hash mismatch! verification.json ModHash=$($verJson.ModHash) != actual DLL SHA256=$actualHash"
}
if ($verJson.UnresolvedReferences -ne 0) {
    throw "verification.json UnresolvedReferences is '$($verJson.UnresolvedReferences)' (expected 0)."
}
foreach ($groupName in @("ActionCapture", "ReverseDelete", "UndoRebuild", "UIAccess")) {
    $group = $verJson.Groups.$groupName
    if ($null -eq $group -or $group.Tier -ne "Verified" -or $group.Missing.Count -ne 0) {
        throw "verification.json group '$groupName' is not Verified (Tier=$($group.Tier), Missing=$($group.Missing -join ', '))."
    }
}

Write-Host "`n=== RELEASE GATE PASSED ===" -ForegroundColor Green
Write-Host "Mod: $($modJson.id) v$($modJson.version)"
Write-Host "Game: $($verJson.GameVersion) MVID $($verJson.GameMvid) (All 4 groups Verified, $($verJson.ResolvedMemberReferences) member refs / $($verJson.ResolvedTypeReferences) type refs)"
Write-Host "DLL SHA256: $actualHash"
