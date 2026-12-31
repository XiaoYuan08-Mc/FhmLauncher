import os
import stat
import sys
import time
import zipfile


def main(src: str, dst: str) -> None:
    src = os.path.abspath(src)
    if not os.path.isdir(src):
        raise SystemExit(f"not a directory: {src}")
    root_name = os.path.basename(src)
    base = os.path.dirname(src)
    now = time.localtime()[:6]
    count = 0
    with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for dirpath, dirnames, filenames in os.walk(src):
            dirnames.sort()
            rel_dir = os.path.relpath(dirpath, base).replace("\\", "/")
            if rel_dir != root_name:
                info = zipfile.ZipInfo(rel_dir + "/", now)
                info.create_system = 3
                info.external_attr = ((stat.S_IFDIR | 0o755) << 16) | 0x10
                info.compress_type = zipfile.ZIP_STORED
                z.writestr(info, b"")
            for name in sorted(filenames):
                full = os.path.join(dirpath, name)
                rel = os.path.relpath(full, base).replace("\\", "/")
                mode = 0o755 if name == "FhmMac" else 0o644
                info = zipfile.ZipInfo(rel, now)
                info.create_system = 3
                info.external_attr = (stat.S_IFREG | mode) << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                with open(full, "rb") as fh:
                    z.writestr(info, fh.read())
                count += 1
    print(f"{count} files -> {dst} ({os.path.getsize(dst) / 1048576:.1f} MB)")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("usage: zip-macos.py <app-dir> <output.zip>")
    main(sys.argv[1], sys.argv[2])
