#!/usr/bin/env python3
"""把 dotnet publish 的 linux 产物打成三种 Linux 发行格式。

  python packaging/package-linux.py --publish artifacts/publish/linux-x64 --arch x64 --out artifacts

产出：
  FhmLauncher-linux-<arch>.tar.gz      便携包，带 install.sh
  fhm-launcher_1.4.0_<debarch>.deb     Debian/Ubuntu 安装包
  appdir/linux-<arch>/AppDir           AppImage 的 AppDir，交给 appimagetool 出 .AppImage
"""
import argparse
import io
import os
import shutil
import stat
import tarfile
import time

VERSION = "1.4.0"
APP = "FhmLinux"
PKG = "fhm-launcher"
ICON = "fhm-launcher.png"
DESKTOP = "fhm-launcher.desktop"


def files_of(src):
    for root, dirs, files in os.walk(src):
        dirs.sort()
        for name in sorted(files):
            full = os.path.join(root, name)
            rel = os.path.relpath(full, src).replace("\\", "/")
            yield full, rel


def add_file(tf, full, arcname, mode=None, mtime=0):
    info = tarfile.TarInfo(arcname)
    info.size = os.path.getsize(full)
    info.mtime = mtime
    info.mode = mode if mode is not None else 0o644
    info.uid = info.gid = 0
    info.uname = info.gname = "root"
    with open(full, "rb") as fh:
        tf.addfile(info, fh)


def add_dir(tf, arcname, mtime=0):
    info = tarfile.TarInfo(arcname)
    info.type = tarfile.DIRTYPE
    info.mode = 0o755
    info.mtime = mtime
    info.uid = info.gid = 0
    info.uname = info.gname = "root"
    tf.addfile(info)


def add_bytes(tf, arcname, data, mode=0o644, mtime=0):
    info = tarfile.TarInfo(arcname)
    info.size = len(data)
    info.mode = mode
    info.mtime = mtime
    info.uid = info.gid = 0
    info.uname = info.gname = "root"
    tf.addfile(info, io.BytesIO(data))


def add_symlink(tf, arcname, target, mtime=0):
    info = tarfile.TarInfo(arcname)
    info.type = tarfile.SYMTYPE
    info.linkname = target
    info.mode = 0o777
    info.mtime = mtime
    info.uid = info.gid = 0
    info.uname = info.gname = "root"
    tf.addfile(info)


def stage_app(publish, stage, with_installer_files, packaging_dir):
    """把 publish 目录 + 桌面文件复制到 stage。"""
    if os.path.isdir(stage):
        shutil.rmtree(stage)
    os.makedirs(stage)
    for full, rel in files_of(publish):
        dst = os.path.join(stage, rel)
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(full, dst)
    if with_installer_files:
        os.makedirs(os.path.join(stage, "share", "applications"), exist_ok=True)
        os.makedirs(os.path.join(stage, "share", "icons", "hicolor", "512x512", "apps"), exist_ok=True)
        shutil.copy2(os.path.join(packaging_dir, DESKTOP), os.path.join(stage, "share", "applications", DESKTOP))
        shutil.copy2(os.path.join(packaging_dir, "AppIcon.png"), os.path.join(stage, "share", "icons", "hicolor", "512x512", "apps", ICON))
        shutil.copy2(os.path.join(packaging_dir, "install.sh"), os.path.join(stage, "install.sh"))
        os.chmod(os.path.join(stage, "install.sh"), 0o755)
        with open(os.path.join(stage, "使用说明.txt"), "w", encoding="utf-8") as fh:
            fh.write(
                "繁花梦启动器 Linux 版 1.4.0\n\n"
                "一、直接运行\n"
                "  ./FhmLinux\n\n"
                "二、安装到菜单（推荐）\n"
                "  ./install.sh            装到 ~/.local/share/fhm-launcher\n"
                "  sudo ./install.sh --system   装到 /opt，全机可用\n\n"
                "三、数据目录\n"
                "  ~/.local/share/FhmLauncher（可用 FHM_DATA_ROOT 覆盖）\n"
                "  日志：~/.local/share/FhmLauncher/launcher/logs\n\n"
                "四、依赖\n"
                "  自包含 .NET 10，不需要另装运行时。需要 libX11、libGL、libfontconfig、libasound2。\n"
                "  Debian/Ubuntu 缺库时：sudo apt install libx11-6 libgl1 libfontconfig1 libasound2\n"
            )


def build_tar(publish, out_dir, arch, packaging_dir):
    stage_root = os.path.join(out_dir, f"FhmLauncher-linux-{arch}")
    stage_app(publish, stage_root, True, packaging_dir)
    dst = os.path.join(out_dir, f"FhmLauncher-linux-{arch}.tar.gz")
    if os.path.exists(dst):
        os.remove(dst)
    now = int(time.time())
    with tarfile.open(dst, "w:gz", compresslevel=6) as tf:
        add_dir(tf, f"FhmLauncher-linux-{arch}", now)
        for full, rel in files_of(stage_root):
            mode = 0o755 if rel == APP or rel.endswith(".sh") else 0o644
            add_file(tf, full, f"FhmLauncher-linux-{arch}/{rel}", mode, now)
    return dst


