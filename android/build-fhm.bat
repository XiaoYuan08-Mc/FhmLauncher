@echo off
rem 繁花梦启动器（FCL 定制版）一键构建脚本
rem 用法: build-fhm.bat [arm64|arm|all]   默认 arm64
rem 说明: 项目路径含中文，CMake 在 UTF-8 代码页下写出的 build.ninja
rem       会让 ninja 的 ANSI 调用找不到源文件，因此强制 936 代码页，
rem       并且每次都重建 CMake 缓存（FCL\.cxx），否则增量构建仍会踩到旧缓存。

chcp 936 >nul
setlocal

set ARCH=%1
if "%ARCH%"=="" set ARCH=arm64

set JAVA_HOME=C:\Program Files\Java\jdk-17.0.21.10002-hotspot
set PATH=%JAVA_HOME%\bin;%PATH%

cd /d "%~dp0"

echo === 构建繁花梦启动器 (%ARCH%) ===
if exist "FCL\.cxx" rmdir /s /q "FCL\.cxx"
call gradlew.bat assemblefordebug -Darch=%ARCH% --no-daemon --console=plain
if errorlevel 1 (
    echo.
    echo === 构建失败，清理 CMake 缓存后重试 ===
    if exist "FCL\.cxx" rmdir /s /q "FCL\.cxx"
    call gradlew.bat assemblefordebug -Darch=%ARCH% --no-daemon --console=plain
)

if errorlevel 1 (
    echo.
    echo 构建失败，请查看上方日志。
    exit /b 1
)

echo.
echo 构建完成，产物:
dir /b FCL\build\outputs\apk\fordebug\*.apk
endlocal
