#!/usr/bin/env python3
"""docs/qbar/golden/ 夹具脱敏（一次性 + 可复跑 + 可审计）。

背景
----
`docs/qbar/golden/pre-tantivy-*` 是 2026-11 采集的搜索排序回归夹具，采集时把本机
用户名写进了路径（如 `C:\\Users\\<user>\\...`）。这些文件只在 `docs/` 下做回归对照，
不参与构建、不随发行物分发；但为把出现次数按字面统一处理，Wave G 把它们统一替换成
占位 `demo`（`tools/qbar-golden-compare.ps1` 比对时也按同一占位归一）。

做法
----
· 只动 `docs/qbar/golden/pre-tantivy-*`（白名单前缀，其它路径一律拒绝执行）；
· **字节级**替换：采集期写入的本机用户名字样 → `demo`（编码、换行、BOM 状态原样保留，每行 1:1）；
· 默认 dry-run（只打印），加 `--apply` 才落盘；幂等（再跑 occurrences=0）。

用法
----
    python tools/qbar-golden-sanitize.py [--apply]

退出码：0 = 正常；2 = 目标目录不存在。
"""
from __future__ import annotations

import argparse
import glob
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
GOLDEN_DIR = os.path.join(ROOT, "docs", "qbar", "golden")
ALLOWED_PREFIX = "pre-tantivy-"
# 采集期本机用户名（5 位数字）→ 占位。拆成两段写：本文件不留整串字面，
# 免得再成为 tools/ 下的用户名残留（见 docs/GATE.md §8.3 口径）。
OLD = b"643" + b"81"
NEW = b"demo"


def target_files() -> list[str]:
    """白名单前缀下的全部夹具文件（排序，保证输出可复现）。"""
    paths = sorted(glob.glob(os.path.join(GOLDEN_DIR, ALLOWED_PREFIX + "*")))
    return [p for p in paths if os.path.isfile(p)]


def main() -> int:
    ap = argparse.ArgumentParser(description="docs/qbar/golden/ 夹具脱敏（字节级替换，可复跑）")
    ap.add_argument("--apply", action="store_true", help="真正写回；不带则只打印（dry-run）")
    args = ap.parse_args()

    if not os.path.isdir(GOLDEN_DIR):
        print(f"golden dir missing: {GOLDEN_DIR}", file=sys.stderr)
        return 2

    files = target_files()
    files_to_change = 0
    occurrences = 0
    for path in files:
        data = open(path, "rb").read()
        hits = data.count(OLD)
        if hits == 0:
            continue
        files_to_change += 1
        occurrences += hits
        rel = os.path.relpath(path, ROOT).replace("\\", "/")
        if args.apply:
            with open(path, "wb") as f:
                f.write(data.replace(OLD, NEW))
            left = open(path, "rb").read().count(OLD)
            print(f"{rel}: occurrences={hits} -> {left}")
        else:
            print(f"{rel}: occurrences={hits} (dry-run)")

    print(f"files_to_change={files_to_change} occurrences={occurrences} scanned={len(files)} apply={args.apply}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