def build_deb(publish, out_dir, arch, packaging_dir):
    debarch = "arm64" if arch == "arm64" else "amd64"
    data_root = os.path.join(out_dir, f".deb-data-{arch}")
    if os.path.isdir(data_root):
        shutil.rmtree(data_root)
    app_root = os.path.join(data_root, "opt", PKG)
    os.makedirs(app_root)
    total = 0
    for full, rel in files_of(publish):
        dst = os.path.join(app_root, rel)
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(full, dst)
        total += os.path.getsize(full)

    desktop = os.path.join(data_root, "usr", "share", "applications", DESKTOP)
    icon = os.path.join(data_root, "usr", "share", "icons", "hicolor", "512x512", "apps", ICON)
    os.makedirs(os.path.dirname(desktop))
    os.makedirs(os.path.dirname(icon))
    shutil.copy2(os.path.join(packaging_dir, DESKTOP), desktop)
    shutil.copy2(os.path.join(packaging_dir, "AppIcon.png"), icon)
    os.makedirs(os.path.join(data_root, "usr", "bin"), exist_ok=True)

    now = int(time.time())
    data_tar = io.BytesIO()
    with tarfile.open(fileobj=data_tar, mode="w:gz", compresslevel=6) as tf:
        for root, dirs, files in os.walk(data_root):
            dirs.sort()
            rel_root = os.path.relpath(root, data_root).replace("\\", "/")
            if rel_root != ".":
                add_dir(tf, "./" + rel_root, now)
            for name in sorted(files):
                full = os.path.join(root, name)
                rel = os.path.relpath(full, data_root).replace("\\", "/")
                mode = 0o755 if rel.startswith("opt/") and (name == APP or name.endswith(".so")) else 0o644
                add_file(tf, full, "./" + rel, mode, now)
        add_symlink(tf, f"./usr/bin/{PKG}", f"/opt/{PKG}/{APP}", now)

    control = f"""Package: {PKG}
Version: {VERSION}
Section: games
Priority: optional
Architecture: {debarch}
Maintainer: 繁花梦 <support@mcfhm.cn>
Installed-Size: {max(1, total // 1024)}
Depends: libx11-6, libxext6, libxrandr2, libxi6, libxcursor1, libxinerama1, libice6, libsm6, libfontconfig1, libfreetype6, libgl1, libasound2, libssl3, libicu70 | libicu72 | libicu74 | libicu76
Recommends: openjdk-21-jre-headless | openjdk-17-jre-headless
Homepage: https://ds.mcfhm.cn
Description: 繁花梦 Minecraft 启动器
 繁花梦服务器官方启动器：微软正版登录、自动选路、进服准入、
 整合包下发与 Java 运行时准备。五端（Windows / Android / iOS /
 macOS / Linux）共用同一套账号与封禁策略。
"""
    control_tar = io.BytesIO()
    with tarfile.open(fileobj=control_tar, mode="w:gz", compresslevel=6) as tf:
        add_bytes(tf, "./control", control.encode("utf-8"), 0o644, now)
        postinst = b"""#!/bin/sh
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
exit 0
"""
        add_bytes(tf, "./postinst", postinst, 0o755, now)

    dst = os.path.join(out_dir, f"{PKG}_{VERSION}_{debarch}.deb")
    if os.path.exists(dst):
        os.remove(dst)
    with open(dst, "wb") as fh:
        fh.write(b"!<arch>\n")
        for name, blob in (("debian-binary", b"2.0\n"),
                           ("control.tar.gz", control_tar.getvalue()),
                           ("data.tar.gz", data_tar.getvalue())):
            header = f"{name:<16}{now:<12}{0:<6}{0:<6}{'100644':<8}{len(blob):<10}`\n".encode("ascii")
            fh.write(header)
            fh.write(blob)
            if len(blob) % 2:
                fh.write(b"\n")
    shutil.rmtree(data_root, ignore_errors=True)
    return dst


def build_appdir(publish, out_dir, arch, packaging_dir):
    appdir = os.path.join(out_dir, "appdir", f"linux-{arch}", "AppDir")
    if os.path.isdir(appdir):
        shutil.rmtree(appdir)
    os.makedirs(appdir)
    shutil.copy2(os.path.join(packaging_dir, "AppRun"), os.path.join(appdir, "AppRun"))
    os.chmod(os.path.join(appdir, "AppRun"), 0o755)
    shutil.copy2(os.path.join(packaging_dir, DESKTOP), os.path.join(appdir, DESKTOP))
    shutil.copy2(os.path.join(packaging_dir, "AppIcon.png"), os.path.join(appdir, ICON))
    os.makedirs(os.path.join(appdir, "usr", "bin"))
    for full, rel in files_of(publish):
        dst = os.path.join(appdir, "usr", "bin", rel)
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(full, dst)
        if rel == APP or rel.endswith(".so"):
            os.chmod(dst, 0o755)
    usr_share_desktop = os.path.join(appdir, "usr", "share", "applications")
    usr_share_icon = os.path.join(appdir, "usr", "share", "icons", "hicolor", "512x512", "apps")
    os.makedirs(usr_share_desktop)
    os.makedirs(usr_share_icon)
    shutil.copy2(os.path.join(packaging_dir, DESKTOP), usr_share_desktop)
    shutil.copy2(os.path.join(packaging_dir, "AppIcon.png"), usr_share_icon)
    return appdir


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--publish", required=True)
    ap.add_argument("--arch", required=True, choices=["x64", "arm64"])
    ap.add_argument("--out", required=True)
    ap.add_argument("--packaging", default=os.path.join(os.path.dirname(os.path.abspath(__file__))))
    args = ap.parse_args()

    publish = os.path.abspath(args.publish)
    out = os.path.abspath(args.out)
    if not os.path.isfile(os.path.join(publish, APP)):
        raise SystemExit(f"missing executable: {publish}/{APP}")
    os.makedirs(out, exist_ok=True)

    tar_path = build_tar(publish, out, args.arch, args.packaging)
    deb_path = build_deb(publish, out, args.arch, args.packaging)
    appdir = build_appdir(publish, out, args.arch, args.packaging)
    for p in (tar_path, deb_path):
        print(f"{os.path.basename(p)}  {os.path.getsize(p) / 1048576:.1f} MB")
    print("AppDir:", appdir)


if __name__ == "__main__":
    main()
