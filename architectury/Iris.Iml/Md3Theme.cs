using System;
using System.Collections.Generic;
using UnityEngine;

namespace Iris.Iml
{
    /// <summary>
    /// Full Material Design 3 / Material You semantic color palette derived from a single seed color.
    /// Supports both Dark and Light tonal schemes plus arbitrary per-token user overrides.
    /// </summary>
    public sealed class Md3ColorScheme
    {
        public Color Primary;
        public Color OnPrimary;
        public Color PrimaryContainer;
        public Color OnPrimaryContainer;

        public Color Secondary;
        public Color OnSecondary;
        public Color SecondaryContainer;
        public Color OnSecondaryContainer;

        public Color Tertiary;
        public Color OnTertiary;
        public Color TertiaryContainer;
        public Color OnTertiaryContainer;

        public Color Surface;
        public Color SurfaceDim;
        public Color SurfaceBright;
        public Color SurfaceContainerLowest;
        public Color SurfaceContainerLow;
        public Color SurfaceContainer;
        public Color SurfaceContainerHigh;
        public Color SurfaceContainerHighest;
        public Color OnSurface;
        public Color OnSurfaceVariant;

        public Color Outline;
        public Color OutlineVariant;

        public Color Error;
        public Color OnError;
        public Color ErrorContainer;
        public Color OnErrorContainer;

        public Color Scrim;
        public Color InverseSurface;
        public Color InverseOnSurface;
        public Color InversePrimary;

