//! Hook lifecycle, statistics and the command pump running on the hook thread.
//!
//! Structure
//! ---------
//! * `Runtime` owns every piece of observable state in one place.
//! * The hook thread creates a message-only window, installs the first hook
//!   and runs a message loop.  Commands (rotate, diagnostic strip, stop) are
//!   posted to that window; a message posted to an existing window is never
//!   lost to a not-yet-created thread queue.
//! * A rotate installs the replacement hook *first* and uninstalls the old
//!   one afterwards (make-before-break), so no key event goes unobserved
//!   during the hand-over.  Two alternating entry points make sure a hook
//!   that is still in the chain while being retired only passes events
//!   through.

use std::sync::atomic::{
    AtomicBool, AtomicI32, AtomicIsize, AtomicU32, AtomicU64, AtomicU8, Ordering,
};
use std::sync::{mpsc, Condvar, Mutex, OnceLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::UI::WindowsAndMessaging::{DefWindowProcW, DestroyWindow, KBDLLHOOKSTRUCT};

use crate::platform::{self, LowLevelProc};
use crate::policy::{
    ModifierTracker, SwallowPolicy, WinChordGate, MOD_LALT, MOD_LCTRL, MOD_LSHIFT, MOD_LWIN,
    MOD_RALT, MOD_RCTRL, MOD_RSHIFT, MOD_RWIN, WIN_MASK,
};
use crate::ring::{EventRing, HookEvent};

/// Low 32 bits of `dwExtraInfo` on every input record this crate synthesises.
/// The high 32 bits carry the nesting depth as a single byte.
pub const INJECTION_TAG: u32 = 0x4950_4C58; // bytes "IPLX"

/// Flag bit attached to queued events that were swallowed by this layer.
pub const FLAG_SWALLOWED: u32 = 0x8000_0000;

const HC_ACTION: i32 = 0;
const WM_KEYDOWN: u32 = 0x0100;
const WM_KEYUP: u32 = 0x0101;
const WM_SYSKEYDOWN: u32 = 0x0104;
const WM_SYSKEYUP: u32 = 0x0105;
const WM_DESTROY: u32 = 0x0002;
const WM_CLOSE: u32 = 0x0010;

const CMD_ROTATE: usize = 1;
const CMD_STRIP: usize = 2;
const CMD_STOP: usize = 3;

static TIME_BASE: OnceLock<Instant> = OnceLock::new();

/// Nanoseconds since the first call (monotonic, process-wide).
pub fn monotonic_ns() -> u64 {
    TIME_BASE.get_or_init(Instant::now).elapsed().as_nanos() as u64
}

/// Decode the injection depth from `dwExtraInfo`; foreign events map to -1.
pub fn injection_level(extra: usize) -> i32 {
    if (extra as u32) == INJECTION_TAG {
        ((extra >> 32) & 0xFF) as i32
    } else {
        -1
    }
}

/// Virtual-key pairs released alongside a stuck-modifier cleanup.
const MODIFIER_KEYS: [(u32, u16); 8] = [
    (MOD_LCTRL, 0xA2),
    (MOD_RCTRL, 0xA3),
    (MOD_LALT, 0xA4),
    (MOD_RALT, 0xA5),
    (MOD_LSHIFT, 0xA0),
    (MOD_RSHIFT, 0xA1),
    (MOD_LWIN, 0x5B),
    (MOD_RWIN, 0x5C),
];

// ───────────────────────── counters ─────────────────────────

struct EventCounters {
    events: AtomicU64,
    downs: AtomicU64,
    ups: AtomicU64,
    max_callback_ns: AtomicU64,
    sum_callback_ns: AtomicU64,
    callback_samples: AtomicU64,
    last_vk: AtomicU32,
    last_down: AtomicU32,
    last_level: AtomicI32,
    last_flags: AtomicU32,
    last_seq: AtomicU64,
}

impl EventCounters {
    const fn new() -> Self {
        Self {
            events: AtomicU64::new(0),
            downs: AtomicU64::new(0),
            ups: AtomicU64::new(0),
            max_callback_ns: AtomicU64::new(0),
            sum_callback_ns: AtomicU64::new(0),
            callback_samples: AtomicU64::new(0),
            last_vk: AtomicU32::new(0),
            last_down: AtomicU32::new(0),
            last_level: AtomicI32::new(-1),
            last_flags: AtomicU32::new(0),
            last_seq: AtomicU64::new(0),
        }
    }

    fn note(&self, vk: u32, down: bool, level: i32, flags: u32) {
        self.last_vk.store(vk, Ordering::Relaxed);
        self.last_down.store(u32::from(down), Ordering::Relaxed);
        self.last_level.store(level, Ordering::Relaxed);
        self.last_flags.store(flags, Ordering::Relaxed);
        self.last_seq.fetch_add(1, Ordering::Relaxed);
        self.events.fetch_add(1, Ordering::Relaxed);
        if down {
            self.downs.fetch_add(1, Ordering::Relaxed);
        } else {
            self.ups.fetch_add(1, Ordering::Relaxed);
        }
    }

    fn record_latency(&self, ns: u64) {
        if ns > self.max_callback_ns.load(Ordering::Relaxed) {
            self.max_callback_ns.store(ns, Ordering::Relaxed);
        }
        self.sum_callback_ns.fetch_add(ns, Ordering::Relaxed);
        self.callback_samples.fetch_add(1, Ordering::Relaxed);
    }

    fn average_ns(&self) -> u64 {
        let samples = self.callback_samples.load(Ordering::Relaxed);
        if samples == 0 {
            0
        } else {
            self.sum_callback_ns.load(Ordering::Relaxed) / samples
        }
    }

    fn reset(&self) {
        self.events.store(0, Ordering::Relaxed);
        self.downs.store(0, Ordering::Relaxed);
        self.ups.store(0, Ordering::Relaxed);
        self.max_callback_ns.store(0, Ordering::Relaxed);
        self.sum_callback_ns.store(0, Ordering::Relaxed);
        self.callback_samples.store(0, Ordering::Relaxed);
        self.last_vk.store(0, Ordering::Relaxed);
        self.last_down.store(0, Ordering::Relaxed);
        self.last_level.store(-1, Ordering::Relaxed);
        self.last_flags.store(0, Ordering::Relaxed);
        self.last_seq.store(0, Ordering::Relaxed);
    }
}

// ───────────────────────── rotation receipt ─────────────────────────

#[derive(Clone, Copy)]
struct Receipt {
    /// Highest request sequence whose processing has finished.
    completed: u32,
    /// Whether that latest processed request succeeded.
    last_ok: bool,
}

pub struct Runtime {
    pub ring: EventRing,
    pub policy: SwallowPolicy,
    pub mods: ModifierTracker,
    pub win_gate: WinChordGate,
    counters: EventCounters,
    running: AtomicBool,
    /// Raw handle of the hook currently in the chain (0 = none).
    hook_handle: AtomicU64,
    /// Parity of the active callback entry point (0 = even, 1 = odd).
    hook_parity: AtomicU8,
    /// Parity that must only pass events through; 2 = none muted.
    muted_parity: AtomicU8,
    /// Message-only window owned by the hook thread (0 = not created).
    pump_hwnd: AtomicIsize,
    rotations_ok: AtomicU64,
    rotations_failed: AtomicU64,
    /// Hooks retired with a failed unhook (OS had already removed them).
    retired_invalid: AtomicU64,
    forced_strips: AtomicU64,
    request_seq: AtomicU32,
    receipt: Mutex<Receipt>,
    receipt_cv: Condvar,
}

impl Runtime {
    pub const fn new() -> Self {
        Self {
            ring: EventRing::new(),
            policy: SwallowPolicy::new(),
            mods: ModifierTracker::new(),
            win_gate: WinChordGate::new(),
            counters: EventCounters::new(),
            running: AtomicBool::new(false),
            hook_handle: AtomicU64::new(0),
            hook_parity: AtomicU8::new(0),
            muted_parity: AtomicU8::new(1),
            pump_hwnd: AtomicIsize::new(0),
            rotations_ok: AtomicU64::new(0),
            rotations_failed: AtomicU64::new(0),
            retired_invalid: AtomicU64::new(0),
            forced_strips: AtomicU64::new(0),
            request_seq: AtomicU32::new(0),
            receipt: Mutex::new(Receipt {
                completed: 0,
                last_ok: true,
            }),
            receipt_cv: Condvar::new(),
        }
    }

    pub fn is_running(&self) -> bool {
        self.running.load(Ordering::Relaxed)
    }

    pub fn hook_installed(&self) -> bool {
        self.hook_handle.load(Ordering::Relaxed) != 0
    }

    pub fn rotations_ok(&self) -> u64 {
        self.rotations_ok.load(Ordering::Relaxed)
    }

    pub fn rotations_failed(&self) -> u64 {
        self.rotations_failed.load(Ordering::Relaxed)
    }

    pub fn retired_invalid(&self) -> u64 {
        self.retired_invalid.load(Ordering::Relaxed)
    }

    pub fn forced_strips(&self) -> u64 {
        self.forced_strips.load(Ordering::Relaxed)
    }

    /// `(events, key-downs, key-ups)` observed since the last reset.
    pub fn counters_snapshot(&self) -> (u64, u64, u64) {
        (
            self.counters.events.load(Ordering::Relaxed),
            self.counters.downs.load(Ordering::Relaxed),
            self.counters.ups.load(Ordering::Relaxed),
        )
    }

    pub fn max_callback_ns(&self) -> u64 {
        self.counters.max_callback_ns.load(Ordering::Relaxed)
    }

    pub fn avg_callback_ns(&self) -> u64 {
        self.counters.average_ns()
    }

    /// `(seq, vk, down, level, flags)` of the most recent event.
    pub fn last_event(&self) -> (u64, u32, u32, i32, u32) {
        (
            self.counters.last_seq.load(Ordering::Relaxed),
            self.counters.last_vk.load(Ordering::Relaxed),
            self.counters.last_down.load(Ordering::Relaxed),
            self.counters.last_level.load(Ordering::Relaxed),
            self.counters.last_flags.load(Ordering::Relaxed),
        )
    }

    /// Re-zero every diagnostic counter and drop queued events.  The absolute
    /// ring sequence is deliberately left alone so `seq` stays unique across
    /// a reset; only the counters restart.
    pub fn reset_stats(&self) {
        self.counters.reset();
        self.ring.reset_consumer();
        self.policy.reset_counters();
        self.mods.reset();
        self.rotations_ok.store(0, Ordering::Relaxed);
        self.rotations_failed.store(0, Ordering::Relaxed);
        self.win_gate.reset();
        self.reset_receipt();
    }

    fn reset_receipt(&self) {
        self.request_seq.store(0, Ordering::Relaxed);
        let mut guard = self.receipt.lock().unwrap_or_else(|e| e.into_inner());
        guard.completed = 0;
        guard.last_ok = true;
    }

    fn next_request_seq(&self) -> u32 {
        self.request_seq.fetch_add(1, Ordering::SeqCst) + 1
    }

    fn complete_receipt(&self, seq: u32, ok: bool) {
        let mut guard = self.receipt.lock().unwrap_or_else(|e| e.into_inner());
        if seq >= guard.completed {
            guard.completed = seq;
            guard.last_ok = ok;
        }
        drop(guard);
        self.receipt_cv.notify_all();
    }

    /// Wait until the hook thread has finished processing request `seq`.
    /// Returns the success flag of the latest completed rotation, or `None`
    /// on timeout.
    pub fn await_receipt(&self, seq: u32, timeout: Duration) -> Option<bool> {
        let deadline = Instant::now() + timeout;
        let mut guard = self.receipt.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            if guard.completed >= seq {
                return Some(guard.last_ok);
            }
            let now = Instant::now();
            if now >= deadline {
                return None;
            }
            let (next, wait_result) = self
                .receipt_cv
                .wait_timeout(guard, deadline - now)
                .unwrap_or_else(|e| e.into_inner());
            guard = next;
            if wait_result.timed_out() && guard.completed < seq {
                return None;
            }
        }
    }
}

