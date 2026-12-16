//! InputPlus 的原生低级键盘钩子。
//!
//! ## 为什么要有这一层
//!
//! InputPlus 的钩子原本跑在 C# 里（`KeyboardHook.cs`），而托管线程会被 GC 的
//! stop-the-world 暂停。2026-12-02 现场：文件索引重建时主进程 170%~320% CPU、
//! 68 线程、工作集在 233MB 和 386MB 之间抖 —— 那段时间低级钩子回调排不上队，
//! Alt 的 KEYUP 丢掉，系统认为 Alt 一直按着，用户在键盘上按什么都是 Alt 组合键。
//! 表现就是"键盘失灵"。
//!
//! 纯原生实现没有这个问题：不是它写得多好，而是它不受托管 GC 暂停影响。
//! 这个 crate 就是把钩子层放到独立原生线程上的原因。
//!
//! ## 线程模型
//!
//! * 钩子装在**专用线程**上，那条线程只做 `GetMessageW` 泵
//! * 回调里**只判定**：读 KBDLLHOOKSTRUCT、认注入标记、记状态、入无锁环
//! * **零分配、零锁、绝不回调进 C#** —— 这些都会拖慢钩子线程，而 Windows
//!   只给 300ms 预算（`LowLevelHooksTimeout` 默认值），超了系统就把钩子摘掉
//!
//! C# 侧靠两条路取数据：`iphook_drain` 拿事件，各种 `iphook_*` 拿统计。

use std::panic::catch_unwind;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicIsize, AtomicU32, AtomicU64, Ordering};
use std::sync::Mutex;
use std::thread::{self, JoinHandle};

