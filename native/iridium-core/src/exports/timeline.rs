use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

use crate::compute::timeline::{TimelineEngine, TimelineSegment};
use crate::ffi;

static NEXT_HANDLE: AtomicU64 = AtomicU64::new(1);

fn registry() -> &'static Mutex<HashMap<u64, TimelineEngine>> {
    static REGISTRY: OnceLock<Mutex<HashMap<u64, TimelineEngine>>> = OnceLock::new();
    REGISTRY.get_or_init(|| Mutex::new(HashMap::new()))
}

#[no_mangle]
pub unsafe extern "C" fn iridium_core_timeline_create(
    segments: *const TimelineSegment,
    count: u32,
    out_handle: *mut u64,
) -> i32 {
    crate::guard(|| {
        if out_handle.is_null() {
            return ffi::ERR_NULL_ARG;
        }
        let slice = if count == 0 {
            &[]
        } else {
            match ffi::slice(segments, count) {
                Some(s) => s,
                None => return ffi::ERR_NULL_ARG,
            }
        };
        let engine = TimelineEngine::new(slice);
        let handle = NEXT_HANDLE.fetch_add(1, Ordering::Relaxed);
        let mut map = match registry().lock() {
            Ok(g) => g,
            Err(_) => return ffi::ERR_PANIC,
        };
        map.insert(handle, engine);
        *out_handle = handle;
        ffi::ERR_OK
    })
}

#[no_mangle]
pub extern "C" fn iridium_core_timeline_destroy(handle: u64) -> i32 {
    crate::guard(|| {
        let mut map = match registry().lock() {
            Ok(g) => g,
            Err(_) => return ffi::ERR_PANIC,
        };
        map.remove(&handle);
        ffi::ERR_OK
    })
}

#[no_mangle]
pub extern "C" fn iridium_core_timeline_reset(handle: u64) -> i32 {
    crate::guard(|| {
        let mut map = match registry().lock() {
            Ok(g) => g,
            Err(_) => return ffi::ERR_PANIC,
        };
        match map.get_mut(&handle) {
            Some(engine) => {
                engine.reset();
                ffi::ERR_OK
            }
            None => ffi::ERR_BAD_LEN,
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn iridium_core_timeline_tick(
    handle: u64,
    time: f64,
    out_entity_ids: *mut u32,
    out_channels: *mut u8,
    out_values: *mut f32,
    max_out: u32,
    out_count: *mut u32,
) -> i32 {
    crate::guard(|| {
        if out_count.is_null() {
            return ffi::ERR_NULL_ARG;
        }
        let ids = match ffi::slice_mut(out_entity_ids, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let chs = match ffi::slice_mut(out_channels, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let vals = match ffi::slice_mut(out_values, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let mut map = match registry().lock() {
            Ok(g) => g,
            Err(_) => return ffi::ERR_PANIC,
        };
        match map.get_mut(&handle) {
            Some(engine) => {
                *out_count = engine.tick(time, ids, chs, vals) as u32;
                ffi::ERR_OK
            }
            None => ffi::ERR_BAD_LEN,
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn iridium_core_timeline_scrub(
    handle: u64,
    time: f64,
    out_entity_ids: *mut u32,
    out_channels: *mut u8,
    out_values: *mut f32,
    max_out: u32,
    out_count: *mut u32,
) -> i32 {
    crate::guard(|| {
        if out_count.is_null() {
            return ffi::ERR_NULL_ARG;
        }
        let ids = match ffi::slice_mut(out_entity_ids, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let chs = match ffi::slice_mut(out_channels, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let vals = match ffi::slice_mut(out_values, max_out) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let mut map = match registry().lock() {
            Ok(g) => g,
            Err(_) => return ffi::ERR_PANIC,
        };
        match map.get_mut(&handle) {
            Some(engine) => {
                *out_count = engine.scrub(time, ids, chs, vals) as u32;
                ffi::ERR_OK
            }
            None => ffi::ERR_BAD_LEN,
        }
    })
}
