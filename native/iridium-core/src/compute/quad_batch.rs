//! Batch quad-geometry & frustum-culling kernel for GameObject-free virtual decorations.
//!
//! Pure computation kernel with zero FFI types:
//! - Matches ADOFAI's `scrDecoration` + `scrParallax` world-space transform math:
//!   - `Tile` / `Global`: `W = (cam - pos) * parallax + pos + parallax_offset`
//!   - `Camera` / `CameraAspect`: projects `(pos + pivot) / 20` onto the rotated ortho view
//!   - `LockRotation` / `LockScale`: adds `cam_rot_deg` / multiplies `cam_scale_mult`
//!   - Pivot offset is applied in child local space before pivot scale and rotation
//! - Supports alpha-trimmed tight sprite sub-rects via `trim_off_{x,y}`, `half_{w,h}`, `uv_{min,max}`.
//! - Performs exact AABB frustum culling before emitting 4 vertices / 4 UVs / 4 RGBA colors.

use std::f32::consts::PI;

pub const FLAG_VISIBLE: u32 = 1 << 0;
pub const FLAG_HYDRATED: u32 = 1 << 1;
pub const FLAG_CLAMP_SCREEN: u32 = 1 << 2;
pub const FLAG_CAMERA_ASPECT: u32 = 1 << 3;
pub const FLAG_LOCK_ROTATION: u32 = 1 << 4;
pub const FLAG_LOCK_SCALE: u32 = 1 << 5;
pub const FLAG_FULLY_OPAQUE: u32 = 1 << 6;
pub const FLAG_OCCLUDER_ONLY: u32 = 1 << 7;

/// Blittable per-decoration input matching C# `VirtualQuadInput` byte-for-byte.
/// Size: 96 bytes (24 x 4-byte scalars, zero padding holes on all targets).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct QuadBuildInput {
    pub pos_x: f32,
    pub pos_y: f32,
    pub pivot_x: f32,
    pub pivot_y: f32,
    pub start_pos_x: f32,
    pub start_pos_y: f32,
    pub rot_deg: f32,
    pub scale_x: f32,
    pub scale_y: f32,
    pub half_w: f32,
    pub half_h: f32,
    pub trim_off_x: f32,
    pub trim_off_y: f32,
    pub parallax_x: f32,
    pub parallax_y: f32,
    pub parallax_off_x: f32,
    pub parallax_off_y: f32,
    pub uv_min_x: f32,
    pub uv_min_y: f32,
    pub uv_max_x: f32,
    pub uv_max_y: f32,
    pub z_order: f32,
    pub color_rgba: u32,
    pub flags: u32,
}

/// Blittable camera parameters matching C# `QuadCameraParams` byte-for-byte.
/// Size: 48 bytes (12 x f32).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct QuadCameraParams {
    pub cam_x: f32,
    pub cam_y: f32,
    pub cam_rot_deg: f32,
    pub cam_scale_mult: f32,
    pub view_min_x: f32,
    pub view_min_y: f32,
    pub view_max_x: f32,
    pub view_max_y: f32,
    pub ortho_size: f32,
    pub aspect: f32,
    pub cam_cos: f32,
    pub cam_sin: f32,
}

const DEG_TO_RAD: f32 = PI / 180.0;

