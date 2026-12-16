#!/usr/bin/env python3
"""账本候选生成器（只读，不写账本本体）。

背景
----
`docs/PROVENANCE-LEDGER.csv` 是人写的账本，当前有 130 个"带第三方便用标记词但不在账本"
的文件（记 `LEDGER-GAP-130`，见 `docs/GATE.md`）。逐个手抄容易漏、也难复核，所以这里给一个
**只读**生成器：按 01 §1.3 #6 的 9 词口径扫 `src/`，产出候选清单
`docs/PROVENANCE-LEDGER.auto.csv`（列：`path,loc,hit_terms,first_hit_line`），
人工只在这份候选上补 `grade` / `disposition` 两列，再合并进账本。

它**不**改 `docs/PROVENANCE-LEDGER.csv`：自动产物不进账本本体，否则"谁改的、为什么"就看不见了。

词表口径（与 01 号交付文档一致，Wave H 扩展）
-----------------------------------------------
    wg2 | wgestures | altsnap | altdrag | smoothscroll | tantivy | liquiddx11 | liquidglass | poncipp
    | capslock-plus | capslockplus | autohotkey | ahk      ← Wave H：旧版键盘脚本（CapsLock+）行为面

用法
----
    python tools/ledger_scan.py [--root src] [--out docs/PROVENANCE-LEDGER.auto.csv]

退出码：0 = 正常产出（是否有未登记文件都不影响退出码；这是生成器不是门禁）。
"""
from __future__ import annotations

import argparse
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

TERMS = ["wg2", "wgestures", "altsnap", "altdrag", "smoothscroll", "tantivy", "liquiddx11", "liquidglass", "poncipp",
         "capslock-plus", "capslockplus", "autohotkey", "ahk"]
TERM_RE = re.compile("|".join(TERMS), re.IGNORECASE)

SKIP_DIRS = {".git", "bin", "obj", "bin2", "node_modules", "__pycache__", "target", ".vs"}
TEXT_SUFFIXES = {".cs", ".rs", ".md", ".txt", ".json", ".xml", ".xaml", ".csproj", ".props", ".targets",
                 ".toml", ".inc", ".hlsl", ".py", ".cfg", ".csv", ".tsv", ".ps1", ".sh"}


def iter_source_files(root: str):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS)
        for name in sorted(filenames):
            if os.path.splitext(name)[1].lower() not in TEXT_SUFFIXES:
                continue
            full = os.path.join(dirpath, name)
            yield os.path.relpath(full, ROOT).replace("\\", "/"), full


def scan(root: str) -> list[tuple[str, int, str, int]]:
    """返回 (相对路径, loc=wc-l, 命中词集合, 首次命中行号)。"""
    rows: list[tuple[str, int, str, int]] = []
    for rel, full in iter_source_files(root):
        try:
            text = open(full, encoding="utf-8-sig", errors="replace").read()
        except OSError:
            continue
        hits: set[str] = set()
        first = 0
        for lineno, line in enumerate(text.splitlines(), start=1):
            for m in TERM_RE.finditer(line):
                hits.add(m.group(0).lower())
                if not first:
                    first = lineno
        if not hits:
            continue
        loc = open(full, "rb").read().count(b"\n")  # 口径 = wc -l
        rows.append((rel, loc, "|".join(sorted(hits)), first))
    return rows


def main() -> int:
    ap = argparse.ArgumentParser(description="账本候选生成器（只读）")
    ap.add_argument("--root", default=os.path.join(ROOT, "src"))
    ap.add_argument("--out", default=os.path.join(ROOT, "docs", "PROVENANCE-LEDGER.auto.csv"))
    args = ap.parse_args()

    rows = scan(args.root)
    lines = [
        "# PROVENANCE-LEDGER.auto.csv —— 自动生成的**候选**清单，不是账本本体",
        "# 生成器：tools/ledger_scan.py（只读）；口径：9 词 " + " | ".join(TERMS),
        "# 人工只补 grade / disposition 两列，再合并进 docs/PROVENANCE-LEDGER.csv",
        "path,loc,hit_terms,first_hit_line",
    ]
    for rel, loc, hits, first in sorted(rows):
        lines.append(f"{rel},{loc},{hits},{first}")
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    print(f"ledger candidates written: {args.out} (files={len(rows)})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