pub static RUNTIME: Runtime = Runtime::new();

static HOOK_THREAD: Mutex<Option<JoinHandle<()>>> = Mutex::new(None);
static WATCHDOG_THREAD: Mutex<Option<JoinHandle<()>>> = Mutex::new(None);
static WATCHDOG_STOP: AtomicBool = AtomicBool::new(false);

// ───────────────────────── injection helpers ─────────────────────────

/// Synthesise a tap of the Control key (down + up in one SendInput batch).
/// Called only while the gate has granted a slot.
fn emit_win_qualifier_tap() {
    let down = platform::key_input(0x11, false, INJECTION_TAG);
    let up = platform::key_input(0x11, true, INJECTION_TAG);
    platform::send_inputs(&[down, up]);
}

/// Release every held modifier key listed in `mods` with synthetic key-ups.
fn release_modifier_keys(mods: u32) {
    for (bit, vk) in MODIFIER_KEYS {
        if mods & bit == 0 {
            continue;
        }
        let input = platform::key_input(vk, true, INJECTION_TAG);
        platform::send_inputs(std::slice::from_ref(&input));
    }
}

/// Release stuck modifiers immediately (diagnostic / shutdown helper).
pub fn release_modifiers_now() -> u32 {
    let held = RUNTIME.mods.current();
    if held == 0 {
        return 0;
    }
    release_modifier_keys(held);
    RUNTIME.mods.clear();
    held.count_ones()
}

