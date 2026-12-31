using System;
using System.Collections.Generic;
using UnityEngine;

namespace Iris.Iml
{
    /// <summary>
    /// Font selection for UGUI text. The game ships the SUIT family for Latin (looks far
    /// better than Arial), but SUIT has no CJK glyphs, so strings containing other scripts
    /// fall back to a system CJK font. Unity's legacy Text has no per-glyph fallback, so the
    /// decision is made per string.
    /// </summary>
    public static class ImlFonts
    {
        private static readonly string[] LatinCandidates =
        {
            "SUIT", "SUIT Variable", "SUIT-Regular", "SUIT Regular", "SUIT-Medium", "SUIT Medium",
        };

        private static readonly string[] FallbackCandidates =
        {
            "Microsoft YaHei", "Noto Sans CJK SC", "Noto Sans CJK TC", "Noto Sans CJK JP",
            "Noto Sans CJK KR", "PingFang SC", "Source Han Sans SC", "WenQuanYi Micro Hei",
            "WenQuanYi Zen Hei", "Droid Sans Fallback", "SimHei",
        };

        private static Font _latin;
        private static Font _fallback;
        private static bool _resolved;

        /// <summary>CJK-capable font (also carries Latin glyphs as a last resort).</summary>
        public static Font Fallback
        {
            get
            {
                Resolve();
                return _fallback;
            }
        }

        /// <summary>SUIT when present, otherwise the fallback font.</summary>
        public static Font Latin
        {
            get
            {
                Resolve();
                return _latin ?? _fallback;
            }
        }

        /// <summary>Picks the font for a string: SUIT for Latin, CJK font for anything else.</summary>
        public static Font For(string text) => NeedsFallback(text) ? Fallback : Latin;

        /// <summary>True when the string contains glyphs outside the Latin ranges.</summary>
        public static bool NeedsFallback(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text)
            {
                // ASCII, Latin-1 supplement, Latin Extended-A/B: covered by SUIT.
                if (c <= 0x24F) continue;
                if (c >= 0x2000 && c <= 0x206F) continue; // general punctuation (— … “ ”)
                if (c >= 0x20A0 && c <= 0x20CF) continue; // currency symbols
                return true;
            }
            return false;
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            _fallback = LoadOsFont(FallbackCandidates)
                        ?? FindLoadedFont("Noto")              // bundled game fonts, if any
                        ?? Resources.GetBuiltinResource<Font>("Arial.ttf");

            _latin = LoadOsFont(LatinCandidates)
                     ?? FindLoadedFont("SUIT");
        }

        private static Font LoadOsFont(IEnumerable<string> candidates)
        {
            foreach (var name in candidates)
            {
                try
                {
                    var font = Font.CreateDynamicFontFromOSFont(name, 14);
                    if (font != null) return font;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Scans already-loaded Font assets (the game's bundles register them).</summary>
        private static Font FindLoadedFont(string namePart)
        {
            try
            {
                foreach (var font in Resources.FindObjectsOfTypeAll<Font>())
                {
                    if (font == null || string.IsNullOrEmpty(font.name)) continue;
                    if (font.name.IndexOf(namePart, StringComparison.OrdinalIgnoreCase) >= 0)
                        return font;
                }
            }
            catch { }
            return null;
        }
    }
}