use windows::core::PCWSTR;
use windows::Win32::Foundation::{
    CloseHandle, HANDLE, HINSTANCE, LPARAM, LRESULT, WAIT_OBJECT_0, WPARAM,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::{
    CreateEventW, GetCurrentThread, GetCurrentThreadId, SetEvent, SetThreadPriority,
    WaitForSingleObject, THREAD_PRIORITY_TIME_CRITICAL,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    SendInput, INPUT, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, VIRTUAL_KEY,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CallNextHookEx, GetMessageW, PostThreadMessageW, SetWindowsHookExW, UnhookWindowsHookEx,
    KBDLLHOOKSTRUCT, MSG, WH_KEYBOARD_LL, WM_QUIT,
};

const HC_ACTION: i32 = 0;

const WM_KEYDOWN: u32 = 0x0100;
const WM_KEYUP: u32 = 0x0101;
const WM_SYSKEYDOWN: u32 = 0x0104;
const WM_SYSKEYUP: u32 = 0x0105;

/// 注入标记的魔数（"CLP!"），与 C# 的 `InputSender.InjectionTagBits` 一致。
const INJECTION_TAG: u32 = 0x434C_5021;

// ───────────────────────── 状态（回调里只用原子操作） ─────────────────────────

static RUNNING: AtomicBool = AtomicBool::new(false);
static HOOK_THREAD_ID: AtomicU32 = AtomicU32::new(0);
static HOOK_HANDLE: AtomicU64 = AtomicU64::new(0);

static EVENT_COUNT: AtomicU64 = AtomicU64::new(0);
static DOWN_COUNT: AtomicU64 = AtomicU64::new(0);
static UP_COUNT: AtomicU64 = AtomicU64::new(0);

static MAX_CB_NS: AtomicU64 = AtomicU64::new(0);
static SUM_CB_NS: AtomicU64 = AtomicU64::new(0);
static CB_SAMPLES: AtomicU64 = AtomicU64::new(0);

static LAST_VK: AtomicU32 = AtomicU32::new(0);
static LAST_DOWN: AtomicU32 = AtomicU32::new(0);
static LAST_LEVEL: AtomicI32 = AtomicI32::new(-1);
static LAST_FLAGS: AtomicU32 = AtomicU32::new(0);
static LAST_SEQ: AtomicU64 = AtomicU64::new(0);

/// 单调时钟起点。用 `std::time::Instant` 而不是 QPC：
/// 第一版用 `QueryPerformanceFrequency` 拿不到频率，统计恒 0（实测）。
static TIME_BASE: std::sync::OnceLock<std::time::Instant> = std::sync::OnceLock::new();

static THREAD: Mutex<Option<JoinHandle<()>>> = Mutex::new(None);

#[inline]
fn now_ns() -> u64 {
    let base = TIME_BASE.get_or_init(std::time::Instant::now);
    base.elapsed().as_nanos() as u64
}

// ───────────────────── 事件环形队列（无锁 SPSC） ─────────────────────
//
// 生产者是**钩子回调**，那条线程绝不能因为等锁而错过 300ms 预算。
// 单生产者 / 单消费者，原子读写指针 + 预分配槽位就够了。
//
// 满了直接丢弃新事件并记 dropped：在钩子回调里挪数据比丢一个事件危险得多。
// C# 每秒 drain 好几次，1024 个槽正常用不满。

#[repr(C)]
#[derive(Clone, Copy)]
pub struct HookEvent {
    pub seq: u64,
    pub vk: u32,
    pub down: u32,
    pub level: i32,
    pub flags: u32,
    pub time_ns: u64,
}

impl HookEvent {
    const fn zeroed() -> Self {
        Self {
            seq: 0,
            vk: 0,
            down: 0,
            level: -1,
            flags: 0,
            time_ns: 0,
        }
    }
}

struct Slot(std::cell::UnsafeCell<HookEvent>);
unsafe impl Sync for Slot {}

impl Slot {
    const fn new() -> Self {
        Self(std::cell::UnsafeCell::new(HookEvent::zeroed()))
    }
}

const RING_CAP: usize = 1024;
static RING: [Slot; RING_CAP] = [const { Slot::new() }; RING_CAP];
static WRITE_IDX: AtomicU64 = AtomicU64::new(0);
static READ_IDX: AtomicU64 = AtomicU64::new(0);
static DROPPED: AtomicU64 = AtomicU64::new(0);

/* ── 唤醒事件（K1，2026-12-03）─────────────────────────────────────────
 *
 * 现场：宿主（C#）那侧的事件泵以前是 `Thread.Sleep(2)` 空转 —— 每秒 500 次唤醒，
 * 一个常驻托盘程序整夜开着笔记本，这就是白白多出来的唤醒次数与电量。
 *
 * 这里给一个自动重置的事件对象：`push_event` 写完就 `SetEvent`，
 * 宿主用 `iphook_wait` 阻塞等。没有按键时**一个唤醒都没有**。
 *
 * 事件句柄是进程级的、懒创建：第一个 `iphook_wait` 调用时建。
 * 用 `AtomicIsize` 存是为了让钩子回调里读它时不需要锁 —— 钩子回调里
 * 任何锁都是自找 `LowLevelHooksTimeout`。
 */
static WAKE: AtomicIsize = AtomicIsize::new(0);

/// 取（或建）唤醒事件。0 = 建不出来（宿主退回 Sleep 轮询）。
fn wake_handle() -> isize {
    let existing = WAKE.load(Ordering::Acquire);
    if existing != 0 {
        return existing;
    }
    unsafe {
        if let Ok(h) = CreateEventW(None, false.into(), false.into(), PCWSTR::null()) {
            let raw = h.0 as isize;
            /* 竞态（极少）：两个线程同时进来会各建一个。收一个、关掉多余的。 */
            return match WAKE.compare_exchange(0, raw, Ordering::AcqRel, Ordering::Acquire) {
                Ok(_) => raw,
                Err(winner) => {
                    let _ = CloseHandle(h);
                    winner
                }
            };
        }
    }
    0
}

#[inline]
fn wake_pump() {
    let h = WAKE.load(Ordering::Relaxed);
    if h != 0 {
        unsafe {
            let _ = SetEvent(HANDLE(h as *mut std::ffi::c_void));
        }
    }
}

/// 等一个按键事件（阻塞，直到有事件或超时）。
///
/// 返回：0 = 有事件（去 drain），1 = 超时，2 = 没有事件对象（宿主自己 Sleep）。
///
/// **只能在消费线程上调**，钩子线程永远不该阻塞在这里。
#[no_mangle]
pub extern "C" fn iphook_wait(timeout_ms: u32) -> u32 {
    let h = wake_handle();
    if h == 0 {
        return 2;
    }
    let r = unsafe { WaitForSingleObject(HANDLE(h as *mut std::ffi::c_void), timeout_ms) };
    if r == WAIT_OBJECT_0 {
        0
    } else {
        1
    }
}

#[inline]
fn push_event(vk: u32, down: bool, level: i32, flags: u32, time_ns: u64) {
    let w = WRITE_IDX.load(Ordering::Relaxed);
    let r = READ_IDX.load(Ordering::Acquire);
    if w.wrapping_sub(r) >= RING_CAP as u64 {
        DROPPED.fetch_add(1, Ordering::Relaxed);
        return;
    }
    let i = (w % RING_CAP as u64) as usize;
    unsafe {
        let p = RING[i].0.get();
        (*p).seq = w;
        (*p).vk = vk;
        (*p).down = u32::from(down);
        (*p).level = level;
        (*p).flags = flags;
        (*p).time_ns = time_ns;
    }
    WRITE_IDX.store(w + 1, Ordering::Release);
    /* 发布之后再唤醒：对面看到事件时数据一定已经写好了（Release/Acquire 配对）。 */
    wake_pump();
}

// ───────────────────── 吞键决策表（C# 下发，原生侧执行） ─────────────────────
//
// 低级钩子回调**必须同步**回答是否吞掉这个键。C# 那边一旦 GC 停顿，
// 回调就赶不上 300ms 预算，系统直接摘钩子。
//
// 所以 C# 只把当前策略编成一张 256 位的表推下来（层切换、绑定变更时才推），
// 回调里 O(1) 查表。复杂判定（层内绑定、连续量、宏）仍然回 C#，
// 但**吞还是放行这一票**在原生层出。

static SWALLOW_ENABLED: AtomicBool = AtomicBool::new(false);
static SWALLOWED_COUNT: AtomicU64 = AtomicU64::new(0);

/// 被我们吞过**按下**的键（256 位图，一个 u64 装 64 个 vk）。
///
/// 为什么需要：吞键表是按"当前状态"算的，层一退出就要重算，于是
/// "按下时被吞、抬起时已经不在表里"的键会漏出一颗没有按下的抬起。
/// 记事本无感，但开始菜单/游戏/远程桌面会当真：最典型的就是
/// "按住 Caps 按 Win，先松 Caps 再松 Win" —— 那颗漏出去的 Win 抬起
/// 会把开始菜单弹出来，用户看到的就是"已经吞了怎么还弹"。
///
/// C# 那边的 `_swallowedUp` 在原生模式下帮不上忙（原生模式下 C# 的返回值被忽略），
/// 所以这份账必须在钩子自己手里。抬起时查一次、顺手销账。
static SWALLOWED_DOWN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

/// 抬起侧**补吞**的累计颗数（口径：粘性账本 `SWALLOWED_DOWN` 命中）。
///
/// 为什么要跟 `SWALLOWED_COUNT` 分开记：总数只能说明"一共吞了多少颗"，按下侧吞的
/// 和抬起侧补吞的混在一个格子里。现场一旦对不上（最典型的是某颗按下被系统丢了、
/// 抬起却在），总数既可能是漏吞也可能是多吞，方向都判不出来。
/// 分开之后 `SWALLOWED_COUNT - SWALLOWED_UP` 就是按下侧吞了多少，
/// 两边一对比就能定位是记账丢了按下，还是抬起多补了一颗。
static SWALLOWED_UP: AtomicU64 = AtomicU64::new(0);

#[inline]
fn mark_swallowed_down(vk: u32) {
    if vk < 256 {
        SWALLOWED_DOWN[(vk / 64) as usize].fetch_or(1u64 << (vk % 64), Ordering::Relaxed);
    }
}

/// 这个键的"按下"是不是被我们吞过？**顺手销账**（一颗按下只对应一颗抬起）。
#[inline]
fn take_swallowed_down(vk: u32) -> bool {
    if vk >= 256 {
        return false;
    }
    let w = (vk / 64) as usize;
    let bit = 1u64 << (vk % 64);
    SWALLOWED_DOWN[w].fetch_and(!bit, Ordering::Relaxed) & bit != 0
}

/// 最终的吞/放决定：**抬起只看"这一颗按下有没有被我们吞过"**，表只决定按下那一侧。
///
/// 为什么不能只信表（2026-12-02 现场，1.7.72 把键鼠卡死）：
/// 表是按"当前修饰键状态"算的，抬起到来时状态可能已经变了。典型场景：
/// 按住 Caps 进层 → 按住 Shift 按 A（`caps_a` 是"无修饰键时吞"，所以 A 按下放行、
/// 前台收到 A）→ 先松 Shift 再松 A（状态回到 0，表命中）→ **A 的抬起被吞**。
/// 前台从此认为 A 一直按着：要么一直自动重复，要么后续按键全变成 A 的组合。
///
/// 反过来（按下吞了、抬起没吞）也要补：层退出后表里已经没这个键了，
/// 那颗抬起会漏给前台，前台收到一颗"没有按下的抬起"。
#[inline]
fn finalize_swallow(vk: u32, down: bool, level: i32, by_table: bool) -> bool {
    if level >= 0 {
        return by_table;      // 注入事件：should_swallow 已经一律放行
    }
    if down {
        if by_table {
            mark_swallowed_down(vk);
        }
        by_table
    } else {
        /* 抬起侧的账只认**粘性账本**：`by_table` 为真的抬起是"表命中"，
         * 那是按下侧的判据被误用到抬起上（见上面 1.7.72 那段），
         * 把它计进 SWALLOWED_UP 等于把按下侧的账算到补吞头上，差值就失去意义了。
         * 这里的口径必须与 `iphook_swallowed_up_count` 的注释一致。 */
        let sticky = take_swallowed_down(vk);
        if sticky {
            SWALLOWED_UP.fetch_add(1, Ordering::Relaxed);
        }
        sticky
    }
}

/// 修饰键维度：每个 vk 一张 16 位掩码，bit N 表示"按住第 N 种修饰键组合时要吞"。
///
/// N 的位约定与 C# 的 KeyModifiers 一致：1=Ctrl 2=Shift 4=Alt 8=Win。
/// 为什么需要它：只看 vk 会把"层里绑了 a"错当成"任何情况下按 a 都吞"，
/// 于是层里 Ctrl+C、Shift+方向键这种**别的组合**也被吃掉，
/// 用户看到的是"进了层以后快捷键全没了"。热键判定需要同时包含
/// vk 与修饰键组合两个维度，这里用 16 位掩码位图表达。
///
/// 16 位 × 256 vk = 4096 位 = 64 个 u64；一个 u64 装 4 个 vk。
static SWALLOW_MODS: [AtomicU64; 64] = [const { AtomicU64::new(0) }; 64];

#[inline]
fn swallow_word(vk: u32) -> (usize, u32) {
    ((vk / 4) as usize, (vk % 4) * 16)
}

/// 当前按住的修饰键 → 掩码 bit（1/2/4/8）。
#[inline]
fn mods_state() -> u32 {
    let m = PHYS_MODS.load(Ordering::Relaxed);
    let mut s = 0u32;
    if m & (MOD_LCTRL | MOD_RCTRL) != 0 {
        s |= 1;
    }
    if m & (MOD_LSHIFT | MOD_RSHIFT) != 0 {
        s |= 2;
    }
    if m & (MOD_LALT | MOD_RALT) != 0 {
        s |= 4;
    }
    if m & (MOD_LWIN | MOD_RWIN) != 0 {
        s |= 8;
    }
    s
}

/// 这个物理键位**自己**对应的修饰键状态位（0 = 不是修饰键）。
///
/// 用途只有一个：判断"要不要吞"时把它从当前修饰键状态里剔掉。
/// 2026-12-02 现场：按住 Caps 进层后按 Win（层里绑的是附加菜单），
/// 菜单弹出来了，开始菜单也跟着弹。根因是 `PHYS_MODS` 在 `should_swallow`
/// 之前就已经把"Win 按下了"记进去，于是查表拿到的是 Ctrl/Shift/Alt/Win
/// **含自己** 的那一态 —— 表里 `caps_win` 记的是"没有修饰键时吞"（mask 0x0001），
/// 含自己之后状态变成 8，`0x0001 & (1<<8)` = 0，于是这一票放行了。
/// 抬起时反过来（先清位再查表）又会被吞 —— 结果是"按下漏、抬起吞"，
/// 系统看到一次没有按下的抬起，照样把开始菜单弹出来。
#[inline]
fn mod_self_index(bit: u32) -> u32 {
    if bit & (MOD_LCTRL | MOD_RCTRL) != 0 {
        1
    } else if bit & (MOD_LSHIFT | MOD_RSHIFT) != 0 {
        2
    } else if bit & (MOD_LALT | MOD_RALT) != 0 {
        4
    } else if bit & (MOD_LWIN | MOD_RWIN) != 0 {
        8
    } else {
        0
    }
}

#[inline]
fn should_swallow(vk: u32, level: i32, self_bit: u32) -> bool {
    // 自己注入的一律放行：吞了会让 C# 那边的回声账本永远销不掉。
    if level >= 0 {
        return false;
    }
    if !SWALLOW_ENABLED.load(Ordering::Relaxed) || vk > 255 {
        return false;
    }
    let (word, shift) = swallow_word(vk);
    let mask = (SWALLOW_MODS[word].load(Ordering::Relaxed) >> shift) & 0xFFFF;
    // 修饰键自己按下/抬起时，不能把它自己算进"当前按住哪些修饰键"。
    let state = mods_state() & !mod_self_index(self_bit);
    mask & (1u64 << state) != 0
}

// ───────────────────── 物理修饰键表 + 卡住自动释放 ─────────────────────
//
// 2026-12-02 现场：主进程 170%~320% CPU，钩子回调排不上队，Alt 的 KEYUP 丢掉，
// 系统认为 Alt 一直按着，用户按什么都是 Alt 组合键。
//
// C# 那边的 ReleaseStaleModifiers 只认"自己记账按下过的键"；用户手按的 Alt、
// up 被丢了，账本里根本没这条。所以这一层自己记：物理层的修饰键状态
// + 最后一次任何按键活动的时间。超时且无活动就补发 up，补发带注入标记。

const MOD_LCTRL: u32 = 1 << 0;
const MOD_RCTRL: u32 = 1 << 1;
const MOD_LALT: u32 = 1 << 2;
const MOD_RALT: u32 = 1 << 3;
const MOD_LSHIFT: u32 = 1 << 4;
const MOD_RSHIFT: u32 = 1 << 5;
const MOD_LWIN: u32 = 1 << 6;
const MOD_RWIN: u32 = 1 << 7;

static PHYS_MODS: AtomicU32 = AtomicU32::new(0);
static LAST_ACTIVITY_NS: AtomicU64 = AtomicU64::new(0);
static AUTO_RELEASED: AtomicU64 = AtomicU64::new(0);
static REARMS: AtomicU64 = AtomicU64::new(0);

/* ── 重装的同步回执 ────────────────────────────────────────────────
 *
 * 为什么需要：`PostThreadMessage` 返回成功只说明消息**进了队列**，重装本身要等
 * 钩子线程被调度到、`GetMessage` 取出这条消息之后才发生。C# 侧拿到"投递成功"
 * 立刻去轮询 `iphook_hook_installed()`，读到的是重装**之前**的旧句柄 ——
 * "刚重装完"和"还没开始重装"在外部看起来一模一样，这是纯粹的时间窗口竞态。
 *
 * 同步重装要求调用方等到钩子线程真正完成重装才返回。这里用一对序号做同一件事：
 * 请求方先给 `REARM_REQ` 取号，钩子线程做完把该号写进 `REARM_DONE`，
 * 请求方等到自己那个号被覆盖为止。
 *
 * 失败次数单独累计，而不是从 DONE 里编码出来：DONE 是"做到哪儿"的水位，
 * 混进结果码会让"有没有做完"和"做成了没有"两件事互相干扰。
 */
/// 重装请求序号（每次请求 +1）。
static REARM_REQ: AtomicU32 = AtomicU32::new(0);
/// 已完成的重装序号（回执水位，追上 REARM_REQ 即表示本次请求已处理完）。
static REARM_DONE: AtomicU32 = AtomicU32::new(0);
/// 重装失败累计次数（`install_hook` 返回 None）。
static REARM_FAILS: AtomicU64 = AtomicU64::new(0);
/// 诊断用：被"人为摘钩"的次数（CLP_HOOK_STRIP_AFTER 触发）。
static STRIPPED: AtomicU64 = AtomicU64::new(0);

/// **系统/第三方把钩子摘掉**的确认次数：
/// 卸钩子时拿到 `ERROR_INVALID_HOOK_HANDLE`，说明这个句柄早就不在链上了。
///
/// 这是唯一能"确认"而不是"从收不到事件推断"的证据。以前只能靠 Raw Input 对照
/// 猜（`installed` 还是 True，因为句柄非零），有了这个计数就能在日志里写死：
/// "系统摘了 N 次"。
static OS_STRIPPED: AtomicU64 = AtomicU64::new(0);
const ERROR_INVALID_HOOK_HANDLE: u32 = 1404;
/// 卡住判定的阈值（毫秒）。**默认 0 = 关闭**。
///
/// 为什么默认关：这一层只能靠"多久没活动"猜人手松没松，而长按修饰键
/// （按住 Shift 拖鼠标选字、按住 Ctrl 点选、按住 Alt 悬停菜单）本来就会
/// 长时间没有键盘事件 —— 按时间猜必然误伤。2026-12-02 现场就是
/// "一用鼠标选区就断"，根子在这条 3 秒强拆上。
///
/// 正确的时机不是"等多久"，而是"钩子重装 / 丢事件 / 切换桌面"这些
/// 确实可能丢 KEYUP 的时刻 —— 那时由 C# 显式调 `iphook_release_mods_now`。
static RELEASE_AFTER_NS: AtomicU64 = AtomicU64::new(0);
static WATCHDOG: Mutex<Option<JoinHandle<()>>> = Mutex::new(None);
static WATCHDOG_STOP: AtomicBool = AtomicBool::new(false);

#[inline]
fn mod_bit(vk: u32) -> u32 {
    match vk {
        0xA2 => MOD_LCTRL,
        0xA3 => MOD_RCTRL,
        0xA4 => MOD_LALT,
        0xA5 => MOD_RALT,
        0xA0 => MOD_LSHIFT,
        0xA1 => MOD_RSHIFT,
        0x5B => MOD_LWIN,
        0x5C => MOD_RWIN,
        _ => 0,
    }
}

/// 给一批修饰键补发抬起。带注入标记，免得 C# 侧钩子把它当成用户按键。
fn release_modifiers(mods: u32) {
    let pairs: [(u32, u16); 8] = [
        (MOD_LCTRL, 0xA2),
        (MOD_RCTRL, 0xA3),
        (MOD_LALT, 0xA4),
        (MOD_RALT, 0xA5),
        (MOD_LSHIFT, 0xA0),
        (MOD_RSHIFT, 0xA1),
        (MOD_LWIN, 0x5B),
        (MOD_RWIN, 0x5C),
    ];
    for (bit, vk) in pairs {
        if mods & bit == 0 {
            continue;
        }
        let mut inp = INPUT::default();
        inp.r#type = INPUT_KEYBOARD;
        inp.Anonymous.ki = KEYBDINPUT {
            wVk: VIRTUAL_KEY(vk),
            wScan: 0,
            dwFlags: KEYEVENTF_KEYUP,
            time: 0,
            dwExtraInfo: INJECTION_TAG as usize,
        };
        unsafe {
            SendInput(&[inp], std::mem::size_of::<INPUT>() as i32);
        }
    }
}

/* ── Win 组合键"伪装"（K2，2026-12-03）──────────────────────────────
 *
 * 现象：把 `Win+X` 这类组合吞掉之后，用户松手时**开始菜单还是弹出来了**。
 *
 * 根因：系统判断"这一下 Win 是不是单按"看的是 Win 按下期间有没有被别的键修饰过。
 * 我们把 `X` 吞掉了，系统那边就是"只按了 Win、然后松开" —— 于是照单按处理。
 * 解法是在 `CallNextHookEx` **之前**注入一次 Ctrl 按下+抬起，让系统认为 Win 被修饰过；
 * 注入时机必须在 `CallNextHookEx` 之前，否则系统已经按"单按 Win"结算。
 *
 * 实现时加两道闸：
 *   · 只在**真的吞掉了一颗键、且当前有 Win 按着**时才做；
 *   · 250ms 内只做一次 —— 按住不放会自动重复发 down，每次都注入就是每秒几百个
 *     假 Ctrl，前台程序会看到一串莫名其妙的修饰键事件。
 */
static DISGUISE: AtomicBool = AtomicBool::new(false);
static LAST_DISGUISE_MS: AtomicU64 = AtomicU64::new(0);

fn disguise_win_combo() {
    let now_ms = now_ns() / 1_000_000;
    let last = LAST_DISGUISE_MS.load(Ordering::Relaxed);
    if now_ms.saturating_sub(last) < 250 {
        return;
    }
    LAST_DISGUISE_MS.store(now_ms, Ordering::Relaxed);

    let mut down = INPUT::default();
    down.r#type = INPUT_KEYBOARD;
    down.Anonymous.ki = KEYBDINPUT {
        wVk: VIRTUAL_KEY(0x11), // VK_CONTROL
        dwExtraInfo: INJECTION_TAG as usize,
        ..Default::default()
    };
    let mut up = down;
    up.Anonymous.ki.dwFlags = KEYEVENTF_KEYUP;

    unsafe {
        /* 一次 SendInput 发两条：中间不会被别的输入插进来。 */
        SendInput(&[down, up], std::mem::size_of::<INPUT>() as i32);
    }
}

#[no_mangle]
pub extern "C" fn iphook_disguise_enabled(on: i32) {
    DISGUISE.store(on != 0, Ordering::Relaxed);
}

fn watchdog_body() {
    while !WATCHDOG_STOP.load(Ordering::Relaxed) {
        thread::sleep(std::time::Duration::from_millis(500));

        /* 阈值 0 = 关闭（默认）。理由见 RELEASE_AFTER_NS 的注释：
         * 按时间猜"手松了"一定会误伤长按修饰键的操作。 */
        let threshold = RELEASE_AFTER_NS.load(Ordering::Relaxed);
        if threshold == 0 {
            continue;
        }

        let mods = PHYS_MODS.load(Ordering::Relaxed);
        if mods == 0 {
            continue;
        }
        let last = LAST_ACTIVITY_NS.load(Ordering::Relaxed);
        let now = now_ns();
        if now.saturating_sub(last) < threshold {
            continue;
        }
        release_modifiers(mods);
        PHYS_MODS.store(0, Ordering::Relaxed);
        AUTO_RELEASED.fetch_add(1, Ordering::Relaxed);
    }
}

/// 中立修饰键 → 左右具体键。
///
/// 低级钩子在部分驱动 / 远程桌面 / 触摸键盘下报的是 `VK_SHIFT(0x10)`、
/// `VK_CONTROL(0x11)`、`VK_MENU(0x12)`，而不是 A0/A2/A4。C# 那边的
/// `IsPhysicalModifierDown` 和这里的 PHYS_MODS 都按左右分位记账，不归一的话
/// 这些事件全被当成"不是修饰键"，卡键判定和"Ctrl+滚轮放行"就时真时假。
/// 归一规则：用扫描码区分左右，扩展键区分右 Alt/右 Ctrl。
#[inline]
fn normalize_vk(vk: u32, sc: u32, extended: bool) -> u32 {
    match vk {
        0x10 => {
            if sc == 0x36 {
                0xA1
            } else {
                0xA0
            }
        }
        0x11 => {
            if extended && sc == 0x1D {
                0xA3
            } else {
                0xA2
            }
        }
        0x12 => {
            if extended && sc == 0x38 {
                0xA5
            } else {
                0xA4
            }
        }
        _ => vk,
    }
}

// ───────────────────────────── 钩子回调 ─────────────────────────────

/// 入队事件的 flags 上，我们自己的一位：这一条被原生层吞掉了。
///
/// 只占用 bit31 —— KBDLLHOOKSTRUCT 的 flags 只用到低 8 位和 0x10（注入标记），
/// 不会撞。C# 的 `--trace` 靠它标出"按了没反应"到底是没收到还是被吞了。
const FLAG_SWALLOWED: u32 = 0x8000_0000;

/// 小键盘归一：NumLock 关闭时，小键盘的物理键会被系统报成 Home/End/方向键。
///
/// 为什么必须归一：用户把 `numpad7` 绑成动作之后，NumLock 一关这个绑定就"失灵"了 ——
/// 钩子收到的是 `VK_HOME(0x24)`，配置里根本没有这个名字。
/// 这里用更便宜的办法：
/// 扫描码 + 扩展位就能唯一确定是不是小键盘（`E0 47` 才是真的 Home，
/// 不带扩展位的 `47` 永远是小键盘 7），所以不需要去查 NumLock 状态。
///
/// 只改我们**自己看到**的 vk；系统发给前台程序的仍然是原来那个键 ——
/// NumLock 关着的时候前台照样收到 Home，行为一点不变。
#[inline]
fn normalize_numpad(vk: u32, sc: u32, extended: bool) -> u32 {
    if extended {
        return vk;
    }
    match sc {
        0x47 => 0x67, // Numpad7
        0x48 => 0x68, // Numpad8
        0x49 => 0x69, // Numpad9
        0x4B => 0x64, // Numpad4
        0x4D => 0x66, // Numpad6
        0x4F => 0x61, // Numpad1
        0x50 => 0x62, // Numpad2
        0x51 => 0x63, // Numpad3
        0x52 => 0x60, // Numpad0
        0x53 => 0x6E, // NumpadDel
        _ => vk,
    }
}

unsafe extern "system" fn ll_keyboard(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    let t0 = now_ns();
    let mut swallow = false;

    if code == HC_ACTION {
        let kb = &*(lparam.0 as *const KBDLLHOOKSTRUCT);
        let msg = wparam.0 as u32;
        let down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;

        if down || msg == WM_KEYUP || msg == WM_SYSKEYUP {
            /* 注入标记：低 32 位是魔数，高 32 位是 level。
             * level == -1 表示不是我们发的；255 是自检探针（LevelSelfTest）。 */
            let extra = kb.dwExtraInfo;
            let level: i32 = if (extra as u32) == INJECTION_TAG {
                ((extra >> 32) & 0xFF) as i32
            } else {
                -1
            };
            let extended = (kb.flags.0 & 0x01) != 0; // LLKHF_EXTENDED

            /* 物理修饰键表：只认非注入事件。注入来的 Ctrl/Alt 不代表人的手按着。
             * 中立 VK_SHIFT/CONTROL/MENU 先按扫描码归一成左右键（见 normalize_vk），
             * 否则部分驱动/远程桌面下修饰键状态永远记不到。 */
            /* 这一键**自己**的修饰键位：查吞键表时要把它从"当前按住哪些修饰键"里剔掉。
             * 不剔的话，Win/Ctrl/Alt 这些键在层里永远吞不掉（见 mod_self_index）。 */
            let self_bit = mod_bit(normalize_vk(kb.vkCode, kb.scanCode, extended));

            if level < 0 {
                if self_bit != 0 {
                    if down {
                        PHYS_MODS.fetch_or(self_bit, Ordering::Relaxed);
                    } else {
                        PHYS_MODS.fetch_and(!self_bit, Ordering::Relaxed);
                    }
                }
                LAST_ACTIVITY_NS.store(t0, Ordering::Relaxed);
            }

            /* 小键盘归一：NumLock 关闭时同一个小键位报的是 Home/方向键，
             * 见 normalize_numpad。只改我们**自己看到**的 vk，
             * 不碰系统实际收到的东西 —— 前台程序该收到 Home 还是 Home。 */
            let vk_for_swallow = normalize_numpad(kb.vkCode, kb.scanCode, extended);

            LAST_VK.store(vk_for_swallow, Ordering::Relaxed);
            LAST_DOWN.store(u32::from(down), Ordering::Relaxed);
            LAST_LEVEL.store(level, Ordering::Relaxed);
            LAST_FLAGS.store(kb.flags.0, Ordering::Relaxed);
            LAST_SEQ.fetch_add(1, Ordering::Relaxed);

            EVENT_COUNT.fetch_add(1, Ordering::Relaxed);
            if down {
                DOWN_COUNT.fetch_add(1, Ordering::Relaxed);
            } else {
                UP_COUNT.fetch_add(1, Ordering::Relaxed);
            }

            /* 吞键这一票在原生层出：查表 O(1)，不受 C# 那边 GC 停顿影响。
             * 先算出来再入队 —— 入队那条记录要带上"这次吞没吞"，
             * 否则 `--trace` 只能看到按键、看不到按键被谁吃掉了，
             * 而"按了没反应"最需要的恰恰是这一位。 */
            swallow = should_swallow(vk_for_swallow, level, self_bit);
            swallow = finalize_swallow(vk_for_swallow, down, level, swallow);
            if swallow {
                SWALLOWED_COUNT.fetch_add(1, Ordering::Relaxed);

                /* K2：吞掉的是 Win 组合键 → 补一次 Ctrl 伪装，别让开始菜单弹出来。
                 * `self_bit == 0` = 这颗键本身不是修饰键（Win 按下/抬起不走这条路，
                 * 那条由 C# 的层逻辑自己处理）。必须在返回吞之前做，见函数注释。 */
                if down
                    && self_bit == 0
                    && DISGUISE.load(Ordering::Relaxed)
                    && (PHYS_MODS.load(Ordering::Relaxed) & (MOD_LWIN | MOD_RWIN)) != 0
                {
                    disguise_win_combo();
                }
            }

            /* 入队给 C# 消费。**即使这一条要被吞掉也要入队** ——
             * C# 那边要靠它更新层状态、记账、决定下一次的吞键表。 */
            let flags = kb.flags.0 | if swallow { FLAG_SWALLOWED } else { 0 };
            push_event(vk_for_swallow, down, level, flags, t0);
        }
    }

    if t0 != 0 && !swallow {
        let dt = now_ns().saturating_sub(t0);
        if dt > MAX_CB_NS.load(Ordering::Relaxed) {
            MAX_CB_NS.store(dt, Ordering::Relaxed);
        }
        SUM_CB_NS.fetch_add(dt, Ordering::Relaxed);
        CB_SAMPLES.fetch_add(1, Ordering::Relaxed);
    }

    if swallow {
        return LRESULT(1); // 吞掉：不再往下传
    }
    CallNextHookEx(None, code, wparam, lparam)
}

// ───────────────────────────── 钩子线程 ─────────────────────────────

/// 让钩子线程把自己身上的钩子重装一遍（C# 的看门狗用）。
const WM_APP_REARM: u32 = 0x8000 + 1;

/// 诊断用：把钩子**静默摘掉**（卸掉、但保留句柄非零）—— 复现"系统摘钩"现场。
const WM_APP_STRIP: u32 = 0x8000 + 2;

fn install_hook() -> Option<windows::Win32::UI::WindowsAndMessaging::HHOOK> {
    unsafe {
        /* 重装（含看门狗修复性重装）时把"按下被吞"的账清掉。
         *
         * 重装前后很可能有按键正处于按下状态，而它那一颗抬起在钩子缺席时已经丢了 ——
         * 账留着就会在**下一次**抬起时误吞（前台认为键一直按着）。
         * 清掉之后最坏是漏一颗"没有按下的抬起"，比卡住键盘好得多。 */
        for w in SWALLOWED_DOWN.iter() {
            w.store(0, Ordering::Relaxed);
        }
        let hmod = GetModuleHandleW(None).unwrap_or_default();
        match SetWindowsHookExW(WH_KEYBOARD_LL, Some(ll_keyboard), Some(HINSTANCE(hmod.0)), 0) {
            Ok(h) => Some(h),
            Err(_) => None,
        }
    }
}

fn hook_thread_body() {
    unsafe {
        /* 优先级提到 TIME_CRITICAL。
         *
         * 约束：钩子线程须高于普通 UI 线程，否则消息泵排队过长，回调超 300ms
         * 预算会被系统摘钩。钩子回调只跑几十微秒，却卡在**整机**的输入路径上。
         * 机器一忙（文件索引、编译、GC 风暴），普通优先级的钩子线程会被排到后面，
         * 用户看到的就是"光标一顿一顿""按键有延迟"—— 哪怕回调本身很快。
         * 提到 15 只影响它被唤醒的那一刻，不会长期占 CPU。 */
        let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);

        match install_hook() {
            Some(h) => {
                HOOK_HANDLE.store(h.0 as u64, Ordering::Relaxed);
                HOOK_THREAD_ID.store(GetCurrentThreadId(), Ordering::Relaxed);

                /* 低级钩子挂在**装钩子的那条线程**的消息队列上：不取消息就永远收不到事件。
                 * 这条循环除了泵消息什么都不做。 */
                let mut msg = MSG::default();
                loop {
                    let r = GetMessageW(&mut msg, None, 0, 0);
                    if r.0 <= 0 || !RUNNING.load(Ordering::Relaxed) {
                        break;
                    }

                    /* 诊断：模拟"系统静默摘钩" —— 卸掉钩子，但**句柄保持非零**。
                     * 这正是被 Windows 摘掉之后的样子：任何 API 都查不出来，
                     * 只有"收不到事件"能说明问题。用来复现整条检测→重装→恢复链路。 */
                    if msg.message == WM_APP_STRIP {
                        let h = HOOK_HANDLE.load(Ordering::Relaxed);
                        if h != 0 {
                            let _ = UnhookWindowsHookEx(
                                windows::Win32::UI::WindowsAndMessaging::HHOOK(
                                    h as usize as *mut core::ffi::c_void,
                                ),
                            );
                        }
                        STRIPPED.fetch_add(1, Ordering::Relaxed);
                        continue;
                    }

                    if msg.message == WM_APP_REARM {
                        /* 原地重装，必须在这条线程上做：换线程装出来的钩子
                         * 没有消息泵，等于装了个收不到事件的空壳。
                         *
                         * 为什么要重装：钩子被系统静默摘掉之后句柄仍然非零，
                         * 没有任何 API 能查出来（只能在卸载时靠
                         * ERROR_INVALID_HOOK_HANDLE 间接发现）。定期重装是唯一可靠的兜底。 */
                        let old = HOOK_HANDLE.swap(0, Ordering::Relaxed);
                        if old != 0 {
                            let r = UnhookWindowsHookEx(
                                windows::Win32::UI::WindowsAndMessaging::HHOOK(
                                    old as usize as *mut core::ffi::c_void,
                                ),
                            );
                            /* 由 OS 行为观测：卸钩失败且错误码是 ERROR_INVALID_HOOK_HANDLE(1404)，
                             * 说明 **系统早就把它摘了**（句柄还非零，任何查询都看不出来）。
                             * 这不是"推断"，是确认 —— 日志里能写死"系统摘了 N 次"。 */
                            if r.is_err() {
                                let code = windows::Win32::Foundation::GetLastError().0;
                                if code == ERROR_INVALID_HOOK_HANDLE {
                                    OS_STRIPPED.fetch_add(1, Ordering::Relaxed);
                                }
                            }
                        }
                        /* 装不回来就保持句柄 0：C# 的 iphook_hook_installed() 会看到 0，
                         * 走"原生不可用"的分支。 */
                        let installed = match install_hook() {
                            Some(h2) => {
                                HOOK_HANDLE.store(h2.0 as u64, Ordering::Relaxed);
                                REARMS.fetch_add(1, Ordering::Relaxed);
                                true
                            }
                            None => false,
                        };
                        if !installed {
                            REARM_FAILS.fetch_add(1, Ordering::Relaxed);
                        }

                        /* 回执：不管成没成，收尾时都要把"已处理的请求序号"推到当前请求号。
                         * 少写这一笔，`iphook_rearm_sync` 的等待方就会一直空转到超时 ——
                         * 失败也必须回执，否则"失败"和"没开始"在外部还是分不开。
                         *
                         * 注意这是**水位**而不是逐条确认：一次重装顺带把已经排进来的
                         * 后续请求号一并标成"处理过"。这是刻意的 —— 同一时刻只可能
                         * 有一条线程在处理消息，后取号的那些请求本来就会在紧接着的
                         * 下一轮循环里被处理，逐条精确对应没有额外价值，
                         * 而 DONE 只要单调不减，"等到 >= 自己那个号"就是安全判据。 */
                        let done = REARM_REQ.load(Ordering::SeqCst);
                        REARM_DONE.store(done, Ordering::SeqCst);
                        continue;
                    }
                }

                let old = HOOK_HANDLE.swap(0, Ordering::Relaxed);
                if old != 0 {
                    let _ = UnhookWindowsHookEx(windows::Win32::UI::WindowsAndMessaging::HHOOK(
                        old as usize as *mut core::ffi::c_void,
                    ));
                }
            }
            None => {
                HOOK_THREAD_ID.store(0, Ordering::Relaxed);
            }
        }
    }

    RUNNING.store(false, Ordering::Relaxed);
}

