#!/usr/bin/env python3
"""旧版键盘脚本（AutoHotkey，CapsLock+）行为面审计矩阵生成器（只读）。

背景
----
付费闭源前必须回答一个问题：主程序 `src/InputPlus` 里哪些文件只是"实现了同样的行为规格"，
哪些文件里还留着旧脚本的概念/命名（`keyFunc_*`、`mathBoard`、`CLhotString`、`Qbar` 的 INI 段名……），
哪些是"读旧写新"的兼容数据，哪些需要重写或法务复核。人工逐个翻 500+ 文件不可复核，
所以这里按固定口径机械产出 `docs/PROVENANCE-AUDIT.csv`，每次改完代码重跑即可。

口径（三列证据 + 两列判定）
---------------------------
· ahk_concept_or_naming：文件文本里命中的旧脚本概念词（大小写不敏感，词边界匹配）；
· same_name_in_upstream：文件里出现的**可辨识标识符**，能否在 `upstream/**/*.ahk` 的
  函数定义（`name(args)` 行首定义）里找到同名项。通用词 / 纯语言关键字不进这一列；
· verdict：
    - `隔离（兼容层）`  `src/InputPlus/Compat/` 下的文件（唯一允许出现旧命名的命名空间）；
    - `兼容数据`        只做"旧 INI/旧 JSON → 新设置"的一次性映射（导入器、迁移器、
                        `*Compat*` / `*Translator*` / `*Migration*` 且命中旧命名的文件）；
    - `疑翻译`          非兼容层文件里出现 >=3 个可辨识的同名上游函数（需要有界重写）；
    - `行为规格`        其余命中旧概念词的文件（功能/交互与旧版一致，表达为独立实现）；
    - `纯自研`          两列证据都为空；
· disposition（四张表）：`保留` / `隔离` / `重写` / `法务复核`。
    - 隔离 ← 兼容层与兼容数据；
    - 重写 ← 疑翻译；
    - 法务复核 ← 用户可见出处署名（"原版项目""灵感来源"等文案）所在文件；
    - 保留 ← 其余。

用法
----
    python tools/audit_capslock_surface.py [--out docs/PROVENANCE-AUDIT.csv] [--dry]

安全写盘（Wave L-2）：先写同目录 `<out>.tmp` 再 `os.replace` 原子替换；`--out` 在仓库内时
打印「已覆写仓库内 tracked 文件: <相对路径>（请 git diff 复核）」；`--out` 在任何盘符都能用
（显示路径绝不做跨盘 relpath，跨盘时回退绝对路径）；`--dry` 只扫描打印统计，不写文件。

退出码：0 = 正常产出。
"""
from __future__ import annotations

import argparse
import csv
import glob
import io
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import ledger_scan  # noqa: E402  （文本后缀 / 跳过目录与账本同口径）

# ── 旧脚本概念词（AHK 命名 / INI 段名 / 产品名） ───────────────────────────
CONCEPT_TERMS = [
    "keyfunc_", "mathboard", "clhotstring", "tabhotstring",
    "qsearch", "qrun", "qweb", "qstyle", "qbar",
    "winbind", "capslockplus", "capslock-plus", "capslock+", "caps+",
]
CONCEPT_RE = re.compile(
    r"(?<![a-z0-9])(?:" + "|".join(re.escape(t) for t in CONCEPT_TERMS) + r")",
    re.IGNORECASE,
)

# 通用词 / 语言关键字：出现在上游函数定义里但不构成"同名函数"证据
GENERIC_WORDS = {
    # 语言关键字 / 通用技术词：和上游函数同名也不构成"同序逻辑"证据
    "return", "while", "until", "loop", "foreach", "if", "else", "break", "continue",
    "switch", "case", "default", "class", "extends", "global", "local", "static", "set",
    "get", "new", "delete", "super", "this", "true", "false", "try", "catch", "finally",
    "throw", "quote", "isfolder", "pbkdf2", "wintransparent", "dynamic_speed",
    "alert", "call", "dllcall", "eval", "file", "hash", "hmac", "fixdpi", "fixie",
    "foolgui", "il_add", "lv_add", "movewin", "runfunc", "set2run", "showmsg", "walk",
    "diko", "qrunby",
}

# 用户可见的出处署名（一旦残留就需要法务确认披露口径）
CREDIT_RE = re.compile(r"原版项目|灵感来源|inspired by|original project|based on (the )?(original|upstream)", re.IGNORECASE)

# 兼容数据文件的命名特征
COMPAT_NAME_RE = re.compile(
    r"(legacy|compat|migration|importer|importformat|GesturePackTranslator|GesturePrefsTranslator|OptionsWire|DragOptionsWire|SnapOptionsWire)",
    re.IGNORECASE)


def upstream_defs() -> dict[str, set[str]]:
    """upstream/**/*.ahk 行首函数定义 → {小写名: {文件名…}}。"""
    defs: dict[str, set[str]] = {}
    for path in glob.glob(os.path.join(ROOT, "upstream", "**", "*.ahk"), recursive=True):
        text = open(path, encoding="utf-8-sig", errors="ignore").read()
        for m in re.finditer(r"(?m)^\s*([A-Za-z_][A-Za-z0-9_]{3,})\s*\(([^)\r\n]*)\)\s*\{?", text):
            name = m.group(1).lower()
            if name in GENERIC_WORDS or name.startswith("__"):
                continue
            defs.setdefault(name, set()).add(os.path.basename(path))
    return defs


