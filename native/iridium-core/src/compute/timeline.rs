//! Flat CSR time-indexed animation timeline kernel inspired by ADOKTL's
//! `TimelineManager` / `FilterLog` design.
//!
//! Pure computation kernel with zero FFI types:
//! - Segments are stored in a flat `Vec<TimelineSegment>` (SoA-friendly CSR lookup).
//! - Each `(entity_id, channel)` slot owns a contiguous slice of segments ordered by
//!   `(start_time, seq)` with a `max_end` prefix array for exact `O(log K)` `scrub(time)`.
//! - Forward playback uses a single time-sorted `start_order` cursor + compact `active`
//!   list for `O(active)` `tick(time)` and emits only changed `(entity_id, channel, value)`
//!   deltas into caller-owned output buffers (zero allocations per frame).
//! - Reuses `crate::compute::easing::evaluate` directly.

use std::cmp::Ordering;

use crate::compute::easing;

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct TimelineSegment {
    pub start_time: f64,
    pub end_time: f64,
    pub orig_duration: f32,
    pub start_val: f32,
    pub end_val: f32,
    pub entity_id: u32,
    pub ease: i32,
    pub channel: u8,
    pub _pad0: u8,
    pub _pad1: u8,
    pub _pad2: u8,
}

#[derive(Clone, Copy, Debug)]
struct SlotRange {
    entity_id: u32,
    channel: u8,
    start: u32,
    len: u32,
}

#[inline]
fn eval_segment(seg: &TimelineSegment, time: f64) -> f32 {
    if seg.end_time <= seg.start_time || seg.orig_duration <= 0.0 {
        return if time >= seg.start_time {
            seg.end_val
        } else {
            seg.start_val
        };
    }
    if time <= seg.start_time {
        return seg.start_val;
    }
    if time >= seg.end_time {
        return seg.end_val;
    }
    let elapsed = (time - seg.start_time) as f32;
    let p = easing::evaluate(seg.ease, elapsed, seg.orig_duration, 1.70158, 0.0);
    seg.start_val + (seg.end_val - seg.start_val) * p
}

pub struct TimelineEngine {
    /// All segments sorted by `(entity_id, channel, start_time, original_index)`.
    segments: Vec<TimelineSegment>,
    /// Prefix maximum of `end_time` within each slot range.
    max_end: Vec<f64>,
    /// CSR slot ranges (one per unique `(entity_id, channel)` that has >= 1 segment).
    slots: Vec<SlotRange>,
    /// Indices into `segments`, sorted by `(start_time, original_index)`.
    start_order: Vec<u32>,
    /// Forward playback cursor into `start_order`.
    start_cursor: usize,
    /// Indices into `segments` currently active during forward `tick`.
    active: Vec<u32>,
    /// Last evaluated value per slot (keyed by slot index), `None` if never emitted.
    last_val: Vec<Option<f32>>,
    /// Reusable per-tick scratch: latest active segment index per slot (`u32::MAX` = untouched).
    latest_seg: Vec<u32>,
    /// Reusable per-tick scratch: unique slot indices touched during this tick.
    dirty_slots: Vec<u32>,
    /// Map from segment index to its owning slot index.
    seg_to_slot: Vec<u32>,
    /// Last time passed to `tick` / `scrub`.
    last_time: f64,
    has_last_time: bool,
}