        /// <summary>Derives a full MD3 Dark or Light color scheme from any seed color.</summary>
        public static Md3ColorScheme FromSeed(Color seed, bool dark, IDictionary<string, string>? overrides = null)
        {
            Color.RGBToHSV(seed, out float h, out float s, out _);
            float primaryC = Mathf.Clamp(s, 0.24f, 0.85f);
            float secondaryC = Mathf.Clamp(s * 0.32f, 0.08f, 0.28f);
            float tertiaryH = (h + 0.16667f) % 1f;
            float tertiaryC = Mathf.Clamp(s * 0.50f, 0.16f, 0.46f);
            float neutralC = Mathf.Clamp(s * 0.12f, 0.03f, 0.11f);
            float neutralVarC = Mathf.Clamp(s * 0.20f, 0.06f, 0.18f);

            // Aligned to official androidx.compose.material3.tokens ColorDarkTokens / ColorLightTokens
            var scheme = dark
                ? new Md3ColorScheme
                {
                    Primary = ToneFromLStar(h, Mathf.Clamp(primaryC * 0.82f, 0.44f, 0.80f), 80f),
                    OnPrimary = ToneFromLStar(h, primaryC, 20f),
                    PrimaryContainer = ToneFromLStar(h, Mathf.Clamp(primaryC * 0.70f, 0.36f, 0.70f), 30f),
                    OnPrimaryContainer = ToneFromLStar(h, primaryC * 0.45f, 90f),

                    Secondary = ToneFromLStar(h, secondaryC * 0.85f, 80f),
                    OnSecondary = ToneFromLStar(h, secondaryC, 20f),
                    SecondaryContainer = ToneFromLStar(h, Mathf.Clamp(secondaryC * 1.35f, 0.16f, 0.34f), 30f),
                    OnSecondaryContainer = ToneFromLStar(h, secondaryC * 0.50f, 90f),

                    Tertiary = ToneFromLStar(tertiaryH, tertiaryC * 0.72f, 80f),
                    OnTertiary = ToneFromLStar(tertiaryH, tertiaryC, 20f),
                    TertiaryContainer = ToneFromLStar(tertiaryH, tertiaryC * 0.82f, 30f),
                    OnTertiaryContainer = ToneFromLStar(tertiaryH, tertiaryC * 0.45f, 90f),

                    Surface = ToneFromLStar(h, neutralC, 6f),
                    SurfaceDim = ToneFromLStar(h, neutralC, 6f),
                    SurfaceBright = ToneFromLStar(h, neutralC, 24f),
                    SurfaceContainerLowest = ToneFromLStar(h, neutralC, 4f),
                    SurfaceContainerLow = ToneFromLStar(h, neutralC, 10f),
                    SurfaceContainer = ToneFromLStar(h, neutralC, 12f),
                    SurfaceContainerHigh = ToneFromLStar(h, neutralC, 17f),
                    SurfaceContainerHighest = ToneFromLStar(h, neutralC, 22f),

                    OnSurface = ToneFromLStar(h, neutralC * 0.35f, 90f),
                    OnSurfaceVariant = ToneFromLStar(h, neutralVarC * 0.75f, 80f),
                    Outline = ToneFromLStar(h, neutralVarC * 0.80f, 60f),
                    OutlineVariant = ToneFromLStar(h, neutralVarC * 0.75f, 30f),

                    Error = HexColor(0xF2B8B5),
                    OnError = HexColor(0x601410),
                    ErrorContainer = HexColor(0x8C1D18),
                    OnErrorContainer = HexColor(0xF9DEDC),

                    Scrim = new Color(0f, 0f, 0f, 0.60f),
                    InverseSurface = ToneFromLStar(h, neutralC * 0.45f, 90f),
                    InverseOnSurface = ToneFromLStar(h, neutralC, 20f),
                    InversePrimary = ToneFromLStar(h, primaryC * 0.88f, 40f)
                }
                : new Md3ColorScheme
                {
                    Primary = ToneFromLStar(h, Mathf.Clamp(primaryC * 0.68f, 0.30f, 0.68f), 42f),
                    OnPrimary = Color.white,
                    PrimaryContainer = ToneFromLStar(h, Mathf.Clamp(primaryC * 0.38f, 0.16f, 0.38f), 86f),
                    OnPrimaryContainer = ToneFromLStar(h, primaryC * 0.80f, 16f),

                    Secondary = ToneFromLStar(h, secondaryC * 0.80f, 42f),
                    OnSecondary = Color.white,
                    SecondaryContainer = ToneFromLStar(h, Mathf.Clamp(secondaryC * 0.90f, 0.14f, 0.30f), 84f),
                    OnSecondaryContainer = ToneFromLStar(h, secondaryC, 15f),

                    Tertiary = ToneFromLStar(tertiaryH, tertiaryC * 0.72f, 42f),
                    OnTertiary = Color.white,
                    TertiaryContainer = ToneFromLStar(tertiaryH, tertiaryC * 0.36f, 86f),
                    OnTertiaryContainer = ToneFromLStar(tertiaryH, tertiaryC * 0.80f, 16f),

                    Surface = ToneFromLStar(h, neutralC * 0.55f, 94f),
                    SurfaceDim = ToneFromLStar(h, neutralC * 0.65f, 84f),
                    SurfaceBright = ToneFromLStar(h, neutralC * 0.40f, 96f),
                    SurfaceContainerLowest = ToneFromLStar(h, neutralC * 0.35f, 98f),
                    SurfaceContainerLow = ToneFromLStar(h, neutralC * 0.55f, 92f),
                    SurfaceContainer = ToneFromLStar(h, neutralC * 0.65f, 90f),
                    SurfaceContainerHigh = ToneFromLStar(h, neutralC * 0.72f, 86f),
                    SurfaceContainerHighest = ToneFromLStar(h, neutralC * 0.80f, 82f),

                    OnSurface = ToneFromLStar(h, neutralC, 12f),
                    OnSurfaceVariant = ToneFromLStar(h, neutralVarC * 0.85f, 32f),
                    Outline = ToneFromLStar(h, neutralVarC * 0.75f, 48f),
                    OutlineVariant = ToneFromLStar(h, neutralVarC * 0.65f, 72f),

                    Error = HexColor(0xA63A32),
                    OnError = Color.white,
                    ErrorContainer = HexColor(0xF5D8D5),
                    OnErrorContainer = HexColor(0x410E0B),

                    Scrim = new Color(0f, 0f, 0f, 0.36f),
                    InverseSurface = ToneFromLStar(h, neutralC, 20f),
                    InverseOnSurface = ToneFromLStar(h, neutralC * 0.45f, 94f),
                    InversePrimary = ToneFromLStar(h, primaryC * 0.72f, 78f)
                };

            // Guarantee crisp readability on every Monet seed color (including very bright or
            // very dark seeds) by inverting ink lightness when contrast falls below WCAG AA (4.5:1).
            scheme.OnPrimary = EnsureContrast(scheme.Primary, scheme.OnPrimary, h, primaryC * 0.25f);
            scheme.OnPrimaryContainer = EnsureContrast(scheme.PrimaryContainer, scheme.OnPrimaryContainer, h, primaryC * 0.30f);
            scheme.OnSecondary = EnsureContrast(scheme.Secondary, scheme.OnSecondary, h, secondaryC * 0.25f);
            scheme.OnSecondaryContainer = EnsureContrast(scheme.SecondaryContainer, scheme.OnSecondaryContainer, h, secondaryC * 0.30f);
            scheme.OnTertiary = EnsureContrast(scheme.Tertiary, scheme.OnTertiary, tertiaryH, tertiaryC * 0.25f);
            scheme.OnTertiaryContainer = EnsureContrast(scheme.TertiaryContainer, scheme.OnTertiaryContainer, tertiaryH, tertiaryC * 0.30f);
            scheme.OnSurface = EnsureContrast(scheme.Surface, scheme.OnSurface, h, neutralC * 0.30f);
            scheme.OnSurfaceVariant = EnsureContrast(scheme.SurfaceContainer, scheme.OnSurfaceVariant, h, neutralVarC * 0.45f);
            scheme.OnError = EnsureContrast(scheme.Error, scheme.OnError, 0.01f, 0.20f);
            scheme.OnErrorContainer = EnsureContrast(scheme.ErrorContainer, scheme.OnErrorContainer, 0.01f, 0.20f);

            if (overrides != null)
            {
                foreach (var kv in overrides)
                {
                    if (!string.IsNullOrEmpty(kv.Value) && ColorUtility.TryParseHtmlString(kv.Value, out var col))
                        scheme.SetToken(kv.Key, col);
                }
            }

            return scheme;
        }

