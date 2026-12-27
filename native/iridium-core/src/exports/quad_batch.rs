//! Optional C ABI export for the batch quad-geometry & frustum-culling kernel.

use crate::compute::quad_batch::{build_quads, build_quads_occluded, QuadBuildInput, QuadCameraParams};
use crate::ffi;

/// Builds frustum-culled world-space quads from packed `QuadBuildInput` records.
/// Outputs 12 `f32`s/quad into `out_verts_xyz`, 8 `f32`s/quad into `out_uvs_xy`,
/// and 4 `u32`s/quad into `out_colors_rgba`.
#[no_mangle]
pub unsafe extern "C" fn iridium_core_quad_batch_build(
    items: *const QuadBuildInput,
    count: u32,
    cam: *const QuadCameraParams,
    out_verts_xyz: *mut f32,
    out_uvs_xy: *mut f32,
    out_colors_rgba: *mut u32,
    max_quads: u32,
    out_written: *mut u32,
) -> i32 {
    crate::guard(|| {
        if cam.is_null() || out_written.is_null() {
            return ffi::ERR_NULL_ARG;
        }
        if count == 0 || max_quads == 0 {
            *out_written = 0;
            return ffi::ERR_OK;
        }
        if items.is_null()
            || out_verts_xyz.is_null()
            || out_uvs_xy.is_null()
            || out_colors_rgba.is_null()
        {
            return ffi::ERR_NULL_ARG;
        }

        let item_slice = match ffi::slice(items, count) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let cam_ref = &*cam;
        let max_q = max_quads as usize;
        let verts_len = match max_q.checked_mul(12) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };
        let uvs_len = match max_q.checked_mul(8) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };
        let colors_len = match max_q.checked_mul(4) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };

        let out_v = std::slice::from_raw_parts_mut(out_verts_xyz, verts_len);
        let out_u = std::slice::from_raw_parts_mut(out_uvs_xy, uvs_len);
        let out_c = std::slice::from_raw_parts_mut(out_colors_rgba, colors_len);

        let written = build_quads(item_slice, cam_ref, out_v, out_u, out_c, max_q);
        *out_written = written as u32;
        ffi::ERR_OK
    })
}

/// Same as `iridium_core_quad_batch_build`, with front-to-back software opaque occlusion culling.
/// Input items should be ordered back-to-front (painter's order).
#[no_mangle]
pub unsafe extern "C" fn iridium_core_quad_batch_build_occluded(
    items: *const QuadBuildInput,
    count: u32,
    cam: *const QuadCameraParams,
    out_verts_xyz: *mut f32,
    out_uvs_xy: *mut f32,
    out_colors_rgba: *mut u32,
    max_quads: u32,
    out_written: *mut u32,
) -> i32 {
    crate::guard(|| {
        if cam.is_null() || out_written.is_null() {
            return ffi::ERR_NULL_ARG;
        }
        if count == 0 || max_quads == 0 {
            *out_written = 0;
            return ffi::ERR_OK;
        }
        if items.is_null()
            || out_verts_xyz.is_null()
            || out_uvs_xy.is_null()
            || out_colors_rgba.is_null()
        {
            return ffi::ERR_NULL_ARG;
        }

        let item_slice = match ffi::slice(items, count) {
            Some(s) => s,
            None => return ffi::ERR_NULL_ARG,
        };
        let cam_ref = &*cam;
        let max_q = max_quads as usize;
        let verts_len = match max_q.checked_mul(12) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };
        let uvs_len = match max_q.checked_mul(8) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };
        let colors_len = match max_q.checked_mul(4) {
            Some(v) => v,
            None => return ffi::ERR_BAD_LEN,
        };

        let out_v = std::slice::from_raw_parts_mut(out_verts_xyz, verts_len);
        let out_u = std::slice::from_raw_parts_mut(out_uvs_xy, uvs_len);
        let out_c = std::slice::from_raw_parts_mut(out_colors_rgba, colors_len);

        let written = build_quads_occluded(item_slice, cam_ref, out_v, out_u, out_c, max_q);
        *out_written = written as u32;
        ffi::ERR_OK
    })
}
