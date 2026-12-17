#!/usr/bin/env python3
r"""发行物符号门禁（R-16 / D-07）。

背景
----
`PublishSingleFile=true` + 框架依赖模式下，托管程序集被打进 `InputPlus.exe`，
且**未压缩**（`EnableCompressionInSingleFile` 在框架依赖模式开不了，见 csproj 注释）。
所以 exe 里可以按字节搜到类型名/字符串。历史上就出现过：发行物含 `SelfTest*`
分部、旧滚动引擎符号、以及本机路径/用户名。这个门禁在写 `SHA256SUMS.txt` 之前
把这类残留拦住 —— 一旦命中就直接失败，不允许带病发布。

判据（四组，全部区分大小写）
------------------------------
  1. 旧引擎符号  12 个退役类型名（WgEngine/WgPath/WgStroke/WgVec2/WgCorner/WgMath/WgPrefs/WgStep/
                 WgStrokeStep/WgCornerStep/WgStrokeDistance ×11 + 三个 Wg2 前缀名 Wg2EdgeTrack/
                 Wg2Triggers/Wg2Color）、WGesturesImporter / WGesturesPrefs / 「WGestures 2」、
                 AltDrag\w* / AltSnap\w* / SnapEngine / SmoothScroll / ScrollMath / ScrollPulse /
                 FrameClock / WheelGate / WheelVerdict
  2. 诊断残留    SelfTest（证明 `-p:IncludeDiagnostics=false` 真的生效）
  3. 本轮清理项  QuickAchieve / MacroRepair / repair-quickachieve（防回归入包）
  4. 隐私        \b64381\b / D:\\Downloads / D:\\Local AI / C:\\Users\\64381 /
                 AltSnap-main / altdrag-master

  ⚠ Wave E 收窄（GATE-RULE-W3W4，见 docs/GATE.md §6）：原来那两条「\bWg[A-Z]\w*」「WGestures?」
  会连**发布过的配置键名**与 6 条互操作文案一起拦下。Wave M 已把 3 个阈值 wire 键改名为
  AlignThreshold / AlignImmediateThreshold / AlignTieMargin（旧名只读兼容，只在 GestureOptionsWire
  的 Legacy* 常量里），互作文案已从资源移除；判据正则保持逐名列举，不放宽。
  原 `\bWg[A-Z]\w*` 因 `2` 不是大写字母，从来没拦过 Wg2EdgeTrack/Wg2Triggers/Wg2Color，
  收窄时顺手补上（真空白，不是放宽）。

检索引擎
--------
同一组正则在**两种编码**上各搜一遍：
  · ASCII（原样字节）；
  · UTF-16LE（`data[0::2]` 与 `data[1::2]` 两条"偶/奇对齐"的 ASCII 投影 ——
    托管字符串在 PE 里就是 UTF-16LE，ASCII 正则在投影上仍然有效，`\b` 也不会失效）。

白名单
------
`tools/symbols_allowlist.txt`，每行 `模式#理由#负责人#到期版本`（`#` 后可省，但
理由与负责人必填，否则本脚本直接失败）。**禁止**在源码/脚本里写行内注释自授权；
白名单是独立文件，改动会单独进 diff、单独被审阅。被白名单放行的条目仍会打印为
`ALLOW <file> <pattern> x<n>`，保证审计可见。

用法
----
    python tools/check_symbols.py --dir <发行物目录> [--pattern "*.exe,*.dll"]

退出码：0 = 全部通过；1 = 有命中（或白名单文件格式不合法）；2 = 参数/目录错误。
"""
from __future__ import annotations

import argparse
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ALLOWLIST = os.path.join(ROOT, "tools", "symbols_allowlist.txt")

# (组名, 正则)：区分大小写；`\b` 只对 ASCII 词字符边界成立，正合此处需要。
GROUPS: list[tuple[str, str]] = [
    # GATE-RULE-W3W4：逐名列举的退役类型名（原 `\bWg[A-Z]\w*` 会连当时的配置键一起拦）
    ("old-engine", r"\bWg(?:2(?:EdgeTrack|Triggers|Color)|Engine|Path|Stroke|Vec2|Corner|Math|Prefs|Step|StrokeStep|CornerStep|StrokeDistance)\b"),
    ("old-engine", r"AltDrag\w*"),
    ("old-engine", r"AltSnap\w*"),
    # GATE-RULE-W3W4：只拦退役的两个类名与「WGestures 2」（互作文案已随 Wave M 从资源移除）
    ("old-engine", r"WGestures(?:Importer|Prefs|2)"),
    ("old-engine", r"\bSnapEngine\b"),
    ("old-engine", r"SmoothScroll"),
    ("old-engine", r"ScrollMath"),
    ("old-engine", r"ScrollPulse"),
    ("old-engine", r"FrameClock"),
    ("old-engine", r"\bWheelGate\b"),
    ("old-engine", r"WheelVerdict"),
    # 用词边界而不是裸子串：`IsSelfTestProcess` / `CaptureSelfTest` / `HookSelfTest`
    # 是产品自身的运行时标识（自检模式检测），必须留在发行物里；
    # 被剥掉的诊断分部是独立类型名 `SelfTest`，在元数据里是整串，`\bSelfTest\b` 仍能命中。
    ("diagnostics", r"\bSelfTest\b"),
    ("cleanup", r"QuickAchieve"),
    ("cleanup", r"MacroRepair"),
    ("cleanup", r"repair-quickachieve"),
    ("privacy", r"\b64381\b"),
    ("privacy", r"D:\\Downloads"),
    # Wave L-1：开发机的源码根目录与用户目录同样属于本机信息 —— 自检源码/发行物里
    # 带上它们，和带上用户名是同一种泄露。规则只匹配字面路径，不影响正常文案。
    ("privacy", r"D:\\Local AI"),
    ("privacy", r"C:\\Users\\64381"),
    ("privacy", r"AltSnap-main"),
    ("privacy", r"altdrag-master"),
]