/// 给钩子线程投一条消息；目标线程消息队列尚未建立时按指数退避重试。
///
/// 为什么必须重试：`PostThreadMessage` 在目标线程还没执行到 `GetMessage`
/// （消息队列还没建出来）时会失败。窗口刚起来那几十毫秒正好是这个状态。
/// 退避序列 1、2、4、8、16、32 ms（总等待上限 63 ms），成功即返回、耗尽即失败。
fn post_to_hook_thread(msg: u32) -> bool {
    post_to_hook_thread_until(msg, None)
}

/// 与 [`post_to_hook_thread`] 相同，但总等待不超过 `deadline`（若给出）。
///
/// 同步重装路径把 `timeout_ms` 换算成同一个 deadline 传进来，投递与等回执
/// 共享一份时间预算，不再与重试次数耦合。
fn post_to_hook_thread_until(msg: u32, deadline: Option<std::time::Instant>) -> bool {
    let tid = HOOK_THREAD_ID.load(Ordering::Relaxed);
    if tid == 0 {
        return false;
    }
    for attempt in 0..6u32 {
        if let Some(limit) = deadline {
            if std::time::Instant::now() >= limit {
                return false;
            }
        }
        unsafe {
            if PostThreadMessageW(tid, msg, WPARAM(0), LPARAM(0)).is_ok() {
                return true;
            }
        }
        let backoff = std::time::Duration::from_millis(1u64 << attempt);
        match deadline {
            Some(limit) => {
                let now = std::time::Instant::now();
                if now >= limit {
                    return false;
                }
                thread::sleep(backoff.min(limit - now));
            }
            None => thread::sleep(backoff),
        }
    }
    false
}