        public bool TryGetToken(string name, out Color color)
        {
            color = default;
            if (string.IsNullOrEmpty(name)) return false;
            switch (NormalizeTokenName(name))
            {
                case "primary": color = Primary; return true;
                case "on-primary": color = OnPrimary; return true;
                case "primary-container": color = PrimaryContainer; return true;
                case "on-primary-container": color = OnPrimaryContainer; return true;
                case "secondary": color = Secondary; return true;
                case "on-secondary": color = OnSecondary; return true;
                case "secondary-container": color = SecondaryContainer; return true;
                case "on-secondary-container": color = OnSecondaryContainer; return true;
                case "tertiary": color = Tertiary; return true;
                case "on-tertiary": color = OnTertiary; return true;
                case "tertiary-container": color = TertiaryContainer; return true;
                case "on-tertiary-container": color = OnTertiaryContainer; return true;
                case "surface": color = Surface; return true;
                case "surface-dim": color = SurfaceDim; return true;
                case "surface-bright": color = SurfaceBright; return true;
                case "surface-container-lowest": color = SurfaceContainerLowest; return true;
                case "surface-container-low": color = SurfaceContainerLow; return true;
                case "surface-container": color = SurfaceContainer; return true;
                case "surface-container-high": color = SurfaceContainerHigh; return true;
                case "surface-container-highest": color = SurfaceContainerHighest; return true;
                case "on-surface": color = OnSurface; return true;
                case "on-surface-variant": color = OnSurfaceVariant; return true;
                case "outline": color = Outline; return true;
                case "outline-variant": color = OutlineVariant; return true;
                case "error": color = Error; return true;
                case "on-error": color = OnError; return true;
                case "error-container": color = ErrorContainer; return true;
                case "on-error-container": color = OnErrorContainer; return true;
                case "scrim": color = Scrim; return true;
                case "inverse-surface": color = InverseSurface; return true;
                case "inverse-on-surface": color = InverseOnSurface; return true;
                case "inverse-primary": color = InversePrimary; return true;
                default: return false;
            }
        }

