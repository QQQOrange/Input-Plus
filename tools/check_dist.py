#!/usr/bin/env python3
"""发行目录合规守卫（G4）。

规则：
  1. 已发布且早于补发策略的版本（<= 1.9.50）：不得原地回填 LICENSE / THIRD-PARTY-NOTICES.txt；
     SHA256SUMS.txt 与 manifest.json 里的哈希必须和目录内真实文件一致（防篡改已发布资产）。
  2. 新版本发行目录（> 1.9.50）：必须含 LICENSE、THIRD-PARTY-NOTICES.txt、licenses/*.txt、
     sbom.cdx.json、InputPlus.exe、SHA256SUMS.txt、manifest.json；NOTICES 必须覆盖关键第三方组件；
     LICENSE 必须是 GPLv3 全文（见 §LICENSE 规则）；哈希必须与 SHA256SUMS.txt / manifest.json 一致。
  3. 补发许可文本目录（<ver>+lic）：必须含 LICENSE、THIRD-PARTY-NOTICES.txt、licenses/*.txt、
     sbom.cdx.json、README.txt；若有 SHA256SUMS.txt 则逐项核对。
  4. 形状守卫：`dist/` 下只允许 `<版本>` 与 `<版本>+lic` 两种目录名 ——
     非发行目录与非文件条目**直接报错**（2026-12-16 前是静默 `continue`，
     于是 CI 残留、旧 E2E 构建与运行日志长期躲在守卫的盲区里）。
  5. 资产形状：发行目录里的 `InputPlus.exe` 必须是 PE（前 2 字节 `MZ`）且 >= 5 MiB
     （现状 ~20 MB；把一小段 JSON 改名成 exe 放进来会直接红）；
     `manifest.json` 必须是合法 JSON 且含 `shapes` 数组。

LICENSE 规则（只作用于 > 1.9.50 的新版本与 +lic 目录，冻结目录一律不看）：
  · 字节数 >= 20000（GPLv3 全文 35,823 B）；不得含占位词 PLACEHOLDER / TODO / TBD /
    `<insert` / 待补；必须同时出现 "GNU GENERAL PUBLIC LICENSE" 与 "Version 3"。

用法：python tools/check_dist.py [--root dist] [--source-only]
     --source-only 不开 dist/，检查仓库自身的许可文本 / NOTICES / SBOM 生成。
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
REQUIRED_NOTICE_TERMS = ("tantivy", "AltSnap", "AltDrag", "CapsLock+", "AutoHotkey",
                         "windows", "Apache-2.0", "Unicode-3.0")
NAME_RE = re.compile(r"^(\d+(?:\.\d+)+)(\+lic)?$")

# ---- LICENSE 文本守卫（D-11）----
LICENSE_MIN_BYTES = 20000
# Wave L-2：licenses/ 只列当前源码树实际依赖（Rust crates：windows 系 + proc-macro 系 + unicode-ident + tantivy）
# = 6 份原文（windows-rs MIT / Apache-2.0、rust-proc-macro MIT / Apache-2.0、unicode-ident Unicode-3.0、tantivy MIT）
LICENSE_MIN_LICENSE_TEXTS = 6
LICENSE_MIN_TEXT_BYTES = 600           # 单份许可证全文下限（现有 6 份实测 1,023–11,351 B）
LICENSE_KEYWORDS = ("GNU GENERAL PUBLIC LICENSE", "Version 3")
LICENSE_PLACEHOLDERS = ("PLACEHOLDER", "TODO", "TBD", "<insert", "待补")

# ---- 资产形状守卫 ----
EXE_MIN_BYTES = 5 * 1024 * 1024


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


def check_license_text(folder: str, errors: list[str]) -> None:
    """LICENSE 正文充分性：体积 + 关键词 + 无占位词。"""
    path = os.path.join(folder, "LICENSE")
    if not os.path.exists(path):
        return  # 缺文件由 check_common_texts 报
    size = os.path.getsize(path)
    if size < LICENSE_MIN_BYTES:
        errors.append(f"{folder}: LICENSE 太小（{size} B < {LICENSE_MIN_BYTES} B），疑似占位文本")
    text = open(path, encoding="utf-8-sig", errors="replace").read()
    for kw in LICENSE_KEYWORDS:
        if kw.lower() not in text.lower():
            errors.append(f"{folder}: LICENSE 缺少 GPLv3 关键文本 {kw!r}")
    for bad in LICENSE_PLACEHOLDERS:
        if bad.lower() in text.lower():
            errors.append(f"{folder}: LICENSE 含占位词 {bad!r}")


def check_asset_shape(folder: str, errors: list[str]) -> None:
    """资产形状：exe 是 PE 且够大；manifest 是合法 JSON 且带 shapes 数组。"""
    exe = os.path.join(folder, "InputPlus.exe")
    if os.path.exists(exe):
        size = os.path.getsize(exe)
        if size < EXE_MIN_BYTES:
            errors.append(f"{folder}: InputPlus.exe 只有 {size} B（< {EXE_MIN_BYTES} B），不是发布形态的产物")
        else:
            with open(exe, "rb") as f:
                magic = f.read(2)
            if magic != b"MZ":
                errors.append(f"{folder}: InputPlus.exe 前 2 字节不是 PE 魔数 MZ（实际 {magic!r}）")
    mpath = os.path.join(folder, "manifest.json")
    if os.path.exists(mpath):
        try:
            data = json.load(open(mpath, encoding="utf-8"))
        except Exception:  # noqa: BLE001  —— 解析失败由 check_manifest 报，这里不重复
            return
        if not isinstance(data.get("shapes"), list):
            errors.append(f"{folder}: manifest.json 缺 shapes 数组")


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


def load_sbom_allowlist() -> set[str]:
    """读 `tools/sbom_allowlist.txt` 的组件名集合（`组件名#理由#负责人#到期版本`）。"""
    path = os.path.join(ROOT, "tools", "sbom_allowlist.txt")
    names: set[str] = set()
    if not os.path.exists(path):
        return names
    for line in open(path, encoding="utf-8-sig"):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        names.add(line.split("#", 1)[0].strip())
    return names


def load_license_registry() -> dict[str, str]:
    """读 `tools/license.sha256`（`<sha256>  <相对仓库根的路径>`，# 行为注释）。"""
    path = os.path.join(ROOT, "tools", "license.sha256")
    out: dict[str, str] = {}
    if not os.path.exists(path):
        return out
    for line in open(path, encoding="utf-8-sig"):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        m = re.match(r"^([0-9A-Fa-f]{64})\s+(.+)$", line)
        if m:
            out[m.group(2).strip().replace("\\", "/")] = m.group(1).upper()
    return out


