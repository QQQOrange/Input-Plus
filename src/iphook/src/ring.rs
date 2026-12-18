//! Lock-free single-producer / single-consumer event ring.
//!
//! The producer is the low-level keyboard hook callback, which sits on the
//! machine-wide input path and therefore must never block: publishing is one
//! store plus one release increment.  The consumer is the host's pump thread
//! draining batches through `iphook_drain`.
//!
//! When the ring is full the newest event is dropped and a counter is bumped;
//! moving data around inside the callback would be far more dangerous than
//! losing one diagnostic event (the host drains many times per second, so a
//! full ring only happens when the host is stalled).

use std::cell::UnsafeCell;
use std::sync::atomic::{AtomicU64, Ordering};

/// One keyboard event handed to the host.  `#[repr(C)]` layout is part of the
/// FFI contract: the C# side blits an array of these (32 bytes each).
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HookEvent {
    pub seq: u64,
    pub vk: u32,
    pub down: u32,
    pub level: i32,
    pub flags: u32,
    pub time_ns: u64,
}

impl HookEvent {
    pub const EMPTY: Self = Self {
        seq: 0,
        vk: 0,
        down: 0,
        level: -1,
        flags: 0,
        time_ns: 0,
    };
}

/// Ring capacity (power of two is not required because we use `%`).
pub const CAPACITY: usize = 1024;

struct Slot(UnsafeCell<HookEvent>);

// The ring is SPSC: the producer only touches slot `write_pos % CAPACITY`,
// the consumer only touches slots in `[read_pos, write_pos)`, and the
// release/acquire pairing on the two indices publishes the payload.
unsafe impl Sync for Slot {}

impl Slot {
    const fn new() -> Self {
        Self(UnsafeCell::new(HookEvent::EMPTY))
    }
}

pub struct EventRing {
    /// Absolute index of the next slot to write (also the `seq` handed out).
    write_pos: AtomicU64,
    /// Absolute index of the next slot to read.
    read_pos: AtomicU64,
    /// Which consumer generation is allowed to drain. A stale pump sees epoch
    /// mismatch and drains nothing, so two pumps can never race on this SPSC ring.
    consumer_epoch: AtomicU64,
    dropped: AtomicU64,
    slots: [Slot; CAPACITY],
}

impl EventRing {
    pub const fn new() -> Self {
        Self {
            write_pos: AtomicU64::new(0),
            read_pos: AtomicU64::new(0),
            consumer_epoch: AtomicU64::new(0),
            dropped: AtomicU64::new(0),
            slots: [const { Slot::new() }; CAPACITY],
        }
    }

    /// Producer side.  Stamps `event.seq` with the ring position and returns
    /// `true` when stored, `false` when the ring was full (event dropped).
    pub fn publish(&self, mut event: HookEvent) -> bool {
        let w = self.write_pos.load(Ordering::Relaxed);
        let r = self.read_pos.load(Ordering::Acquire);
        if w.wrapping_sub(r) >= CAPACITY as u64 {
            self.dropped.fetch_add(1, Ordering::Relaxed);
            return false;
        }
        let idx = (w % CAPACITY as u64) as usize;
        event.seq = w;
        // Safety: the consumer cannot read this slot until `write_pos` is
        // advanced below, and the producer is single-threaded.
        unsafe {
            *self.slots[idx].0.get() = event;
        }
        self.write_pos.store(w + 1, Ordering::Release);
        true
    }

    /// Consumer side.  Copies up to `cap` events into `out` (FIFO order) and
    /// returns the number copied.
    ///
    /// Safety: `out` must be valid for writes of up to `cap` `HookEvent`s.
    ///
    /// This is the legacy entry point kept for old hosts: it ignores the epoch
    /// gate entirely, so an older iphook.dll / older C# pump behaves exactly as
    /// before.
    pub unsafe fn drain(&self, out: *mut HookEvent, cap: u32) -> u32 {
        self.drain_inner(out, cap)
    }