// ───────────────────────────── 导出 API ─────────────────────────────

fn reset_stats() {
    EVENT_COUNT.store(0, Ordering::Relaxed);
    DOWN_COUNT.store(0, Ordering::Relaxed);
    UP_COUNT.store(0, Ordering::Relaxed);
    MAX_CB_NS.store(0, Ordering::Relaxed);
    SUM_CB_NS.store(0, Ordering::Relaxed);
    CB_SAMPLES.store(0, Ordering::Relaxed);
    LAST_SEQ.store(0, Ordering::Relaxed);
    READ_IDX.store(WRITE_IDX.load(Ordering::Acquire), Ordering::Release);
    DROPPED.store(0, Ordering::Relaxed);
    REARMS.store(0, Ordering::Relaxed);
    SWALLOWED_COUNT.store(0, Ordering::Relaxed);
    /* 抬起侧补吞的账跟着总数一起归零，否则 `SWALLOWED_COUNT - SWALLOWED_UP`
     * 会在 reset 之后变成负数（u64 回绕成一个巨大的数），差值诊断直接失效。 */
    SWALLOWED_UP.store(0, Ordering::Relaxed);
    /* 重装回执一并归零：reset 是"重新开始统计"的语义，序号留着旧值会让
     * 下一次 `iphook_rearm_sync` 的 `DONE >= seq` 判据一开始就成立（假回执）。 */
    REARM_REQ.store(0, Ordering::Relaxed);
    REARM_DONE.store(0, Ordering::Relaxed);
    REARM_FAILS.store(0, Ordering::Relaxed);
    AUTO_RELEASED.store(0, Ordering::Relaxed);
    PHYS_MODS.store(0, Ordering::Relaxed);
}

