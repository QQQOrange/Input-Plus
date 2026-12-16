//! Win32 boundary of the crate.  Everything `unsafe` that talks to the OS
//! lives here or in the hook callback; the policy and ring modules stay pure.

use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicIsize, Ordering};

use windows::core::PCWSTR;
use windows::Win32::Foundation::{
    CloseHandle, HANDLE, HINSTANCE, HWND, LPARAM, LRESULT, WAIT_OBJECT_0, WPARAM,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::{
    CreateEventW, GetCurrentThread, SetEvent, SetThreadPriority, WaitForSingleObject,
    THREAD_PRIORITY_TIME_CRITICAL,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    SendInput, INPUT, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, VIRTUAL_KEY,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CallNextHookEx, CreateWindowExW, DestroyWindow, DispatchMessageW,
    GetMessageW, PostMessageW, PostQuitMessage, RegisterClassExW, SetWindowsHookExW,
    TranslateMessage, UnhookWindowsHookEx, HHOOK, MSG, WH_KEYBOARD_LL,
    WINDOW_EX_STYLE, WNDCLASSEXW, WS_OVERLAPPED, WNDPROC,
};

/// Window message used to deliver pump commands to the hook thread.
pub const WM_APP_PUMP: u32 = 0x8000 + 0x10;

/// Signature of a low-level keyboard hook procedure.
pub type LowLevelProc = unsafe extern "system" fn(i32, WPARAM, LPARAM) -> LRESULT;

fn hwnd_from_raw(raw: isize) -> HWND {
    HWND(raw as *mut c_void)
}

// ───────────────────────── data-ready event ─────────────────────────

static DATA_READY: AtomicIsize = AtomicIsize::new(0);

/// Lazily creates the auto-reset event the host blocks on in `iphook_wait`.
/// Returns 0 when creation failed (the host then falls back to polling).
fn data_ready_handle() -> isize {
    let existing = DATA_READY.load(Ordering::Acquire);
    if existing != 0 {
        return existing;
    }
    unsafe {
        if let Ok(handle) = CreateEventW(None, false.into(), false.into(), PCWSTR::null()) {
            let raw = handle.0 as isize;
            return match DATA_READY.compare_exchange(0, raw, Ordering::AcqRel, Ordering::Acquire) {
                Ok(_) => raw,
                Err(winner) => {
                    // Another thread won the race; close our duplicate.
                    let _ = CloseHandle(handle);
                    winner
                }
            };
        }
    }
    0
}

/// Wake the host after publishing an event.  Must not allocate or block.
#[inline]
pub fn signal_data_ready() {
    let handle = DATA_READY.load(Ordering::Relaxed);
    if handle != 0 {
        unsafe {
            let _ = SetEvent(HANDLE(handle as *mut c_void));
        }
    }
}

/// Block until an event is published or `timeout_ms` elapses.
/// Returns 0 = signalled, 1 = timeout, 2 = event unavailable.
pub fn wait_for_data(timeout_ms: u32) -> u32 {
    let handle = data_ready_handle();
    if handle == 0 {
        return 2;
    }
    let result = unsafe {
        WaitForSingleObject(HANDLE(handle as *mut c_void), timeout_ms)
    };
    if result == WAIT_OBJECT_0 {
        0
    } else {
        1
    }
}

// ───────────────────────── input injection ─────────────────────────

/// Build one keyboard INPUT record.  `tag` is stored in `dwExtraInfo` so our
/// own hook can recognise the synthetic event (low 32 bits) and its nesting
/// depth (high bits).
pub fn key_input(vk: u16, is_up: bool, tag: u32) -> INPUT {
    let mut input = INPUT::default();
    input.r#type = INPUT_KEYBOARD;
    input.Anonymous.ki = KEYBDINPUT {
        wVk: VIRTUAL_KEY(vk),
        wScan: 0,
        dwFlags: if is_up { KEYEVENTF_KEYUP } else { Default::default() },
        time: 0,
        dwExtraInfo: tag as usize,
    };
    input
}

/// Submit a batch of input records atomically with respect to other injected
/// input (a single `SendInput` call).
pub fn send_inputs(inputs: &[INPUT]) -> u32 {
    unsafe { SendInput(inputs, std::mem::size_of::<INPUT>() as i32) }
}

// ───────────────────────── hook driver ─────────────────────────

pub fn install_keyboard_hook(proc: LowLevelProc) -> Option<isize> {
    unsafe {
        let module = GetModuleHandleW(None).unwrap_or_default();
        SetWindowsHookExW(WH_KEYBOARD_LL, Some(proc), Some(HINSTANCE(module.0)), 0)
            .ok()
            .map(|hook| hook.0 as isize)
    }
}

/// Returns true when the OS accepted the unhook request.
pub fn remove_hook(handle: isize) -> bool {
    unsafe { UnhookWindowsHookEx(HHOOK(handle as *mut c_void)).is_ok() }
}

/// Pass the event to the next hook in the chain.
#[inline]
pub unsafe fn next_hook(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    unsafe { CallNextHookEx(None, code, wparam, lparam) }
}

/// Raise the calling thread to time-critical priority so hook callbacks are
/// dispatched promptly even when the machine is busy.
pub fn raise_thread_priority() {
    unsafe {
        let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    }
}

// ───────────────────────── message-only pump window ─────────────────────────

/// UTF-16 class name `InputPlus.HookPump`, NUL terminated.
const PUMP_CLASS: [u16; 19] = [
    b'I' as u16, b'n' as u16, b'p' as u16, b'u' as u16, b't' as u16, b'P' as u16, b'l' as u16,
    b'u' as u16, b's' as u16, b'.' as u16, b'H' as u16, b'o' as u16, b'o' as u16, b'k' as u16,
    b'P' as u16, b'u' as u16, b'm' as u16, b'p' as u16, 0,
];

static CLASS_REGISTERED: AtomicBool = AtomicBool::new(false);

/// Creates the hidden message-only window owned by the calling (hook) thread.
///
/// The window's message queue is created as part of `CreateWindowExW`, so
/// once it returns, `PostMessageW` to this window always succeeds and no
/// "retry until the thread's queue exists" dance is needed.
pub fn create_pump_window(proc: WNDPROC) -> Option<isize> {
    unsafe {
        let module = GetModuleHandleW(None).unwrap_or_default();
        if !CLASS_REGISTERED.load(Ordering::Acquire) {
            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                lpfnWndProc: proc,
                hInstance: HINSTANCE(module.0),
                lpszClassName: PCWSTR(PUMP_CLASS.as_ptr()),
                ..Default::default()
            };
            if RegisterClassExW(&wc) == 0 {
                return None;
            }
            CLASS_REGISTERED.store(true, Ordering::Release);
        }
        match CreateWindowExW(
            WINDOW_EX_STYLE(0),
            PCWSTR(PUMP_CLASS.as_ptr()),
            PCWSTR(PUMP_CLASS.as_ptr()),
            WS_OVERLAPPED,
            0, 0, 0, 0,
            Some(windows::Win32::UI::WindowsAndMessaging::HWND_MESSAGE),
            None,
            Some(HINSTANCE(module.0)),
            None,
        ) {
            Ok(hwnd) => Some(hwnd.0 as isize),
            Err(_) => None,
        }
    }
}

pub fn destroy_pump_window(hwnd: isize) {
    if hwnd != 0 {
        unsafe {
            let _ = DestroyWindow(hwnd_from_raw(hwnd));
        }
    }
}

/// Post a command to the pump window.  Returns false when the window no
/// longer exists (hook thread has exited).
pub fn post_pump_message(hwnd: isize, command: usize, arg: u32) -> bool {
    if hwnd == 0 {
        return false;
    }
    unsafe {
        PostMessageW(Some(hwnd_from_raw(hwnd)), WM_APP_PUMP, WPARAM(command), LPARAM(arg as isize))
            .is_ok()
    }
}

/// Pump messages until `WM_QUIT` arrives.
pub fn run_message_loop() {
    unsafe {
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).0 > 0 {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}

pub fn quit_message_loop() {
    unsafe {
        PostQuitMessage(0);
    }
}
