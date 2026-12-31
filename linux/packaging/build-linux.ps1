param(
    [ValidateSet("x64", "arm64", "both")]
    [string]$Arch = "x64",
    [switch]$SkipPublish
)

# 在 Windows 上交叉构建 Linux 包：dotnet publish 出 linux-<arch>，再用 package-linux.py 打成 tar.gz / deb / AppDir。
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root "src\FhmLinux\FhmLinux.csproj"
$artifacts = Join-Path $root "artifacts"

$targets = if ($Arch -eq "both") { @("x64", "arm64") } else { @($Arch) }
foreach ($a in $targets) {
    $rid = "linux-$a"
    $pub = Join-Path $artifacts "publish\$rid"
    if (-not $SkipPublish) {
        Write-Host "publish $rid ..."
        dotnet publish $csproj -c Release -r $rid --self-contained true `
            -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false `
            -o $pub --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $rid" }
    }
    if (-not (Test-Path (Join-Path $pub "FhmLinux"))) { throw "missing executable: $pub\FhmLinux" }

    python (Join-Path $PSScriptRoot "package-linux.py") --publish $pub --arch $a --out $artifacts
    if ($LASTEXITCODE -ne 0) { throw "package failed: $rid" }
}
