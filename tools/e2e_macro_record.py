"""真机端到端验证：`SendInput` 敲 5 2 1 5 2 1 → 程序录一次宏 → 断言宏里正好 12 个事件（6 颗键）。

为什么需要它（和单元断言的区别）：
    宏录制这条链是 低级键盘钩子 → HotkeyEngine → MacroRecorder，旁边还有一条
    Raw Input 直录 + 一条 Raw 兜底投喂，三条路喂同一颗物理按键，靠 `MacroRecorder`
    的去重（物理事件编号 pkt / 时间窗 + 来源）折成一颗。单元级断言只能证明
    「给定事件序列能生成 12 步」，证明不了真实输入链把用户按的 6 颗键
    **每一下都送到了录制器**：
      · 去重写错 → 12 变 24（1.9.19 现场那个 55 22 11）；
      · 兜底/钩子只剩一路 → 12 变 0（"点了开始录制完全没反应"）；
      · 自检探针漏进录制 → 多出一颗 F24。
    这些只在真机上现形。

被测程序侧（`--macro-e2e <毫秒>`，见 src/InputPlus/App.xaml.cs 的 RunMacroE2E）：
    跟着**正常启动**跑（钩子 / Raw Input / 兜底拓扑都照真实来），启动完成后
    在界面线程上：写标记 → 录 windowMs → 停止 → 把宏写进 settings → 退出。

本脚本只做这一件事，三个断言任一不满足就 sys.exit(1)：
    ① 日志 `[macro-e2e] 完成 evt=…` 的 evt **等于 12**（无噪声时；见下面的"噪声"）；
    ② 同时打印 `dedup=`（不强断言数值：宿主机钩子状态不定，可能是
       `hook=12 raw=12 dedup=12`，也可能是 `hook=0 raw=12 dedup=0`）；
    ③ 隔离目录 settings.json 里名为 `e2e-macro` 的宏：keyDown 6 步、keyUp 6 步，
       且按下顺序是 5,2,1,5,2,1。

噪声：录制器吃的是**全局**钩子，同一台机器上别人的鼠标点击 / 别的测试脚本的注入
也会进这次录制（实测到过两次 `mouseLeft` 混进来）。所以断言按**键**做：
5/2/1 必须正好 12 条（6 按 6 抬、顺序一致），其它事件单独计数并满足
`evt == 12 + 噪声条数`。这样"去重失效记成 24 条"照样红，"别人点了下鼠标"不会假红。
反过来说：**这条用例不能和其它注入型测试并行跑**。

两处"读不到"的坑（都靠被测程序自己的命令行出口绕开）：
    · `logs\\app.log` 是密文（每行 `CLP2:` 前缀，AES-GCM）→ 用 `--export-log <文件>` 解密；
    · `settings.json` 同样是密文 → 用 `--dump-settings-json` 解密成 `%TEMP%\\clp-settings.json`。
程序另外写了一份只含计数的明文 `logs\\macro-e2e.txt`（`start …` / `done evt=…`），
脚本靠它判"录制真的开始了"（轮询这个文件，比固定 sleep 可靠）和读结果。

用法：
    python tools/e2e_macro_record.py --exe "dist\\e2e-1.9.20\\InputPlus.exe"
    python tools/e2e_macro_record.py --exe "…\\InputPlus.exe" --repeat 3
    python tools/e2e_macro_record.py --exe "…\\InputPlus.exe" --repeat 3 --window 5000

依赖：只有 ctypes（本机没装 pywinauto / pyautogui / pynput / pillow，也不该装）。
"""

import argparse
import ctypes
import ctypes.wintypes as wt
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from datetime import datetime

u32 = ctypes.WinDLL("user32", use_last_error=True)
k32 = ctypes.WinDLL("kernel32", use_last_error=True)

INPUT_KEYBOARD = 1
KEYEVENTF_KEYUP = 0x0002

# 要敲的 6 颗键（虚拟键码）：5 2 1 5 2 1
VK_5 = 0x35
VK_2 = 0x32
VK_1 = 0x31
TAP_SEQUENCE = [VK_5, VK_2, VK_1, VK_5, VK_2, VK_1]
EXPECTED_KEY_NAMES = ["5", "2", "1", "5", "2", "1"]

