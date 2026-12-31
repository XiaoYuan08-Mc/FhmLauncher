param(
    [ValidateSet("arm64", "x64", "both")]
    [string]$Arch = "arm64",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root "src\FhmMac\FhmMac.csproj"
$artifacts = Join-Path $root "artifacts"
$publishBase = Join-Path $artifacts "publish"
$bundleBase = Join-Path $artifacts "bundle"

function Build-One([string]$arch) {
    $rid = "osx-$arch"
    $pub = Join-Path $publishBase $rid
    $app = Join-Path $bundleBase "$rid\FhmLauncher.app"
    $macos = Join-Path $app "Contents\MacOS"
    $resources = Join-Path $app "Contents\Resources"

    if (-not $SkipPublish) {
        Write-Host "publish $rid ..."
        dotnet publish $csproj -c Release -r $rid --self-contained true `
            -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false `
            -o $pub --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $rid" }
    }

    if (-not (Test-Path (Join-Path $pub "FhmMac"))) { throw "missing executable: $pub\FhmMac" }

    if (Test-Path $app) { Remove-Item $app -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $macos, $resources | Out-Null

    Copy-Item (Join-Path $pub "*") $macos -Recurse -Force
    Copy-Item (Join-Path $PSScriptRoot "Info.plist") (Join-Path $app "Contents\Info.plist") -Force
    Copy-Item (Join-Path $PSScriptRoot "AppIcon.icns") (Join-Path $resources "AppIcon.icns") -Force
    [System.IO.File]::WriteAllText((Join-Path $app "Contents\PkgInfo"), "APPL????", [System.Text.Encoding]::ASCII)

    # 在 macOS 上构建时顺手做 ad-hoc 签名；Windows 交叉构建则跳过。
    if ($IsMacOS -and (Get-Command codesign -ErrorAction SilentlyContinue)) {
        & codesign --force --deep --sign - $app
        if ($LASTEXITCODE -ne 0) { Write-Warning "codesign failed; bundle left unsigned" }
    }

    $zip = Join-Path $artifacts "FhmLauncher-macOS-$arch.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    python (Join-Path $PSScriptRoot "zip-macos.py") $app $zip | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "zip failed: $zip" }
    $size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
    Write-Host "built $zip ($size MB)"
}

$targets = if ($Arch -eq "both") { @("arm64", "x64") } else { @($Arch) }
foreach ($a in $targets) { Build-One $a }