// ───────────────────────── hook callback ─────────────────────────

unsafe fn hook_entry(parity: u8, code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    if RUNTIME.muted_parity.load(Ordering::Relaxed) == parity {
        // Retired hook still lingering in the chain during a hand-over.
        return unsafe { platform::next_hook(code, wparam, lparam) };
    }

    let t0 = monotonic_ns();
    let mut swallow = false;

    if code == HC_ACTION {
        let kb = unsafe { &*(lparam.0 as *const KBDLLHOOKSTRUCT) };
        let message = wparam.0 as u32;
        let is_down = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;

        if is_down || message == WM_KEYUP || message == WM_SYSKEYUP {
            let level = injection_level(kb.dwExtraInfo);
            let extended = (kb.flags.0 & 0x01) != 0;

            // Modifier bookkeeping only tracks real key events; injected ones
            // say nothing about what the user is holding.
            let neutral_vk = crate::policy::neutral_modifier(kb.vkCode, kb.scanCode, extended);
            let self_bit = crate::policy::modifier_physical_bit(neutral_vk);
            if level < 0 {
                RUNTIME.mods.note_key(self_bit, is_down, t0);
            }

            let logical_vk = crate::policy::numpad_virtual_key(kb.vkCode, kb.scanCode, extended);
            RUNTIME.counters.note(logical_vk, is_down, level, kb.flags.0);

            swallow = RUNTIME.policy.decide(
                logical_vk,
                is_down,
                level,
                RUNTIME.mods.current(),
                self_bit,
            );

            // A swallowed Win chord must not leave the shell thinking Win was
            // tapped on its own.  Only ordinary keys (not the modifier key
            // itself) trigger the tap, only while enabled, and only when the
            // gate grants a slot.
            if swallow
                && is_down
                && self_bit == 0
                && RUNTIME.win_gate.is_enabled()
                && (RUNTIME.mods.current() & WIN_MASK) != 0
                && RUNTIME.win_gate.try_acquire(t0)
            {
                emit_win_qualifier_tap();
            }

            // Events are queued even when swallowed: the host needs them to
            // update its layer state and bookkeeping.
            let flags = kb.flags.0 | if swallow { FLAG_SWALLOWED } else { 0 };
            let event = HookEvent {
                seq: 0,
                vk: logical_vk,
                down: u32::from(is_down),
                level,
                flags,
                time_ns: t0,
            };
            if RUNTIME.ring.publish(event) {
                platform::signal_data_ready();
            }
        }
    }

    if !swallow {
        let elapsed = monotonic_ns().saturating_sub(t0);
        RUNTIME.counters.record_latency(elapsed);
    }

    if swallow {
        LRESULT(1)
    } else {
        unsafe { platform::next_hook(code, wparam, lparam) }
    }
}