impl TimelineEngine {
    pub fn new(raw: &[TimelineSegment]) -> Self {
        let count = raw.len();
        if count == 0 {
            return Self {
                segments: Vec::new(),
                max_end: Vec::new(),
                slots: Vec::new(),
                start_order: Vec::new(),
                start_cursor: 0,
                active: Vec::new(),
                last_val: Vec::new(),
                latest_seg: Vec::new(),
                dirty_slots: Vec::new(),
                seg_to_slot: Vec::new(),
                last_time: f64::NEG_INFINITY,
                has_last_time: false,
            };
        }

        // Preserve original order as deterministic tie-breaker for identical timestamps.
        let mut indexed: Vec<(usize, TimelineSegment)> =
            raw.iter().copied().enumerate().collect();
        indexed.sort_by(|(ia, a), (ib, b)| {
            a.entity_id
                .cmp(&b.entity_id)
                .then_with(|| a.channel.cmp(&b.channel))
                .then_with(|| {
                    a.start_time
                        .partial_cmp(&b.start_time)
                        .unwrap_or(Ordering::Equal)
                })
                .then_with(|| ia.cmp(ib))
        });

        let mut segments = Vec::with_capacity(count);
        let mut max_end = Vec::with_capacity(count);
        let mut slots = Vec::new();
        let mut seg_to_slot = Vec::with_capacity(count);

        let mut cur_entity = indexed[0].1.entity_id;
        let mut cur_channel = indexed[0].1.channel;
        let mut slot_start: u32 = 0;
        let mut slot_max_end: f64 = f64::NEG_INFINITY;
        let mut slot_idx: u32 = 0;

        for (i, (_, seg)) in indexed.into_iter().enumerate() {
            if seg.entity_id != cur_entity || seg.channel != cur_channel {
                let end = i as u32;
                slots.push(SlotRange {
                    entity_id: cur_entity,
                    channel: cur_channel,
                    start: slot_start,
                    len: end - slot_start,
                });
                cur_entity = seg.entity_id;
                cur_channel = seg.channel;
                slot_start = end;
                slot_max_end = f64::NEG_INFINITY;
                slot_idx += 1;
            }
            if seg.end_time > slot_max_end {
                slot_max_end = seg.end_time;
            }
            max_end.push(slot_max_end);
            seg_to_slot.push(slot_idx);
            segments.push(seg);
        }
        slots.push(SlotRange {
            entity_id: cur_entity,
            channel: cur_channel,
            start: slot_start,
            len: count as u32 - slot_start,
        });

        let mut start_order: Vec<u32> = (0..count as u32).collect();
        start_order.sort_by(|&a, &b| {
            let sa = &segments[a as usize];
            let sb = &segments[b as usize];
            sa.start_time
                .partial_cmp(&sb.start_time)
                .unwrap_or(Ordering::Equal)
                .then_with(|| a.cmp(&b))
        });

        let slot_count = slots.len();
        let last_val = vec![None; slot_count];
        let latest_seg = vec![u32::MAX; slot_count];
        Self {
            segments,
            max_end,
            slots,
            start_order,
            start_cursor: 0,
            active: Vec::new(),
            last_val,
            latest_seg,
            dirty_slots: Vec::new(),
            seg_to_slot,
            last_time: f64::NEG_INFINITY,
            has_last_time: false,
        }
    }

    pub fn reset(&mut self) {
        self.start_cursor = 0;
        self.active.clear();
        for v in &mut self.last_val {
            *v = None;
        }
        self.last_time = f64::NEG_INFINITY;
        self.has_last_time = false;
    }

    #[inline]
    fn emit_if_changed(
        &mut self,
        slot_idx: usize,
        value: f32,
        out_entity_ids: &mut [u32],
        out_channels: &mut [u8],
        out_values: &mut [f32],
        written: &mut usize,
        max_out: usize,
    ) {
        if let Some(prev) = self.last_val[slot_idx] {
            if prev.to_bits() == value.to_bits() {
                return;
            }
        }
        if *written >= max_out {
            return;
        }
        let slot = &self.slots[slot_idx];
        out_entity_ids[*written] = slot.entity_id;
        out_channels[*written] = slot.channel;
        out_values[*written] = value;
        *written += 1;
        self.last_val[slot_idx] = Some(value);
    }

