#!/usr/bin/env python3
"""发行目录合规守卫（G4）。

规则：
  1. 已发布且早于补发策略的版本（<= 1.9.50）：不得原地回填 LICENSE / THIRD-PARTY-NOTICES.txt；
     SHA256SUMS.txt 与 manifest.json 里的哈希必须和目录内真实文件一致（防篡改已发布资产）。
  2. 新版本发行目录（> 1.9.50）：必须含 LICENSE、THIRD-PARTY-NOTICES.txt、licenses/*.txt（>=2）、
     sbom.cdx.json、InputPlus.exe、SHA256SUMS.txt、manifest.json；NOTICES 必须覆盖关键第三方组件；
     哈希必须与 SHA256SUMS.txt / manifest.json 一致。
  3. 补发许可文本目录（<ver>+lic）：必须含 LICENSE、THIRD-PARTY-NOTICES.txt、licenses/*.txt（>=2）、
     sbom.cdx.json、README.txt；若有 SHA256SUMS.txt 则逐项核对。

用法：python tools/check_dist.py [--root dist]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FROZEN_MAX = (1, 9, 50)
REQUIRED_NOTICE_TERMS = ("tantivy", "poncipp", "AltSnap", "AltDrag", "CapsLock+", "AutoHotkey")
NAME_RE = re.compile(r"^(\d+(?:\.\d+)+)(\+lic)?$")


def ver_tuple(v: str) -> tuple[int, ...]:
    return tuple(int(x) for x in v.split("."))


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def read_sha256sums(path: str) -> dict[str, str]:
    out: dict[str, str] = {}
    for line in open(path, encoding="utf-8-sig"):
        line = line.strip()
        if not line:
            continue
        m = re.match(r"^([0-9A-Fa-f]{64})\s+\*?(.+)$", line)
        if not m:
            raise ValueError(f"SHA256SUMS.txt 行格式无法识别: {line}")
        out[m.group(2).strip()] = m.group(1).upper()
    return out


def check_sums(folder: str, errors: list[str]) -> None:
    sums_path = os.path.join(folder, "SHA256SUMS.txt")
    if not os.path.exists(sums_path):
        return
    try:
        entries = read_sha256sums(sums_path)
    except Exception as ex:  # noqa: BLE001
        errors.append(f"{folder}: SHA256SUMS.txt 解析失败: {ex}")
        return
    if not entries:
        errors.append(f"{folder}: SHA256SUMS.txt 为空")
    for name, expected in entries.items():
        target = os.path.join(folder, name)
        if not os.path.exists(target):
            errors.append(f"{folder}: SHA256SUMS.txt 列出的文件不存在: {name}")
            continue
        actual = sha256_file(target)
        if actual != expected:
            errors.append(f"{folder}: {name} 哈希不一致 (expected {expected[:12]}…, actual {actual[:12]}…)")


def check_manifest(folder: str, errors: list[str]) -> None:
    mpath = os.path.join(folder, "manifest.json")
    if not os.path.exists(mpath):
        return
    try:
        data = json.load(open(mpath, encoding="utf-8"))
    except Exception as ex:  # noqa: BLE001
        errors.append(f"{folder}: manifest.json 解析失败: {ex}")
        return
    for shape in data.get("shapes", []):
        asset = shape.get("asset")
        expected = (shape.get("sha256") or "").upper()
        target = os.path.join(folder, asset or "")
        if not asset or not os.path.exists(target):
            errors.append(f"{folder}: manifest.json 列出的资产不存在: {asset}")
            continue
        if expected and sha256_file(target) != expected:
            errors.append(f"{folder}: {asset} 与 manifest.json 哈希不一致")


def check_notices_coverage(folder: str, errors: list[str]) -> None:
    notices = os.path.join(folder, "THIRD-PARTY-NOTICES.txt")
    if not os.path.exists(notices):
        errors.append(f"{folder}: 缺少 THIRD-PARTY-NOTICES.txt")
        return
    text = open(notices, encoding="utf-8-sig").read()
    for term in REQUIRED_NOTICE_TERMS:
        if term.lower() not in text.lower():
            errors.append(f"{folder}: THIRD-PARTY-NOTICES.txt 缺少组件说明: {term}")


def check_common_texts(folder: str, errors: list[str]) -> None:
    for required in ("LICENSE", "THIRD-PARTY-NOTICES.txt", "sbom.cdx.json"):
        if not os.path.exists(os.path.join(folder, required)):
            errors.append(f"{folder}: 缺少 {required}")
    lic_dir = os.path.join(folder, "licenses")
    texts = []
    if os.path.isdir(lic_dir):
        texts = [f for f in os.listdir(lic_dir) if f.lower().endswith(".txt")]
    if len(texts) < 2:
        errors.append(f"{folder}: licenses/ 下至少需要 2 份许可证全文（实际 {len(texts)}）")
    sbom_path = os.path.join(folder, "sbom.cdx.json")
    if os.path.exists(sbom_path):
        try:
            bom = json.load(open(sbom_path, encoding="utf-8"))
            if bom.get("bomFormat") != "CycloneDX" or not bom.get("components"):
                errors.append(f"{folder}: sbom.cdx.json 不是有效的 CycloneDX 或 components 为空")
        except Exception as ex:  # noqa: BLE001
            errors.append(f"{folder}: sbom.cdx.json 解析失败: {ex}")
    check_notices_coverage(folder, errors)


def check_release(folder: str, name: str, errors: list[str]) -> None:
    major = ver_tuple(name)
    if major <= FROZEN_MAX:
        # 已发布旧版本：禁止原地回填许可文本
        for forbidden in ("LICENSE", "THIRD-PARTY-NOTICES.txt", "licenses"):
            if os.path.exists(os.path.join(folder, forbidden)):
                errors.append(f"{folder}: 已发布基线版本不得原地回填 {forbidden}（补发请用 {name}+lic 或新版本）")
        if not os.path.exists(os.path.join(folder, "InputPlus.exe")):
            errors.append(f"{folder}: 缺少 InputPlus.exe")
        check_sums(folder, errors)
        check_manifest(folder, errors)
        return
    check_common_texts(folder, errors)
    for required in ("InputPlus.exe", "SHA256SUMS.txt", "manifest.json"):
        if not os.path.exists(os.path.join(folder, required)):
            errors.append(f"{folder}: 缺少 {required}")
    check_sums(folder, errors)
    check_manifest(folder, errors)


def check_source() -> list[str]:
    """源码级检查（CI 没有 dist/ 时使用）：仓内许可文本齐全、NOTICES 覆盖关键组件、SBOM 可生成。"""
    errors: list[str] = []
    if not os.path.exists(os.path.join(ROOT, "LICENSE")):
        errors.append("缺少仓库根 LICENSE")
    notices = os.path.join(ROOT, "THIRD-PARTY-NOTICES.md")
    if not os.path.exists(notices):
        errors.append("缺少 THIRD-PARTY-NOTICES.md")
    else:
        text = open(notices, encoding="utf-8-sig").read()
        for term in REQUIRED_NOTICE_TERMS:
            if term.lower() not in text.lower():
                errors.append(f"THIRD-PARTY-NOTICES.md 缺少组件说明: {term}")
    lic_dir = os.path.join(ROOT, "licenses")
    texts = [f for f in os.listdir(lic_dir) if f.lower().endswith(".txt")] if os.path.isdir(lic_dir) else []
    if len(texts) < 2:
        errors.append(f"licenses/ 下至少需要 2 份许可证全文（实际 {len(texts)}）")
    import subprocess
    import tempfile
    with tempfile.TemporaryDirectory() as td:
        out = os.path.join(td, "sbom.cdx.json")
        proc = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "gen_sbom.py"), "--out", out],
                              capture_output=True, text=True)
        if proc.returncode != 0:
            errors.append("gen_sbom.py 执行失败: " + (proc.stderr.strip() or proc.stdout.strip()))
        elif os.path.exists(out):
            try:
                bom = json.load(open(out, encoding="utf-8"))
                if bom.get("bomFormat") != "CycloneDX" or not bom.get("components"):
                    errors.append("生成的 SBOM 不是有效 CycloneDX 或 components 为空")
            except Exception as ex:  # noqa: BLE001
                errors.append(f"生成的 SBOM 解析失败: {ex}")
    return errors


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", default=os.path.join(ROOT, "dist"))
    ap.add_argument("--source-only", action="store_true")
    args = ap.parse_args()
    if args.source_only:
        errors = check_source()
        if errors:
            print("SOURCE COMPLIANCE GUARD FAILED:")
            for e in errors:
                print("  - " + e)
            return 1
        print("SOURCE COMPLIANCE GUARD PASSED")
        return 0
    root = args.root
    if not os.path.isdir(root):
        print(f"dist 目录不存在: {root}", file=sys.stderr)
        return 1
    errors: list[str] = []
    checked = 0
    releases = 0
    supplements = 0
    for entry in sorted(os.listdir(root)):
        folder = os.path.join(root, entry)
        if not os.path.isdir(folder):
            continue
        m = NAME_RE.match(entry)
        if not m:
            continue
        checked += 1
        if m.group(2):
            supplements += 1
            check_common_texts(folder, errors)
            if not os.path.exists(os.path.join(folder, "README.txt")):
                errors.append(f"{folder}: 补发目录缺少 README.txt")
            check_sums(folder, errors)
        else:
            releases += 1
            check_release(folder, m.group(1), errors)

    if errors:
        print("DIST GUARD FAILED:")
        for e in errors:
            print("  - " + e)
        return 1
    print(f"DIST GUARD PASSED: releases={releases} supplements={supplements} checked={checked}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