def check_license_registry(folder: str, errors: list[str]) -> None:
    """LICENSE 与 licenses/*.txt 必须逐字节命中 `tools/license.sha256` 的登记值。

    换许可文本 = 改登记表 = 单独进 diff、单独被审阅；悄悄替换一份文本会在这里红。
    """
    registry = load_license_registry()
    if not registry:
        errors.append("缺少 tools/license.sha256 登记表（许可文本没有可核对的基准）")
        return
    rels = ["LICENSE"]
    lic_dir = os.path.join(folder, "licenses")
    if os.path.isdir(lic_dir):
        rels += [f"licenses/{n}" for n in sorted(os.listdir(lic_dir)) if n.lower().endswith(".txt")]
    for rel in rels:
        target = os.path.join(folder, rel)
        if not os.path.exists(target):
            continue
        expected = registry.get(rel)
        if not expected:
            errors.append(f"{folder}: {rel} 未登记在 tools/license.sha256")
        elif sha256_file(target) != expected:
            errors.append(f"{folder}: {rel} 与 tools/license.sha256 的登记值不一致（许可文本被替换？）")


def check_notices_coverage(folder: str, errors: list[str]) -> None:
    notices = os.path.join(folder, "THIRD-PARTY-NOTICES.txt")
    if not os.path.exists(notices):
        errors.append(f"{folder}: 缺少 THIRD-PARTY-NOTICES.txt")
        return
    text = open(notices, encoding="utf-8-sig").read()
    for term in REQUIRED_NOTICE_TERMS:
        if term.lower() not in text.lower():
            errors.append(f"{folder}: THIRD-PARTY-NOTICES.txt 缺少组件说明: {term}")


def check_common_texts(folder: str, errors: list[str], min_license_texts: int = LICENSE_MIN_LICENSE_TEXTS) -> None:
    """公共合规文本。`min_license_texts` 由版本决定：>= 1.9.51 起为 LICENSE_MIN_LICENSE_TEXTS（当前 6），
    更早的补发目录仍是 2。"""
    for required in ("LICENSE", "THIRD-PARTY-NOTICES.txt", "sbom.cdx.json"):
        if not os.path.exists(os.path.join(folder, required)):
            errors.append(f"{folder}: 缺少 {required}")
    lic_dir = os.path.join(folder, "licenses")
    texts = []
    if os.path.isdir(lic_dir):
        texts = [f for f in os.listdir(lic_dir) if f.lower().endswith(".txt")]
    if len(texts) < min_license_texts:
        errors.append(f"{folder}: licenses/ 下至少需要 {min_license_texts} 份许可证全文（实际 {len(texts)}）")
    for name in sorted(texts):
        size = os.path.getsize(os.path.join(lic_dir, name))
        if size < LICENSE_MIN_TEXT_BYTES:
            errors.append(f"{folder}: licenses/{name} 太小（{size} B < {LICENSE_MIN_TEXT_BYTES} B）")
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
        check_asset_shape(folder, errors)
        check_sums(folder, errors)
        check_manifest(folder, errors)
        return
    check_common_texts(folder, errors)
    check_license_text(folder, errors)
    check_license_registry(folder, errors)
    for required in ("InputPlus.exe", "SHA256SUMS.txt", "manifest.json"):
        if not os.path.exists(os.path.join(folder, required)):
            errors.append(f"{folder}: 缺少 {required}")
    check_asset_shape(folder, errors)
    check_sums(folder, errors)
    check_manifest(folder, errors)


