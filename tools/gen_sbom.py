#!/usr/bin/env python3
"""生成 Input-Plus 发行物的 CycloneDX 1.5 SBOM（离线）。

数据来源：
  · csproj 里的 <Version> 与 <PackageReference>；
  · src/ipidx、src/iphook、src/ipglass 的 Cargo.lock（全部解析到的 crate）；
  · 本地 NuGet 包缓存里的 .nuspec 与 Cargo registry 源码目录里的 Cargo.toml（尽力读取 license）；
  · `docs/SBOM-EVIDENCE-WAVE-G.tsv`（Wave G 取证：本地读不到 license 的 Rust 传递项按
    name@version 回退查该表，`licenseSource=evidence`）；
  · 主仓内置/参考的第三方组件表（AltSnap / AltDrag / tantivy / liquidDX11 / CapsLock+ / AutoHotkey）。

用法：
  python tools/gen_sbom.py [--out sbom.cdx.json] [--version 1.9.50]
"""
from __future__ import annotations

import argparse
import datetime
import glob
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# NuGet 包 nuspec 里的许可字段有三种不合格形态（实测）：
#   · 缺字段（TinyPinyin.Net 1.0.2）；
#   · 给 GitHub URL 而不是 SPDX 表达式（MoonSharp 2.0.0 走 licenseUrl）；
#   · 给 `LicenseRef-…`（Interop.UIAutomationClient 用 <license type="file">）。
# 这三类都没法被 SBOM 消费方当 SPDX 用。下面这张表把它们对齐到**核对过的权威事实**：
# 每个值都有 `licenses/<…>.txt` 的全文与 `THIRD-PARTY-NOTICES.md` 的署名行，
# 且 Nuspec / 官方仓库许可是同一许可（不是我们在猜）。
SPDX_OVERRIDE: dict[str, str] = {
    "MoonSharp": "BSD-3-Clause",
    "PdfPig": "Apache-2.0",
    "Interop.UIAutomationClient": "MIT",
    "System.Management": "MIT",
    "TinyPinyin.Net": "MIT",
}
ALLOWLIST_PATH = os.path.join(ROOT, "tools", "sbom_allowlist.txt")

# Wave G（SBOM-GAP-23）：23 个 Rust 传递项的 license 不在本地 registry，
# 按 docs/SBOM-EVIDENCE-WAVE-G.tsv 的 crates.io 取证补齐（licenseSource=evidence）；
# tools/sbom_allowlist.txt 自此清空，保留文件只为不动读取路径。
CARGO_EVIDENCE_PATH = os.path.join(ROOT, "docs", "SBOM-EVIDENCE-WAVE-G.tsv")


def load_cargo_license_evidence() -> dict[str, str]:
    """读 `docs/SBOM-EVIDENCE-WAVE-G.tsv`：`name@version` -> SPDX 表达式。

    表格式：`name@version<TAB>spdx<TAB>license_field<TAB>repository<TAB>api_url<TAB>queried_at`，
    `#` 开头的整行与空行忽略，表头行（首列 `name@version`）跳过。
    文件不存在 → 返回 `{}`（不抛）：行为退回取证前状态（`--strict` 会自曝，不静默）。
    """
    entries: dict[str, str] = {}
    if not os.path.exists(CARGO_EVIDENCE_PATH):
        return entries
    with open(CARGO_EVIDENCE_PATH, encoding="utf-8-sig") as f:
        for lineno, raw in enumerate(f, start=1):
            line = raw.rstrip("\n")
            if not line.strip() or line.lstrip().startswith("#"):
                continue
            parts = line.split("\t")
            if len(parts) < 2 or not parts[0].strip() or not parts[1].strip():
                raise SystemExit(f"{CARGO_EVIDENCE_PATH}:{lineno}: 每行必须形如 name@version<TAB>spdx<TAB>…")
            key = parts[0].strip()
            if key == "name@version":
                continue  # 表头
            entries[key] = parts[1].strip()
    return entries


def load_allowlist() -> dict[str, tuple[str, str, str]]:
    """读 `tools/sbom_allowlist.txt`：组件名 -> (理由, 负责人, 到期版本)。

    格式：`组件名#理由#负责人#到期版本`；`#` 整行与空行忽略。
    理由/负责人为空视为格式错误（直接抛出，避免"默认放行"）。
    """
    entries: dict[str, tuple[str, str, str]] = {}
    if not os.path.exists(ALLOWLIST_PATH):
        return entries
    with open(ALLOWLIST_PATH, encoding="utf-8-sig") as f:
        for lineno, raw in enumerate(f, start=1):
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            parts = [p.strip() for p in line.split("#", 3)]
            if len(parts) < 4 or not parts[1] or not parts[2]:
                raise SystemExit(f"{ALLOWLIST_PATH}:{lineno}: 条目必须形如 组件名#理由#负责人#到期版本")
            entries[parts[0]] = (parts[1], parts[2], parts[3])
    return entries


