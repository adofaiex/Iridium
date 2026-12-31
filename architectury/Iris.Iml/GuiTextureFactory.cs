using System.Collections.Generic;
using UnityEngine;

namespace Iris.Iml
{
    public static class GuiTextureFactory
    {
        private static readonly Dictionary<string, Texture2D> _cache = new();
        // Permanent cache for theme-independent white SDF masks (never cleared on theme switch).
        private static readonly Dictionary<string, Texture2D> _maskCache = new();

        /// <summary>
        /// 可选的外部箭头纹理提供者（由宿主注入，参数: size, dir, stroke）。
        /// 注入后 <see cref="GetArrow"/> 优先使用它，内置逐像素绘制不再执行。
        /// </summary>
        public static System.Func<int, int, Color, Texture2D>? ExternalArrowRenderer;

        /// <summary>
        /// 可选的外部“箭头按钮”合成纹理提供者（背景+边框+箭头烘焙为单张纹理，
        /// 避免 GUI 里两次 DrawTexture 叠加）。参数: size, dir, fill, border,
        /// borderWidth, radius, stroke。返回 null 表示外部不提供。
        /// </summary>
        public static System.Func<int, int, Color, Color, int, int, Color, Texture2D>? ExternalArrowButtonRenderer;

        public static bool TryGetExternalArrowButton(int size, ArrowDir dir, Color fill, Color border,
            int borderWidth, int radius, Color stroke, out Texture2D tex)
        {
            if (ExternalArrowButtonRenderer == null)
            {
                tex = null;
                return false;
            }
            var key = Key("arrbtn", size, size, (int)dir, fill, border, borderWidth) + $"_{radius}_{stroke.ToHex()}";
            if (_cache.TryGetValue(key, out var cached) && cached != null)
            {
                tex = cached;
                return true;
            }
            tex = ExternalArrowButtonRenderer(size, (int)dir, fill, border, borderWidth, radius, stroke);
            if (tex == null) return false;
            _cache[key] = tex;
            return true;
        }

        private static readonly List<Texture2D> _retiredTextures = new();

        public static void ClearCache()
        {
            foreach (var tex in _cache.Values)
                if (tex != null)
                    Object.DestroyImmediate(tex);
            _cache.Clear();
            foreach (var tex in _retiredTextures)
                if (tex != null)
                    Object.DestroyImmediate(tex);
            _retiredTextures.Clear();
        }

        /// <summary>
        /// Moves theme-colored textures out of the lookup cache without destroying textures
        /// that live UGUI/IMGUI Sprites may still be sampling (prevents white-square corruption).
        /// White SDF masks in <see cref="_maskCache"/> are preserved permanently.
        /// </summary>
        public static void ClearColoredCacheDeferred()
        {
            if (_cache.Count == 0) return;
            foreach (var tex in _cache.Values)
                if (tex != null)
                    _retiredTextures.Add(tex);
            _cache.Clear();
            // Bound memory only when retired count grows very large during heavy live theme scrubbing.
            const int maxRetired = 512;
            if (_retiredTextures.Count > maxRetired)
            {
                int drop = _retiredTextures.Count - maxRetired;
                for (int i = 0; i < drop; i++)
                    if (_retiredTextures[i] != null)
                        Object.Destroy(_retiredTextures[i]);
                _retiredTextures.RemoveRange(0, drop);
            }
        }

        private static bool IsWhiteMask(Color fill, Color? border, float borderWidth)
            => borderWidth <= 0.01f && !border.HasValue
               && fill.r >= 0.999f && fill.g >= 0.999f && fill.b >= 0.999f && fill.a >= 0.999f;

        private static string Key(string prefix, int w, int h, int r, Color c, Color? bc, int bw)
            => $"{prefix}_{w}_{h}_{r}_{c.ToHex()}_{bc?.ToHex() ?? "none"}_{bw}";

