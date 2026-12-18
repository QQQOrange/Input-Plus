//! InputPlus 的原生低级键盘钩子（FFI 薄层）。
//!
//! 这个文件只做两件事：声明内部模块，把稳定的 C ABI 导出转发给
//! [`runtime`]。所有行为都在模块里：
//!
//! * [`ring`]     —— 无锁 SPSC 事件环（钩子回调是唯一生产者）
//! * [`policy`]   —— 纯判定逻辑：吞键掩码表、修饰键账本、Win 组合键限流闸
//! * [`platform`] —— Win32 边界：消息专用窗口、钩子安装/卸载、SendInput 批处理
//! * [`runtime`]  —— 生命周期、统计、钩子轮换（先装后卸）与看门狗
//!
//! 钩子回调里零分配、零阻塞；所有导出都经 `catch_unwind` 拦住 panic，
//! 因为 panic 穿过 C ABI 会带走宿主进程。导出符号名与参数布局是对 C# 的
//! 公开契约（`Core/Input/NativeHook.cs`），不要改名。

mod platform;
mod policy;
mod ring;
mod runtime;

use std::panic::catch_unwind;

pub use ring::HookEvent;

use runtime::RUNTIME;

const PANIC_RC: i32 = 3;

// ───────────────────────────── 数据等待 / 事件环 ─────────────────────────────

/// 等一个按键事件。返回 0 = 有事件，1 = 超时，2 = 事件对象不可用。
///
/// 只能在消费线程上调；钩子线程永远不该阻塞在这里。
#[no_mangle]
pub extern "C" fn iphook_wait(timeout_ms: u32) -> u32 {
    catch_unwind(|| platform::wait_for_data(timeout_ms)).unwrap_or(2)
}

/// 取走最多 `cap` 个事件，返回实际取到的个数。
#[no_mangle]
pub extern "C" fn iphook_drain(out: *mut HookEvent, cap: u32) -> u32 {
    if out.is_null() || cap == 0 {
        return 0;
    }
    catch_unwind(|| unsafe { RUNTIME.ring.drain(out, cap) }).unwrap_or(0)
}

/// Epoch-checked drain for a forcibly rebuilt pump. A stale generation gets 0
/// and cannot advance the ring's read position (see `ring::drain_epoch`).
#[no_mangle]
pub extern "C" fn iphook_drain_epoch(out: *mut HookEvent, cap: u32, epoch: u64) -> u32 {
    if out.is_null() || cap == 0 {
        return 0;
    }
    catch_unwind(|| unsafe { RUNTIME.ring.drain_epoch(out, cap, epoch) }).unwrap_or(0)
}

/// Bind the consumer generation and drop the old pump's backlog. `seq` stays
/// monotonic, so events delivered after a rebuild are never duplicated.
#[no_mangle]
pub extern "C" fn iphook_bind_consumer(epoch: u64) {
    let _ = catch_unwind(|| RUNTIME.ring.bind_consumer(epoch));
}

/// 队列满导致丢弃的事件数。
#[no_mangle]
pub extern "C" fn iphook_dropped() -> u64 {
    catch_unwind(|| RUNTIME.ring.dropped()).unwrap_or(0)
}

/// 队列里还有多少条待取。
#[no_mangle]
pub extern "C" fn iphook_pending() -> u32 {
    catch_unwind(|| RUNTIME.ring.pending()).unwrap_or(0)
}

/// 丢掉当前积压（重新开始消费时用）。
#[no_mangle]
pub extern "C" fn iphook_ring_clear() {
    let _ = catch_unwind(|| RUNTIME.ring.clear());
}

// ───────────────────────────── 生命周期 ─────────────────────────────

/// 启动钩子线程。0 = 成功，1 = 线程起不来，2 = 钩子没装上，3 = panic。
#[no_mangle]
pub extern "C" fn iphook_start() -> i32 {
    catch_unwind(runtime::start).unwrap_or(PANIC_RC)
}

/// 停止钩子线程。返回 0 = 成功。
#[no_mangle]
pub extern "C" fn iphook_stop() -> i32 {
    catch_unwind(runtime::stop).unwrap_or(PANIC_RC)
}

#[no_mangle]
pub extern "C" fn iphook_is_running() -> i32 {
    i32::from(RUNTIME.is_running())
}

#[no_mangle]
pub extern "C" fn iphook_hook_installed() -> i32 {
    i32::from(RUNTIME.hook_installed())
}

/// 异步请求钩子线程原地轮换钩子。0 = 已投递，1 = 没在跑 / 投递失败。
#[no_mangle]
pub extern "C" fn iphook_rearm() -> i32 {
    catch_unwind(runtime::rearm_async).unwrap_or(PANIC_RC)
}

/// 累计成功轮换次数。
#[no_mangle]
pub extern "C" fn iphook_rearms() -> u64 {
    RUNTIME.rotations_ok()
}

/// 累计轮换失败次数（新钩子没装上）。
#[no_mangle]
pub extern "C" fn iphook_rearm_fails() -> u64 {
    RUNTIME.rotations_failed()
}

/// 同步轮换钩子并等回执。0 = 成功，-1 = 失败，-2 = 没在跑，-3 = 超时。
#[no_mangle]
pub extern "C" fn iphook_rearm_sync(timeout_ms: u32) -> i32 {
    catch_unwind(|| runtime::rearm_sync(timeout_ms)).unwrap_or(-1)
}