def read_version() -> str:
    csproj = os.path.join(ROOT, "src", "InputPlus", "InputPlus.csproj")
    text = open(csproj, encoding="utf-8-sig").read()
    m = re.search(r"<Version>([^<]+)</Version>", text)
    if not m:
        raise SystemExit("csproj 里没有 <Version>")
    return m.group(1).strip()


def license_of(lic: str | None) -> list[dict]:
    if not lic:
        return []
    lic = lic.strip()
    if not lic or lic.upper() == "NOASSERTION":
        return []
    return [{"expression": lic}]


def component(name: str, version: str, ctype: str, purl: str, lic: str | None = None, properties: dict | None = None) -> dict:
    item = {
        "type": ctype,
        "bom-ref": purl,
        "name": name,
        "version": version,
        "purl": purl,
    }
    licenses = license_of(lic)
    if licenses:
        item["licenses"] = licenses
    if properties:
        item["properties"] = [{"name": k, "value": v} for k, v in sorted(properties.items())]
    return item


def parse_package_refs() -> list[tuple[str, str]]:
    csproj = os.path.join(ROOT, "src", "InputPlus", "InputPlus.csproj")
    text = open(csproj, encoding="utf-8-sig").read()
    refs = re.findall(r'<PackageReference\s+Include="([^"]+)"\s+Version="([^"]+)"', text)
    return sorted(set(refs))


def nuget_license(name: str, version: str) -> str | None:
    base = os.path.expanduser(os.path.join("~", ".nuget", "packages", name.lower(), version))
    for spec in glob.glob(os.path.join(base, "*.nuspec")):
        text = open(spec, encoding="utf-8-sig").read()
        m = re.search(r"<license\s+type=\"expression\">([^<]+)</license>", text)
        if m:
            return m.group(1).strip()
        m = re.search(r"<license\s+type=\"file\">([^<]+)</license>", text)
        if m:
            return "LicenseRef-" + name
        m = re.search(r"<licenseUrl>([^<]+)</licenseUrl>", text)
        if m:
            url = m.group(1).strip()
            if "licenses.nuget.org/" in url:
                return url.rsplit("/", 1)[-1]
            return url
    return None


def parse_cargo_locks() -> list[tuple[str, str, str]]:
    found: dict[tuple[str, str], bool] = {}
    for rel in ("src/ipidx/Cargo.lock", "src/iphook/Cargo.lock", "src/ipglass/Cargo.lock"):
        path = os.path.join(ROOT, rel)
        if not os.path.exists(path):
            continue
        text = open(path, encoding="utf-8-sig").read()
        for block in text.split("[[package]]")[1:]:
            name = re.search(r'(?m)^name = "([^"]+)"', block)
            ver = re.search(r'(?m)^version = "([^"]+)"', block)
            src = re.search(r'(?m)^source = "([^"]+)"', block)
            if not (name and ver):
                continue
            source = src.group(1) if src else "path"
            found[(f"{name.group(1)}@{ver.group(1)}", source)] = True
    return sorted((n, s) for n, s in found)


def cargo_license(name: str, version: str) -> str | None:
    patterns = [
        os.path.expanduser(os.path.join("~", ".cargo", "registry", "src", "*", f"{name}-{version}", "Cargo.toml")),
    ]
    for pat in patterns:
        for path in glob.glob(pat):
            text = open(path, encoding="utf-8-sig").read()
            m = re.search(r'(?m)^license\s*=\s*"([^"]+)"', text)
            if m:
                return m.group(1).strip()
    return None


