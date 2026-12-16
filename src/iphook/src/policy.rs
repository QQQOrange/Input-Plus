//! Pure key-handling policy: virtual-key normalisation, swallow decisions and
//! a small modifier-key ledger.
//!
//! Everything here is deterministic and free of Win32 calls so the rules can
//! be unit-tested directly; the Win32 hook callback only feeds observations
//! in and acts on the answers.

use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};

/// Physical modifier bits (bit0 = left Ctrl ... bit7 = right Win).
pub const MOD_LCTRL: u32 = 1 << 0;
pub const MOD_RCTRL: u32 = 1 << 1;
pub const MOD_LALT: u32 = 1 << 2;
pub const MOD_RALT: u32 = 1 << 3;
pub const MOD_LSHIFT: u32 = 1 << 4;
pub const MOD_RSHIFT: u32 = 1 << 5;
pub const MOD_LWIN: u32 = 1 << 6;
pub const MOD_RWIN: u32 = 1 << 7;

/// Either Windows key (used by the Start-menu suppression gate).
pub const WIN_MASK: u32 = MOD_LWIN | MOD_RWIN;

/// Physical bit of a modifier key, or 0 for ordinary keys.
pub fn modifier_physical_bit(vk: u32) -> u32 {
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

/// Collapse a single physical modifier bit to its chord dimension
/// (1 = Ctrl, 2 = Shift, 4 = Alt, 8 = Win), or 0 for none.
pub fn chord_bit_of_physical(physical_bit: u32) -> u32 {
    if physical_bit & (MOD_LCTRL | MOD_RCTRL) != 0 {
        1
    } else if physical_bit & (MOD_LSHIFT | MOD_RSHIFT) != 0 {
        2
    } else if physical_bit & (MOD_LALT | MOD_RALT) != 0 {
        4
    } else if physical_bit & (MOD_LWIN | MOD_RWIN) != 0 {
        8
    } else {
        0
    }
}

/// Chord index (bit0 Ctrl, bit1 Shift, bit2 Alt, bit3 Win) computed from the
/// tracked physical modifiers while excluding the key itself.
///
/// Excluding the key itself matters for modifier keys bound inside a layer
/// (Win+key etc.): the table records the state the user means, not the state
/// that already includes the key being evaluated.
pub fn chord_state(physical: u32, self_bit: u32) -> u32 {
    // Physical mask covering every key of the same chord as `self_bit`.
    let exclude = match chord_bit_of_physical(self_bit) {
        1 => MOD_LCTRL | MOD_RCTRL,
        2 => MOD_LSHIFT | MOD_RSHIFT,
        4 => MOD_LALT | MOD_RALT,
        8 => MOD_LWIN | MOD_RWIN,
        _ => 0,
    };
    let others = physical & !exclude;
    let mut state = 0u32;
    if others & (MOD_LCTRL | MOD_RCTRL) != 0 {
        state |= 1;
    }
    if others & (MOD_LSHIFT | MOD_RSHIFT) != 0 {
        state |= 2;
    }
    if others & (MOD_LALT | MOD_RALT) != 0 {
        state |= 4;
    }
    if others & (MOD_LWIN | MOD_RWIN) != 0 {
        state |= 8;
    }
    state
}

/// Map the generic modifier virtual keys (VK_SHIFT / VK_CONTROL / VK_MENU)
/// reported by some drivers, remote-desktop sessions and on-screen keyboards
/// onto a concrete left/right physical key.  Scan code and the extended flag
/// disambiguate the right-hand variants.
pub fn neutral_modifier(vk: u32, scan: u32, extended: bool) -> u32 {
    match vk {
        0x10 => {
            if scan == 0x36 {
                0xA1
            } else {
                0xA0
            }
        }
        0x11 => {
            if extended && scan == 0x1D {
                0xA3
            } else {
                0xA2
            }
        }
        0x12 => {
            if extended && scan == 0x38 {
                0xA5
            } else {
                0xA4
            }
        }
        _ => vk,
    }
}

/// Translate keypad keys to their numeric virtual keys when NumLock is off.
///
/// Only the scanner's non-extended codes belong to the keypad (the extended
/// E0 variants are the real Home/End/arrow keys), so no NumLock query is
/// needed.  The system still delivers the original key to the foreground
/// application; this mapping is only what the hook itself reasons about.
pub fn numpad_virtual_key(vk: u32, scan: u32, extended: bool) -> u32 {
    if extended {
        return vk;
    }
    match scan {
        0x47 => 0x67,
        0x48 => 0x68,
        0x49 => 0x69,
        0x4B => 0x64,
        0x4D => 0x66,
        0x4F => 0x61,
        0x50 => 0x62,
        0x51 => 0x63,
        0x52 => 0x60,
        0x53 => 0x6E,
        _ => vk,
    }
}

/// Per-key swallow masks plus the press ledger that keeps key-up events in
/// step with the key-down events that were actually swallowed.
///
/// `masks[vk]` is a 16-bit set of chord states (bit N = swallow when chord
/// index N is held).  256 keys x 16 bits are packed into 64 atomic words,
/// four keys per word; a compare-exchange loop updates one key without
/// disturbing its three neighbours.
pub struct SwallowPolicy {
    enabled: AtomicBool,
    masks: [AtomicU64; 64],
    /// Bit per virtual key: its key-down was swallowed by the table and the
    /// matching key-up must be swallowed too, whatever the table says later.
    pending_up: [AtomicU64; 4],
    swallowed_total: AtomicU64,
    swallowed_on_up: AtomicU64,
}

impl SwallowPolicy {
    pub const fn new() -> Self {
        Self {
            enabled: AtomicBool::new(false),
            masks: [const { AtomicU64::new(0) }; 64],
            pending_up: [const { AtomicU64::new(0) }; 4],
            swallowed_total: AtomicU64::new(0),
            swallowed_on_up: AtomicU64::new(0),
        }
    }

    fn slot_of(vk: u32) -> Option<(usize, u32)> {
        if vk > 255 {
            None
        } else {
            Some(((vk / 4) as usize, (vk % 4) * 16))
        }
    }

    pub fn set_enabled(&self, on: bool) {
        self.enabled.store(on, Ordering::Relaxed);
    }

    #[allow(dead_code)]
    pub fn is_enabled(&self) -> bool {
        self.enabled.load(Ordering::Relaxed)
    }

    pub fn set_mask(&self, vk: u32, mask: u16) {
        let Some((word, shift)) = Self::slot_of(vk) else {
            return;
        };
        let bits = u64::from(mask) << shift;
        let clear = !(0xFFFFu64 << shift);
        let mut current = self.masks[word].load(Ordering::Relaxed);
        loop {
            let next = (current & clear) | bits;
            match self.masks[word].compare_exchange_weak(
                current,
                next,
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => break,
                Err(actual) => current = actual,
            }
        }
    }

    pub fn mask_of(&self, vk: u32) -> u16 {
        match Self::slot_of(vk) {
            Some((word, shift)) => ((self.masks[word].load(Ordering::Relaxed) >> shift) & 0xFFFF) as u16,
            None => 0,
        }
    }

    /// Turn the table off and forget every mask and pending key-up.
    pub fn clear(&self) {
        for word in self.masks.iter() {
            word.store(0, Ordering::Relaxed);
        }
        for word in self.pending_up.iter() {
            word.store(0, Ordering::Relaxed);
        }
        self.enabled.store(false, Ordering::Relaxed);
    }

    /// Forget pending key-ups only (used when the hook is replaced, because a
    /// key released while the old hook was absent would otherwise stay owed).
    pub fn forget_pending_ups(&self) {
        for word in self.pending_up.iter() {
            word.store(0, Ordering::Relaxed);
        }
    }

    pub fn reset_counters(&self) {
        self.swallowed_total.store(0, Ordering::Relaxed);
        self.swallowed_on_up.store(0, Ordering::Relaxed);
    }

    fn remember_down(&self, vk: u32) {
        if vk <= 255 {
            self.pending_up[(vk / 64) as usize].fetch_or(1u64 << (vk % 64), Ordering::Relaxed);
        }
    }

    fn take_down(&self, vk: u32) -> bool {
        if vk > 255 {
            return false;
        }
        let word = (vk / 64) as usize;
        let bit = 1u64 << (vk % 64);
        self.pending_up[word].fetch_and(!bit, Ordering::Relaxed) & bit != 0
    }

    fn table_hit(&self, vk: u32, physical_mods: u32, self_bit: u32) -> bool {
        if !self.enabled.load(Ordering::Relaxed) {
            return false;
        }
        let mask = u64::from(self.mask_of(vk));
        let chord = chord_state(physical_mods, self_bit);
        mask & (1u64 << chord) != 0
    }

    /// Decide whether one key event is swallowed.
    ///
    /// * Injected events (`level >= 0`) always pass through, otherwise the
    ///   host's own echo bookkeeping could never settle.
    /// * Key-down is decided by the table; the key is then remembered.
    /// * Key-up is decided solely by whether the matching key-down was
    ///   swallowed.  Trusting the table again would swallow an up whose down
    ///   had been delivered (the foreground would think the key is stuck),
    ///   or leak an up whose down had been swallowed.
    pub fn decide(
        &self,
        vk: u32,
        is_down: bool,
        level: i32,
        physical_mods: u32,
        self_bit: u32,
    ) -> bool {
        if level >= 0 {
            return false;
        }
        if is_down {
            let hit = self.table_hit(vk, physical_mods, self_bit);
            if hit {
                self.remember_down(vk);
                self.swallowed_total.fetch_add(1, Ordering::Relaxed);
            }
            hit
        } else {
            let owed = self.take_down(vk);
            if owed {
                self.swallowed_on_up.fetch_add(1, Ordering::Relaxed);
                self.swallowed_total.fetch_add(1, Ordering::Relaxed);
            }
            owed
        }
    }

    pub fn swallowed_total(&self) -> u64 {
        self.swallowed_total.load(Ordering::Relaxed)
    }

    pub fn swallowed_on_up(&self) -> u64 {
        self.swallowed_on_up.load(Ordering::Relaxed)
    }
}

/// Tracks which physical modifier keys are currently held, when the last
/// physical key activity happened, and the optional inactivity release.
pub struct ModifierTracker {
    physical: AtomicU32,
    last_activity_ns: AtomicU64,
    auto_released: AtomicU64,
    release_after_ns: AtomicU64,
}

impl ModifierTracker {
    pub const fn new() -> Self {
        Self {
            physical: AtomicU32::new(0),
            last_activity_ns: AtomicU64::new(0),
            auto_released: AtomicU64::new(0),
            release_after_ns: AtomicU64::new(0),
        }
    }

    /// Record a physical (non-injected) key event.
    pub fn note_key(&self, self_bit: u32, is_down: bool, now_ns: u64) {
        if self_bit != 0 {
            if is_down {
                self.physical.fetch_or(self_bit, Ordering::Relaxed);
            } else {
                self.physical.fetch_and(!self_bit, Ordering::Relaxed);
            }
        }
        self.last_activity_ns.store(now_ns, Ordering::Relaxed);
    }

    pub fn current(&self) -> u32 {
        self.physical.load(Ordering::Relaxed)
    }

    pub fn clear(&self) {
        self.physical.store(0, Ordering::Relaxed);
    }

    pub fn last_activity_ns(&self) -> u64 {
        self.last_activity_ns.load(Ordering::Relaxed)
    }

    pub fn release_after_ns(&self) -> u64 {
        self.release_after_ns.load(Ordering::Relaxed)
    }

    pub fn set_release_after_ms(&self, ms: u32) {
        self.release_after_ns
            .store(u64::from(ms).saturating_mul(1_000_000), Ordering::Relaxed);
    }

    pub fn auto_released(&self) -> u64 {
        self.auto_released.load(Ordering::Relaxed)
    }

    pub fn bump_auto_released(&self) {
        self.auto_released.fetch_add(1, Ordering::Relaxed);
    }

    pub fn reset(&self) {
        self.physical.store(0, Ordering::Relaxed);
        self.auto_released.store(0, Ordering::Relaxed);
    }
}

/// Rate gate for the Start-menu suppression tap.
///
/// While a Win chord is being swallowed, the shell still sees "Win pressed
/// and released without another key".  A qualifying tap tells the shell the
/// Win press was chorded.  Key-repeat would otherwise fire hundreds of taps
/// per second, so taps are spaced at least `WINDOW_NS` apart; the very first
/// tap after start-up always fires (the previous implementation used a zero
/// timestamp, which silently suppressed suppression during the first 250 ms).
pub struct WinChordGate {
    enabled: AtomicBool,
    last_fire_ns: AtomicU64,
}

impl WinChordGate {
    const NEVER: u64 = u64::MAX;
    pub const WINDOW_NS: u64 = 250_000_000;

    pub const fn new() -> Self {
        Self {
            enabled: AtomicBool::new(false),
            last_fire_ns: AtomicU64::new(Self::NEVER),
        }
    }

    pub fn set_enabled(&self, on: bool) {
        self.enabled.store(on, Ordering::Relaxed);
    }

    pub fn is_enabled(&self) -> bool {
        self.enabled.load(Ordering::Relaxed)
    }

    pub fn try_acquire(&self, now_ns: u64) -> bool {
        loop {
            let last = self.last_fire_ns.load(Ordering::Acquire);
            if last != Self::NEVER && now_ns.saturating_sub(last) < Self::WINDOW_NS {
                return false;
            }
            match self.last_fire_ns.compare_exchange_weak(
                last,
                now_ns,
                Ordering::AcqRel,
                Ordering::Acquire,
            ) {
                Ok(_) => return true,
                Err(_) => continue,
            }
        }
    }

    pub fn reset(&self) {
        self.last_fire_ns.store(Self::NEVER, Ordering::Relaxed);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numpad_keys_map_only_when_not_extended() {
        assert_eq!(numpad_virtual_key(0x24, 0x47, false), 0x67);
        assert_eq!(numpad_virtual_key(0x24, 0x47, true), 0x24);
        assert_eq!(numpad_virtual_key(0x26, 0x48, false), 0x68);
        assert_eq!(numpad_virtual_key(0x26, 0x48, true), 0x26);
        assert_eq!(numpad_virtual_key(0x31, 0x02, false), 0x31);
        assert_eq!(numpad_virtual_key(0x67, 0x47, false), 0x67);
    }

    #[test]
    fn neutral_modifiers_use_scan_code_and_extended_flag() {
        assert_eq!(neutral_modifier(0x10, 0x36, false), 0xA1);
        assert_eq!(neutral_modifier(0x10, 0x2A, false), 0xA0);
        assert_eq!(neutral_modifier(0x11, 0x1D, true), 0xA3);
        assert_eq!(neutral_modifier(0x11, 0x1D, false), 0xA2);
        assert_eq!(neutral_modifier(0x12, 0x38, true), 0xA5);
        assert_eq!(neutral_modifier(0x12, 0x38, false), 0xA4);
        assert_eq!(neutral_modifier(0x41, 0x1E, false), 0x41);
    }

    #[test]
    fn masks_are_independent_within_a_word() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);
        policy.set_mask(0x41, 0x0001);
        policy.set_mask(0x42, 0xFFFF);
        policy.set_mask(0x43, 0); // same 64-bit word as 0x41 / 0x42 / 0x43
        assert_eq!(policy.mask_of(0x41), 0x0001);
        assert_eq!(policy.mask_of(0x42), 0xFFFF);
        assert_eq!(policy.mask_of(0x43), 0);
        // Out-of-range virtual keys are ignored, not wrapped around.
        policy.set_mask(256 + 0x41, 0x1234);
        assert_eq!(policy.mask_of(0x41), 0x0001);
        assert_eq!(policy.mask_of(300), 0);
        policy.clear();
        assert!(!policy.is_enabled());
        assert_eq!(policy.mask_of(0x42), 0);
    }

    #[test]
    fn modified_key_uses_its_own_chord_without_counting_itself() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);
        policy.set_mask(0x5B, 0x0001); // Win alone in the layer

        // Key-down: tracker already contains the Win bit.
        let swallow_down = policy.decide(0x5B, true, -1, MOD_LWIN, MOD_LWIN);
        assert!(swallow_down, "Win down must be swallowed");
        // Key-up: tracker has already cleared the Win bit; ledger still owes an up.
        let swallow_up = policy.decide(0x5B, false, -1, 0, MOD_LWIN);
        assert!(swallow_up, "Win up must be swallowed");

        // Ctrl+Win is a different chord: not matched.
        policy.forget_pending_ups();
        assert!(!policy.decide(0x5B, true, -1, MOD_LWIN | MOD_LCTRL, MOD_LWIN));

        // Ordinary key with Shift held matches the Shift chord.
        policy.set_mask(0x41, 0x0004);
        assert!(policy.decide(0x41, true, -1, MOD_LSHIFT, 0));
        policy.clear();
    }

    #[test]
    fn key_up_follows_the_down_decision_not_the_live_table() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);

        // Down was delivered because Shift was held and only the bare chord
        // is swallowed; when Shift is released the table now matches, yet the
        // up must still pass through.
        policy.set_mask(0x41, 0x0001);
        assert!(!policy.decide(0x41, true, -1, MOD_LSHIFT, 0));
        assert!(!policy.decide(0x41, false, -1, 0, 0), "down passed => up passes");

        // Down swallowed => up swallowed even if the layer has exited by then.
        assert!(policy.decide(0x41, true, -1, 0, 0));
        assert!(policy.decide(0x41, false, -1, MOD_LSHIFT, 0), "down swallowed => up swallowed");
        assert!(!policy.decide(0x41, false, -1, 0, 0), "one down owes exactly one up");
        policy.clear();
    }

    #[test]
    fn counters_separate_down_swallows_from_up_swallows() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);
        policy.set_mask(0x70, 0xFFFF);

        assert!(policy.decide(0x70, true, -1, 0, 0));
        assert_eq!(policy.swallowed_on_up(), 0, "down-side swallow is not an up-side one");
        assert_eq!(policy.swallowed_total(), 1);

        assert!(policy.decide(0x70, false, -1, 0, 0));
        assert_eq!(policy.swallowed_on_up(), 1);
        assert_eq!(policy.swallowed_total(), 2);

        // Up without a swallowed down neither counts nor swallows.
        assert!(!policy.decide(0x71, false, -1, 0, 0));
        assert_eq!(policy.swallowed_on_up(), 1);
        assert_eq!(policy.swallowed_total(), 2);
        policy.clear();
    }

    #[test]
    fn injected_events_always_pass_and_never_touch_the_ledger() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);
        policy.set_mask(0x73, 0xFFFF);

        assert!(policy.decide(0x73, true, -1, 0, 0));
        assert!(!policy.decide(0x73, false, 0, 0, 0), "injected up passes");
        assert!(!policy.decide(0x73, true, 0, 0, 0), "injected down passes");
        assert_eq!(policy.swallowed_on_up(), 0);
        // The real up is still owed.
        assert!(policy.decide(0x73, false, -1, 0, 0));
        policy.clear();
    }

    #[test]
    fn reset_counters_clears_both_totals() {
        let policy = SwallowPolicy::new();
        policy.set_enabled(true);
        policy.set_mask(0x75, 0xFFFF);
        policy.decide(0x75, true, -1, 0, 0);
        policy.decide(0x75, false, -1, 0, 0);
        policy.reset_counters();
        assert_eq!(policy.swallowed_total(), 0);
        assert_eq!(policy.swallowed_on_up(), 0);
    }

    #[test]
    fn win_gate_fires_immediately_then_rate_limits() {
        let gate = WinChordGate::new();
        assert!(gate.try_acquire(10), "first tap fires even at start-up");
        assert!(!gate.try_acquire(20), "repeat within window");
        assert!(!gate.try_acquire(249_999_999), "just before the window ends");
        assert!(gate.try_acquire(250_000_010), "next window fires");
        gate.reset();
        assert!(gate.try_acquire(250_000_020), "reset re-arms the gate");
    }

    #[test]
    fn modifier_tracker_tracks_and_resets() {
        let tracker = ModifierTracker::new();
        tracker.note_key(MOD_LSHIFT, true, 100);
        tracker.note_key(MOD_LALT, true, 200);
        assert_eq!(tracker.current(), MOD_LSHIFT | MOD_LALT);
        assert_eq!(tracker.last_activity_ns(), 200);
        tracker.note_key(MOD_LSHIFT, false, 300);
        assert_eq!(tracker.current(), MOD_LALT);
        tracker.note_key(0, true, 400);
        assert_eq!(tracker.current(), MOD_LALT, "non-modifier key leaves mask alone");
        assert_eq!(tracker.last_activity_ns(), 400);
        tracker.set_release_after_ms(1500);
        assert_eq!(tracker.release_after_ns(), 1_500_000_000);
        tracker.bump_auto_released();
        tracker.reset();
        assert_eq!(tracker.current(), 0);
        assert_eq!(tracker.auto_released(), 0);
    }
}