    /// Epoch-checked drain: a stale consumer generation gets **nothing** (and
    /// never advances `read_pos`), which is what makes a forced pump rebuild
    /// safe — the old pump may still be stuck in a callback, but it can no
    /// longer steal events from the new one.
    ///
    /// Safety: `out` must be valid for writes of up to `cap` `HookEvent`s.
    pub unsafe fn drain_epoch(&self, out: *mut HookEvent, cap: u32, epoch: u64) -> u32 {
        if epoch != self.consumer_epoch.load(Ordering::Acquire) {
            return 0;
        }
        self.drain_inner(out, cap)
    }

    unsafe fn drain_inner(&self, out: *mut HookEvent, cap: u32) -> u32 {
        let mut copied: u32 = 0;
        let mut r = self.read_pos.load(Ordering::Relaxed);
        let w = self.write_pos.load(Ordering::Acquire);
        while copied < cap && r < w {
            let idx = (r % CAPACITY as u64) as usize;
            let src = self.slots[idx].0.get();
            std::ptr::copy_nonoverlapping(src, out.add(copied as usize), 1);
            r += 1;
            copied += 1;
        }
        if copied > 0 {
            self.read_pos.store(r, Ordering::Release);
        }
        copied
    }

    /// Bind a new consumer generation, dropping any backlog left by the old
    /// one. `write_pos` (hence `seq`) is untouched, so sequence numbers stay
    /// monotonic across a rebuild — no duplicate, no out-of-order delivery.
    pub fn bind_consumer(&self, epoch: u64) {
        self.consumer_epoch.store(epoch, Ordering::Release);
        self.reset_consumer();
    }

    #[cfg(test)]
    pub fn consumer_epoch(&self) -> u64 {
        self.consumer_epoch.load(Ordering::Acquire)
    }

    /// Events waiting to be drained.
    pub fn pending(&self) -> u32 {
        let w = self.write_pos.load(Ordering::Acquire);
        let r = self.read_pos.load(Ordering::Relaxed);
        w.saturating_sub(r).min(CAPACITY as u64) as u32
    }

    pub fn dropped(&self) -> u64 {
        self.dropped.load(Ordering::Relaxed)
    }

    pub fn clear(&self) {
        let w = self.write_pos.load(Ordering::Acquire);
        self.read_pos.store(w, Ordering::Release);
    }

