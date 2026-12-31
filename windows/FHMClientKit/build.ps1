# 构建 FHMClientKit（不用 Gradle/Maven，直接拿服务端自带的 paper-api 与 libraries 当 classpath）
#
#   .\build.ps1 -ServerDir "D:\server" -JdkHome "C:\Program Files\Java\jdk-25"
#
# 也可以先设环境变量 FHM_SERVER_DIR / JAVA_HOME 再直接跑 .\build.ps1。
param(
    [string]$ServerDir = $env:FHM_SERVER_DIR,
    [string]$JdkHome = $env:JAVA_HOME
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $ServerDir -or -not (Test-Path (Join-Path $ServerDir 'libraries'))) {
    throw '请用 -ServerDir 或 FHM_SERVER_DIR 指定服务端目录（里面要有 libraries 和 paper-api）'
}

$libs = Get-ChildItem (Join-Path $ServerDir 'libraries') -Recurse -Filter *.jar | ForEach-Object { $_.FullName }
$api  = $libs | Where-Object { $_ -match 'paper-api-[\d.]+.*\.jar$' } | Select-Object -First 1
if (-not $api) { throw "在 $ServerDir\libraries 里找不到 paper-api" }
$cp = (($libs + $api) -join ';')

$bin   = if ($JdkHome) { Join-Path $JdkHome 'bin' } else { '' }
$javac = if ($bin) { Join-Path $bin 'javac.exe' } else { 'javac.exe' }
$jar   = if ($bin) { Join-Path $bin 'jar.exe' } else { 'jar.exe' }

$classes = Join-Path $root 'build\classes'
if (Test-Path $classes) { Remove-Item $classes -Recurse -Force }
New-Item -ItemType Directory -Path $classes -Force | Out-Null

$sources = Get-ChildItem (Join-Path $root 'src\main\java') -Recurse -Filter *.java | ForEach-Object { $_.FullName }

& $javac -encoding UTF-8 --release 25 -cp $cp -d $classes $sources
if ($LASTEXITCODE -ne 0) { throw 'javac 失败' }

Copy-Item (Join-Path $root 'src\main\resources\*') $classes -Recurse -Force

$jarPath = Join-Path $root 'build\FHMClientKit-1.3.0.jar'
if (Test-Path $jarPath) { Remove-Item $jarPath -Force }
& $jar --create --file $jarPath -C $classes .
if ($LASTEXITCODE -ne 0) { throw 'jar 打包失败' }

Write-Output "构建完成: $jarPath"