        /// <summary>
        /// Renders a crisp supersampled SDF rounded rectangle (with optional outline) for
        /// razor-sharp 9-slice rendering on UGUI/IMGUI at any display scale.
        /// Use <paramref name="scale"/> = 2 with <c>pixelsPerUnit = 200f</c> in UGUI sprites.
        /// </summary>
        public static Texture2D GetRoundedRectSdf(int width, int height, float radius, Color fill, Color? border = null, float borderWidth = 0f, int scale = 2)
        {
            scale = Mathf.Clamp(scale, 1, 4);
            int sw = Mathf.Max(Mathf.RoundToInt(width * scale), Mathf.RoundToInt(2f * radius * scale) + 4);
            int sh = Mathf.Max(Mathf.RoundToInt(height * scale), Mathf.RoundToInt(2f * radius * scale) + 4);
            float sr = Mathf.Min(radius * scale, Mathf.Min(sw, sh) * 0.5f - 1f);
            float sbw = Mathf.Max(0f, borderWidth * scale);
            bool isMask = IsWhiteMask(fill, border, borderWidth);
            var targetCache = isMask ? _maskCache : _cache;
            var key = $"rrsdf_{sw}_{sh}_{sr:F1}_{sbw:F1}_{fill.ToHex()}_{border?.ToHex() ?? "none"}";
            if (targetCache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = new Texture2D(sw, sh, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            var pixels = new Color32[sw * sh];
            bool hasBorder = sbw > 0.01f && border.HasValue;
            Color bCol = border ?? fill;
            Color32 edgeZero = (Color32)new Color((hasBorder ? bCol : fill).r, (hasBorder ? bCol : fill).g, (hasBorder ? bCol : fill).b, 0f);
            float hx = sw * 0.5f;
            float hy = sh * 0.5f;

            for (int y = 0; y < sh; y++)
            {
                float py = (y + 0.5f) - hy;
                for (int x = 0; x < sw; x++)
                {
                    float px = (x + 0.5f) - hx;
                    float dist = SdRoundBox(px, py, hx - 0.5f, hy - 0.5f, sr);
                    float outerAlpha = Mathf.Clamp01(0.5f - dist);
                    if (outerAlpha <= 0.002f)
                    {
                        pixels[y * sw + x] = edgeZero;
                        continue;
                    }

                    Color outCol;
                    if (hasBorder)
                    {
                        float innerDist = dist + sbw;
                        float innerMask = Mathf.Clamp01(0.5f - innerDist);
                        outCol = Color.Lerp(bCol, fill, innerMask);
                        outCol.a *= outerAlpha;
                    }
                    else
                    {
                        outCol = new Color(fill.r, fill.g, fill.b, fill.a * outerAlpha);
                    }
                    pixels[y * sw + x] = outCol;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            targetCache[key] = tex;
            return tex;
        }

        private static float SdRoundBox(float px, float py, float bx, float by, float r)
        {
            float qx = Mathf.Abs(px) - (bx - r);
            float qy = Mathf.Abs(py) - (by - r);
            float ox = Mathf.Max(qx, 0f);
            float oy = Mathf.Max(qy, 0f);
            return Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - r;
        }

        private static float SdRoundBox4(float px, float py, float bx, float by, float rTL, float rTR, float rBR, float rBL)
        {
            // Unity texture space: y > 0 is TOP, y < 0 is BOTTOM.
            float r = px >= 0f
                ? (py >= 0f ? rTR : rBR)
                : (py >= 0f ? rTL : rBL);
            float qx = Mathf.Abs(px) - bx + r;
            float qy = Mathf.Abs(py) - by + r;
            float ox = Mathf.Max(qx, 0f);
            float oy = Mathf.Max(qy, 0f);
            return Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - r;
        }

        /// <summary>
        /// Renders a crisp supersampled SDF rounded rectangle with independent per-corner radii
        /// (top-left, top-right, bottom-right, bottom-left) for M3 Expressive segmented CardGroups.
        /// </summary>
        public static Texture2D GetRoundedRectSdf(
            int width, int height,
            float rTL, float rTR, float rBR, float rBL,
            Color fill, Color? border = null, float borderWidth = 0f, int scale = 2)
        {
            scale = Mathf.Clamp(scale, 1, 4);
            float maxR = Mathf.Max(Mathf.Max(rTL, rTR), Mathf.Max(rBR, rBL));
            int sw = Mathf.Max(Mathf.RoundToInt(width * scale), Mathf.RoundToInt(2f * maxR * scale) + 4);
            int sh = Mathf.Max(Mathf.RoundToInt(height * scale), Mathf.RoundToInt(2f * maxR * scale) + 4);
            float cap = Mathf.Min(sw, sh) * 0.5f - 1f;
            float sTL = Mathf.Clamp(rTL * scale, 0f, cap);
            float sTR = Mathf.Clamp(rTR * scale, 0f, cap);
            float sBR = Mathf.Clamp(rBR * scale, 0f, cap);
            float sBL = Mathf.Clamp(rBL * scale, 0f, cap);
            float sbw = Mathf.Max(0f, borderWidth * scale);
            bool isMask = IsWhiteMask(fill, border, borderWidth);
            var targetCache = isMask ? _maskCache : _cache;
            var key = $"rrsdf4_{sw}_{sh}_{sTL:F1}_{sTR:F1}_{sBR:F1}_{sBL:F1}_{sbw:F1}_{fill.ToHex()}_{border?.ToHex() ?? "none"}";
            if (targetCache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = new Texture2D(sw, sh, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            var pixels = new Color32[sw * sh];
            bool hasBorder = sbw > 0.01f && border.HasValue;
            Color bCol = border ?? fill;
            Color32 edgeZero = (Color32)new Color((hasBorder ? bCol : fill).r, (hasBorder ? bCol : fill).g, (hasBorder ? bCol : fill).b, 0f);
            float hx = sw * 0.5f;
            float hy = sh * 0.5f;

            for (int y = 0; y < sh; y++)
            {
                float py = (y + 0.5f) - hy;
                for (int x = 0; x < sw; x++)
                {
                    float px = (x + 0.5f) - hx;
                    float dist = SdRoundBox4(px, py, hx - 0.5f, hy - 0.5f, sTL, sTR, sBR, sBL);
                    float outerAlpha = Mathf.Clamp01(0.5f - dist);
                    if (outerAlpha <= 0.002f)
                    {
                        pixels[y * sw + x] = edgeZero;
                        continue;
                    }

                    Color outCol;
                    if (hasBorder)
                    {
                        float innerDist = dist + sbw;
                        float innerMask = Mathf.Clamp01(0.5f - innerDist);
                        outCol = Color.Lerp(bCol, fill, innerMask);
                        outCol.a *= outerAlpha;
                    }
                    else
                    {
                        outCol = new Color(fill.r, fill.g, fill.b, fill.a * outerAlpha);
                    }
                    pixels[y * sw + x] = outCol;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            targetCache[key] = tex;
            return tex;
        }

        /// <summary>
        /// Renders a crisp 2x supersampled Material Design 3 icon texture by semantic name.
        /// Supports: search, close, tune, speed, memory, image, edit, bug, audio, settings,
        /// palette, check, chevron_right, expand_more, info/information, success, warning, error, stop.
        /// </summary>
        public static Texture2D GetMd3Icon(string iconName, int size, Color color)
        {
            string name = (iconName ?? "info").Trim().ToLowerInvariant();
            if (name == "information") name = "info";
            int ss = Mathf.Max(size, 8) * 2;
            var key = $"md3ico_{name}_{ss}_{color.ToHex()}";
            if (_cache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = new Texture2D(ss, ss, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            var pixels = new Color32[ss * ss];
            float inv = 1f / ss;
            float stroke = 0.085f;

            for (int y = 0; y < ss; y++)
            {
                float ny = (y + 0.5f) * inv;
                for (int x = 0; x < ss; x++)
                {
                    float nx = (x + 0.5f) * inv;
                    var p = new Vector2(nx, ny);
                    float d = EvalMd3IconSdf(name, p, stroke);
                    float a = Mathf.Clamp01((0.5f - d * ss)) * color.a;
                    pixels[y * ss + x] = a <= 0.002f
                        ? new Color32(0, 0, 0, 0)
                        : new Color(color.r, color.g, color.b, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            _cache[key] = tex;
            return tex;
        }

        private static float EvalMd3IconSdf(string name, Vector2 p, float stroke)
        {
            float hs = stroke * 0.5f;
            switch (name)
            {
                case "search":
                {
                    float circle = Mathf.Abs((p - new Vector2(0.42f, 0.58f)).magnitude - 0.24f) - hs;
                    float handle = PointToLineDist(p, new Vector2(0.60f, 0.40f), new Vector2(0.84f, 0.16f)) - hs;
                    return Mathf.Min(circle, handle);
                }
                case "close":
                case "error":
                {
                    float d1 = PointToLineDist(p, new Vector2(0.24f, 0.24f), new Vector2(0.76f, 0.76f)) - hs;
                    float d2 = PointToLineDist(p, new Vector2(0.24f, 0.76f), new Vector2(0.76f, 0.24f)) - hs;
                    return Mathf.Min(d1, d2);
                }
                case "check":
                case "success":
                {
                    float d1 = PointToLineDist(p, new Vector2(0.18f, 0.48f), new Vector2(0.40f, 0.26f)) - hs;
                    float d2 = PointToLineDist(p, new Vector2(0.40f, 0.26f), new Vector2(0.82f, 0.72f)) - hs;
                    return Mathf.Min(d1, d2);
                }
                case "chevron_right":
                {
                    float d1 = PointToLineDist(p, new Vector2(0.36f, 0.76f), new Vector2(0.64f, 0.50f)) - hs;
                    float d2 = PointToLineDist(p, new Vector2(0.64f, 0.50f), new Vector2(0.36f, 0.24f)) - hs;
                    return Mathf.Min(d1, d2);
                }
                case "expand_more":
                {
                    float d1 = PointToLineDist(p, new Vector2(0.24f, 0.64f), new Vector2(0.50f, 0.36f)) - hs;
                    float d2 = PointToLineDist(p, new Vector2(0.50f, 0.36f), new Vector2(0.76f, 0.64f)) - hs;
                    return Mathf.Min(d1, d2);
                }
                case "tune":
                {
                    float l1 = PointToLineDist(p, new Vector2(0.15f, 0.72f), new Vector2(0.85f, 0.72f)) - hs * 0.75f;
                    float l2 = PointToLineDist(p, new Vector2(0.15f, 0.50f), new Vector2(0.85f, 0.50f)) - hs * 0.75f;
                    float l3 = PointToLineDist(p, new Vector2(0.15f, 0.28f), new Vector2(0.85f, 0.28f)) - hs * 0.75f;
                    float k1 = (p - new Vector2(0.35f, 0.72f)).magnitude - 0.085f;
                    float k2 = (p - new Vector2(0.68f, 0.50f)).magnitude - 0.085f;
                    float k3 = (p - new Vector2(0.45f, 0.28f)).magnitude - 0.085f;
                    return Mathf.Min(Mathf.Min(l1, Mathf.Min(l2, l3)), Mathf.Min(k1, Mathf.Min(k2, k3)));
                }
                case "speed":
                {
                    float c = p.y >= 0.25f ? Mathf.Abs((p - new Vector2(0.5f, 0.42f)).magnitude - 0.34f) - hs : 1f;
                    float n = PointToLineDist(p, new Vector2(0.5f, 0.42f), new Vector2(0.72f, 0.62f)) - hs * 0.9f;
                    float dot = (p - new Vector2(0.5f, 0.42f)).magnitude - 0.065f;
                    return Mathf.Min(c, Mathf.Min(n, dot));
                }
                case "memory":
                {
                    float body = SdRoundBox(p.x - 0.5f, p.y - 0.5f, 0.26f, 0.26f, 0.05f);
                    float ring = Mathf.Abs(body) - hs * 0.85f;
                    float core = SdRoundBox(p.x - 0.5f, p.y - 0.5f, 0.10f, 0.10f, 0.02f);
                    float pins = Mathf.Min(
                        Mathf.Min(PointToLineDist(p, new Vector2(0.36f, 0.76f), new Vector2(0.36f, 0.88f)) - hs * 0.7f,
                                  PointToLineDist(p, new Vector2(0.64f, 0.76f), new Vector2(0.64f, 0.88f)) - hs * 0.7f),
                        Mathf.Min(PointToLineDist(p, new Vector2(0.36f, 0.12f), new Vector2(0.36f, 0.24f)) - hs * 0.7f,
                                  PointToLineDist(p, new Vector2(0.64f, 0.12f), new Vector2(0.64f, 0.24f)) - hs * 0.7f));
                    return Mathf.Min(ring, Mathf.Min(core, pins));
                }
                case "image":
                {
                    float frame = Mathf.Abs(SdRoundBox(p.x - 0.5f, p.y - 0.5f, 0.34f, 0.28f, 0.06f)) - hs * 0.85f;
                    float m1 = PointToLineDist(p, new Vector2(0.24f, 0.30f), new Vector2(0.42f, 0.50f)) - hs * 0.75f;
                    float m2 = PointToLineDist(p, new Vector2(0.42f, 0.50f), new Vector2(0.56f, 0.38f)) - hs * 0.75f;
                    float m3 = PointToLineDist(p, new Vector2(0.56f, 0.38f), new Vector2(0.76f, 0.58f)) - hs * 0.75f;
                    float sun = (p - new Vector2(0.34f, 0.62f)).magnitude - 0.055f;
                    return Mathf.Min(Mathf.Min(frame, sun), Mathf.Min(m1, Mathf.Min(m2, m3)));
                }
                case "edit":
                {
                    float shaft = PointToLineDist(p, new Vector2(0.26f, 0.26f), new Vector2(0.74f, 0.74f)) - 0.09f;
                    float tip = (p - new Vector2(0.20f, 0.20f)).magnitude - 0.055f;
                    return Mathf.Min(shaft, tip);
                }
                case "audio":
                {
                    float b1 = PointToLineDist(p, new Vector2(0.22f, 0.38f), new Vector2(0.22f, 0.62f)) - hs;
                    float b2 = PointToLineDist(p, new Vector2(0.40f, 0.20f), new Vector2(0.40f, 0.80f)) - hs;
                    float b3 = PointToLineDist(p, new Vector2(0.58f, 0.32f), new Vector2(0.58f, 0.68f)) - hs;
                    float b4 = PointToLineDist(p, new Vector2(0.76f, 0.26f), new Vector2(0.76f, 0.74f)) - hs;
                    return Mathf.Min(Mathf.Min(b1, b2), Mathf.Min(b3, b4));
                }
                case "bug":
                {
                    float body = Mathf.Abs((p - new Vector2(0.5f, 0.48f)).magnitude - 0.22f) - hs * 0.85f;
                    float split = PointToLineDist(p, new Vector2(0.5f, 0.26f), new Vector2(0.5f, 0.70f)) - hs * 0.65f;
                    float leg1 = PointToLineDist(p, new Vector2(0.16f, 0.56f), new Vector2(0.28f, 0.52f)) - hs * 0.65f;
                    float leg2 = PointToLineDist(p, new Vector2(0.72f, 0.52f), new Vector2(0.84f, 0.56f)) - hs * 0.65f;
                    float leg3 = PointToLineDist(p, new Vector2(0.16f, 0.38f), new Vector2(0.29f, 0.42f)) - hs * 0.65f;
                    float leg4 = PointToLineDist(p, new Vector2(0.71f, 0.42f), new Vector2(0.84f, 0.38f)) - hs * 0.65f;
                    return Mathf.Min(Mathf.Min(body, split), Mathf.Min(Mathf.Min(leg1, leg2), Mathf.Min(leg3, leg4)));
                }
                case "palette":
                case "settings":
                {
                    float ring = Mathf.Abs((p - new Vector2(0.5f, 0.5f)).magnitude - 0.30f) - hs;
                    float dot1 = (p - new Vector2(0.5f, 0.5f)).magnitude - 0.09f;
                    return Mathf.Min(ring, dot1);
                }
                case "stop":
                    return SdRoundBox(p.x - 0.5f, p.y - 0.5f, 0.24f, 0.24f, 0.06f);
                case "warning":
                {
                    float e1 = PointToLineDist(p, new Vector2(0.50f, 0.80f), new Vector2(0.18f, 0.22f)) - hs * 0.85f;
                    float e2 = PointToLineDist(p, new Vector2(0.18f, 0.22f), new Vector2(0.82f, 0.22f)) - hs * 0.85f;
                    float e3 = PointToLineDist(p, new Vector2(0.82f, 0.22f), new Vector2(0.50f, 0.80f)) - hs * 0.85f;
                    float stem = PointToLineDist(p, new Vector2(0.50f, 0.44f), new Vector2(0.50f, 0.64f)) - hs * 0.75f;
                    float dot = (p - new Vector2(0.50f, 0.32f)).magnitude - hs * 0.8f;
                    return Mathf.Min(Mathf.Min(Mathf.Min(e1, e2), e3), Mathf.Min(stem, dot));
                }
                default: // info
                {
                    float ring = Mathf.Abs((p - new Vector2(0.5f, 0.5f)).magnitude - 0.36f) - hs * 0.85f;
                    float stem = PointToLineDist(p, new Vector2(0.5f, 0.28f), new Vector2(0.5f, 0.50f)) - hs * 0.85f;
                    float dot = (p - new Vector2(0.5f, 0.66f)).magnitude - hs * 0.9f;
                    return Mathf.Min(ring, Mathf.Min(stem, dot));
                }
            }
        }

        /// <summary>Renders a crisp 2x supersampled SDF circle (used for MD3 stop indicators).</summary>
        public static Texture2D GetMd3Circle(int diameter, Color fill, int scale = 2)
        {
            scale = Mathf.Clamp(scale, 1, 4);
            int ss = Mathf.Max(2, diameter) * scale;
            var key = $"md3circ_{ss}_{fill.ToHex()}";
            if (_cache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = new Texture2D(ss, ss, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var pixels = new Color32[ss * ss];
            float c = ss * 0.5f;
            float r = c - 0.5f;
            for (int y = 0; y < ss; y++)
            {
                float dy = (y + 0.5f) - c;
                for (int x = 0; x < ss; x++)
                {
                    float dx = (x + 0.5f) - c;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
                    float a = Mathf.Clamp01(0.5f - dist) * fill.a;
                    pixels[y * ss + x] = a <= 0.002f
                        ? new Color32(0, 0, 0, 0)
                        : new Color(fill.r, fill.g, fill.b, a);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            _cache[key] = tex;
            return tex;
        }

        /// <summary>
        /// Renders a strict Material Design 3 Switch texture (2x supersampled SDF):
        /// pill track with outline fading out when ON, thumb sliding smoothly while morphing
        /// from 0.50*h (OFF) to 0.78*h (ON), and an inner checkmark fading in after t=0.55.
        /// Quantizes <paramref name="t"/> to 16 steps for zero-GC cached animation.
        /// </summary>
        public static Texture2D GetMd3Switch(
            int width, int height, float t,
            Color trackOff, Color trackOutline, Color trackOn,
            Color thumbOff, Color thumbOn, Color checkColor,
            int scale = 2)
        {
            scale = Mathf.Clamp(scale, 1, 4);
            int step = Mathf.RoundToInt(Mathf.Clamp01(t) * 16f);
            float qt = step / 16f;
            int sw = Mathf.Max(width, 24) * scale;
            int sh = Mathf.Max(height, 14) * scale;
            var key = $"md3sw_{sw}x{sh}_{step}_{trackOff.ToHex()}_{trackOutline.ToHex()}_{trackOn.ToHex()}_{thumbOff.ToHex()}_{thumbOn.ToHex()}_{checkColor.ToHex()}";
            if (_cache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = new Texture2D(sw, sh, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var pixels = new Color32[sw * sh];

            float hx = sw * 0.5f;
            float hy = sh * 0.5f;
            float trackR = hy - 0.5f;
            float borderW = 1.75f * scale;
            float outlineFade = 1f - Mathf.Clamp01(qt * 1.4f);

            Color trackFill = Color.Lerp(trackOff, trackOn, qt);
            Color thumbCol = Color.Lerp(thumbOff, thumbOn, qt);
            float checkAlpha = Mathf.Clamp01((qt - 0.55f) / 0.45f);

            float thumbMinX = hy;
            float thumbMaxX = sw - hy;
            float thumbCx = Mathf.Lerp(thumbMinX, thumbMaxX, qt);
            float thumbR = Mathf.Lerp(sh * 0.25f, sh * 0.375f, qt);

            for (int y = 0; y < sh; y++)
            {
                float py = (y + 0.5f);
                for (int x = 0; x < sw; x++)
                {
                    float px = (x + 0.5f);
                    float dTrack = SdRoundBox(px - hx, py - hy, hx - 0.5f, hy - 0.5f, trackR);
                    float outerA = Mathf.Clamp01(0.5f - dTrack);
                    if (outerA <= 0.002f)
                    {
                        pixels[y * sw + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }

                    // Track fill + fading outline when OFF
                    Color col = trackFill;
                    if (outlineFade > 0.01f)
                    {
                        float innerMask = Mathf.Clamp01(0.5f - (dTrack + borderW));
                        Color outlined = Color.Lerp(trackOutline, trackFill, innerMask);
                        col = Color.Lerp(trackFill, outlined, outlineFade);
                    }

                    // Thumb circle
                    float dx = px - thumbCx;
                    float dy = py - hy;
                    float dThumb = Mathf.Sqrt(dx * dx + dy * dy) - thumbR;
                    float thumbA = Mathf.Clamp01(0.5f - dThumb);
                    if (thumbA > 0.002f)
                    {
                        Color tc = thumbCol;
                        if (checkAlpha > 0.01f && thumbR > 2f)
                        {
                            // Normalized thumb-space checkmark SDF (0.62 * thumb diameter per Compose SwitchTokens)
                            float ckScale = thumbR * 1.24f;
                            Vector2 np = new Vector2((px - thumbCx) / ckScale + 0.5f,
                                                     (py - hy) / ckScale + 0.5f);
                            float ck1 = PointToLineDist(np, new Vector2(0.18f, 0.49f), new Vector2(0.39f, 0.28f)) - 0.085f;
                            float ck2 = PointToLineDist(np, new Vector2(0.39f, 0.28f), new Vector2(0.82f, 0.72f)) - 0.085f;
                            float dCk = Mathf.Min(ck1, ck2) * ckScale;
                            float ckA = Mathf.Clamp01(0.5f - dCk) * checkAlpha;
                            if (ckA > 0.002f)
                                tc = Color.Lerp(tc, checkColor, ckA);
                        }
                        col = Color.Lerp(col, tc, thumbA);
                    }

                    col.a *= outerA;
                    pixels[y * sw + x] = col;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            _cache[key] = tex;
            return tex;
        }

        public static Texture2D GetRoundedRect(int width, int height, int radius, Color fill, Color? border = null, int borderWidth = 0)
        {
            var key = Key("rr", width, height, radius, fill, border, borderWidth);
            if (_cache.TryGetValue(key, out var tex) && tex != null)
                return tex;

            int w = Mathf.Max(width, 2 * radius + 2);
            int h = Mathf.Max(height, 2 * radius + 2);
            tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            Color transparent = new(0, 0, 0, 0);
            bool hasBorder = borderWidth > 0 && border.HasValue;
            Color borderCol = border ?? fill;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Color col = fill;
                    float alpha = 1f;

                    if (CornerDist(x, y, w, h, radius, out float dist))
                    {
                        alpha = Mathf.Clamp01(-dist + 0.5f);
                    }

                    if (hasBorder)
                    {
                        // Inner shape (smaller by borderWidth)
                        int innerR = Mathf.Max(radius - borderWidth, 0);
                        if (x >= borderWidth && x < w - borderWidth &&
                            y >= borderWidth && y < h - borderWidth)
                        {
                            if (CornerDist(x - borderWidth, y - borderWidth, w - 2 * borderWidth, h - 2 * borderWidth, innerR, out float innerDist))
                            {
                                float innerAlpha = Mathf.Clamp01(-innerDist + 0.5f);
                                if (innerAlpha > 0.5f)
                                {
                                    col = fill;
                                    alpha = 1f;
                                }
                                else if (alpha > 0.5f)
                                {
                                    col = borderCol;
                                    alpha = 1f;
                                }
                                else
                                {
                                    col = borderCol;
                                    alpha = Mathf.Clamp01(-dist + 0.5f);
                                }
                            }
                            else
                            {
                                col = fill;
                                alpha = 1f;
                            }
                        }
                        // else: keep border color
                    }

                    if (alpha < 0.003f)
                        tex.SetPixel(x, y, transparent);
                    else
                    {
                        col.a = alpha;
                        tex.SetPixel(x, y, col);
                    }
                }
            }

            tex.Apply();
            _cache[key] = tex;
            return tex;
        }

        public static Texture2D GetPill(int width, int height, Color fill, Color? knobColor = null, float knobPos = 0f)
        {
            var key = Key("pill", width, height, 0, fill, knobColor, (int)(knobPos * 100));
            if (_cache.TryGetValue(key, out var tex) && tex != null)
                return tex;

            tex = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            int radius = height / 2;
            int knobR = Mathf.Max(radius - 3, 3);
            int knobX = (int)(knobPos * (width - 2 * knobR) + knobR);

            Color transparent = new(0, 0, 0, 0);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float alpha = 1f;

                    if (CornerDist(x, y, width, height, radius, out float dist))
                    {
                        alpha = Mathf.Clamp01(-dist + 0.5f);
                    }

                    if (alpha < 0.003f)
                    {
                        tex.SetPixel(x, y, transparent);
                        continue;
                    }

                    // Check knob area
                    float kdx = x - knobX;
                    float kdy = y - radius;
                    float kdist = Mathf.Sqrt(kdx * kdx + kdy * kdy);
                    if (kdist <= knobR)
                    {
                        Color kc = knobColor ?? Color.white;
                        float ka = Mathf.Clamp01(knobR - kdist + 0.5f);
                        kc.a = ka;
                        tex.SetPixel(x, y, kc);
                    }
                    else
                    {
                        Color c = fill;
                        c.a = alpha;
                        tex.SetPixel(x, y, c);
                    }
                }
            }

            tex.Apply();
            _cache[key] = tex;
            return tex;
        }

        public static Texture2D GetCircle(int size, Color fill, Color? border = null, int borderWidth = 0)
        {
            var key = Key("circle", size, size, size / 2, fill, border, borderWidth);
            if (_cache.TryGetValue(key, out var tex) && tex != null)
                return tex;

            tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            int radius = size / 2;
            Color transparent = new(0, 0, 0, 0);
            bool hasBorder = borderWidth > 0 && border.HasValue;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - radius + 0.5f;
                    float dy = y - radius + 0.5f;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = Mathf.Clamp01(radius - dist + 0.5f);

                    if (alpha < 0.003f)
                    {
                        tex.SetPixel(x, y, transparent);
                        continue;
                    }

                    Color col = fill;
                    if (hasBorder && dist > radius - borderWidth)
                        col = border.Value;
                    col.a = alpha;
                    tex.SetPixel(x, y, col);
                }
            }

            tex.Apply();
            _cache[key] = tex;
            return tex;
        }

        public static Texture2D GetCheckmark(int size, Color stroke)
        {
            var key = Key("chk", size, size, 0, stroke, null, 0);
            if (_cache.TryGetValue(key, out var tex) && tex != null)
                return tex;

            tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            Color transparent = new(0, 0, 0, 0);
            // control points for checkmark
            float s = size;
            Vector2 p1 = new(s * 0.2f, s * 0.5f);
            Vector2 p2 = new(s * 0.42f, s * 0.72f);
            Vector2 p3 = new(s * 0.78f, s * 0.28f);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    Vector2 p = new(x + 0.5f, y + 0.5f);
                    float d1 = PointToLineDist(p, p1, p2);
                    float d2 = PointToLineDist(p, p2, p3);
                    float d = Mathf.Min(d1, d2);
                    float alpha = Mathf.Clamp01(-d + 1.5f);
                    if (alpha < 0.003f)
                        tex.SetPixel(x, y, transparent);
                    else
                    {
                        Color c = stroke;
                        c.a = alpha;
                        tex.SetPixel(x, y, c);
                    }
                }
            }

            tex.Apply();
            _cache[key] = tex;
            return tex;
        }

        public static Texture2D GetArrow(int size, ArrowDir dir, Color stroke)
        {
            var key = Key("arr", size, size, (int)dir, stroke, null, 0);
            if (_cache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            var tex = ExternalArrowRenderer != null
                ? ExternalArrowRenderer(size, (int)dir, stroke)
                : RenderBuiltinArrow(size, dir, stroke);
            _cache[key] = tex;
            return tex;
        }

        private static Texture2D RenderBuiltinArrow(int size, ArrowDir dir, Color stroke)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            Color transparent = new(0, 0, 0, 0);
            float s = size;
            float cx = s / 2, cy = s / 2;
            // Equilateral triangle: base half-width hw and arm such that all three
            // sides are equal. arm = hw * sqrt(3).
            float hw = s * 0.22f;
            float arm = hw * 1.732f;

            Vector2[] arrowPts = dir switch
            {
                ArrowDir.Right => new[] { new Vector2(cx - arm, cy - hw), new Vector2(cx + arm, cy), new Vector2(cx - arm, cy + hw) },
                ArrowDir.Left => new[] { new Vector2(cx + arm, cy - hw), new Vector2(cx - arm, cy), new Vector2(cx + arm, cy + hw) },
                // Unity Texture2D origin is bottom-left (y grows upward), so the
                // "down" apex must sit at the smaller y (bottom).
                ArrowDir.Down => new[] { new Vector2(cx - hw, cy + arm), new Vector2(cx, cy - arm), new Vector2(cx + hw, cy + arm) },
                ArrowDir.Up => new[] { new Vector2(cx - hw, cy - arm), new Vector2(cx, cy + arm), new Vector2(cx + hw, cy - arm) },
                _ => null
            };

            if (arrowPts == null) return tex;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    Vector2 p = new(x + 0.5f, y + 0.5f);
                    bool inside = PointInTriangle(p, arrowPts[0], arrowPts[1], arrowPts[2]);
                    // Anti-alias the edges by checking distance to the three sides.
                    float d = PointToLineDist(p, arrowPts[0], arrowPts[1]);
                    d = Mathf.Min(d, PointToLineDist(p, arrowPts[1], arrowPts[2]));
                    d = Mathf.Min(d, PointToLineDist(p, arrowPts[0], arrowPts[2]));
                    float alpha;
                    if (inside)
                        alpha = Mathf.Clamp01(d + 1.2f); // solid fill, smooth edge
                    else
                        alpha = 0f;
                    if (alpha < 0.003f)
                        tex.SetPixel(x, y, transparent);
                    else
                    {
                        Color c = stroke;
                        c.a = alpha;
                        tex.SetPixel(x, y, c);
                    }
                }
            }

            tex.Apply();
            return tex;
        }

        public static Texture2D GetIconSymbol(int size, IconSymbol symbol, Color stroke)
        {
            var key = Key("sym", size, size, (int)symbol, stroke, null, 0);
            if (_cache.TryGetValue(key, out var tex) && tex != null)
                return tex;

            tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };

            Color transparent = new(0, 0, 0, 0);
            int half = size / 2;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    Vector2 p = new(x + 0.5f, y + 0.5f);
                    float d = symbol switch
                    {
                        IconSymbol.Information => InfoSymbolDist(p, size),
                        IconSymbol.Success => SuccessSymbolDist(p, size, half),
                        IconSymbol.Warning => WarnSymbolDist(p, size, half),
                        IconSymbol.Error => CircleSymbolDist(p, size, half, '!'),
                        IconSymbol.Stop => CircleSymbolDist(p, size, half, '='),
                        _ => float.MaxValue
                    };
                    float alpha = Mathf.Clamp01(-d + 1.5f);
                    if (alpha < 0.003f)
                        tex.SetPixel(x, y, transparent);
                    else
                    {
                        Color c = stroke;
                        c.a = alpha;
                        tex.SetPixel(x, y, c);
                    }
                }
            }

            tex.Apply();
            _cache[key] = tex;
            return tex;
        }

        // ── internal helpers ──────────────────────────────

        private static bool CornerDist(int x, int y, int w, int h, int r, out float dist)
        {
            dist = 0f;
            // corners centered at (r,r), (w-r,r), (r,h-r), (w-r,h-r)
            float cx = 0, cy = 0;
            bool inCorner = false;

            if (x < r && y < r) { cx = r; cy = r; inCorner = true; }
            else if (x >= w - r && y < r) { cx = w - r; cy = r; inCorner = true; }
            else if (x < r && y >= h - r) { cx = r; cy = h - r; inCorner = true; }
            else if (x >= w - r && y >= h - r) { cx = w - r; cy = h - r; inCorner = true; }

            if (!inCorner) return false;
            float dx = x + 0.5f - cx;
            float dy = y + 0.5f - cy;
            dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
            return true;
        }

        private static float PointToLineDist(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            Vector2 ap = p - a;
            float t = Vector2.Dot(ap, ab) / Vector2.Dot(ab, ab);
            t = Mathf.Clamp01(t);
            Vector2 closest = a + t * ab;
            return (p - closest).magnitude;
        }

        private static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float sign(Vector2 p1, Vector2 p2, Vector2 p3) => (p1.x - p3.x) * (p2.y - p3.y) - (p2.x - p3.x) * (p1.y - p3.y);
            float d1 = sign(p, a, b);
            float d2 = sign(p, b, c);
            float d3 = sign(p, c, a);
            bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
            bool hasPos = d1 > 0 || d2 > 0 || d3 > 0;
            return !(hasNeg && hasPos);
        }

        // Symbol distance fields

        private static float InfoSymbolDist(Vector2 p, float s)
        {
            float cx = s / 2, cy = s / 2;
            float r = s * 0.08f;
            // dot at center
            float dotDist = (p - new Vector2(cx, cy)).magnitude - r;
            // vertical line
            float lineX = s * 0.48f, lineTop = s * 0.56f, lineBot = s * 0.85f;
            float lineDist = PointToLineDist(p, new(lineX, lineTop), new(lineX, lineBot));
            return Mathf.Min(dotDist, lineDist);
        }

        private static float SuccessSymbolDist(Vector2 p, float s, int half)
        {
            Vector2 p1 = new(s * 0.18f, s * 0.5f);
            Vector2 p2 = new(s * 0.38f, s * 0.7f);
            Vector2 p3 = new(s * 0.82f, s * 0.3f);
            float d1 = PointToLineDist(p, p1, p2);
            float d2 = PointToLineDist(p, p2, p3);
            return Mathf.Min(d1, d2);
        }

        private static float WarnSymbolDist(Vector2 p, float s, int half)
        {
            // triangle point up, exclamation in center
            float cx = s / 2, top = s * 0.15f, bot = s * 0.78f;
            float triHalfW = s * 0.3f;
            float dot = PointToLineDist(p, new(cx, top), new(cx - triHalfW, bot));
            dot = Mathf.Min(dot, PointToLineDist(p, new(cx - triHalfW, bot), new(cx + triHalfW, bot)));
            dot = Mathf.Min(dot, PointToLineDist(p, new(cx + triHalfW, bot), new(cx, top)));
            // ! stem
            float stem = PointToLineDist(p, new(cx, s * 0.30f), new(cx, s * 0.55f));
            return Mathf.Min(dot, stem);
        }

        private static float CircleSymbolDist(Vector2 p, float s, int half, char ch)
        {
            // just return the center distance - the circle is drawn separately
            return float.MaxValue;
        }

        public enum ArrowDir { Right, Down, Left, Up }
        public enum IconSymbol { Information, Success, Warning, Error, Stop }
    }

    internal static class ColorExtensions
    {
        public static string ToHex(this Color c)
        {
            return $"{(int)(c.r * 255):X2}{(int)(c.g * 255):X2}{(int)(c.b * 255):X2}{(int)(c.a * 255):X2}";
        }
    }
}
