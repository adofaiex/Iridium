using System;
using UnityEngine;

namespace Iris.Iml
{
    /// <summary>
    /// Single source of truth for the settings UI look, shared by the UGUI layout toolkit
    /// (Iridium.UI.Layout) and this renderer. Hosts may override the values at startup; the
    /// renderer reads them when it applies the semantic theme to an element.
    /// </summary>
    public static class ImlTheme
    {
        public static Color Window = Hex(0x151617);
        public static Color WindowAlt = Hex(0x0D0E0F);
        public static Color Backdrop = new Color(0f, 0f, 0f, 0.55f);
        public static Color Surface = Hex(0x151719);
        public static Color Control = Hex(0x313338);
        public static Color ControlBorder = Hex(0x222326);
        public static Color Accent = Hex(0xD973A5);
        public static Color AccentText = Color.white;
        public static Color TextTitle = Hex(0xF8F9FA);
        public static Color TextSubtitle = Hex(0xF1F3F5);
        public static Color TextNormal = Hex(0xE9ECEF);
        public static Color TextMuted = Hex(0x7D7E7F);
        public static Color Separator = new Color(1f, 1f, 1f, 0.12f);

        public static int TextSize = 12;
        public static int SubtitleSize = 18;
        public static int TitleSize = 24;
        public static int ControlRadius = 8;
        public static int ContainerRadius = 16;
        public static int ContainerPadding = 8;
        public static int Spacing = 8;

        public static Color Hex(int rgb)
            => new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

        /// <summary>Hex string for the style-setter pipeline (e.g. "#D973A5").</summary>
        public static string Html(Color color)
            => "#" + ColorUtility.ToHtmlStringRGBA(color);
    }
}