unsafe extern "system" fn hook_entry_even(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    unsafe { hook_entry(0, code, wparam, lparam) }
}

unsafe extern "system" fn hook_entry_odd(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    unsafe { hook_entry(1, code, wparam, lparam) }
}

fn entry_for(parity: u8) -> LowLevelProc {
    if parity == 0 {
        hook_entry_even
    } else {
        hook_entry_odd
    }
}

// ───────────────────────── hook thread commands ─────────────────────────

/// Install a replacement hook with the opposite parity, then retire the old
/// one.  Runs on the hook thread (inside the pump window procedure).
fn rotate_hook() -> bool {
    let current_parity = RUNTIME.hook_parity.load(Ordering::Relaxed);
    let next_parity = current_parity ^ 1;

    // Mute the current entry point while the replacement is being installed.
    let previous_mute = RUNTIME.muted_parity.swap(current_parity, Ordering::SeqCst);

    match platform::install_keyboard_hook(entry_for(next_parity)) {
        Some(new_handle) => {
            let old_handle = RUNTIME.hook_handle.swap(new_handle as u64, Ordering::SeqCst);
            RUNTIME.hook_parity.store(next_parity, Ordering::Relaxed);
            // The retired parity stays muted permanently.  A key held across
            // the hand-over may have lost its key-up, so owed key-ups are
            // forgotten: leaking one orphan key-up is safer than a stuck key.
            RUNTIME.policy.forget_pending_ups();
            RUNTIME.rotations_ok.fetch_add(1, Ordering::Relaxed);
            if old_handle != 0 && !platform::remove_hook(old_handle as isize) {
                // Unhook was refused: the OS had already removed that hook.
                RUNTIME.retired_invalid.fetch_add(1, Ordering::Relaxed);
            }
            true
        }
        None => {
            // Keep the existing hook; only restore the mute marker.
            RUNTIME.muted_parity.store(previous_mute, Ordering::SeqCst);
            RUNTIME.rotations_failed.fetch_add(1, Ordering::Relaxed);
            false
        }
    }
}