        public void SetToken(string name, Color color)
        {
            switch (NormalizeTokenName(name))
            {
                case "primary": Primary = color; break;
                case "on-primary": OnPrimary = color; break;
                case "primary-container": PrimaryContainer = color; break;
                case "on-primary-container": OnPrimaryContainer = color; break;
                case "secondary": Secondary = color; break;
                case "on-secondary": OnSecondary = color; break;
                case "secondary-container": SecondaryContainer = color; break;
                case "on-secondary-container": OnSecondaryContainer = color; break;
                case "tertiary": Tertiary = color; break;
                case "on-tertiary": OnTertiary = color; break;
                case "tertiary-container": TertiaryContainer = color; break;
                case "on-tertiary-container": OnTertiaryContainer = color; break;
                case "surface": Surface = color; break;
                case "surface-dim": SurfaceDim = color; break;
                case "surface-bright": SurfaceBright = color; break;
                case "surface-container-lowest": SurfaceContainerLowest = color; break;
                case "surface-container-low": SurfaceContainerLow = color; break;
                case "surface-container": SurfaceContainer = color; break;
                case "surface-container-high": SurfaceContainerHigh = color; break;
                case "surface-container-highest": SurfaceContainerHighest = color; break;
                case "on-surface": OnSurface = color; break;
                case "on-surface-variant": OnSurfaceVariant = color; break;
                case "outline": Outline = color; break;
                case "outline-variant": OutlineVariant = color; break;
                case "error": Error = color; break;
                case "on-error": OnError = color; break;
                case "error-container": ErrorContainer = color; break;
                case "on-error-container": OnErrorContainer = color; break;
                case "scrim": Scrim = color; break;
                case "inverse-surface": InverseSurface = color; break;
                case "inverse-on-surface": InverseOnSurface = color; break;
                case "inverse-primary": InversePrimary = color; break;
            }
        }

        private static string NormalizeTokenName(string name)
            => name.Trim().Replace("_", "-").ToLowerInvariant();

        /// <summary>
        /// Approximates Material 3 perceptual CIE L* tone (0..100) into an sRGB color
        /// so dark containers (T4/T6/T10/T12/T17/T22) match official Compose PaletteTokens.
        /// </summary>
        private static Color ToneFromLStar(float h, float s, float lStar)
        {
            float t = Mathf.Clamp(lStar, 0f, 100f);
            float y = t <= 8f ? t / 903.296f : Mathf.Pow((t + 16f) / 116f, 3f);
            float srgbL = y <= 0.0031308f ? 12.92f * y : 1.055f * Mathf.Pow(y, 1f / 2.4f) - 0.055f;
            return Tone(h, s, Mathf.Clamp01(srgbL));
        }

        /// <summary>Generates an sRGB color matching a target HSL hue/saturation/lightness tone.</summary>
        private static Color Tone(float h, float s, float l)
        {
            s = Mathf.Clamp01(s);
            l = Mathf.Clamp01(l);
            float c = (1f - Mathf.Abs(2f * l - 1f)) * s;
            float hp = (h % 1f + 1f) % 1f * 6f;
            float x = c * (1f - Mathf.Abs(hp % 2f - 1f));
            float r = 0f, g = 0f, b = 0f;
            if (hp < 1f) { r = c; g = x; }
            else if (hp < 2f) { r = x; g = c; }
            else if (hp < 3f) { g = c; b = x; }
            else if (hp < 4f) { g = x; b = c; }
            else if (hp < 5f) { r = x; b = c; }
            else { r = c; b = x; }
            float m = l - c * 0.5f;
            return new Color(Mathf.Clamp01(r + m), Mathf.Clamp01(g + m), Mathf.Clamp01(b + m), 1f);
        }

        private static Color HexColor(int rgb)
            => new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

        /// <summary>Blends an MD3 state-layer overlay (e.g. 0.08 hover, 0.12 pressed) over a base surface.</summary>
        public static Color ApplyStateLayer(Color baseColor, Color stateColor, float alpha)
            => Color.Lerp(baseColor, new Color(stateColor.r, stateColor.g, stateColor.b, 1f), Mathf.Clamp01(alpha));

        private static float Linearize(float c)
            => c <= 0.03928f ? c / 12.92f : Mathf.Pow((c + 0.055f) / 1.055f, 2.4f);