    /// Exact state evaluation for every slot at `time` (`O(slots * log K)`).
    /// Also resets the forward playback cursor so subsequent `tick` calls continue cleanly.
    pub fn scrub(
        &mut self,
        time: f64,
        out_entity_ids: &mut [u32],
        out_channels: &mut [u8],
        out_values: &mut [f32],
    ) -> usize {
        let max_out = out_entity_ids
            .len()
            .min(out_channels.len())
            .min(out_values.len());
        let mut written = 0usize;

        let slot_count = self.slots.len();
        for s_idx in 0..slot_count {
            let slot = self.slots[s_idx];
            let base = slot.start as usize;
            let len = slot.len as usize;
            if len == 0 {
                continue;
            }
            // Binary search for the last segment with start_time <= time.
            let mut lo = 0usize;
            let mut hi = len;
            while lo < hi {
                let mid = (lo + hi) >> 1;
                if self.segments[base + mid].start_time <= time {
                    lo = mid + 1;
                } else {
                    hi = mid;
                }
            }
            if lo == 0 {
                // Before this slot's first segment: restore its initial `start_val`
                // if a previous tick/scrub had already moved it past the first segment.
                if self.last_val[s_idx].is_some() {
                    let val = self.segments[base].start_val;
                    self.emit_if_changed(
                        s_idx,
                        val,
                        out_entity_ids,
                        out_channels,
                        out_values,
                        &mut written,
                        max_out,
                    );
                }
                continue;
            }
            let pick = base + lo - 1;
            let val = eval_segment(&self.segments[pick], time);
            self.emit_if_changed(
                s_idx,
                val,
                out_entity_ids,
                out_channels,
                out_values,
                &mut written,
                max_out,
            );
        }

        // Rebuild forward cursor and active list positioned at `time`.
        self.active.clear();
        let mut cursor = 0usize;
        while cursor < self.start_order.len() {
            let seg_idx = self.start_order[cursor] as usize;
            let seg = &self.segments[seg_idx];
            if seg.start_time > time {
                break;
            }
            if seg.end_time > time {
                self.active.push(seg_idx as u32);
            }
            cursor += 1;
        }
        self.start_cursor = cursor;
        self.last_time = time;
        self.has_last_time = true;
        written
    }