pub fn build_quads(
    items: &[QuadBuildInput],
    cam: &QuadCameraParams,
    out_verts: &mut [f32],
    out_uvs: &mut [f32],
    out_colors: &mut [u32],
    max_quads: usize,
) -> usize {
    let cap = max_quads
        .min(out_verts.len() / 12)
        .min(out_uvs.len() / 8)
        .min(out_colors.len() / 4);
    if cap == 0 || items.is_empty() {
        return 0;
    }

    let safe_aspect = if cam.aspect > 1e-6 { cam.aspect } else { 1.0 };
    let inv_aspect = 1.0 / safe_aspect;
    let screen_w = 2.0 * cam.ortho_size * safe_aspect;
    let screen_h = 2.0 * cam.ortho_size;
    let mut written = 0usize;

    for item in items {
        let flags = item.flags;
        if (flags & FLAG_VISIBLE) == 0 || (flags & FLAG_HYDRATED) != 0 || (flags & FLAG_OCCLUDER_ONLY) != 0 {
            continue;
        }
        // Alpha is stored in the top byte (RGBA packed into u32 matching Color32 r|g<<8|b<<16|a<<24).
        if (item.color_rgba >> 24) == 0 {
            continue;
        }

        let (wx, wy) = if (flags & FLAG_CLAMP_SCREEN) != 0 {
            let mut sx = item.pos_x + item.pivot_x;
            let sy = item.pos_y + item.pivot_y;
            if (flags & FLAG_CAMERA_ASPECT) != 0 {
                sx *= inv_aspect;
            }
            let nx = sx / 20.0;
            let ny = sy / 20.0;
            let lx = nx * screen_w;
            let ly = ny * screen_h;
            let rx = lx * cam.cam_cos - ly * cam.cam_sin;
            let ry = lx * cam.cam_sin + ly * cam.cam_cos;
            (
                cam.cam_x + rx + item.parallax_off_x,
                cam.cam_y + ry + item.parallax_off_y,
            )
        } else {
            (
                (cam.cam_x - item.pos_x) * item.parallax_x + item.pos_x + item.parallax_off_x,
                (cam.cam_y - item.pos_y) * item.parallax_y + item.pos_y + item.parallax_off_y,
            )
        };

        let csm = if (flags & FLAG_LOCK_SCALE) != 0 {
            cam.cam_scale_mult
        } else {
            1.0
        };
        let sx = item.scale_x * csm;
        let sy = item.scale_y * csm;

        let deg = item.rot_deg
            + if (flags & FLAG_LOCK_ROTATION) != 0 {
                cam.cam_rot_deg
            } else {
                0.0
            };
        let rad = deg * DEG_TO_RAD;
        let (sin_r, cos_r) = rad.sin_cos();

        let cx0 = (item.pivot_x + item.trim_off_x - item.half_w) * sx;
        let cx1 = (item.pivot_x + item.trim_off_x + item.half_w) * sx;
        let cy0 = (item.pivot_y + item.trim_off_y - item.half_h) * sy;
        let cy1 = (item.pivot_y + item.trim_off_y + item.half_h) * sy;

        let x0 = wx + (cx0 * cos_r - cy0 * sin_r);
        let y0 = wy + (cx0 * sin_r + cy0 * cos_r);
        let x1 = wx + (cx0 * cos_r - cy1 * sin_r);
        let y1 = wy + (cx0 * sin_r + cy1 * cos_r);
        let x2 = wx + (cx1 * cos_r - cy1 * sin_r);
        let y2 = wy + (cx1 * sin_r + cy1 * cos_r);
        let x3 = wx + (cx1 * cos_r - cy0 * sin_r);
        let y3 = wy + (cx1 * sin_r + cy0 * cos_r);

        let min_x = x0.min(x1).min(x2).min(x3);
        let max_x = x0.max(x1).max(x2).max(x3);
        let min_y = y0.min(y1).min(y2).min(y3);
        let max_y = y0.max(y1).max(y2).max(y3);

        if max_x < cam.view_min_x
            || min_x > cam.view_max_x
            || max_y < cam.view_min_y
            || min_y > cam.view_max_y
        {
            continue;
        }

        if written >= cap {
            break;
        }

        let vb = written * 12;
        let z = item.z_order;
        out_verts[vb] = x0;
        out_verts[vb + 1] = y0;
        out_verts[vb + 2] = z;
        out_verts[vb + 3] = x1;
        out_verts[vb + 4] = y1;
        out_verts[vb + 5] = z;
        out_verts[vb + 6] = x2;
        out_verts[vb + 7] = y2;
        out_verts[vb + 8] = z;
        out_verts[vb + 9] = x3;
        out_verts[vb + 10] = y3;
        out_verts[vb + 11] = z;

        let ub = written * 8;
        out_uvs[ub] = item.uv_min_x;
        out_uvs[ub + 1] = item.uv_min_y;
        out_uvs[ub + 2] = item.uv_min_x;
        out_uvs[ub + 3] = item.uv_max_y;
        out_uvs[ub + 4] = item.uv_max_x;
        out_uvs[ub + 5] = item.uv_max_y;
        out_uvs[ub + 6] = item.uv_max_x;
        out_uvs[ub + 7] = item.uv_min_y;

        let cb = written * 4;
        let col = item.color_rgba;
        out_colors[cb] = col;
        out_colors[cb + 1] = col;
        out_colors[cb + 2] = col;
        out_colors[cb + 3] = col;

        written += 1;
    }

    written
}