        /// <summary>WCAG relative luminance (0 = black, 1 = white).</summary>
        public static float RelativeLuminance(Color c)
            => 0.2126f * Linearize(c.r) + 0.7152f * Linearize(c.g) + 0.0722f * Linearize(c.b);

        /// <summary>WCAG contrast ratio between two colors (1..21).</summary>
        public static float ContrastRatio(Color a, Color b)
        {
            float la = RelativeLuminance(a);
            float lb = RelativeLuminance(b);
            return (Mathf.Max(la, lb) + 0.05f) / (Mathf.Min(la, lb) + 0.05f);
        }

        /// <summary>
        /// Keeps <paramref name="preferred"/> when it meets <paramref name="minRatio"/> against
        /// <paramref name="bg"/>; otherwise inverts lightness toward dark/light ink with a subtle Monet hue tint.
        /// </summary>
        public static Color EnsureContrast(Color bg, Color preferred, float hue, float tintSat = 0.08f, float minRatio = 4.5f)
        {
            if (ContrastRatio(bg, preferred) >= minRatio)
                return preferred;

            float lum = RelativeLuminance(bg);
            float sat = Mathf.Clamp(tintSat, 0f, 0.28f);
            Color lightInk = ToneFromLStar(hue, sat * 0.5f, 94f);
            Color darkInk = ToneFromLStar(hue, sat, 12f);
            return ContrastRatio(bg, lightInk) >= ContrastRatio(bg, darkInk) ? lightInk : darkInk;
        }
    }

    public readonly struct Md3Preset
    {
        public readonly string Id;
        public readonly string Name;
        public readonly string SeedHex;

        public Md3Preset(string id, string name, string seedHex)
        {
            Id = id;
            Name = name;
            SeedHex = seedHex;
        }
    }

    /// <summary>
    /// Global Material Design 3 / Material You theme state shared by IMGUI, UGUI, and UIToolkit renderers.
    /// Exposes CSS-like <c>var(--md-sys-*)</c> token resolution and live <see cref="ThemeChanged"/> notifications.
    /// </summary>
    public static class Md3Theme
    {
        public static readonly Md3Preset[] Presets =
        {
            new("lavender", "Lavender", "#6750A4"),
            new("sakura",   "Sakura",   "#D973A5"),
            new("ocean",    "Ocean",    "#006A6A"),
            new("sage",     "Sage",     "#386A20"),
            new("amber",    "Amber",    "#8B5000"),
            new("crimson",  "Crimson",  "#B3261E")
        };

        public static Md3ColorScheme Current { get; private set; } =
            Md3ColorScheme.FromSeed(ImlTheme.Hex(0x6750A4), dark: true);

        public static bool IsDark { get; private set; } = true;
        public static string SeedHex { get; private set; } = "#6750A4";
        public static float UiScale { get; private set; } = 1.0f;
        public static float CornerScale { get; private set; } = 1.0f;
        public static float AnimationSpeed { get; private set; } = 1.0f;

        /// <summary>Fired whenever theme mode, seed color, overrides, scale, or corner ratio changes.</summary>
        public static event Action? ThemeChanged;

        static Md3Theme()
        {
            SyncLegacyTheme();
        }

        public static void Apply(
            string themeMode,
            string seedColor,
            float uiScale = 1.0f,
            float cornerScale = 1.0f,
            float animationSpeed = 1.0f,
            IDictionary<string, string>? overrides = null)
        {
            bool dark = !string.Equals(themeMode, "light", StringComparison.OrdinalIgnoreCase);
            string hex = string.IsNullOrWhiteSpace(seedColor) ? "#6750A4" : seedColor.Trim();
            if (!hex.StartsWith("#", StringComparison.Ordinal)) hex = "#" + hex;
            if (!ColorUtility.TryParseHtmlString(hex, out var seed))
            {
                hex = "#6750A4";
                seed = ImlTheme.Hex(0x6750A4);
            }

            float clampedUi = Mathf.Clamp(uiScale, 0.75f, 1.5f);
            float clampedCorner = Mathf.Clamp(cornerScale, 0.0f, 1.5f);
            float clampedAnim = Mathf.Clamp(animationSpeed, 0.0f, 2.0f);
            string upperHex = hex.ToUpperInvariant();

            // Skip cache invalidation & rebuild broadcast when nothing changed.
            if (overrides == null
                && IsDark == dark
                && string.Equals(SeedHex, upperHex, StringComparison.Ordinal)
                && Mathf.Approximately(UiScale, clampedUi)
                && Mathf.Approximately(CornerScale, clampedCorner)
                && Mathf.Approximately(AnimationSpeed, clampedAnim))
            {
                return;
            }

            IsDark = dark;
            SeedHex = upperHex;
            UiScale = clampedUi;
            CornerScale = clampedCorner;
            AnimationSpeed = clampedAnim;
            Current = Md3ColorScheme.FromSeed(seed, dark, overrides);

            SyncLegacyTheme();
            GuiTextureFactory.ClearColoredCacheDeferred();
            ThemeChanged?.Invoke();
        }