    /// Incremental forward tick (`O(newly_started + active)`).
    /// Automatically falls back to `scrub(time)` if time moves backwards.
    pub fn tick(
        &mut self,
        time: f64,
        out_entity_ids: &mut [u32],
        out_channels: &mut [u8],
        out_values: &mut [f32],
    ) -> usize {
        if !self.has_last_time || time < self.last_time {
            return self.scrub(time, out_entity_ids, out_channels, out_values);
        }

        let max_out = out_entity_ids
            .len()
            .min(out_channels.len())
            .min(out_values.len());
        let mut written = 0usize;

        // 1. Activate newly started segments and stage already-finished segments into
        //    the same per-slot `latest_seg` map so same-frame zero-duration events can
        //    never be overwritten by an older still-active segment (last-writer-wins).
        self.dirty_slots.clear();
        while self.start_cursor < self.start_order.len() {
            let seg_idx = self.start_order[self.start_cursor] as usize;
            let seg = self.segments[seg_idx];
            if seg.start_time > time {
                break;
            }
            self.start_cursor += 1;
            if seg.end_time <= time {
                let s_idx = self.seg_to_slot[seg_idx] as usize;
                let cur = self.latest_seg[s_idx];
                if cur == u32::MAX {
                    self.latest_seg[s_idx] = seg_idx as u32;
                    self.dirty_slots.push(s_idx as u32);
                } else if (seg_idx as u32) >= cur {
                    self.latest_seg[s_idx] = seg_idx as u32;
                }
            } else {
                self.active.push(seg_idx as u32);
            }
        }

        // 2. Evaluate active segments; swap-remove finished ones after snapping to end_val.
        //    Uses pre-allocated `latest_seg` / `dirty_slots` for zero per-frame allocation.
        let mut i = 0usize;
        while i < self.active.len() {
            let seg_idx = self.active[i];
            let s_idx = self.seg_to_slot[seg_idx as usize] as usize;
            let cur = self.latest_seg[s_idx];
            if cur == u32::MAX {
                self.latest_seg[s_idx] = seg_idx;
                self.dirty_slots.push(s_idx as u32);
            } else if seg_idx >= cur {
                // Higher segment index within a slot wins (last-writer-wins semantics).
                self.latest_seg[s_idx] = seg_idx;
            }

            if time >= self.segments[seg_idx as usize].end_time {
                self.active.swap_remove(i);
            } else {
                i += 1;
            }
        }

        let dirty_count = self.dirty_slots.len();
        for d in 0..dirty_count {
            let s_idx = self.dirty_slots[d] as usize;
            let seg_idx = self.latest_seg[s_idx] as usize;
            self.latest_seg[s_idx] = u32::MAX;
            let val = eval_segment(&self.segments[seg_idx], time);
            self.emit_if_changed(
                s_idx,
                val,
                out_entity_ids,
                out_channels,
                out_values,
                &mut written,
                max_out,
            );
        }

        let _ = &self.max_end;
        self.last_time = time;
        self.has_last_time = true;
        written
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn seg(entity_id: u32, channel: u8, start: f64, end: f64, sv: f32, ev: f32) -> TimelineSegment {
        TimelineSegment {
            start_time: start,
            end_time: end,
            orig_duration: (end - start) as f32,
            start_val: sv,
            end_val: ev,
            entity_id,
            ease: 1, // Linear
            channel,
            _pad0: 0,
            _pad1: 0,
            _pad2: 0,
        }
    }

    #[test]
    fn zero_duration_beats_older_active_same_tick() {
        let segs = [
            seg(1, 0, 0.0, 2.0, 0.0, 100.0),
            seg(1, 0, 1.0, 1.0, 0.0, 999.0),
        ];
        let mut eng = TimelineEngine::new(&segs);
        let mut ids = [0u32; 8];
        let mut chs = [0u8; 8];
        let mut vals = [0f32; 8];

        let n = eng.tick(1.0, &mut ids, &mut chs, &mut vals);
        assert_eq!(n, 1);
        assert_eq!(ids[0], 1);
        assert_eq!(vals[0], 999.0);
    }

    #[test]
    fn high_entity_spaces_and_scrub_roundtrip() {
        let segs = [
            seg(0, 0, 0.0, 1.0, 0.0, 10.0),
            seg(0x1000_0005, 1, 0.0, 1.0, 5.0, 15.0),
            seg(0x2000_0000, 14, 0.0, 1.0, 1.0, 2.0),
        ];
        let mut eng = TimelineEngine::new(&segs);
        let mut ids = [0u32; 8];
        let mut chs = [0u8; 8];
        let mut vals = [0f32; 8];

        let n = eng.tick(1.0, &mut ids, &mut chs, &mut vals);
        assert_eq!(n, 3);
        let n2 = eng.tick(1.0, &mut ids, &mut chs, &mut vals);
        assert_eq!(n2, 0);
        let n3 = eng.scrub(0.0, &mut ids, &mut chs, &mut vals);
        assert_eq!(n3, 3);
    }

    #[test]
    fn scrub_before_first_segment_restores_start_val() {
        let segs = [
            seg(7, 13, 10.0, 10.0, 0.0, 1.0), // hidden -> visible at t=10
            seg(8, 13, 10.0, 10.0, 1.0, 0.0), // visible -> hidden at t=10
        ];
        let mut eng = TimelineEngine::new(&segs);
        let mut ids = [0u32; 8];
        let mut chs = [0u8; 8];
        let mut vals = [0f32; 8];

        // Stale forward jump (e.g. t=81.860 on first editor frame)
        let n1 = eng.tick(81.86, &mut ids, &mut chs, &mut vals);
        assert_eq!(n1, 2);

        // Rewind to t=1.18 before first segment: MUST restore start_val for both slots
        let n2 = eng.tick(1.18, &mut ids, &mut chs, &mut vals);
        assert_eq!(n2, 2);
        assert_eq!(vals[0], 0.0);
        assert_eq!(vals[1], 1.0);

        // Subsequent rewind to -1.915 emits nothing (already restored)
        let n3 = eng.tick(-1.915, &mut ids, &mut chs, &mut vals);
        assert_eq!(n3, 0);
    }
}