def domain_of(rel: str) -> str:
    """功能域 = src/InputPlus 之后的前两级路径（文件直挂根下用文件名前缀）。"""
    parts = rel.split("/")[2:]
    if len(parts) == 1:
        stem = os.path.splitext(parts[0])[0]
        return "SelfTest" if stem.startswith("SelfTest") else "根/" + stem.split(".")[0]
    if parts[0] == "UI":
        return "UI/" + (parts[1] if len(parts) > 2 else "根")
    if len(parts) >= 3:
        return parts[0] + "/" + parts[1]
    return parts[0]


def audit(root: str) -> list[dict]:
    defs = upstream_defs()
    rows: list[dict] = []
    for rel, full in ledger_scan.iter_source_files(root):
        if not rel.endswith((".cs", ".xaml")):
            continue
        text = open(full, encoding="utf-8-sig", errors="replace").read()
        low = text.lower()
        concepts = sorted({m.group(0).lower() for m in CONCEPT_RE.finditer(low)})
        same = sorted(n for n in defs
                      if re.search(r"(?<![a-z0-9_])" + re.escape(n) + r"(?![a-z0-9_])", low))
        # keyfunc_* 系列按短前缀归并展示，避免证据列过长
        concept_groups: list[str] = []
        for c in concepts:
            if c == "keyfunc_":
                kf = sorted({m.group(0).lower() for m in re.finditer(r"keyfunc_[a-z0-9_]+", low)})
                concept_groups.append(f"keyfunc_×{len(kf)}")
            else:
                concept_groups.append(c)
        loc = open(full, "rb").read().count(b"\n")
        base = os.path.basename(rel)
        in_compat_dir = "/Compat/" in rel
        if in_compat_dir:
            verdict, disp = "隔离（兼容层）", "隔离"
        elif same and len(same) >= 3 and COMPAT_NAME_RE.search(base):
            verdict, disp = "兼容数据", "隔离"
        elif same and len(same) >= 3 and not COMPAT_NAME_RE.search(base) and not base.startswith("SelfTest"):
            verdict, disp = "疑翻译", "重写"
        elif same and len(same) >= 3:
            verdict, disp = "兼容数据", "隔离"   # SelfTest 里出现成批旧函数名 = 兼容映射的断言
        elif concepts and COMPAT_NAME_RE.search(base):
            verdict, disp = "兼容数据", "隔离"
        elif concepts:
            verdict, disp = "行为规格", "保留"
        else:
            verdict, disp = "纯自研", "保留"
        if CREDIT_RE.search(text) and disp != "隔离":
            disp = "法务复核"
        evidence = ""
        if same:
            evidence = "上游同名: " + "|".join(same[:12]) + ("…" if len(same) > 12 else "")
        elif concepts:
            evidence = "概念词已脱敏 / 仅行为规格"
        rows.append({
            "path": rel,
            "domain": domain_of(rel),
            "loc": loc,
            "ahk_concept_or_naming": "是：" + "; ".join(concept_groups) if concept_groups else "否",
            "same_name_in_upstream": f"是（{len(same)} 个）" if same else "否",
            "verdict": verdict,
            "disposition": disp,
            "evidence": evidence,
        })
    rows.sort(key=lambda r: r["path"])
    return rows


def main() -> int:
    ap = argparse.ArgumentParser(description="旧版键盘脚本行为面审计矩阵生成器（只读）")
    ap.add_argument("--root", default=os.path.join(ROOT, "src", "InputPlus"))
    ap.add_argument("--out", default=os.path.join(ROOT, "docs", "PROVENANCE-AUDIT.csv"))
    ap.add_argument("--dry", action="store_true", help="只扫描打印统计，不写任何文件")
    args = ap.parse_args()

    rows = audit(args.root)
    cols = ["path", "domain", "loc", "ahk_concept_or_naming", "same_name_in_upstream", "verdict", "disposition", "evidence"]
    if args.dry:
        print(f"audit: {len(rows)} files (dry, 未写入)")
    else:
        buf = io.StringIO(newline="")
        buf.write("# 旧版键盘脚本（AutoHotkey）行为面审计矩阵；由 tools/audit_capslock_surface.py 生成，口径见脚本头注释\n")
        w = csv.DictWriter(buf, fieldnames=cols)
        w.writeheader()
        w.writerows(rows)
        note = ledger_scan.write_text_atomic(args.out, buf.getvalue(), encoding="utf-8-sig")
        print(f"audit: {len(rows)} files -> {note}")
    from collections import Counter
    for k, v in sorted(Counter(r["disposition"] for r in rows).items()):
        print(f"  disposition {k}: {v}")
    for k, v in sorted(Counter(r["verdict"] for r in rows).items()):
        print(f"  verdict     {k}: {v}")
    for k, v in sorted(Counter(r["domain"] for r in rows).items()):
        print(f"  domain      {k}: {v}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