def build_sbom(version: str) -> dict:
    comps: list[dict] = []

    # 随包/参考的第三方组件（人工维护，许可证以 NOTICES 为准）
    comps.append(component(
        "tantivy", "0.27.0", "library", "pkg:cargo/tantivy@0.27.0", "MIT",
        {"scope": "required", "vendored": "third_party/tantivy", "patches": "2 (VENDOR.md)"},
    ))
    comps.append(component(
        "AltSnap", "main", "application", "pkg:generic/AltSnap", "GPL-3.0-or-later",
        {"scope": "legacy-v1.9.50", "notice": "THIRD-PARTY-NOTICES.md"},
    ))
    comps.append(component(
        "AltDrag", "1.0", "application", "pkg:generic/AltDrag", "GPL-3.0-only",
        {"scope": "legacy-v1.9.50", "notice": "THIRD-PARTY-NOTICES.md"},
    ))
    comps.append(component(
        "liquidDX11-glass-example", "main", "library", "pkg:generic/liquidDX11-glass-example", "MIT",
        {"scope": "reference", "copyright": "Copyright (c) 2026 poncipp"},
    ))
    comps.append(component(
        "CapsLock+", "upstream", "application", "pkg:generic/CapsLockPlus", "GPL-2.0-only",
        {"scope": "reference-not-distributed"},
    ))
    comps.append(component(
        "AutoHotkey", "reference", "application", "pkg:generic/AutoHotkey", "GPL-2.0-only",
        {"scope": "reference-note", "notice": "THIRD-PARTY-NOTICES.md"},
    ))

    # NuGet 直接依赖
    for name, ver in parse_package_refs():
        raw = nuget_license(name, ver)
        if name in SPDX_OVERRIDE:
            lic, lic_src = SPDX_OVERRIDE[name], "override"
        elif raw:
            lic, lic_src = raw, "nuspec"
        else:
            lic, lic_src = None, "missing"
        comps.append(component(
            name, ver, "library", f"pkg:nuget/{name}@{ver}", lic,
            {"scope": "required", "licenseSource": lic_src},
        ))

    # Rust 依赖（来自 Cargo.lock）
    own = {"ipidx", "iphook", "ipglass"}
    evidence = load_cargo_license_evidence()
    for pair, source in parse_cargo_locks():
        name, ver = pair.split("@", 1)
        if name in own:
            continue
        lic = "GPL-3.0-only" if name == "tantivy" else cargo_license(name, ver)
        if name == "tantivy":
            continue  # 已由上面的具名组件表示
        lic_src = "cargo" if lic else "missing"
        if not lic:
            lic = evidence.get(f"{name}@{ver}")
            if lic:
                lic_src = "evidence"
        scope = "required" if source != "path" else "workspace"
        if source == "path":
            continue  # 本地路径依赖（tantivy 已是具名组件）
        comps.append(component(
            name, ver, "library", f"pkg:cargo/{name}@{ver}", lic,
            {"scope": scope, "licenseSource": lic_src},
        ))

    # 去重并按 purl 排序
    uniq: dict[str, dict] = {}
    for c in comps:
        uniq.setdefault(c["bom-ref"], c)
    components = [uniq[k] for k in sorted(uniq)]

    # 无许可组件必须**显式**落在 allowlist 里（否则 --strict 失败）
    allow = load_allowlist()
    unlicensed: list[str] = []      # 既无许可、也不在 allowlist（严格模式失败项）
    allowlisted: list[str] = []     # 无许可但在 allowlist（被放行，留痕）
    for c in components:
        if c.get("licenses"):
            continue
        props = {p["name"]: p["value"] for p in c.get("properties", [])}
        if c["name"] in allow:
            props["licenseSource"] = "allowlist"
            allowlisted.append(f"{c['name']}@{c['version']}")
        else:
            props["licenseSource"] = "missing"
            unlicensed.append(f"{c['name']}@{c['version']}")
        c["properties"] = [{"name": k, "value": v} for k, v in sorted(props.items())]

    return {
        "bomFormat": "CycloneDX",
        "specVersion": "1.5",
        "version": 1,
        "metadata": {
            "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "tools": [{"vendor": "Input-Plus", "name": "tools/gen_sbom.py", "version": "1"}],
            "component": {
                "type": "application",
                "bom-ref": f"pkg:generic/InputPlus@{version}",
                "name": "Input Plus",
                "version": version,
                "licenses": [{"expression": "GPL-3.0-only"}],
            },
        },
        "components": components,
    }, unlicensed, allowlisted


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=os.path.join(ROOT, "sbom.cdx.json"))
    ap.add_argument("--version", default=None)
    ap.add_argument("--strict", action="store_true",
                    help="有既无 license 又不在 tools/sbom_allowlist.txt 的组件时退出码 1（发布链使用）")
    args = ap.parse_args()
    version = args.version or read_version()
    bom, unlicensed, allowlisted = build_sbom(version)
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8", newline="\n") as f:
        json.dump(bom, f, ensure_ascii=False, indent=2)
        f.write("\n")
    comps = bom["components"]
    with_lic = sum(1 for c in comps if c.get("licenses"))
    print(f"SBOM written: {args.out} (version={version}, components={len(comps)}, "
          f"with_license={with_lic}, allowlisted={len(allowlisted)}, missing={len(unlicensed)})")
    if unlicensed:
        print("UNLICENSED COMPONENTS (既无 license 又未登记 tools/sbom_allowlist.txt):")
        for name in sorted(unlicensed):
            print("  - " + name)
        if args.strict:
            print("SBOM STRICT FAILED")
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