/// Diagnostic: unhook without clearing the handle (simulates an OS-side
/// silent strip so the detection path can be reproduced).  Hook thread only.
fn force_strip_hook() {
    let handle = RUNTIME.hook_handle.load(Ordering::Relaxed);
    if handle != 0 {
        let _ = platform::remove_hook(handle as isize);
    }
    RUNTIME.forced_strips.fetch_add(1, Ordering::Relaxed);
}

unsafe extern "system" fn pump_window_proc(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match message {
        platform::WM_APP_PUMP => match wparam.0 {
            CMD_ROTATE => {
                let ok = rotate_hook();
                RUNTIME.complete_receipt(lparam.0 as u32, ok);
                LRESULT(0)
            }
            CMD_STRIP => {
                force_strip_hook();
                LRESULT(0)
            }
            CMD_STOP => {
                let _ = unsafe { DestroyWindow(hwnd) };
                LRESULT(0)
            }
            _ => unsafe { DefWindowProcW(hwnd, message, wparam, lparam) },
        },
        WM_CLOSE => {
            let _ = unsafe { DestroyWindow(hwnd) };
            LRESULT(0)
        }
        WM_DESTROY => {
            platform::quit_message_loop();
            LRESULT(0)
        }
        _ => unsafe { DefWindowProcW(hwnd, message, wparam, lparam) },
    }
}