# 期望的事件数 = 6 颗键 × (按下 + 抬起)
EXPECTED_EVENTS = 12
EXPECTED_KEYS = 6

# 每颗键：按下 → 抬起间隔；颗与颗之间的间隔。
# 60ms 足够让钩子和 Raw Input 都看到这一次独立按键（远大于去重的 80ms 判定窗之外
# 也无所谓：同一颗键的两条传输带同一个 pkt，靠编号配对，不靠时间）。
HOLD_SEC = 0.06
GAP_SEC = 0.14

# 等"录制真的开始"的上限。启动要解锁配置、迁移、装钩子，慢机器 3~5 秒很正常。
START_TIMEOUT_SEC = 12.0

# ★ 看到"开始录制"标记之后**再等一会儿**才敲第一颗键。
#
# 这不是随手加的保守值，是实测出来的：三次连跑里有一次第一颗键的 **keyDown** 丢了
# （宏里 down=5 up=6，且那颗 keyUp 的 Raw Input 物理事件编号是 **#1** ——
# 说明这次按下连 `WM_INPUT` 都没产生，是**注入侧/系统输入栈**的竞态，
# 不是录制器丢事件：录制器把交给它的 11 条一条不落全记了）。
# 那次从"标记出现"到第一颗按下只隔了 ~26ms；正常那两次是 ~42ms。
# 所以录制开始后的头几十毫秒里，注入的第一颗按下可能根本不进系统输入栈。
# 250ms 在 4000ms 的窗口里完全不影响时序，却把这条竞态挡在外面。
SETTLE_AFTER_START_SEC = 0.25

# 敲完等进程自己退出（窗口 4000ms，敲键约 1.2s，留足余量）。
EXIT_TIMEOUT_SEC = 15.0

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

MACRO_NAME = "e2e-macro"

# 单实例互斥体名（`Local\` = 当前登录会话）。
#
# ★ 为什么必须有：这条用例往**同一张桌面**里注入按键，而录制器吃的是全局钩子 ——
# 两个脚本实例同时跑，两边敲的键会一起进同一个录制窗口。实测踩到过一次：
# 一个被杀掉的命令留下了僵尸 python，它和我这轮并行敲了各自的 5 2 1 5 2 1，
# 录出来的宏是 24 个事件、时序上两条序列交错（evt=24 → 假红）。
# 用命名互斥体而不是锁文件：进程被强杀时内核自动释放，不会留下陈旧锁。
MUTEX_NAME = "Local\\InputPlusE2EMacroRecording"
ERROR_ALREADY_EXISTS = 183

k32.CreateMutexW.argtypes = [ctypes.c_void_p, wt.BOOL, wt.LPCWSTR]
k32.CreateMutexW.restype = wt.HANDLE
k32.CloseHandle.argtypes = [wt.HANDLE]
k32.CloseHandle.restype = wt.BOOL


# --------------------------------------------------------------------------- 注入


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", wt.WORD), ("wScan", wt.WORD), ("dwFlags", wt.DWORD),
                ("time", wt.DWORD), ("dwExtraInfo", ctypes.c_size_t)]


class _U(ctypes.Union):
    _fields_ = [("ki", KEYBDINPUT), ("pad", ctypes.c_byte * 32)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wt.DWORD), ("u", _U)]


u32.SendInput.argtypes = [wt.UINT, ctypes.POINTER(INPUT), ctypes.c_int]
u32.SendInput.restype = wt.UINT


def _key(vk, up=False):
    """发一颗键。

    ★ `dwExtraInfo` 必须是 **0**（或 harness 里那个 `0x494D4554`），
    **绝不能**带本程序的注入标记 `InputSender.TagOf(LevelSelfTest)`（level 0xFF）：
    带上了审计/自检链路会直接放行，一个事件都进不了录制器（`HotkeyEngine.KeyEvents.cs`
    里 `injectLevel == LevelSelfTest` 那条路第一句就 return），测出来恒为 0 事件 ——
    看起来像"录制器坏了"。0 = 认不出来源 = 物理键，正是我们要的。
    """
    inp = INPUT(type=INPUT_KEYBOARD)
    inp.u.ki = KEYBDINPUT(wVk=vk, wScan=0,
                          dwFlags=KEYEVENTF_KEYUP if up else 0,
                          time=0, dwExtraInfo=0)
    sent = u32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))
    if sent != 1:
        raise ctypes.WinError(ctypes.get_last_error())