        private static void SyncLegacyTheme()
        {
            var c = Current;
            ImlTheme.Window = c.Surface;
            ImlTheme.WindowAlt = c.SurfaceContainerLowest;
            ImlTheme.Backdrop = c.Scrim;
            ImlTheme.Surface = c.SurfaceContainer;
            ImlTheme.Control = c.SurfaceContainerHigh;
            ImlTheme.ControlBorder = c.OutlineVariant;
            ImlTheme.Accent = c.Primary;
            ImlTheme.AccentText = c.OnPrimary;
            ImlTheme.TextTitle = c.OnSurface;
            ImlTheme.TextSubtitle = c.OnSurface;
            ImlTheme.TextNormal = c.OnSurface;
            ImlTheme.TextMuted = c.OnSurfaceVariant;
            ImlTheme.Separator = c.OutlineVariant;
            ImlTheme.TextSize = 13;
            ImlTheme.SubtitleSize = 15;
            ImlTheme.TitleSize = 19;
            ImlTheme.ControlRadius = Mathf.RoundToInt(12f * CornerScale);
            ImlTheme.ContainerRadius = Mathf.RoundToInt(16f * CornerScale);
        }

        /// <summary>
        /// Resolves CSS-like <c>var(--md-sys-color-*)</c> and <c>var(--md-sys-shape-corner-*)</c>
        /// tokens against the active theme. Non-token strings are returned unchanged.
        /// </summary>
        public static string ResolveToken(string? value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            string trimmed = value!.Trim();
            if (!trimmed.StartsWith("var(--", StringComparison.Ordinal) || !trimmed.EndsWith(")", StringComparison.Ordinal))
                return value!;

            string token = trimmed.Substring(6, trimmed.Length - 7).Trim().ToLowerInvariant();
            // Optional fallback syntax: var(--token, #fallback)
            string? fallback = null;
            int comma = token.IndexOf(',');
            if (comma >= 0)
            {
                fallback = trimmed.Substring(6 + comma + 1, trimmed.Length - 7 - comma - 1).Trim();
                token = token.Substring(0, comma).Trim();
            }

            if (token.StartsWith("md-sys-color-", StringComparison.Ordinal))
            {
                string colorName = token.Substring("md-sys-color-".Length);
                if (Current.TryGetToken(colorName, out var col))
                    return ImlTheme.Html(col);
            }
            else if (token.StartsWith("md-sys-shape-corner-", StringComparison.Ordinal))
            {
                string shapeName = token.Substring("md-sys-shape-corner-".Length);
                float baseRadius = shapeName switch
                {
                    "none" => 0f,
                    "extra-small" => 4f,
                    "small" => 8f,
                    "medium" => 12f,
                    "large" => 16f,
                    "extra-large" => 28f,
                    "full" => 999f,
                    _ => -1f
                };
                if (baseRadius >= 0f)
                {
                    float scaled = shapeName == "full" ? baseRadius : Mathf.Round(baseRadius * CornerScale);
                    return ((int)scaled).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            return fallback ?? value!;
        }

        public static float ResolveShapeRadius(float baseRadius)
            => baseRadius >= 900f ? baseRadius : Mathf.Round(baseRadius * CornerScale);
    }
}