DEFAULT_PATTERNS = ["*.exe", "*.dll"]


def load_allowlist(path: str) -> tuple[dict[str, tuple[str, str, str]], list[str]]:
    """读白名单。返回 (模式 -> (理由, 负责人, 到期版本), 格式错误列表)。

    允许 `#` 开头的整行注释与空行。每条必须四段：模式#理由#负责人#到期版本。
    理由或负责人为空 ⇒ 记为格式错误（门禁拒绝运行，避免"默认放行"）。
    """
    entries: dict[str, tuple[str, str, str]] = {}
    problems: list[str] = []
    if not os.path.exists(path):
        return entries, problems
    with open(path, encoding="utf-8-sig") as f:
        for lineno, raw in enumerate(f, start=1):
            line = raw.rstrip("\n").rstrip("\r").strip()
            if not line or line.startswith("#"):
                continue
            parts = [p.strip() for p in line.split("#", 3)]
            if len(parts) < 4 or not parts[1] or not parts[2]:
                problems.append(f"{path}:{lineno}: 白名单条目必须形如 模式#理由#负责人#到期版本（理由与负责人不得为空）")
                continue
            entries[parts[0]] = (parts[1], parts[2], parts[3])
    return entries, problems


def collect_files(directory: str, patterns: list[str]) -> list[str]:
    out: list[str] = []
    for name in sorted(os.listdir(directory)):
        full = os.path.join(directory, name)
        if not os.path.isfile(full):
            continue
        low = name.lower()
        for pat in patterns:
            if low.endswith(pat.lstrip("*").lower()):
                out.append(full)
                break
    return out


def _is_text_byte(chunk: bytes) -> bool:
    """投影里的一个字符是否"像文本"：字符串结束符 0x00 或可打印 ASCII。"""
    return chunk == b"" or chunk == b"\x00" or 0x20 <= chunk[0] <= 0x7E


def search(data: bytes, rx: re.Pattern[bytes]) -> int:
    r"""在 ASCII 与两条 UTF-16LE 投影上各搜一遍，返回总命中次数。

    UTF-16LE 投影（`data[0::2]` / `data[1::2]`）把任意二进制都摊成字符流，
    短正则（如 `\bWg[A-Z]\w*` 只要 3 个字符）会在代码/资源字节上撞出假阳
    （实测：TinyPinyin.dll 撞出 `WgUPM`、`WgE`，apphost exe 撞出 `WgJ`）。
    故 UTF-16LE 一侧额外要求命中片段的**前后邻字符也是文本**（可打印 ASCII 或
    字符串结束符 0x00）—— 真实托管字符串满足这个条件，随机字节序列不满足。
    """
    hit = len(rx.findall(data))
    if hit:
        return hit
    for offset in (0, 1):
        proj = data[offset::2]
        for m in rx.finditer(proj):
            if _is_text_byte(proj[m.start() - 1:m.start()]) and _is_text_byte(proj[m.end():m.end() + 1]):
                hit += 1
    return hit


def main() -> int:
    ap = argparse.ArgumentParser(description="发行物符号门禁")
    ap.add_argument("--dir", required=True, help="发布输出目录（只看当层 *.exe / *.dll）")
    ap.add_argument("--pattern", default=",".join(DEFAULT_PATTERNS), help="逗号分隔的文件名后缀通配")
    ap.add_argument("--allowlist", default=ALLOWLIST, help="白名单文件（默认 tools/symbols_allowlist.txt）")
    args = ap.parse_args()

    directory = os.path.abspath(args.dir)
    if not os.path.isdir(directory):
        print(f"目录不存在：{directory}", file=sys.stderr)
        return 2

    entries, problems = load_allowlist(args.allowlist)
    if problems:
        print("SYMBOL GATE FAILED (allowlist malformed):")
        for p in problems:
            print("  - " + p)
        return 1

    patterns = [p.strip() for p in args.pattern.split(",") if p.strip()]
    files = collect_files(directory, patterns)
    if not files:
        print(f"SYMBOL GATE FAILED: 目录里没有可扫文件（pattern={patterns}）：{directory}")
        return 1

    compiled = {raw: (group, re.compile(raw.encode("ascii"), re.ASCII)) for group, raw in GROUPS}

    hits: list[str] = []
    allowed: list[str] = []
    total_bytes = 0
    for path in files:
        with open(path, "rb") as f:
            data = f.read()
        total_bytes += len(data)
        name = os.path.basename(path)
        for raw, (group, rx) in compiled.items():
            n = search(data, rx)
            if not n:
                continue
            if raw in entries:
                reason, owner, expiry = entries[raw]
                allowed.append(f"ALLOW {name} {raw} [{group}] x{n} 理由={reason} 负责人={owner} 到期={expiry}")
            else:
                hits.append(f"HIT {name} {raw} [{group}] x{n}")

    for line in sorted(allowed):
        print(line)
    if hits:
        print("SYMBOL GATE FAILED:")
        for line in sorted(hits):
            print("  " + line)
        return 1
    print(f"SYMBOL GATE PASSED (files={len(files)} bytes={total_bytes})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