def tap(vk, hold=HOLD_SEC, gap=GAP_SEC):
    _key(vk)
    time.sleep(hold)
    _key(vk, up=True)
    time.sleep(gap)


def type_sequence():
    """按 TAP_SEQUENCE 敲一遍，每颗按一次（按下-抬起）。"""
    for vk in TAP_SEQUENCE:
        tap(vk)


# --------------------------------------------------------------------------- 工具


def read_text(path):
    try:
        with open(path, "r", encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def parse_marker(text):
    """解析 logs\\macro-e2e.txt：返回 (started, done_dict_or_None, error_or_None)。"""
    started = False
    done = None
    error = None
    for line in text.splitlines():
        line = line.strip()
        if line.startswith("start"):
            started = True
        elif line.startswith("done"):
            done = dict(re.findall(r"(\w+)=(-?\d+)", line))
        elif line.startswith("error"):
            error = line
    return started, done, error


def wait_for_start(marker_path, proc, timeout=START_TIMEOUT_SEC):
    """等标记文件里出现 `start`。进程提前死了就直接返回 False（附带退出码）。"""
    end = time.time() + timeout
    while time.time() < end:
        if os.path.exists(marker_path):
            started, _, _ = parse_marker(read_text(marker_path))
            if started:
                return True
        if proc.poll() is not None:
            return False
        time.sleep(0.05)
    return False


def export_log(exe, env, out_path):
    """用被测程序自己的 `--export-log` 把密文日志解密成明文（读不了就返回空串）。"""
    try:
        subprocess.run([exe, "--export-log", out_path], env=env,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return ""
    return read_text(out_path)


def count_steps(macro):
    """把宏拆成"我们敲的那 6 颗键"和"其它（噪声）事件"。

    ★ 为什么要分：录制器吃的是**全局**钩子，同一台机器上任何人的鼠标点击、
    另一个测试脚本的注入、甚至用户随手一点，都会进这次录制。这台机器上就实测到过：
    一次跑里宏多出两条 `mouseLeft`（按下+抬起），`evt` 从 12 变成 16，
    `raw=1` 也说明那次点击是走 Raw Input 补进来的 —— **录制器没做错**，
    是我们的断言把"别人的鼠标"算进了自己的账。

    所以断言按**键**做，不按总数做：
      · 5/2/1 这三个键的事件必须正好 12 条（6 按 6 抬），顺序必须是 5,2,1,5,2,1；
      · 其它事件（mouse*/别的键）算噪声，条数单独报出来，并用
        `evt == 12 + 噪声条数` 这条等式反查"录制器有没有凭空多记/漏记"。
    这样"去重失效记成 24 条"仍然会红，"别人点了一下鼠标"不会。
    """
    steps = macro.get("Steps") or []
    digit_names = {str(n) for n in EXPECTED_KEY_NAMES}
    digits = [s for s in steps if s.get("Kind") in ("keyDown", "keyUp")
              and str(s.get("Key")) in digit_names]
    noise = [s for s in steps if s.get("Kind") in ("keyDown", "keyUp")
             and s not in digits]

    down = sum(1 for s in digits if s.get("Kind") == "keyDown")
    up = sum(1 for s in digits if s.get("Kind") == "keyUp")
    down_keys = [s.get("Key") for s in digits if s.get("Kind") == "keyDown"]
    up_keys = [s.get("Key") for s in digits if s.get("Kind") == "keyUp"]
    noise_keys = [f"{s.get('Kind')}:{s.get('Key')}" for s in noise]
    return down, up, down_keys, up_keys, noise_keys


def dump_settings_json(exe, env, evidence_path):
    """把**隔离目录**里的设置解密成 JSON 读出来。

    为什么要这一步：`settings.json` 在磁盘上是密文（首字符是 `CLP2:`，AES-GCM + DPAPI
    包起来的密钥），python 直接 `json.load` 只会在第一个字符上炸。被测程序自带
    `--dump-settings-json`（`Core/SettingsJsonDump.cs`），它用程序自己的密钥解密后
    写到 `%TEMP%\\clp-settings.json` —— 那是唯一不需要在脚本里重实现解密的读法。

    返回解析好的 dict；失败返回 None。
    """
    tmp = os.path.join(tempfile.gettempdir(), "clp-settings.json")
    try:
        os.remove(tmp)          # 清掉上一次的，免得读到旧结果还以为这次通过了
    except OSError:
        pass

    try:
        subprocess.run([exe, "--dump-settings-json"], env=env,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return None

    if not os.path.exists(tmp):
        return None

    try:
        shutil.copyfile(tmp, evidence_path)     # 留一份证据在隔离目录里
    except OSError:
        pass

    try:
        with open(tmp, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def kill_tree(proc):
    """兜底清理：进程不退就按 PID 强杀（否则它占着互斥体会让下一次跑失败）。"""
    if proc is None or proc.poll() is not None:
        return
    try:
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15)
    except (OSError, subprocess.TimeoutExpired):
        try:
            proc.kill()
        except OSError:
            pass


def acquire_single_instance():
    """拿命名互斥体；返回 (handle, 是否已有另一个实例在跑)。

    拿到也返回 handle —— 不释放，进程退出时由内核回收（就是要让它活到脚本结束）。
    """
    handle = k32.CreateMutexW(None, True, MUTEX_NAME)
    if not handle:
        return None, False

    if ctypes.get_last_error() == ERROR_ALREADY_EXISTS:
        # 句柄本身是"打开已有那个"，没有所有权意义：关掉它，别误以为锁住了。
        k32.CloseHandle(handle)
        return None, True

    return handle, False


# --------------------------------------------------------------------------- 单次运行


def run_once(exe, index, repeat, window_ms):
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    data = os.path.join(ROOT, f"out-e2e-macro-{stamp}-{index}")
    os.makedirs(data, exist_ok=True)

    env = dict(os.environ)
    env["INPUTPLUS_DATA"] = data
    env["INPUTPLUS_MUTEX_SUFFIX"] = f"_e2e_macro_{stamp}_{index}"

    marker = os.path.join(data, "logs", "macro-e2e.txt")
    settings_path = os.path.join(data, "settings.json")
    exported = os.path.join(data, "logs", "app.log.plain.txt")

    print(f"[run {index}/{repeat}] 隔离目录：{data}")
    print(f"  启动：{os.path.basename(exe)} --tray --macro-e2e {window_ms}")

    proc = subprocess.Popen([exe, "--tray", "--macro-e2e", str(window_ms)], env=env,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    failure = None
    done = None
    parsed = {}

    try:
        if not wait_for_start(marker, proc):
            code = proc.poll()
            _, _, err = parse_marker(read_text(marker))
            failure = ("没等到「开始录制」标记"
                       + (f"（进程已退出，code={code}）" if code is not None else "（超时）")
                       + (f"：{err}" if err else ""))
        else:
            # 标记已见到 = rec.Start() 已经执行过；再让它落一落（见 SETTLE_AFTER_START_SEC）。
            time.sleep(SETTLE_AFTER_START_SEC)
            print("  已看到「开始录制」标记，开始敲 5 2 1 5 2 1")
            type_sequence()

        try:
            code = proc.wait(timeout=EXIT_TIMEOUT_SEC)
            print(f"  进程退出 code={code}")
        except subprocess.TimeoutExpired:
            kill_tree(proc)
            failure = failure or f"进程 {EXIT_TIMEOUT_SEC:.0f}s 内没退出（已强杀）"
    finally:
        kill_tree(proc)
        try:
            out, err = proc.communicate(timeout=5)
        except (subprocess.TimeoutExpired, ValueError):
            out, err = b"", b""
        if err:
            print("  stderr：" + err.decode("utf-8", "replace").strip()[:500])

    # ---- ① 日志：evt / dedup（密文日志用程序自己的 --export-log 解密） ----
    log_text = export_log(exe, env, exported)
    finish_match = re.search(r"\[macro-e2e\] 完成 evt=(\d+) down=(\d+) up=(\d+)", log_text)
    macro_match = re.search(
        r"\[macro evt=(\d+) hook=(\d+) raw=(\d+) dedup=(\d+) probe=(\d+)\]", log_text)

    if macro_match:
        parsed = {
            "evt": int(macro_match.group(1)),
            "hook": int(macro_match.group(2)),
            "raw": int(macro_match.group(3)),
            "dedup": int(macro_match.group(4)),
            "probe": int(macro_match.group(5)),
        }
        print(f"  日志 [macro …]：evt={parsed['evt']} hook={parsed['hook']} raw={parsed['raw']}"
              f" dedup={parsed['dedup']} probe={parsed['probe']}")
    elif not log_text:
        print("  日志：导出失败（读不到 app.log 明文）")

    if finish_match:
        log_evt = int(finish_match.group(1))
        print(f"  日志 [macro-e2e] 完成：evt={log_evt}"
              f" down={finish_match.group(2)} up={finish_match.group(3)}")
    else:
        log_evt = None

    # ---- 标记文件（明文，脚本的主读取面） ----
    _, done, marker_err = parse_marker(read_text(marker))
    if done:
        print(f"  标记 done：evt={done.get('evt')} down={done.get('down')} up={done.get('up')}"
              f" hook={done.get('hook')} raw={done.get('raw')} dedup={done.get('dedup')}"
              f" probe={done.get('probe')}")

    # ---- ③ 设置里的宏（settings.json 是密文，用程序自己的 --dump-settings-json 解密） ----
    down = up = None
    down_keys, up_keys, noise = [], [], []
    if not os.path.exists(settings_path):
        failure = failure or "settings.json 不存在（宏没落盘）"
    else:
        cfg = dump_settings_json(exe, env,
                                 os.path.join(data, "settings.decrypted.json"))
        if cfg is None:
            failure = failure or "设置解密导出失败（--dump-settings-json 没产出可解析的 JSON）"
        else:
            macros = cfg.get("Macros") or []
            macro = next((m for m in macros if m.get("Name") == MACRO_NAME), None)
            if macro is None:
                failure = failure or (f"设置里没有名为「{MACRO_NAME}」的宏"
                                      f"（现有：{[m.get('Name') for m in macros]}）")
            else:
                down, up, down_keys, up_keys, noise = count_steps(macro)
                print(f"  设置：{MACRO_NAME} 共 {len(macro.get('Steps') or [])} 步，"
                      f"keyDown={down} keyUp={up}，按下序列={','.join(str(k) for k in down_keys)}")
                if noise:
                    print(f"  噪声：本次录制窗口里混进了 {len(noise)} 条与 5/2/1 无关的事件"
                          f"（{','.join(noise[:8])}）—— 全局钩子会录到同机任何输入，"
                          f"这些不计入断言，但不能屏蔽别的测试")

    # ---- 断言 ----
    evt_source = "日志" if log_evt is not None else "标记文件"
    evt = log_evt if log_evt is not None else (int(done["evt"]) if done and "evt" in done else None)

    # 期望总数 = 12（我们那 6 颗键）+ 噪声条数。噪声只解释"多出来的那几条是谁"，
    # 不许它替录制器兜底：把鼠标点击算进 12 会让"去重失效记成 24 条"变成绿的。
    expected_evt = EXPECTED_EVENTS + len(noise) if down is not None else EXPECTED_EVENTS

    if marker_err:
        failure = failure or f"程序报错：{marker_err}"

    if evt is None:
        failure = failure or "既没读到日志的 `[macro-e2e] 完成`，也没读到标记文件的 done"
    elif evt != expected_evt:
        extra = f"（12 + {len(noise)} 条噪声）" if noise else ""
        failure = failure or (f"evt={evt}（{evt_source}），期望 {expected_evt}{extra}"
                              f"（{EXPECTED_KEYS} 颗键 × 按下/抬起）")

    if down is not None and up is not None:
        if down != EXPECTED_KEYS:
            failure = failure or f"5/2/1 的 keyDown={down}，期望 {EXPECTED_KEYS}"
        if up != EXPECTED_KEYS:
            failure = failure or f"5/2/1 的 keyUp={up}，期望 {EXPECTED_KEYS}"
        if down == EXPECTED_KEYS and down_keys != EXPECTED_KEY_NAMES:
            failure = failure or (f"按下序列={down_keys}，期望 {EXPECTED_KEY_NAMES}")
        if up == EXPECTED_KEYS and up_keys != EXPECTED_KEY_NAMES:
            failure = failure or (f"抬起序列={up_keys}，期望 {EXPECTED_KEY_NAMES}")

    if done and "evt" in done and int(done["evt"]) != expected_evt:
        failure = failure or f"标记 evt={done['evt']}，期望 {expected_evt}"

    # dedup 不断言数值（宿主机钩子状态不定），但必须打印出来 —— 它是"两路都在投、
    # 第二路被跳过"的正向证据；恒为 0 反而说明只剩一条路在投。
    dedup = parsed.get("dedup", done.get("dedup") if done else None)
    if dedup is not None and int(dedup) < 0:
        failure = failure or f"dedup={dedup} 不合法"

    hook = parsed.get("hook", done.get("hook") if done else "?")
    raw = parsed.get("raw", done.get("raw") if done else "?")

    if failure:
        print(f"FAIL  {failure}")
        print(f"  （隔离目录保留作证据：{data}）")
        return False

    noise_note = f" noise={len(noise)}" if noise else ""
    print(f"PASS evt={evt} down={down} up={up} hook={hook} raw={raw}"
          f" dedup={dedup}{noise_note}")
    return True


# --------------------------------------------------------------------------- main


def main():
    ap = argparse.ArgumentParser(add_help=True,
                                 description="真机端到端验证宏录制：敲 5 2 1 5 2 1，断言 12 个事件")
    ap.add_argument("--exe", default=os.path.join(ROOT, "dist", "InputPlus.exe"),
                    help="被测 InputPlus.exe 路径")
    ap.add_argument("--repeat", type=int, default=1,
                    help="连跑几次（每次都换新的隔离目录；默认 1）")
    ap.add_argument("--window", type=int, default=4000,
                    help="给程序 --macro-e2e 的录制窗口毫秒（默认 4000）")
    args = ap.parse_args()

    exe = os.path.abspath(args.exe)
    if not os.path.exists(exe):
        print(f"找不到 exe：{exe}")
        return 2
    if args.repeat < 1:
        print("--repeat 必须 ≥ 1")
        return 2
    if args.window < 1500:
        print("--window 太小（敲 6 颗键约需 1200ms），至少 1500")
        return 2

    print(f"被测程序：{exe}")
    print(f"计划：{args.repeat} 次，每次窗口 {args.window}ms，"
          f"敲 {len(TAP_SEQUENCE)} 颗键（{' '.join(EXPECTED_KEY_NAMES)}）\n")

    # 同一张桌面上只能有一条注入链在跑（见 MUTEX_NAME 的说明）。
    handle, busy = acquire_single_instance()
    if busy:
        print("另一个 e2e_macro_record.py 正在跑（录制器吃全局钩子，两条注入链会互相污染）。")
        print("请等它结束，或先把它杀掉；确认没有残留进程：tasklist /FI \"IMAGENAME eq python.exe\"")
        return 3
    if handle is None:
        print("（提示：拿不到单实例互斥体，继续跑 —— 只在无法创建命名对象时发生）")

    passed = 0
    for i in range(1, args.repeat + 1):
        try:
            if run_once(exe, i, args.repeat, args.window):
                passed += 1
        except Exception as ex:                      # 脚本自身异常也算一次失败
            print(f"[run {i}/{args.repeat}] FAIL  脚本异常：{type(ex).__name__}: {ex}")
        print()

    total = args.repeat
    if passed == total:
        print(f"全部通过 {passed}/{total}")
        return 0
    print(f"失败 {total - passed}/{total}（通过 {passed}）")
    return 1


if __name__ == "__main__":
    sys.exit(main())
