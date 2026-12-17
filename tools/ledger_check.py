#!/usr/bin/env python3
"""账本机检门禁（D-13）：docs/PROVENANCE-LEDGER.csv 的结构 / 枚举 / 存在性 / loc / 覆盖。

背景
----
账本是人写的文件级来源登记（`path,loc,risk,source,grade,disposition,owner,status`）。
它会烂在两个地方：① 文件还在、loc 早就不对或文件已删；② 9 词扫描里有命中、账本里没行。
这个脚本把这两件事变成一条命令（默认严格：不是 0 就是门禁失败，没有 --strict 开关）。

口径（与 docs/GATE.md §8.3 一致）
--------------------------------
· `loc` = 字节 `\\n` 计数（`open(p,'rb').read().count(b"\\n")`），与 `ledger_scan.scan` 同口径，
  不是 `splitlines()` —— 差 1 的口径不得混用；
· 扫描复用同目录 `tools/ledger_scan.py` 的 `scan(root)`（词表、跳过目录、文本后缀都在那边），
  本脚本**不复制**词表；
· **集合 / 说明行**不查存在性与 loc、不计覆盖、不查重复：`path` 含 `*`、以 `/` 结尾、
  `loc` 不是纯十进制整数（`约1.1MB` / `—` / `5/790/1311` / `349 个`）、或 `path` 含 `（` / ` 等 `；
· `status` 以 `DELETED_` 开头时文件可以不在盘上（已删）。

检查项
------
C1 结构：首行 `#` 注释；表头 = 8 列固定（末尾可多一列 `commit`）；数据行列数 == 表头列数、前 8 列非空
C2 状态枚举：`status` ∈ 已知取值（含 Wave G 新增 `DONE_WG` / `DELETED_WG`、Wave H 新增 `DONE_WAVEH` / `DELETED_WAVEH`、Wave J 新增 `DONE_WAVEJ`、Wave K 新增 `DONE_WAVEK` / `DELETED_WAVEK`）
C3 存在性：非集合行且 `status` 不以 `DELETED_` 开头 → `<仓根>/<path>` 必须存在
C4 loc：非集合行 → `loc` 为整数且 == 该文件字节 `\\n` 计数
C5 覆盖：`ledger_scan.scan(root)` 的每个命中文件必须有一条**字面行**（path 完全相等）；同一字面 path 不得重复
C6 （可选）表头有 `commit` 列时：非空值须 `^[0-9a-f]{7,40}$`；仓内有 `.git` 时 `git cat-file -e <sha>^{commit}` 须成立

用法
----
    python tools/ledger_check.py [--ledger docs/PROVENANCE-LEDGER.csv] [--root src] [--json] [--verbose]

退出码：0 = violations==0；1 = 有违规（仍打印结果）；2 = 用法 / 文件缺失。
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import ledger_scan  # noqa: E402  （同目录；9 词表与 loc 口径的唯一真源）

ROOT = ledger_scan.ROOT
HEADER_BASE = ["path", "loc", "risk", "source", "grade", "disposition", "owner", "status"]
HEADER_OPTIONAL = HEADER_BASE + ["commit"]
STATUSES = {
    "DONE_W0", "DONE_BATCH1", "DONE_W5", "DONE_W5_SUPPLEMENT", "CLEANED_W1", "CLEANED_W2",
    "DONE_WAVEE", "DELETED_W2", "DELETED_WAVEE", "IN_PROGRESS",
    "DONE_WG", "DELETED_WG",
    "DONE_WAVEH", "DELETED_WAVEH",
    "DONE_WAVEJ",
    "DONE_WAVEK", "DELETED_WAVEK",
}
COMMIT_RE = re.compile(r"^[0-9a-f]{7,40}$")


def is_summary_row(path: str, loc: str) -> bool:
    """集合 / 说明行：豁免存在性（C3）与 loc（C4）、不计覆盖（C5）、不查重复。"""
    if "*" in path:
        return True
    if path.endswith("/"):
        return True
    if not loc.isdigit():
        return True
    if "（" in path or " 等 " in path:
        return True
    return False


def _git_has_commit(sha: str) -> bool:
    """仓内有 .git 时：git cat-file -e <sha>^{commit} 是否成立。"""
    if not os.path.isdir(os.path.join(ROOT, ".git")):
        return True  # 不在 git 里 → 跳过该检查
    try:
        r = subprocess.run(["git", "cat-file", "-e", sha + "^{commit}"],
                           cwd=ROOT, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return r.returncode == 0
    except OSError:
        return True


def check(ledger_path: str, root: str, verbose: bool = False) -> dict:
    """返回 {rows, exact, summary, scanned, covered, missing, violations}。"""
    violations: list[dict] = []

    def bad(line: int, rule: str, path: str, message: str) -> None:
        violations.append({"line": line, "rule": rule, "path": path, "message": message})

    with open(ledger_path, encoding="utf-8-sig") as f:
        lines = f.read().splitlines()

    # ── C1 结构：首行必须是 # 注释 ──────────────────────────────
    first_idx = next((i for i, l in enumerate(lines) if l.strip()), None)
    if first_idx is None or not lines[first_idx].lstrip("\ufeff").startswith("#"):
        bad((first_idx or 0) + 1, "C1", "(file)", "第 1 行必须是 # 开头的口径注释行")

    # 表头 = 第一条既非空、也不以 # 开头的行
    header_idx = next((i for i, l in enumerate(lines)
                       if l.strip() and not l.lstrip("\ufeff").startswith("#")), None)
    if header_idx is None:
        bad(1, "C1", "(file)", "找不到表头行（path,loc,risk,source,grade,disposition,owner,status）")
        return {"rows": 0, "exact": 0, "summary": 0, "scanned": 0, "covered": 0,
                "missing": [], "violations": violations}

    header = [c.strip() for c in lines[header_idx].split(",")]
    if header not in (HEADER_BASE, HEADER_OPTIONAL):
        bad(header_idx + 1, "C1", "(header)",
            "表头必须是 " + ",".join(HEADER_BASE) + "（末尾可多一列 commit），实际：" + ",".join(header))
    ncols = len(header)
    has_commit = header == HEADER_OPTIONAL
    if has_commit and not os.path.isdir(os.path.join(ROOT, ".git")):
        if verbose:
            print("skip commit check (no .git)")

    # ── 逐数据行 ────────────────────────────────────────────────
    rows = 0
    exact = 0
    summary = 0
    literal_lines: dict[str, list[int]] = {}   # 字面 path -> [行号…]（C5 覆盖与重复）
    for i in range(header_idx + 1, len(lines)):
        lineno = i + 1
        raw = lines[i]
        if not raw.strip() or raw.lstrip("\ufeff").startswith("#"):
            continue
        rows += 1
        cols = [c.strip() for c in raw.split(",")]
        if len(cols) != ncols:
            bad(lineno, "C1", cols[0] if cols else "", f"列数 {len(cols)} != 表头 {ncols}")
            continue
        if any(not c for c in cols[:8]):
            bad(lineno, "C1", cols[0], "前 8 列不得为空（grade 可写 —，owner 必须填）")
            continue

        path, loc, status = cols[0], cols[1], cols[7]
        if status not in STATUSES:
            bad(lineno, "C2", path, f"status「{status}」不在枚举内")
        if has_commit:
            commit = cols[8] if len(cols) > 8 else ""
            if commit:
                if not COMMIT_RE.match(commit):
                    bad(lineno, "C6", path, f"commit「{commit}」不是 7–40 位十六进制")
                elif not _git_has_commit(commit):
                    bad(lineno, "C6", path, f"commit {commit} 不在本仓历史里")

        if is_summary_row(path, loc):
            summary += 1
            if verbose:
                print(f"row {lineno}: summary {path}")
            continue

        exact += 1
        literal_lines.setdefault(path, []).append(lineno)
        if verbose:
            print(f"row {lineno}: exact {path} loc={loc} status={status}")

        if not status.startswith("DELETED_"):
            full = os.path.join(ROOT, path)
            if not os.path.exists(full):
                bad(lineno, "C3", path, "文件不存在（不存在的行请标 DELETED_*，或删行）")
            else:
                if not loc.isdigit():
                    bad(lineno, "C4", path, f"loc「{loc}」不是整数")
                else:
                    actual = open(full, "rb").read().count(b"\n")
                    if int(loc) != actual:
                        bad(lineno, "C4", path, f"loc {loc} != 实测 wc -l {actual}")

    # ── C5 覆盖：扫描命中必须有字面行 ──────────────────────────
    scanned = ledger_scan.scan(root)
    missing: list[str] = []
    covered = 0
    for rel, _loc, _hits, _first in scanned:
        if rel in literal_lines:
            covered += 1
        else:
            missing.append(rel)
            bad(0, "C5", rel, "9 词扫描命中但账本无字面行（loc/命中词见 tools/ledger_scan.py 输出）")
    for path, lns in sorted(literal_lines.items()):
        if len(lns) > 1:
            for ln in lns[1:]:
                bad(ln, "C5", path, "字面 path 重复（第 " + ",".join(str(x) for x in lns) + " 行）")

    return {
        "rows": rows,
        "exact": exact,
        "summary": summary,
        "scanned": len(scanned),
        "covered": covered,
        "missing": missing,
        "violations": violations,
    }


def main() -> int:
    ap = argparse.ArgumentParser(description="账本机检门禁（只读，不改账本）")
    ap.add_argument("--ledger", default=os.path.join(ROOT, "docs", "PROVENANCE-LEDGER.csv"))
    ap.add_argument("--root", default=os.path.join(ROOT, "src"))
    ap.add_argument("--json", action="store_true", help="按 JSON 输出同一份结果")
    ap.add_argument("--verbose", action="store_true", help="逐行打印分类（summary / exact）")
    args = ap.parse_args()

    if not os.path.exists(args.ledger):
        print(f"ledger not found: {args.ledger}", file=sys.stderr)
        return 2

    result = check(args.ledger, args.root, args.verbose)
    nbad = len(result["violations"])

    if args.json:
        print(json.dumps(result, ensure_ascii=False, indent=2))
    else:
        for v in result["violations"]:
            where = f"第{v['line']}行" if v["line"] else "扫描"
            print(f"{where} {v['rule']} {v['path']} {v['message']}")
        print(f"ledger_check: rows={result['rows']} exact={result['exact']} summary={result['summary']} "
              f"scanned={result['scanned']} covered={result['covered']} "
              f"missing={len(result['missing'])} violations={nbad}")

    return 1 if nbad else 0


if __name__ == "__main__":
    sys.exit(main())