/// 启动钩子线程。返回 0 = 成功，1 = 线程起不来，2 = 钩子没装上，3 = panic。
#[no_mangle]
pub extern "C" fn iphook_start() -> i32 {
    catch_unwind(|| {
        if RUNNING.swap(true, Ordering::SeqCst) {
            return 0; // 已经在跑
        }
        reset_stats();

        match thread::Builder::new()
            .name("iphook".into())
            .spawn(hook_thread_body)
        {
            Ok(h) => {
                *THREAD.lock().unwrap() = Some(h);

                /* 卡住自动释放的看门狗：单独一条线程，和钩子线程分开 ——
                 * 钩子线程只该泵消息，多余工作都可能让它错过 300ms 预算。 */
                WATCHDOG_STOP.store(false, Ordering::Relaxed);
                if let Ok(wd) = thread::Builder::new()
                    .name("iphook-wd".into())
                    .spawn(watchdog_body)
                {
                    *WATCHDOG.lock().unwrap() = Some(wd);
                }

                // 等钩子真正装上（最多约 1 秒）
                for _ in 0..200 {
                    if HOOK_HANDLE.load(Ordering::Relaxed) != 0 {
                        return 0;
                    }
                    thread::sleep(std::time::Duration::from_millis(5));
                }
                2
            }
            Err(_) => {
                RUNNING.store(false, Ordering::SeqCst);
                1
            }
        }
    })
    .unwrap_or(3)
}

/// 停止钩子线程。返回 0 = 成功。
#[no_mangle]
pub extern "C" fn iphook_stop() -> i32 {
    catch_unwind(|| {
        if !RUNNING.swap(false, Ordering::SeqCst) {
            return 0;
        }
        /* 投 WM_QUIT 要重试：线程可能还没走到 GetMessage，消息队列还没建出来
         * （与 post_to_hook_thread 的指数退避策略一致）。 */
        let _ = post_to_hook_thread(WM_QUIT);
        if let Some(h) = THREAD.lock().unwrap().take() {
            let _ = h.join();
        }
        WATCHDOG_STOP.store(true, Ordering::Relaxed);
        if let Some(wd) = WATCHDOG.lock().unwrap().take() {
            let _ = wd.join();
        }
        PHYS_MODS.store(0, Ordering::Relaxed);
        HOOK_HANDLE.store(0, Ordering::Relaxed);
        HOOK_THREAD_ID.store(0, Ordering::Relaxed);
        0
    })
    .unwrap_or(3)
}

#[no_mangle]
pub extern "C" fn iphook_is_running() -> i32 {
    i32::from(RUNNING.load(Ordering::Relaxed))
}

#[no_mangle]
pub extern "C" fn iphook_hook_installed() -> i32 {
    i32::from(HOOK_HANDLE.load(Ordering::Relaxed) != 0)
}