    /// Consumer-side restart: drop everything queued and zero the drop count,
    /// leaving the absolute sequence counter untouched so `seq` stays unique.
    pub fn reset_consumer(&self) {
        self.clear();
        self.dropped.store(0, Ordering::Relaxed);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ev(vk: u32) -> HookEvent {
        HookEvent {
            vk,
            down: 1,
            ..HookEvent::EMPTY
        }
    }

    #[test]
    fn publish_assigns_monotonic_seq_and_drains_fifo() {
        let ring = Box::new(EventRing::new());
        assert!(ring.publish(ev(0x41)));
        assert!(ring.publish(ev(0x42)));
        assert_eq!(ring.pending(), 2);

        let mut out = [HookEvent::EMPTY; 4];
        let n = unsafe { ring.drain(out.as_mut_ptr(), 4) };
        assert_eq!(n, 2);
        assert_eq!(out[0].vk, 0x41);
        assert_eq!(out[0].seq, 0);
        assert_eq!(out[1].vk, 0x42);
        assert_eq!(out[1].seq, 1);
        assert_eq!(ring.pending(), 0);
        assert_eq!(unsafe { ring.drain(out.as_mut_ptr(), 4) }, 0);

        // seq keeps increasing across drains and is never reused.
        assert!(ring.publish(ev(0x43)));
        let n = unsafe { ring.drain(out.as_mut_ptr(), 1) };
        assert_eq!(n, 1);
        assert_eq!(out[0].seq, 2);
    }

    #[test]
    fn full_ring_drops_newest_and_counts() {
        let ring = Box::new(EventRing::new());
        for i in 0..CAPACITY {
            assert!(ring.publish(ev(i as u32)), "slot {i} must accept");
        }
        assert!(!ring.publish(ev(0xFFFF)), "overflow must drop");
        assert_eq!(ring.dropped(), 1);
        assert_eq!(ring.pending(), CAPACITY as u32);

        // Draining one slot frees exactly one slot again.
        let mut out = [HookEvent::EMPTY; 1];
        assert_eq!(unsafe { ring.drain(out.as_mut_ptr(), 1) }, 1);
        assert_eq!(out[0].vk, 0);
        assert!(ring.publish(ev(0x1234)));
        assert_eq!(ring.dropped(), 1);
        assert_eq!(ring.pending(), CAPACITY as u32);
    }

    #[test]
    fn clear_and_reset_consumer() {
        let ring = Box::new(EventRing::new());
        for i in 0..10 {
            ring.publish(ev(i));
        }
        ring.clear();
        assert_eq!(ring.pending(), 0);
        ring.publish(ev(0x99));
        assert_eq!(ring.dropped(), 0);
        assert!(ring.publish(ev(0x9A)));
        ring.reset_consumer();
        assert_eq!(ring.pending(), 0);
        let mut out = [HookEvent::EMPTY; 2];
        assert_eq!(unsafe { ring.drain(out.as_mut_ptr(), 2) }, 0);
        // Absolute sequence continues after reset: 10 initial + 2 published before reset.
        ring.publish(ev(0x9B));
        assert_eq!(unsafe { ring.drain(out.as_mut_ptr(), 1) }, 1);
        assert_eq!(out[0].seq, 12);
    }

    #[test]
    fn epoch_mismatch_returns_zero_and_never_advances_read_pos() {
        let ring = Box::new(EventRing::new());
        ring.bind_consumer(7);
        ring.publish(ev(0x41));
        ring.publish(ev(0x42));

        let mut out = [HookEvent::EMPTY; 4];
        // A stale pump gets nothing even though events are queued.
        assert_eq!(unsafe { ring.drain_epoch(out.as_mut_ptr(), 4, 6) }, 0);
        assert_eq!(ring.pending(), 2);

        // Still stale after more publishes: read_pos must not move at all.
        ring.publish(ev(0x43));
        assert_eq!(unsafe { ring.drain_epoch(out.as_mut_ptr(), 4, 0) }, 0);
        assert_eq!(ring.pending(), 3);

        // The bound generation drains all three in FIFO order.
        assert_eq!(unsafe { ring.drain_epoch(out.as_mut_ptr(), 4, 7) }, 3);
        assert_eq!([out[0].vk, out[1].vk, out[2].vk], [0x41, 0x42, 0x43]);
        assert_eq!(ring.pending(), 0);
    }

    #[test]
    fn bind_consumer_drops_backlog_but_keeps_seq_monotonic_and_ordered() {
        let ring = Box::new(EventRing::new());
        for i in 0..10 {
            assert!(ring.publish(ev(i)));
        }
        assert_eq!(ring.pending(), 10);

        ring.bind_consumer(2);
        assert_eq!(ring.consumer_epoch(), 2);
        assert_eq!(ring.pending(), 0, "backlog must be discarded on bind");
        assert_eq!(ring.dropped(), 0, "bind is a deliberate reset, not a drop");

        // Legacy drain still works (backward compatibility with old hosts).
        ring.publish(ev(0xAA));
        let mut out = [HookEvent::EMPTY; 8];
        assert_eq!(unsafe { ring.drain(out.as_mut_ptr(), 8) }, 1);
        assert_eq!(out[0].vk, 0xAA);
        assert_eq!(out[0].seq, 10, "seq survives bind: 10 published before it");

        // Epoch drain across a second bind: seq keeps climbing, no repeats,
        // no out-of-order events.
        ring.bind_consumer(3);
        let mut seen = Vec::new();
        for i in 0..20 {
            assert!(ring.publish(ev(0x100 + i)));
            let n = unsafe { ring.drain_epoch(out.as_mut_ptr(), 8, 3) };
            assert_eq!(n, 1);
            assert_eq!(out[0].vk, 0x100 + i, "no duplicate / out-of-order event");
            seen.push(out[0].seq);
        }
        seen.dedup();
        assert_eq!(seen.len(), 20, "every seq must be unique");
        assert!(seen.windows(2).all(|w| w[1] == w[0] + 1), "seq must be strictly monotonic");
        assert_eq!(seen[0], 11, "first seq after both binds continues from 10 + one legacy drain");

        // Old generation is inert even at the end.
        ring.publish(ev(0x200));
        assert_eq!(unsafe { ring.drain_epoch(out.as_mut_ptr(), 8, 2) }, 0);
        assert_eq!(ring.pending(), 1);
    }
}
