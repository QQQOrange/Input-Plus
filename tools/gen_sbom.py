#!/usr/bin/env python3
"""生成 Input-Plus 发行物的 CycloneDX 1.5 SBOM（离线）。

数据来源：
  · csproj 里的 <Version> 与 <PackageReference>；
  · src/ipidx、src/iphook、src/ipglass 的 Cargo.lock（全部解析到的 crate）；
  · 本地 NuGet 包缓存里的 .nuspec 与 Cargo registry 源码目录里的 Cargo.toml（尽力读取 license）；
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
        comps.append(component(
            name, ver, "library", f"pkg:nuget/{name}@{ver}", nuget_license(name, ver),
            {"scope": "required"},
        ))

    # Rust 依赖（来自 Cargo.lock）
    own = {"ipidx", "iphook", "ipglass"}
    for pair, source in parse_cargo_locks():
        name, ver = pair.split("@", 1)
        if name in own:
            continue
        lic = "GPL-3.0-only" if name == "tantivy" else cargo_license(name, ver)
        if name == "tantivy":
            continue  # 已由上面的具名组件表示
        scope = "required" if source != "path" else "workspace"
        if source == "path":
            continue  # 本地路径依赖（tantivy 已是具名组件）
        comps.append(component(
            name, ver, "library", f"pkg:cargo/{name}@{ver}", lic,
            {"scope": scope},
        ))

    # 去重并按 purl 排序
    uniq: dict[str, dict] = {}
    for c in comps:
        uniq.setdefault(c["bom-ref"], c)
    components = [uniq[k] for k in sorted(uniq)]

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
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=os.path.join(ROOT, "sbom.cdx.json"))
    ap.add_argument("--version", default=None)
    args = ap.parse_args()
    version = args.version or read_version()
    bom = build_sbom(version)
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8", newline="\n") as f:
        json.dump(bom, f, ensure_ascii=False, indent=2)
        f.write("\n")
    comps = bom["components"]
    with_lic = sum(1 for c in comps if c.get("licenses"))
    print(f"SBOM written: {args.out} (version={version}, components={len(comps)}, with_license={with_lic})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