/// 诊断：静默摘掉钩子（句柄保持非零）。0 = 已投递，1 = 没在跑 / 投递失败。
#[no_mangle]
pub extern "C" fn iphook_force_strip() -> i32 {
    catch_unwind(runtime::force_strip).unwrap_or(PANIC_RC)
}

/// 诊断：人为摘钩累计次数。
#[no_mangle]
pub extern "C" fn iphook_stripped() -> u64 {
    RUNTIME.forced_strips()
}

/// 卸钩/轮换时被系统认定「句柄早已失效」的累计次数（OS 已静默摘钩的确认）。
#[no_mangle]
pub extern "C" fn iphook_os_stripped() -> u64 {
    RUNTIME.retired_invalid()
}

// ───────────────────────────── 统计 ─────────────────────────────

#[no_mangle]
pub extern "C" fn iphook_event_count() -> u64 {
    RUNTIME.counters_snapshot().0
}

#[no_mangle]
pub extern "C" fn iphook_down_count() -> u64 {
    RUNTIME.counters_snapshot().1
}

#[no_mangle]
pub extern "C" fn iphook_up_count() -> u64 {
    RUNTIME.counters_snapshot().2
}

/// 回调最长耗时（纳秒）。
#[no_mangle]
pub extern "C" fn iphook_max_callback_ns() -> u64 {
    RUNTIME.max_callback_ns()
}

#[no_mangle]
pub extern "C" fn iphook_avg_callback_ns() -> u64 {
    RUNTIME.avg_callback_ns()
}

#[no_mangle]
pub extern "C" fn iphook_last_event_seq() -> u64 {
    RUNTIME.last_event().0
}

#[no_mangle]
pub extern "C" fn iphook_last_event_vk() -> u32 {
    RUNTIME.last_event().1
}

#[no_mangle]
pub extern "C" fn iphook_last_event_down() -> u32 {
    RUNTIME.last_event().2
}

/// 注入 level：-1 = 不是本程序发的；0..254 = 普通注入；255 = 自检探针。
#[no_mangle]
pub extern "C" fn iphook_last_event_level() -> i32 {
    RUNTIME.last_event().3
}

#[no_mangle]
pub extern "C" fn iphook_last_event_flags() -> u32 {
    RUNTIME.last_event().4
}

#[no_mangle]
pub extern "C" fn iphook_reset_stats() {
    let _ = catch_unwind(|| RUNTIME.reset_stats());
}

// ───────────────────────────── 吞键策略 ─────────────────────────────

/// 总开关。关掉之后所有键原样放行（fail-open）。
#[no_mangle]
pub extern "C" fn iphook_swallow_enabled(on: i32) {
    let _ = catch_unwind(|| RUNTIME.policy.set_enabled(on != 0));
}

/// 设置某个 vk 的吞键修饰键掩码（16 位：bit0=Ctrl bit1=Shift bit2=Alt bit3=Win…）。
#[no_mangle]
pub extern "C" fn iphook_swallow_set_mods(vk: u32, mask: u32) {
    let _ = catch_unwind(|| RUNTIME.policy.set_mask(vk, mask as u16));
}

/// 设置某个 vk 是否要吞（不看修饰键）。
#[no_mangle]
pub extern "C" fn iphook_swallow_set(vk: u32, on: i32) {
    let mask = if on != 0 { 0xFFFF } else { 0 };
    let _ = catch_unwind(move || RUNTIME.policy.set_mask(vk, mask));
}

/// 清空整张表、未销账的按下账本，并关总开关。
#[no_mangle]
pub extern "C" fn iphook_swallow_clear() {
    let _ = catch_unwind(|| RUNTIME.policy.clear());
}

#[no_mangle]
pub extern "C" fn iphook_swallowed_count() -> u64 {
    RUNTIME.policy.swallowed_total()
}

/// 抬起侧补吞的颗数（按下的账本命中）。
#[no_mangle]
pub extern "C" fn iphook_swallowed_up_count() -> u64 {
    RUNTIME.policy.swallowed_on_up()
}

// ───────────────────────────── 修饰键状态 / 自动释放 ─────────────────────────────

/// 当前被判定为「按着」的修饰键位掩码（bit0=LCTRL … bit7=RWIN）。
#[no_mangle]
pub extern "C" fn iphook_phys_mods() -> u32 {
    RUNTIME.mods.current()
}

/// 累计自动释放了几次。
#[no_mangle]
pub extern "C" fn iphook_auto_released() -> u64 {
    RUNTIME.mods.auto_released()
}

/// 卡住判定阈值（毫秒）。0 = 关掉自动释放。
#[no_mangle]
pub extern "C" fn iphook_set_release_after_ms(ms: u32) {
    let _ = catch_unwind(|| RUNTIME.mods.set_release_after_ms(ms));
}

/// 立刻补发一次抬起。返回释放了几个键。
#[no_mangle]
pub extern "C" fn iphook_release_mods_now() -> u32 {
    catch_unwind(runtime::release_modifiers_now).unwrap_or(0)
}

/// Win 组合键被吞时的 Ctrl 补发闸门开关。
#[no_mangle]
pub extern "C" fn iphook_disguise_enabled(on: i32) {
    let _ = catch_unwind(|| RUNTIME.win_gate.set_enabled(on != 0));
}
