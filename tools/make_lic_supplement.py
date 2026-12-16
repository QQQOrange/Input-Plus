#!/usr/bin/env python3
"""为已发布版本生成补发许可文本目录 dist/<version>+lic/（不修改原 dist/<version>/）。

内容：
  LICENSE                   仓库根许可全文
  THIRD-PARTY-NOTICES.txt   THIRD-PARTY-NOTICES.md 的副本
  licenses/*.txt            MIT 全文分文件
  sbom.cdx.json             对应版本的 CycloneDX SBOM
  README.txt                补发说明（原版本 exe 与哈希不变）
  SHA256SUMS.txt            本补发目录文件的哈希清单

用法：python tools/make_lic_supplement.py [version]
"""
from __future__ import annotations

import hashlib
import os
import re
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read_version() -> str:
    text = open(os.path.join(ROOT, "src", "InputPlus", "InputPlus.csproj"), encoding="utf-8-sig").read()
    m = re.search(r"<Version>([^<]+)</Version>", text)
    if not m:
        raise SystemExit("csproj 里没有 <Version>")
    return m.group(1).strip()


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def main() -> int:
    version = sys.argv[1] if len(sys.argv) > 1 else read_version()
    base = os.path.join(ROOT, "dist", version)
    if not os.path.isdir(base):
        raise SystemExit(f"缺少已发布目录: {base}")
    out = os.path.join(ROOT, "dist", f"{version}+lic")
    os.makedirs(out, exist_ok=True)
    shutil.copyfile(os.path.join(ROOT, "LICENSE"), os.path.join(out, "LICENSE"))
    shutil.copyfile(os.path.join(ROOT, "THIRD-PARTY-NOTICES.md"), os.path.join(out, "THIRD-PARTY-NOTICES.txt"))
    lic_out = os.path.join(out, "licenses")
    os.makedirs(lic_out, exist_ok=True)
    for name in sorted(os.listdir(os.path.join(ROOT, "licenses"))):
        if name.endswith(".txt"):
            shutil.copyfile(os.path.join(ROOT, "licenses", name), os.path.join(lic_out, name))
    subprocess.run(
        [sys.executable, os.path.join(ROOT, "tools", "gen_sbom.py"),
         "--version", version, "--out", os.path.join(out, "sbom.cdx.json")],
        check=True,
    )
    original_sums = os.path.join(base, "SHA256SUMS.txt")
    original_text = open(original_sums, encoding="utf-8-sig").read().strip() if os.path.exists(original_sums) else "(missing)"
    readme = f"""Input Plus {version}+lic —— 许可文本补发包

本目录只补发 {version} 发行时缺少的许可与第三方声明文本，不包含、也不替换可执行文件。
原发布目录 dist/{version}/（InputPlus.exe、SHA256SUMS.txt、manifest.json、release-notes.md）保持原样，未作任何回填。

原发布哈希（dist/{version}/SHA256SUMS.txt）：
{original_text}

本目录内容：
  LICENSE                    GPL-3.0 全文
  THIRD-PARTY-NOTICES.txt    第三方组件与参考实现声明
  licenses/tantivy-MIT.txt   tantivy（MIT）许可全文
  licenses/liquidDX11-glass-example-MIT.txt  liquidDX11 玻璃示例（MIT）许可全文
  sbom.cdx.json              本版本的 CycloneDX 1.5 SBOM

补发日期：2026-12-16
"""
    with open(os.path.join(out, "README.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write(readme)
    files = []
    for dirpath, _, names in os.walk(out):
        for n in names:
            rel = os.path.relpath(os.path.join(dirpath, n), out).replace("\\", "/")
            if rel != "SHA256SUMS.txt":
                files.append(rel)
    lines = [f"{sha256_file(os.path.join(out, rel))}  {rel}" for rel in sorted(files)]
    with open(os.path.join(out, "SHA256SUMS.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    print(f"supplement written: {out} ({len(files)} files)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