/// 让钩子线程把钩子原地重装一遍（看门狗用）。返回 0 = 已投递，1 = 投不进去。
///
/// 为什么需要：钩子被系统静默摘掉之后句柄仍然非零，没有任何 API 能查出来。
/// 只能在卸载时靠 `ERROR_INVALID_HOOK_HANDLE` 间接发现，
/// 而定期"先卸再装"是唯一可靠的兜底。重装必须发生在**装钩子的那条线程**上。
#[no_mangle]
pub extern "C" fn iphook_rearm() -> i32 {
    catch_unwind(|| {
        if !RUNNING.load(Ordering::Relaxed) {
            return 1;
        }
        if post_to_hook_thread(WM_APP_REARM) {
            0
        } else {
            1
        }
    })
    .unwrap_or(3)
}

/// 累计重装次数（诊断用）。
#[no_mangle]
pub extern "C" fn iphook_rearms() -> u64 {
    REARMS.load(Ordering::Relaxed)
}

/// 重装累计失败次数（`install_hook` 返回 None 的次数）。
///
/// 和 `iphook_rearms()` 是两条独立的账：`rearms` 只数成功的，这个只数失败的。
/// 以前失败是**不留痕**的（只是让 `HOOK_HANDLE` 保持 0），于是"重装一直失败"
/// 和"根本没触发重装"在日志里长得一模一样。
#[no_mangle]
pub extern "C" fn iphook_rearm_fails() -> u64 {
    REARM_FAILS.load(Ordering::Relaxed)
}

/// 同步重装钩子并**等回执**。
///
/// 返回：0 = 重装成功；-1 = 重装失败（钩子没装上 / 投递不进去 / panic）；
/// -2 = 钩子没在跑；-3 = 等回执超时。
///
/// 为什么要同步（这条是这个 API 存在的全部理由）：
/// `PostThreadMessage` 返回成功只说明消息进了目标线程的队列，重装要等那条线程
/// 被调度到、`GetMessage` 取出消息之后才真正发生。C# 侧以前只能拿"投递成功"
/// 再去轮询 `iphook_hook_installed()` 猜结果 —— 那是个竞态：立刻去读读到的是
/// 重装**前**的旧句柄，"刚重装完"和"还没开始重装"完全一样。
/// 这里用序号水位做同步回执：钩子线程做完把请求号写进 `REARM_DONE`，
/// 调用方等到自己的号被覆盖才返回；成败由失败计数增量与句柄状态共同判定。
///
/// 为什么自旋 1ms 而不是 Condvar：这个库的钩子路径上要避免长锁
/// （钩子回调里任何锁都是自找 `LowLevelHooksTimeout`）。这条 API 只在诊断 /
/// 兜底重装时走，1ms 的轮询间隔换来的是"钩子路径上一个锁都没有"，很划算。
#[no_mangle]
pub extern "C" fn iphook_rearm_sync(timeout_ms: u32) -> i32 {
    catch_unwind(|| {
        if !RUNNING.load(Ordering::Relaxed) {
            return -2;
        }
        /* 请求前先记下失败次数：回执到了以后靠**增量**判断这次成没成，
         * 这样即使别处并发触发了重装（`iphook_rearm` 的看门狗路径）
         * 也能大致归因到"这段时间里失败过"。 */
        let fails_before = REARM_FAILS.load(Ordering::Acquire);

        /* 先取号再投递：钩子线程写回执时读 REARM_REQ，只要它已经看到自己的号，
         * 就说明这条消息对应的请求已经在处理（SeqCst 保证取号与读号的全局序）。 */
        let seq = REARM_REQ.fetch_add(1, Ordering::SeqCst) + 1;

        /* 投递与等回执共享同一个 timeout_ms 预算：投不进去也不会额外多等。 */
        let deadline = std::time::Instant::now() + std::time::Duration::from_millis(u64::from(timeout_ms));
        if !post_to_hook_thread_until(WM_APP_REARM, Some(deadline)) {
            return -1;
        }

        loop {
            if REARM_DONE.load(Ordering::Acquire) >= seq {
                break;
            }
            if std::time::Instant::now() >= deadline {
                return -3;
            }
            thread::sleep(std::time::Duration::from_millis(1));
        }

        if REARM_FAILS.load(Ordering::Acquire) > fails_before {
            return -1;
        }
        /* 回执的水位是"已处理的请求号"，极端情况下可能被别处并发触发的重装
         * 提前推过自己这一号。这种情况下失败次数可能还没涨，所以再用句柄兜一道：
         * 回执到了但句柄仍是 0 → 视作失败，别把"钩子其实不在"报成成功。 */
        if HOOK_HANDLE.load(Ordering::Relaxed) == 0 {
            return -1;
        }
        0
    })
    .unwrap_or(-1)
}

/// 诊断：把键盘钩子静默摘掉（句柄仍非零，和"被系统摘掉"一模一样）。
/// 返回 0 = 已投递。复现脚本用 `CLP_HOOK_STRIP_AFTER=<秒>`。
#[no_mangle]
pub extern "C" fn iphook_force_strip() -> i32 {
    catch_unwind(|| {
        if !RUNNING.load(Ordering::Relaxed) {
            return 1;
        }
        if post_to_hook_thread(WM_APP_STRIP) {
            0
        } else {
            1
        }
    })
    .unwrap_or(3)
}

/// 诊断：人为摘钩累计次数。
#[no_mangle]
pub extern "C" fn iphook_stripped() -> u64 {
    STRIPPED.load(Ordering::Relaxed)
}

