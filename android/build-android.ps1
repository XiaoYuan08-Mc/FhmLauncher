# 构建安卓启动器。工程在中文路径下会让 CMake/ninja 找不到 jni 目录，
# 这里自动挂一个英文盘符再构建；JDK 25 不被 Gradle 8.14 接受，默认切 JDK 21
# （装在别处时用 FHM_JDK21 指定）。
param(
    [ValidateSet("debug", "release")]
    [string]$Variant = "debug",
    [ValidateSet("arm", "arm64", "x86", "x86_64", "all")]
    [string]$Arch = "arm64",
    [switch]$Checkstyle
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$drive = "X:"

$jdk21 = if ($env:FHM_JDK21) { $env:FHM_JDK21 } else { "C:\Program Files\Java\jdk-21" }
if (Test-Path $jdk21) {
    $env:JAVA_HOME = $jdk21
    $env:Path = "$jdk21\bin;$env:Path"
}

if (Test-Path "$drive\") { subst $drive /D | Out-Null }
subst $drive $root
try {
    Push-Location "$drive\"
    $task = if ($Variant -eq "release") { ":FCL:assembleRelease" } else { ":FCL:assembleFordebug" }
    & .\gradlew.bat $task "-Darch=$Arch" --console=plain
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if ($Checkstyle) {
        & .\gradlew.bat ":FCL:checkstyle" --console=plain
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
} finally {
    Pop-Location
    subst $drive /D | Out-Null
}