fn hook_thread_main(ready: mpsc::Sender<bool>) {
    platform::raise_thread_priority();

    let Some(hwnd) = platform::create_pump_window(Some(pump_window_proc)) else {
        RUNTIME.running.store(false, Ordering::SeqCst);
        let _ = ready.send(false);
        return;
    };
    RUNTIME.pump_hwnd.store(hwnd, Ordering::Release);

    match platform::install_keyboard_hook(entry_for(0)) {
        Some(first_handle) => {
            RUNTIME.hook_parity.store(0, Ordering::SeqCst);
            RUNTIME.muted_parity.store(1, Ordering::SeqCst);
            RUNTIME.hook_handle.store(first_handle as u64, Ordering::SeqCst);
            let _ = ready.send(true);

            if RUNTIME.running.load(Ordering::SeqCst) {
                platform::run_message_loop();
            }

            let current = RUNTIME.hook_handle.swap(0, Ordering::SeqCst);
            if current != 0 {
                let _ = platform::remove_hook(current as isize);
            }
        }
        None => {
            platform::destroy_pump_window(hwnd);
            RUNTIME.running.store(false, Ordering::SeqCst);
            let _ = ready.send(false);
        }
    }

    platform::destroy_pump_window(hwnd);
    RUNTIME.pump_hwnd.store(0, Ordering::Release);
    RUNTIME.running.store(false, Ordering::SeqCst);
}

// ───────────────────────── watchdog ─────────────────────────

fn watchdog_loop() {
    while !WATCHDOG_STOP.load(Ordering::Relaxed) {
        // Sleep in short slices so shutdown is not delayed by the polling period.
        for _ in 0..10 {
            if WATCHDOG_STOP.load(Ordering::Relaxed) {
                return;
            }
            thread::sleep(Duration::from_millis(50));
        }

        // Threshold 0 disables the inactivity release (default): holding a
        // modifier while moving the mouse is a legitimate idle period, so
        // time-based guessing only runs when explicitly requested.
        let threshold = RUNTIME.mods.release_after_ns();
        if threshold == 0 {
            continue;
        }
        let held = RUNTIME.mods.current();
        if held == 0 {
            continue;
        }
        let now = monotonic_ns();
        if now.saturating_sub(RUNTIME.mods.last_activity_ns()) < threshold {
            continue;
        }
        release_modifier_keys(held);
        RUNTIME.mods.clear();
        RUNTIME.mods.bump_auto_released();
    }
}

fn start_watchdog() {
    WATCHDOG_STOP.store(false, Ordering::Relaxed);
    if let Ok(handle) = thread::Builder::new()
        .name("iphook-watchdog".into())
        .spawn(watchdog_loop)
    {
        *WATCHDOG_THREAD.lock().unwrap_or_else(|e| e.into_inner()) = Some(handle);
    }
}

fn stop_watchdog() {
    WATCHDOG_STOP.store(true, Ordering::Relaxed);
    let handle = WATCHDOG_THREAD.lock().unwrap_or_else(|e| e.into_inner()).take();
    if let Some(handle) = handle {
        let _ = handle.join();
    }
}

// ───────────────────────── public lifecycle ─────────────────────────

/// Start the hook thread.  0 = running, 1 = thread creation failed,
/// 2 = hook could not be installed, 3 = panic.
pub fn start() -> i32 {
    if RUNTIME
        .running
        .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
        .is_err()
    {
        return 0;
    }
    RUNTIME.reset_stats();
    RUNTIME.pump_hwnd.store(0, Ordering::SeqCst);
    RUNTIME.hook_handle.store(0, Ordering::SeqCst);
    RUNTIME.hook_parity.store(0, Ordering::SeqCst);
    RUNTIME.muted_parity.store(1, Ordering::SeqCst);
    RUNTIME.retired_invalid.store(0, Ordering::Relaxed);
    RUNTIME.forced_strips.store(0, Ordering::Relaxed);

    let (ready_tx, ready_rx) = mpsc::channel::<bool>();
    match thread::Builder::new()
        .name("iphook-hook".into())
        .spawn(move || hook_thread_main(ready_tx))
    {
        Ok(handle) => {
            *HOOK_THREAD.lock().unwrap_or_else(|e| e.into_inner()) = Some(handle);
            match ready_rx.recv_timeout(Duration::from_millis(1000)) {
                Ok(true) => {
                    start_watchdog();
                    0
                }
                Ok(false) => {
                    let handle = HOOK_THREAD.lock().unwrap_or_else(|e| e.into_inner()).take();
                    if let Some(handle) = handle {
                        let _ = handle.join();
                    }
                    2
                }
                Err(_) => 2,
            }
        }
        Err(_) => {
            RUNTIME.running.store(false, Ordering::SeqCst);
            1
        }
    }
}