def check_source() -> list[str]:
    """源码级检查（CI 没有 dist/ 时使用）：仓内许可文本齐全、NOTICES 覆盖关键组件、SBOM 可生成。"""
    errors: list[str] = []
    license_path = os.path.join(ROOT, "LICENSE")
    if not os.path.exists(license_path):
        errors.append("缺少仓库根 LICENSE")
    else:
        check_license_text(ROOT, errors)
    notices = os.path.join(ROOT, "THIRD-PARTY-NOTICES.md")
    if not os.path.exists(notices):
        errors.append("缺少 THIRD-PARTY-NOTICES.md")
    else:
        text = open(notices, encoding="utf-8-sig").read()
        for term in REQUIRED_NOTICE_TERMS:
            if term.lower() not in text.lower():
                errors.append(f"THIRD-PARTY-NOTICES.md 缺少组件说明: {term}")
        # 声明文件不得带本机盘符路径（D-06）：本机路径既泄露环境，也不是可核对的来源
        for m in re.finditer(r"[A-Za-z]:\\", text):
            head = text[:m.start()].count("\n") + 1
            errors.append(f"THIRD-PARTY-NOTICES.md:{head}: 声明文件不得出现本机盘符路径（{m.group(0)}）")
    lic_dir = os.path.join(ROOT, "licenses")
    texts = [f for f in os.listdir(lic_dir) if f.lower().endswith(".txt")] if os.path.isdir(lic_dir) else []
    if len(texts) < LICENSE_MIN_LICENSE_TEXTS:
        errors.append(f"licenses/ 下至少需要 {LICENSE_MIN_LICENSE_TEXTS} 份许可证全文（实际 {len(texts)}）")
    for name in sorted(texts):
        size = os.path.getsize(os.path.join(lic_dir, name))
        if size < LICENSE_MIN_TEXT_BYTES:
            errors.append(f"licenses/{name} 太小（{size} B < {LICENSE_MIN_TEXT_BYTES} B），疑似占位文本")
    if os.path.isdir(lic_dir):
        check_license_registry(ROOT, errors)
    import subprocess
    import tempfile
    with tempfile.TemporaryDirectory() as td:
        out = os.path.join(td, "sbom.cdx.json")
        proc = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "gen_sbom.py"), "--out", out, "--strict"],
                              capture_output=True, text=True)
        if proc.returncode != 0:
            errors.append("gen_sbom.py --strict 执行失败: " + (proc.stderr.strip() or proc.stdout.strip()))
        elif os.path.exists(out):
            try:
                bom = json.load(open(out, encoding="utf-8"))
                if bom.get("bomFormat") != "CycloneDX" or not bom.get("components"):
                    errors.append("生成的 SBOM 不是有效 CycloneDX 或 components 为空")
                else:
                    # 无许可的组件必须 100% 落在 tools/sbom_allowlist.txt 里（SBOM-GAP-23）
                    allow = load_sbom_allowlist()
                    comps = bom["components"]
                    with_lic = sum(1 for c in comps if c.get("licenses"))
                    allowlisted = sum(1 for c in comps if not c.get("licenses") and c.get("name") in allow)
                    if with_lic + allowlisted != len(comps):
                        errors.append(
                            f"SBOM 有 {len(comps) - with_lic - allowlisted} 个组件既无 license 又未登记在 "
                            f"tools/sbom_allowlist.txt（with_license={with_lic} allowlisted={allowlisted} "
                            f"components={len(comps)}）")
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
    # 只有规范发行根（目录名 dist）才强制"只许发行物"这条线；
    # `--root dist-notes` 这类归档目录只核形状，不因"非发行物"本身报错。
    strict_shape = os.path.basename(os.path.abspath(root).rstrip(os.sep)).lower() == "dist"
    errors: list[str] = []
    checked = 0
    releases = 0
    supplements = 0
    for entry in sorted(os.listdir(root)):
        folder = os.path.join(root, entry)
        if not os.path.isdir(folder):
            if strict_shape:
                errors.append(f"{entry}: dist/ 下出现非发行文件（移入 dist-notes/ 或按发行物补齐）")
            continue
        m = NAME_RE.match(entry)
        if not m:
            if strict_shape:
                errors.append(f"{entry}: dist/ 下出现非发行目录（移入 dist-notes/ 或按发行物补齐）")
            else:
                # 归档根（如 --root dist-notes）：不看发行物形状，只看资产形状，
                # 用来复核"这些对象确实不是发行物"（ci-1.9.48 的假 exe 会在这里被点名）。
                checked += 1
                check_asset_shape(folder, errors)
            continue
        checked += 1
        if m.group(2):
            supplements += 1
            newer = ver_tuple(m.group(1)) > FROZEN_MAX
            check_common_texts(folder, errors, LICENSE_MIN_LICENSE_TEXTS if newer else 2)
            if not os.path.exists(os.path.join(folder, "README.txt")):
                errors.append(f"{folder}: 补发目录缺少 README.txt")
            if ver_tuple(m.group(1)) > FROZEN_MAX:
                check_license_text(folder, errors)
                check_license_registry(folder, errors)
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