/// **系统/第三方摘钩**的确认次数（判据：卸钩时 ERROR_INVALID_HOOK_HANDLE）。
///
/// 这个数字才是"钩子真的被人拿掉了"的铁证 —— 以前只能靠"收不到事件"推断，
/// 而句柄一直是非零的，看起来一切正常。
#[no_mangle]
pub extern "C" fn iphook_os_stripped() -> u64 {
    OS_STRIPPED.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_event_count() -> u64 {
    EVENT_COUNT.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_down_count() -> u64 {
    DOWN_COUNT.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_up_count() -> u64 {
    UP_COUNT.load(Ordering::Relaxed)
}

/// 回调最长耗时（纳秒）。Windows 的预算是 300ms，超了系统静默摘钩子。
#[no_mangle]
pub extern "C" fn iphook_max_callback_ns() -> u64 {
    MAX_CB_NS.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_avg_callback_ns() -> u64 {
    let n = CB_SAMPLES.load(Ordering::Relaxed);
    if n == 0 {
        return 0;
    }
    SUM_CB_NS.load(Ordering::Relaxed) / n
}

#[no_mangle]
pub extern "C" fn iphook_last_event_seq() -> u64 {
    LAST_SEQ.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_last_event_vk() -> u32 {
    LAST_VK.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_last_event_down() -> u32 {
    LAST_DOWN.load(Ordering::Relaxed)
}

/// 注入 level：-1 = 不是本程序发的；0..254 = 普通注入；255 = 自检探针。
#[no_mangle]
pub extern "C" fn iphook_last_event_level() -> i32 {
    LAST_LEVEL.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_last_event_flags() -> u32 {
    LAST_FLAGS.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn iphook_reset_stats() {
    let _ = catch_unwind(reset_stats);
}

// ───────────────────── 事件消费 API ─────────────────────

/// 取走最多 `cap` 个事件，返回实际取到的个数。
/// `out` 必须指向一块能放 `cap` 个 `HookEvent`（每个 32 字节）的缓冲区。
#[no_mangle]
pub extern "C" fn iphook_drain(out: *mut HookEvent, cap: u32) -> u32 {
    if out.is_null() || cap == 0 {
        return 0;
    }
    let mut n: u32 = 0;
    let mut r = READ_IDX.load(Ordering::Relaxed);
    let w = WRITE_IDX.load(Ordering::Acquire);
    while n < cap && r < w {
        let i = (r % RING_CAP as u64) as usize;
        unsafe {
            let src = RING[i].0.get();
            std::ptr::write(out.add(n as usize), *src);
        }
        r += 1;
        n += 1;
    }
    if n > 0 {
        READ_IDX.store(r, Ordering::Release);
    }
    n
}

/// 队列满导致丢弃的事件数。持续增长说明 C# 那边 drain 得不够勤。
#[no_mangle]
pub extern "C" fn iphook_dropped() -> u64 {
    DROPPED.load(Ordering::Relaxed)
}

/// 队列里还有多少条待取。
#[no_mangle]
pub extern "C" fn iphook_pending() -> u32 {
    let w = WRITE_IDX.load(Ordering::Acquire);
    let r = READ_IDX.load(Ordering::Relaxed);
    w.saturating_sub(r).min(RING_CAP as u64) as u32
}

/// 丢掉当前积压（重新开始消费时用）。
#[no_mangle]
pub extern "C" fn iphook_ring_clear() {
    READ_IDX.store(WRITE_IDX.load(Ordering::Acquire), Ordering::Release);
    DROPPED.store(0, Ordering::Relaxed);
}

// ───────────────────── 吞键决策表 API ─────────────────────

/// 总开关：关掉之后所有键原样放行（fail-open）。
#[no_mangle]
pub extern "C" fn iphook_swallow_enabled(on: i32) {
    SWALLOW_ENABLED.store(on != 0, Ordering::Relaxed);
}

/// 设置某个 vk 的吞键**修饰键掩码**（16 位，bit1=Ctrl bit2=Shift bit4=Alt bit8=Win）。
///
/// 例：layer 里只绑了 `a`，就传 `0x0001`（只在无修饰键时吞）；
/// 触发键本身（CapsLock）永远要吞，传 `0xFFFF`。
#[no_mangle]
pub extern "C" fn iphook_swallow_set_mods(vk: u32, mask: u32) {
    if vk > 255 {
        return;
    }
    let (word, shift) = swallow_word(vk);
    let m = ((mask & 0xFFFF) as u64) << shift;
    let clear = !(0xFFFFu64 << shift);
    /* compare_exchange 循环，不用 load+store：同一 word 里住着 4 个 vk，
     * C# 侧若有两个线程同时下发（启动 + 层切换），load+store 会丢掉另一次的改动。 */
    let mut cur = SWALLOW_MODS[word].load(Ordering::Relaxed);
    loop {
        let next = (cur & clear) | m;
        match SWALLOW_MODS[word].compare_exchange_weak(
            cur,
            next,
            Ordering::Relaxed,
            Ordering::Relaxed,
        ) {
            Ok(_) => break,
            Err(actual) => cur = actual,
        }
    }
}

/// 设置某个 vk 是否要吞（不看修饰键，等价于"所有修饰键组合都吞"）。
#[no_mangle]
pub extern "C" fn iphook_swallow_set(vk: u32, on: i32) {
    iphook_swallow_set_mods(vk, if on != 0 { 0xFFFF } else { 0 });
}

/// 清空整张表并关总开关。
#[no_mangle]
pub extern "C" fn iphook_swallow_clear() {
    for w in SWALLOW_MODS.iter() {
        w.store(0, Ordering::Relaxed);
    }
    for w in SWALLOWED_DOWN.iter() {
        w.store(0, Ordering::Relaxed);
    }
    SWALLOW_ENABLED.store(false, Ordering::Relaxed);
}

#[no_mangle]
pub extern "C" fn iphook_swallowed_count() -> u64 {
    SWALLOWED_COUNT.load(Ordering::Relaxed)
}

/// 抬起侧**补吞**的颗数（口径：粘性账本 `SWALLOWED_DOWN` 命中）。
///
/// 为什么要单独计这一项：`iphook_swallowed_count()` 只有"所有被吞的事件总数"，
/// 按下侧吞的和抬起侧补吞的混在一起。现场 `SWALLOWED_DOWN` 的记账一旦和真实
/// 按键流出现偏差（某颗按下被系统丢了、抬起却在，或者反过来），总数只会说
/// "对不上"，看不出是漏吞还是多吞：
///
///   · `swallowed_count - swallowed_up` = 按下侧吞的颗数
///   · `swallowed_up`                     = 抬起侧补吞的颗数
///
/// 这两个数一对比，偏差的方向立刻出来：补吞数明显多于按下数 → 有抬起在
/// 平白吃账（账本没销干净，会把后续键也带坏）；补吞数明显少于按下数 →
/// 有按下的账记上了但抬起没来（系统丢事件 / 钩子中途被摘）。
///
/// 口径上的两个例外，读这个数时必须知道：
/// · 表命中（`by_table`）的抬起**不**计入 —— 那是按下侧判据被误用到抬起上，
///   不是"补吞"；
/// · 注入事件（`level >= 0`）的抬起**不**计入 —— 它走的是早退分支，压根不查账本。
#[no_mangle]
pub extern "C" fn iphook_swallowed_up_count() -> u64 {
    SWALLOWED_UP.load(Ordering::Relaxed)
}

// ───────────────────── 修饰键状态 / 卡住自动释放 API ─────────────────────

/// 当前被判定为"按着"的修饰键位掩码（bit0=LCTRL … bit7=RWIN）。
#[no_mangle]
pub extern "C" fn iphook_phys_mods() -> u32 {
    PHYS_MODS.load(Ordering::Relaxed)
}

/// 累计自动释放了几次（每次可能释放多个键）。
#[no_mangle]
pub extern "C" fn iphook_auto_released() -> u64 {
    AUTO_RELEASED.load(Ordering::Relaxed)
}

/// 卡住判定阈值（毫秒）。0 = 关掉自动释放。
#[no_mangle]
pub extern "C" fn iphook_set_release_after_ms(ms: u32) {
    RELEASE_AFTER_NS.store(u64::from(ms).saturating_mul(1_000_000), Ordering::Relaxed);
}

/// 立刻补发一次抬起（诊断 / 收尾用）。返回释放了几个。
#[no_mangle]
pub extern "C" fn iphook_release_mods_now() -> u32 {
    let mods = PHYS_MODS.load(Ordering::Relaxed);
    if mods == 0 {
        return 0;
    }
    release_modifiers(mods);
    PHYS_MODS.store(0, Ordering::Relaxed);
    mods.count_ones()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tag_decode() {
        // 与 C# 的 TagOf(level) 对齐：高 32 位 level，低 32 位魔数
        let level = 7u64;
        let extra = (level << 32) | u64::from(INJECTION_TAG);
        assert_eq!((extra as u32), INJECTION_TAG);
        assert_eq!(((extra >> 32) & 0xFF) as i32, 7);
    }

    #[test]
    fn swallow_bit_indexing() {
        // 16 位/ vk，一个 u64 装 4 个 vk
        assert_eq!(swallow_word(0x41).0, 0x41 / 4);
        assert_eq!(swallow_word(0x41).1, (0x41 % 4) * 16);
        assert_eq!(swallow_word(255).0, 63);
    }

    #[test]
    fn numpad_normalization() {
        // NumLock 关着：小键盘 7 报成 Home
        assert_eq!(normalize_numpad(0x24, 0x47, false), 0x67);
        // 真的 Home 是扩展键 E0 47 —— 不能被改写
        assert_eq!(normalize_numpad(0x24, 0x47, true), 0x24);
        // 小键盘 8（上箭头）与真的上箭头只差扩展位
        assert_eq!(normalize_numpad(0x26, 0x48, false), 0x68);
        assert_eq!(normalize_numpad(0x26, 0x48, true), 0x26);
        // 主键盘数字不能被牵连
        assert_eq!(normalize_numpad(0x31, 0x02, false), 0x31);
        // NumLock 开着时系统本来就报小键盘码，归一后不变
        assert_eq!(normalize_numpad(0x67, 0x47, false), 0x67);
    }

    #[test]
    fn swallow_mods_roundtrip() {
        iphook_swallow_clear();
        iphook_swallow_set_mods(0x41, 0x0001); // 只有无修饰键时吞
        let (w, sh) = swallow_word(0x41);
        let mask = (SWALLOW_MODS[w].load(Ordering::Relaxed) >> sh) & 0xFFFF;
        assert_eq!(mask, 1);
        // 不影响同一个 word 里的邻居
        iphook_swallow_set_mods(0x42, 0xFFFF);
        let (w2, sh2) = swallow_word(0x42);
        assert_eq!((SWALLOW_MODS[w2].load(Ordering::Relaxed) >> sh2) & 0xFFFF, 0xFFFF);
        let (w3, sh3) = swallow_word(0x41);
        assert_eq!((SWALLOW_MODS[w3].load(Ordering::Relaxed) >> sh3) & 0xFFFF, 1);
        iphook_swallow_clear();
    }

    /// 2026-12-02 现场：按住 Caps 进层后按 Win（层里绑的是附加菜单），
    /// 附加菜单弹了，开始菜单也跟着弹。
    ///
    /// 根因：钩子在查吞键表**之前**就把"Win 按下了"记进了 PHYS_MODS，
    /// 于是 `caps_win`（mask 0x0001 = 没有修饰键时吞）查到的状态是 8，
    /// `0x0001 & (1<<8)` = 0 → 放行。抬起时反过来先清位再查表 → 又被吞。
    /// "按下漏、抬起吞"在系统看来就是一次真实释放，开始菜单照样弹。
    #[test]
    fn modifier_key_swallows_itself() {
        iphook_swallow_clear();
        iphook_swallow_enabled(1);
        iphook_swallow_set_mods(0x5B, 0x0001); // caps_win

        // 按下：物理表已经把自己记上了
        PHYS_MODS.store(MOD_LWIN, Ordering::Relaxed);
        assert!(should_swallow(0x5B, -1, MOD_LWIN), "Win 按下必须被吞");

        // 抬起：物理表已经把自己清掉
        PHYS_MODS.store(0, Ordering::Relaxed);
        assert!(should_swallow(0x5B, -1, MOD_LWIN), "Win 抬起也必须被吞");

        // 别的修饰键一起按着 = 另一个组合，不该吞
        PHYS_MODS.store(MOD_LWIN | MOD_LCTRL, Ordering::Relaxed);
        assert!(!should_swallow(0x5B, -1, MOD_LWIN), "Ctrl+Win 是另一个组合");
        PHYS_MODS.store(0, Ordering::Relaxed);

        // 非修饰键不受影响：caps_shift_a 在按住 Shift 时仍然要吞
        iphook_swallow_set_mods(0x41, 0x0004);
        PHYS_MODS.store(MOD_LSHIFT, Ordering::Relaxed);
        assert!(should_swallow(0x41, -1, 0), "Shift+A 命中 caps_shift_a");
        PHYS_MODS.store(0, Ordering::Relaxed);
        iphook_swallow_clear();
    }

    /// 按下被吞过的键，抬起也要吞 —— 就算那会儿层已经退出、表里已经没有它。
    #[test]
    fn swallowed_down_is_sticky_for_its_up() {
        iphook_swallow_clear();
        assert!(!take_swallowed_down(0x5B));
        mark_swallowed_down(0x5B);
        assert!(take_swallowed_down(0x5B));
        assert!(!take_swallowed_down(0x5B), "一颗按下只对应一颗抬起");
        // 邻居不能被牵连
        mark_swallowed_down(0x5C);
        assert!(!take_swallowed_down(0x5B));
        assert!(take_swallowed_down(0x5C));
        iphook_swallow_clear();
    }

    /// 1.7.72 把键鼠卡死的现场：
    /// 按住 Shift 按 A（`caps_a` 只吞"无修饰键"那一态，所以 A 的按下被放行），
    /// 先松 Shift 再松 A —— 抬起到来时状态回到 0，表命中，于是**抬起被吞**，
    /// 前台从此认为 A 一直按着（一直重复 / 后续按键全变成 A 的组合）。
    #[test]
    fn up_is_swallowed_only_if_down_was() {
        iphook_swallow_clear();

        // 按下：表说放行（Shift 还按着）
        assert!(!finalize_swallow(0x41, true, -1, false), "按下放行就该真的放行");
        // 抬起：表说吞（Shift 已经松开）—— 但按下没吞过，必须放行
        assert!(!finalize_swallow(0x41, false, -1, true), "没吞过按下，绝不吞抬起");

        // 按下吞过 → 抬起也吞
        assert!(finalize_swallow(0x41, true, -1, true));
        assert!(finalize_swallow(0x41, false, -1, false), "按下吞过，抬起必须补吞");

        // 注入事件照表走（should_swallow 对注入一律 false）
        assert!(!finalize_swallow(0x41, false, 0, false));
        iphook_swallow_clear();
    }

    /* ── 全局计数的用例必须串行 ────────────────────────────────────────
     *
     * `SWALLOWED_UP` / `SWALLOWED_COUNT` / `REARM_*` / `SWALLOWED_DOWN` 都是
     * 进程级全局量，而 `cargo test` 默认多线程跑同一个二进制 —— 一个用例在
     * "读基线 → 断言差值"，另一个用例正好 `reset_stats()` 或者吃掉同一颗 vk
     * 的账，差值就随机对不上，变成那种"单独跑必过、一起跑偶尔红"的假故障。
     * 凡是读写这些全局量的用例都先拿这把锁。
     */
    static GLOBAL_STATE_LOCK: Mutex<()> = Mutex::new(());

    /// 拿全局状态锁（被毒化也照样拿：断言失败已经报过了，这里不该再 panic 一次）。
    fn global_state_guard() -> std::sync::MutexGuard<'static, ()> {
        GLOBAL_STATE_LOCK.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// 抬起侧补吞的计数**只认粘性账本**。
    ///
    /// 防的是"把按下侧的表命中算成补吞"：那样 `swallowed_count - swallowed_up`
    /// 这个差值会凭空缩水，现场就再也分不出漏吞和多吞了。
    #[test]
    fn swallowed_up_counts_only_sticky() {
        let _g = global_state_guard();
        iphook_swallow_clear();
        let before = SWALLOWED_UP.load(Ordering::Relaxed);

        // 按下命中表 → 记账，但这一颗是**按下侧**吞的，不能算补吞
        assert!(finalize_swallow(0x70, true, -1, true), "按下命中表就该吞");
        assert_eq!(
            SWALLOWED_UP.load(Ordering::Relaxed),
            before,
            "按下侧吞的颗数绝不能计进抬起补吞"
        );

        // 抬起走粘性账本 → 这才是补吞，恰好 +1
        assert!(finalize_swallow(0x70, false, -1, false), "按下吞过，抬起必须补吞");
        assert_eq!(
            SWALLOWED_UP.load(Ordering::Relaxed),
            before + 1,
            "粘性账本命中的抬起必须恰好 +1"
        );

        // 没吞过按下的抬起：放行，且计数不涨
        assert!(!finalize_swallow(0x71, false, -1, false), "没吞过按下的抬起不能吞");
        assert_eq!(
            SWALLOWED_UP.load(Ordering::Relaxed),
            before + 1,
            "没发生补吞就不许涨计数"
        );
        iphook_swallow_clear();
    }

    /// `by_table` 为真、但粘性账本是空的抬起：必须放行，且**不许**计成补吞。
    ///
    /// 这就是 1.7.72 卡死键盘那一类的形状（按下放行、抬起表命中），
    /// 只不过这次连账都没记。它防的是"抬起只要表命中就当补吞记账"，
    /// 那会把按下侧的账记到抬起头上，差值诊断彻底失效。
    #[test]
    fn swallowed_up_ignores_table_only_up() {
        let _g = global_state_guard();
        iphook_swallow_clear();
        let before = SWALLOWED_UP.load(Ordering::Relaxed);

        assert!(
            !finalize_swallow(0x72, false, -1, true),
            "表命中但按下没吞过 —— 抬起必须放行，否则前台认为键一直按着"
        );
        assert_eq!(
            SWALLOWED_UP.load(Ordering::Relaxed),
            before,
            "表命中不是补吞，不许动补吞计数"
        );
        assert!(!take_swallowed_down(0x72), "顺手确认账本确实是空的");
        iphook_swallow_clear();
    }

    /// 注入事件（`level >= 0`）走早退分支：既不查账本、也不动计数。
    ///
    /// 防的是"自己注入的抬起把物理层的账销掉 / 把补吞计数刷高" ——
    /// C# 侧的回声账本靠这条分支才能销干净。
    #[test]
    fn swallowed_up_ignores_injected() {
        let _g = global_state_guard();
        iphook_swallow_clear();
        let before = SWALLOWED_UP.load(Ordering::Relaxed);

        // 先给 0x73 记一笔真实的"按下被吞"账，看注入事件会不会把它吃掉
        mark_swallowed_down(0x73);
        assert!(!finalize_swallow(0x73, false, 0, false), "注入抬起一律放行");
        // 注入按下：早退分支把 by_table 原样退回，绝不 mark_swallowed_down 记账
        assert!(
            finalize_swallow(0x73, true, 0, true),
            "注入按下照表走（by_table 原样返回），但与补吞计数无关"
        );
        assert_eq!(
            SWALLOWED_UP.load(Ordering::Relaxed),
            before,
            "注入事件不许动补吞计数"
        );
        assert!(take_swallowed_down(0x73), "注入事件也不许把物理账销掉");
        iphook_swallow_clear();
    }

    /// 钩子没在跑的时候同步重装必须立刻报"没在跑"，不能假装成功。
    ///
    /// 防的是调用方（C# 的看门狗）把 -2 当成 0 用：钩子压根没跑还报"重装成功"，
    /// 上层就会以为键盘钩子在线，实际上一颗事件都收不到。
    #[test]
    fn rearm_sync_fails_when_not_running() {
        let _g = global_state_guard();
        // 本测试进程从来没调过 iphook_start()，RUNNING 恒为 false
        assert!(!RUNNING.load(Ordering::Relaxed), "前置条件：钩子没在跑");
        assert_eq!(
            iphook_rearm_sync(50),
            -2,
            "钩子没在跑时必须回 -2（不是 0、也不是 -3 超时）"
        );
    }

    /// 回执判据本身：`DONE < seq` 就是"还没等到"，推到 `seq` 才是"等到了"。
    ///
    /// 这条**不测线程**，只测判据 —— 因为它才是竞态的根子：
    /// 如果判据写成 `!=` 或者用请求前的旧值比较，等待方就会在重装真做完之前
    /// 返回，C# 又能看到"刚重装完"和"还没开始重装"一模一样的现场。
    #[test]
    fn rearm_receipt_is_monotonic() {
        let _g = global_state_guard();
        reset_stats();

        let seq = REARM_REQ.fetch_add(1, Ordering::SeqCst) + 1;
        assert!(
            REARM_DONE.load(Ordering::Acquire) < seq,
            "回执没写之前，等待方必须判出\"未完成\""
        );
        REARM_DONE.store(seq, Ordering::SeqCst);
        assert!(
            REARM_DONE.load(Ordering::Acquire) >= seq,
            "回执写到 seq 之后，等待方必须判出\"完成\""
        );

        // 序号必须只增：否则后来的请求会拿到一个已被写过的号，一开始就"完成"
        let seq2 = REARM_REQ.fetch_add(1, Ordering::SeqCst) + 1;
        assert!(seq2 > seq, "请求序号必须单调递增，否则回执会串台");

        reset_stats();
    }

    /// `reset_stats` 必须把补吞计数和重装回执一起清干净。
    ///
    /// 防两件事：补吞不归零 → `swallowed_count - swallowed_up` 在 reset 后
    /// u64 回绕成一个天文数字；回执不归零 → 下一次 `iphook_rearm_sync` 的
    /// `DONE >= seq` 一上来就成立，等于拿到假回执。
    #[test]
    fn reset_stats_clears_rearm_and_up() {
        let _g = global_state_guard();

        SWALLOWED_UP.store(99, Ordering::Relaxed);
        SWALLOWED_COUNT.store(123, Ordering::Relaxed);
        REARM_REQ.store(5, Ordering::Relaxed);
        REARM_DONE.store(3, Ordering::Relaxed);
        REARM_FAILS.store(7, Ordering::Relaxed);

        reset_stats();

        assert_eq!(SWALLOWED_UP.load(Ordering::Relaxed), 0, "补吞计数必须归零");
        assert_eq!(SWALLOWED_COUNT.load(Ordering::Relaxed), 0, "吞键总数必须归零");
        assert_eq!(REARM_REQ.load(Ordering::Relaxed), 0, "重装请求号必须归零");
        assert_eq!(REARM_DONE.load(Ordering::Relaxed), 0, "重装回执号必须归零");
        assert_eq!(REARM_FAILS.load(Ordering::Relaxed), 0, "重装失败次数必须归零");
    }
}