/// Stop the hook thread and wait for it to finish.  Always returns 0.
pub fn stop() -> i32 {
    if !RUNTIME.running.swap(false, Ordering::SeqCst) {
        return 0;
    }

    // The thread stores the window handle before announcing readiness; if
    // stop races with a slow start, wait briefly for the handle to appear.
    let mut hwnd = RUNTIME.pump_hwnd.load(Ordering::Acquire);
    for _ in 0..100 {
        if hwnd != 0 {
            break;
        }
        thread::sleep(Duration::from_millis(2));
        hwnd = RUNTIME.pump_hwnd.load(Ordering::Acquire);
    }
    if hwnd != 0 {
        let _ = platform::post_pump_message(hwnd, CMD_STOP, 0);
    }

    let handle = HOOK_THREAD.lock().unwrap_or_else(|e| e.into_inner()).take();
    if let Some(handle) = handle {
        let _ = handle.join();
    }
    stop_watchdog();
    RUNTIME.mods.clear();
    RUNTIME.pump_hwnd.store(0, Ordering::SeqCst);
    RUNTIME.hook_handle.store(0, Ordering::SeqCst);
    0
}

/// Ask the hook thread to rotate the hook asynchronously.
/// 0 = command posted, 1 = not running or the pump window is gone.
pub fn rearm_async() -> i32 {
    if !RUNTIME.running.load(Ordering::Relaxed) {
        return 1;
    }
    let seq = RUNTIME.next_request_seq();
    let hwnd = RUNTIME.pump_hwnd.load(Ordering::Acquire);
    if platform::post_pump_message(hwnd, CMD_ROTATE, seq) {
        0
    } else {
        1
    }
}

/// Rotate the hook and wait for the rotation receipt.
/// 0 = rotated, -1 = failed to post / install, -2 = not running, -3 = timeout.
pub fn rearm_sync(timeout_ms: u32) -> i32 {
    if !RUNTIME.running.load(Ordering::Relaxed) {
        return -2;
    }
    let failed_before = RUNTIME.rotations_failed();
    let seq = RUNTIME.next_request_seq();
    let hwnd = RUNTIME.pump_hwnd.load(Ordering::Acquire);
    if !platform::post_pump_message(hwnd, CMD_ROTATE, seq) {
        return -1;
    }
    if RUNTIME
        .await_receipt(seq, Duration::from_millis(u64::from(timeout_ms)))
        .is_none()
    {
        return -3;
    }
    if RUNTIME.rotations_failed() > failed_before {
        return -1;
    }
    if !RUNTIME.hook_installed() {
        return -1;
    }
    0
}