/// Same as `build_quads`, plus exact front-to-back software opaque occlusion culling.
/// Input `items` must be ordered back-to-front (painter's order, matching `VirtualDecoRenderer`).
/// Any quad completely enclosed by a later (closer-to-camera) axis-aligned fully opaque quad
/// (`FLAG_FULLY_OPAQUE` + `alpha == 255` + `rot` a multiple of 90 deg) is removed in-place.
pub fn build_quads_occluded(
    items: &[QuadBuildInput],
    cam: &QuadCameraParams,
    out_verts: &mut [f32],
    out_uvs: &mut [f32],
    out_colors: &mut [u32],
    max_quads: usize,
) -> usize {
    let cap = max_quads
        .min(out_verts.len() / 12)
        .min(out_uvs.len() / 8)
        .min(out_colors.len() / 4);
    if cap == 0 || items.is_empty() {
        return 0;
    }

    let safe_aspect = if cam.aspect > 1e-6 { cam.aspect } else { 1.0 };
    let inv_aspect = 1.0 / safe_aspect;
    let screen_w = 2.0 * cam.ortho_size * safe_aspect;
    let screen_h = 2.0 * cam.ortho_size;
    let min_occluder_area = (cam.view_max_x - cam.view_min_x) * (cam.view_max_y - cam.view_min_y) * 0.025;

    let mut written = 0usize;
    let mut aabbs: Vec<[f32; 4]> = Vec::with_capacity(items.len());
    let mut is_occluder: Vec<bool> = Vec::with_capacity(items.len());
    let mut is_occluder_only: Vec<bool> = Vec::with_capacity(items.len());
    let mut any_occluder = false;

    for item in items {
        let flags = item.flags;
        if (flags & FLAG_VISIBLE) == 0 || (flags & FLAG_HYDRATED) != 0 {
            continue;
        }
        let col = item.color_rgba;
        if (col >> 24) == 0 {
            continue;
        }

        let (wx, wy) = if (flags & FLAG_CLAMP_SCREEN) != 0 {
            let mut sx = item.pos_x + item.pivot_x;
            let sy = item.pos_y + item.pivot_y;
            if (flags & FLAG_CAMERA_ASPECT) != 0 {
                sx *= inv_aspect;
            }
            let nx = sx / 20.0;
            let ny = sy / 20.0;
            let lx = nx * screen_w;
            let ly = ny * screen_h;
            let rx = lx * cam.cam_cos - ly * cam.cam_sin;
            let ry = lx * cam.cam_sin + ly * cam.cam_cos;
            (
                cam.cam_x + rx + item.parallax_off_x,
                cam.cam_y + ry + item.parallax_off_y,
            )
        } else {
            (
                (cam.cam_x - item.pos_x) * item.parallax_x + item.pos_x + item.parallax_off_x,
                (cam.cam_y - item.pos_y) * item.parallax_y + item.pos_y + item.parallax_off_y,
            )
        };

        let csm = if (flags & FLAG_LOCK_SCALE) != 0 {
            cam.cam_scale_mult
        } else {
            1.0
        };
        let sx = item.scale_x * csm;
        let sy = item.scale_y * csm;

        let deg = item.rot_deg
            + if (flags & FLAG_LOCK_ROTATION) != 0 {
                cam.cam_rot_deg
            } else {
                0.0
            };
        let rad = deg * DEG_TO_RAD;
        let (sin_r, cos_r) = rad.sin_cos();

        let cx0 = (item.pivot_x + item.trim_off_x - item.half_w) * sx;
        let cx1 = (item.pivot_x + item.trim_off_x + item.half_w) * sx;
        let cy0 = (item.pivot_y + item.trim_off_y - item.half_h) * sy;
        let cy1 = (item.pivot_y + item.trim_off_y + item.half_h) * sy;

        let x0 = wx + (cx0 * cos_r - cy0 * sin_r);
        let y0 = wy + (cx0 * sin_r + cy0 * cos_r);
        let x1 = wx + (cx0 * cos_r - cy1 * sin_r);
        let y1 = wy + (cx0 * sin_r + cy1 * cos_r);
        let x2 = wx + (cx1 * cos_r - cy1 * sin_r);
        let y2 = wy + (cx1 * sin_r + cy1 * cos_r);
        let x3 = wx + (cx1 * cos_r - cy0 * sin_r);
        let y3 = wy + (cx1 * sin_r + cy0 * cos_r);

        let min_x = x0.min(x1).min(x2).min(x3);
        let max_x = x0.max(x1).max(x2).max(x3);
        let min_y = y0.min(y1).min(y2).min(y3);
        let max_y = y0.max(y1).max(y2).max(y3);

        if max_x < cam.view_min_x
            || min_x > cam.view_max_x
            || max_y < cam.view_min_y
            || min_y > cam.view_max_y
        {
            continue;
        }

        let occ_only = (flags & FLAG_OCCLUDER_ONLY) != 0;
        let axis_aligned = sin_r.abs() < 1e-3 || cos_r.abs() < 1e-3;
        let area = (max_x - min_x) * (max_y - min_y);
        let occ = (flags & FLAG_FULLY_OPAQUE) != 0
            && (col >> 24) == 255
            && axis_aligned
            && area >= min_occluder_area;

        if occ_only {
            if !occ {
                continue;
            }
            any_occluder = true;
            aabbs.push([min_x, min_y, max_x, max_y]);
            is_occluder.push(true);
            is_occluder_only.push(true);
            continue;
        }

        if written >= cap {
            break;
        }

        let vb = written * 12;
        let z = item.z_order;
        out_verts[vb] = x0;
        out_verts[vb + 1] = y0;
        out_verts[vb + 2] = z;
        out_verts[vb + 3] = x1;
        out_verts[vb + 4] = y1;
        out_verts[vb + 5] = z;
        out_verts[vb + 6] = x2;
        out_verts[vb + 7] = y2;
        out_verts[vb + 8] = z;
        out_verts[vb + 9] = x3;
        out_verts[vb + 10] = y3;
        out_verts[vb + 11] = z;

        let ub = written * 8;
        out_uvs[ub] = item.uv_min_x;
        out_uvs[ub + 1] = item.uv_min_y;
        out_uvs[ub + 2] = item.uv_min_x;
        out_uvs[ub + 3] = item.uv_max_y;
        out_uvs[ub + 4] = item.uv_max_x;
        out_uvs[ub + 5] = item.uv_max_y;
        out_uvs[ub + 6] = item.uv_max_x;
        out_uvs[ub + 7] = item.uv_min_y;

        let cb = written * 4;
        out_colors[cb] = col;
        out_colors[cb + 1] = col;
        out_colors[cb + 2] = col;
        out_colors[cb + 3] = col;

        if occ {
            any_occluder = true;
        }
        aabbs.push([min_x, min_y, max_x, max_y]);
        is_occluder.push(occ);
        is_occluder_only.push(false);
        written += 1;
    }

    if !any_occluder || written <= 1 {
        return written;
    }

    // Reverse sweep (front-to-back): keep a quad only if no closer opaque occluder encloses it.
    let mut occluders: [[f32; 4]; 32] = [[0.0; 4]; 32];
    let mut occ_len = 0usize;
    let mut keep = vec![true; written];
    let mut culled = 0usize;
    let mut out_idx = written;

    for i in (0..aabbs.len()).rev() {
        let r = aabbs[i];
        if is_occluder_only[i] {
            if occ_len < 32 {
                occluders[occ_len] = r;
                occ_len += 1;
            }
            continue;
        }
        out_idx -= 1;
        let mut hidden = false;
        for o in 0..occ_len {
            let oc = occluders[o];
            if r[0] >= oc[0] && r[2] <= oc[2] && r[1] >= oc[1] && r[3] <= oc[3] {
                hidden = true;
                break;
            }
        }
        if hidden {
            keep[out_idx] = false;
            culled += 1;
        } else if is_occluder[i] && occ_len < 32 {
            occluders[occ_len] = r;
            occ_len += 1;
        }
    }

    if culled == 0 {
        return written;
    }

    // Compact surviving quads in-place, preserving exact painter order.
    let mut dst = 0usize;
    for src in 0..written {
        if !keep[src] {
            continue;
        }
        if dst != src {
            out_verts.copy_within(src * 12..src * 12 + 12, dst * 12);
            out_uvs.copy_within(src * 8..src * 8 + 8, dst * 8);
            out_colors.copy_within(src * 4..src * 4 + 4, dst * 4);
        }
        dst += 1;
    }
    dst
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::size_of;

    fn base_item() -> QuadBuildInput {
        QuadBuildInput {
            pos_x: 0.0,
            pos_y: 0.0,
            pivot_x: 0.0,
            pivot_y: 0.0,
            start_pos_x: 0.0,
            start_pos_y: 0.0,
            rot_deg: 0.0,
            scale_x: 1.0,
            scale_y: 1.0,
            half_w: 1.0,
            half_h: 1.0,
            trim_off_x: 0.0,
            trim_off_y: 0.0,
            parallax_x: 0.0,
            parallax_y: 0.0,
            parallax_off_x: 0.0,
            parallax_off_y: 0.0,
            uv_min_x: 0.0,
            uv_min_y: 0.0,
            uv_max_x: 1.0,
            uv_max_y: 1.0,
            z_order: 0.0,
            color_rgba: 0xFFFFFFFF,
            flags: FLAG_VISIBLE,
        }
    }

    fn base_cam() -> QuadCameraParams {
        QuadCameraParams {
            cam_x: 0.0,
            cam_y: 0.0,
            cam_rot_deg: 0.0,
            cam_scale_mult: 1.0,
            view_min_x: -10.0,
            view_min_y: -10.0,
            view_max_x: 10.0,
            view_max_y: 10.0,
            ortho_size: 5.0,
            aspect: 2.0,
            cam_cos: 1.0,
            cam_sin: 0.0,
        }
    }

    fn approx(a: f32, b: f32) -> bool {
        (a - b).abs() < 1e-4
    }

    #[test]
    fn size_and_layout_match_expected() {
        assert_eq!(size_of::<QuadBuildInput>(), 96);
        assert_eq!(size_of::<QuadCameraParams>(), 48);
    }

    #[test]
    fn skips_invisible_hydrated_zero_alpha_and_culled() {
        let mut hidden = base_item();
        hidden.flags = 0;

        let mut hydrated = base_item();
        hydrated.flags = FLAG_VISIBLE | FLAG_HYDRATED;

        let mut zero_a = base_item();
        zero_a.color_rgba = 0x00FFFFFF;

        let mut culled = base_item();
        culled.pos_x = 100.0;

        let mut visible = base_item();
        visible.pos_x = 2.0;

        let items = [hidden, hydrated, zero_a, culled, visible];
        let mut verts = [0.0f32; 48];
        let mut uvs = [0.0f32; 32];
        let mut colors = [0u32; 16];

        let n = build_quads(&items, &base_cam(), &mut verts, &mut uvs, &mut colors, 4);
        assert_eq!(n, 1);
        assert!(approx(verts[0], 1.0));
        assert!(approx(verts[6], 3.0));
    }

    #[test]
    fn parallax_rotation_and_pivot_exact() {
        let mut item = base_item();
        item.pos_x = 2.0;
        item.pos_y = 0.0;
        item.parallax_x = 0.5;
        item.parallax_off_x = 1.0;
        item.pivot_x = 1.0;
        item.rot_deg = 90.0;
        item.scale_x = 2.0;
        item.scale_y = 1.0;

        let mut cam = base_cam();
        cam.cam_x = 6.0;

        let mut verts = [0.0f32; 12];
        let mut uvs = [0.0f32; 8];
        let mut colors = [0u32; 4];

        let n = build_quads(&[item], &cam, &mut verts, &mut uvs, &mut colors, 1);
        assert_eq!(n, 1);
        // wx = (6 - 2) * 0.5 + 2 + 1 = 5, wy = 0
        // cx0 = (1 - 1)*2 = 0, cx1 = (1 + 1)*2 = 4, cy0 = -1, cy1 = 1
        // rotated 90 deg: (x, y) -> (-y, x)
        assert!(approx(verts[0], 5.0 + 1.0));
        assert!(approx(verts[1], 0.0));
        assert!(approx(verts[6], 5.0 - 1.0));
        assert!(approx(verts[7], 4.0));
    }

    #[test]
    fn screen_clamp_projects_center_to_camera() {
        let mut item = base_item();
        item.flags = FLAG_VISIBLE | FLAG_CLAMP_SCREEN | FLAG_LOCK_ROTATION | FLAG_LOCK_SCALE;
        item.pos_x = 0.0;
        item.pos_y = 0.0;

        let mut cam = base_cam();
        cam.cam_x = 5.0;
        cam.cam_y = -3.0;
        cam.cam_scale_mult = 2.0;

        let mut verts = [0.0f32; 12];
        let mut uvs = [0.0f32; 8];
        let mut colors = [0u32; 4];

        let n = build_quads(&[item], &cam, &mut verts, &mut uvs, &mut colors, 1);
        assert_eq!(n, 1);
        assert!(approx(verts[0], 3.0));
        assert!(approx(verts[1], -5.0));
        assert!(approx(verts[6], 7.0));
        assert!(approx(verts[7], -1.0));
    }

    #[test]
    fn occlusion_culls_behind_opaque_but_keeps_front_partial_and_transparent() {
        // Painter order: back -> front
        let mut back_hidden = base_item();
        back_hidden.pos_x = 0.0;
        back_hidden.pos_y = 0.0;
        back_hidden.half_w = 1.0;
        back_hidden.half_h = 1.0;
        back_hidden.color_rgba = 0xFF111111;

        let mut back_partial = base_item();
        back_partial.pos_x = 4.5;
        back_partial.pos_y = 0.0;
        back_partial.half_w = 1.0;
        back_partial.half_h = 1.0;
        back_partial.color_rgba = 0xFF222222;

        let mut occluder = base_item();
        occluder.pos_x = 0.0;
        occluder.pos_y = 0.0;
        occluder.half_w = 4.0;
        occluder.half_h = 4.0;
        occluder.color_rgba = 0xFF333333;
        occluder.flags = FLAG_VISIBLE | FLAG_FULLY_OPAQUE;

        let mut front_item = base_item();
        front_item.pos_x = 0.0;
        front_item.pos_y = 0.0;
        front_item.half_w = 0.5;
        front_item.half_h = 0.5;
        front_item.color_rgba = 0xFF444444;

        let items = [back_hidden, back_partial, occluder, front_item];
        let mut verts = [0.0f32; 48];
        let mut uvs = [0.0f32; 32];
        let mut colors = [0u32; 16];

        let n = build_quads_occluded(&items, &base_cam(), &mut verts, &mut uvs, &mut colors, 4);
        // back_hidden culled; back_partial, occluder, front_item kept in order.
        assert_eq!(n, 3);
        assert_eq!(colors[0], 0xFF222222);
        assert_eq!(colors[4], 0xFF333333);
        assert_eq!(colors[8], 0xFF444444);
    }

    #[test]
    fn occlusion_ignores_semitransparent_occluder() {
        let mut back = base_item();
        back.color_rgba = 0xFF111111;

        let mut semi = base_item();
        semi.half_w = 5.0;
        semi.half_h = 5.0;
        semi.color_rgba = 0xEE333333;
        semi.flags = FLAG_VISIBLE | FLAG_FULLY_OPAQUE;

        let items = [back, semi];
        let mut verts = [0.0f32; 24];
        let mut uvs = [0.0f32; 16];
        let mut colors = [0u32; 8];

        let n = build_quads_occluded(&items, &base_cam(), &mut verts, &mut uvs, &mut colors, 2);
        assert_eq!(n, 2);
    }

    #[test]
    fn occluder_only_culls_earlier_quad_without_emitting() {
        let mut back = base_item();
        back.color_rgba = 0xFF111111;

        let mut occ_core = base_item();
        occ_core.half_w = 4.0;
        occ_core.half_h = 4.0;
        occ_core.color_rgba = 0xFFFFFFFF;
        occ_core.flags = FLAG_VISIBLE | FLAG_FULLY_OPAQUE | FLAG_OCCLUDER_ONLY;

        let mut owner_feathered = base_item();
        owner_feathered.half_w = 6.0;
        owner_feathered.half_h = 6.0;
        owner_feathered.color_rgba = 0xFF555555;
        owner_feathered.flags = FLAG_VISIBLE;

        let items = [back, occ_core, owner_feathered];
        let mut verts = [0.0f32; 36];
        let mut uvs = [0.0f32; 24];
        let mut colors = [0u32; 12];

        let n = build_quads_occluded(&items, &base_cam(), &mut verts, &mut uvs, &mut colors, 3);
        assert_eq!(n, 1);
        assert_eq!(colors[0], 0xFF555555);
    }
}