/// Diagnostic strip request.  0 = posted, 1 = not running / not posted.
pub fn force_strip() -> i32 {
    if !RUNTIME.running.load(Ordering::Relaxed) {
        return 1;
    }
    let seq = RUNTIME.next_request_seq();
    let hwnd = RUNTIME.pump_hwnd.load(Ordering::Acquire);
    if platform::post_pump_message(hwnd, CMD_STRIP, seq) {
        0
    } else {
        1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::policy::{MOD_LCTRL as CTRL, MOD_LWIN as LWIN};

    #[test]
    fn injection_tag_and_depth_decode() {
        let extra = (7u64 << 32) | u64::from(INJECTION_TAG);
        assert_eq!(extra as u32, INJECTION_TAG);
        assert_eq!(injection_level(extra as usize), 7);
        assert_eq!(injection_level(INJECTION_TAG as usize), 0);
        // A foreign tag (even one sharing the low bits pattern) is not ours.
        assert_eq!(injection_level(0x1234_5678), -1);
        assert_eq!(injection_level(((9u64 << 32) | 0xDEAD_BEEF) as usize), -1);
        // Depth only uses one byte; higher bits are ignored.
        let noisy = (0x03FFu64 << 32) | u64::from(INJECTION_TAG);
        assert_eq!(injection_level(noisy as usize), 0xFF);
    }

    #[test]
    fn rearm_sync_reports_not_running_without_a_hook_thread() {
        // This test binary never starts the hook, so `running` stays false.
        assert!(!RUNTIME.is_running());
        assert_eq!(rearm_sync(50), -2);
        assert_eq!(rearm_async(), 1);
        assert_eq!(force_strip(), 1);
    }

    #[test]
    fn receipt_waits_for_sequence_and_honours_timeout() {
        let rt = Box::new(Runtime::new());
        let seq = rt.next_request_seq();
        let before = rt.await_receipt(seq, Duration::from_millis(10));
        assert_eq!(before, None, "nothing completed yet => timeout");

        // Complete from another thread slightly later; the waiter must wake.
        let raw: &'static Runtime = Box::leak(rt);
        let worker = thread::spawn(move || {
            thread::sleep(Duration::from_millis(20));
            raw.complete_receipt(1, true);
        });
        let result = raw.await_receipt(1, Duration::from_millis(500));
        assert_eq!(result, Some(true));
        worker.join().unwrap();

        // A later sequence is not covered by an earlier completion.
        let next = raw.next_request_seq();
        assert_eq!(next, 2);
        assert_eq!(raw.await_receipt(2, Duration::from_millis(5)), None);
        raw.complete_receipt(2, false);
        assert_eq!(raw.await_receipt(2, Duration::from_millis(5)), Some(false));
        // Watermark semantics: waiting for an older sequence is already done.
        assert_eq!(raw.await_receipt(1, Duration::from_millis(5)), Some(false));
    }

    #[test]
    fn reset_stats_clears_counters_and_receipt() {
        let rt = Box::new(Runtime::new());
        rt.counters.note(0x41, true, -1, 0);
        rt.counters.note(0x41, false, -1, 0);
        rt.counters.record_latency(1234);
        rt.policy.set_enabled(true);
        rt.policy.set_mask(0x41, 0xFFFF);
        rt.policy.decide(0x41, true, -1, 0, 0);
        rt.policy.decide(0x41, false, -1, 0, 0);
        rt.mods.note_key(MOD_LSHIFT, true, 10);
        rt.mods.bump_auto_released();
        rt.win_gate.set_enabled(true);
        rt.win_gate.try_acquire(1);
        rt.rotations_ok.store(4, Ordering::Relaxed);
        rt.rotations_failed.store(2, Ordering::Relaxed);
        rt.next_request_seq();
        rt.complete_receipt(1, true);

        rt.reset_stats();

        assert_eq!(rt.counters.events.load(Ordering::Relaxed), 0);
        assert_eq!(rt.counters.downs.load(Ordering::Relaxed), 0);
        assert_eq!(rt.counters.ups.load(Ordering::Relaxed), 0);
        assert_eq!(rt.counters.average_ns(), 0);
        assert_eq!(rt.counters.max_callback_ns.load(Ordering::Relaxed), 0);
        assert_eq!(rt.counters.last_vk.load(Ordering::Relaxed), 0);
        assert_eq!(rt.counters.last_level.load(Ordering::Relaxed), -1);
        assert_eq!(rt.policy.swallowed_total(), 0);
        assert_eq!(rt.policy.swallowed_on_up(), 0);
        assert_eq!(rt.mods.current(), 0);
        assert_eq!(rt.mods.auto_released(), 0);
        assert_eq!(rt.rotations_ok(), 0);
        assert_eq!(rt.rotations_failed(), 0);
        assert_eq!(rt.ring.dropped(), 0);
        assert_eq!(rt.await_receipt(0, Duration::from_millis(1)), Some(true));
        assert!(rt.win_gate.is_enabled(), "enabled flag is configuration, not stats");
    }

    #[test]
    fn modifier_constants_match_policy_layout() {
        // Guard against accidental reordering between runtime and policy.
        assert_eq!(CTRL, 1 << 0);
        assert_eq!(LWIN, 1 << 6);
        let chord = crate::policy::chord_state(MOD_LWIN | MOD_LCTRL, MOD_LWIN);
        assert_eq!(chord, 1, "Win excluded, Ctrl remains => chord bit0");
    }
}
