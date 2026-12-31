using System;
using System.Collections.Generic;
using UnityEngine;

namespace Iris.Iml
{
    public enum Md3Easing
    {
        Linear,
        Standard,
        Emphasized,
        EmphasizedDecelerate,
        EmphasizedAccelerate
    }

    /// <summary>
    /// Material Design 3 motion curves and reusable per-renderer transition state.
    /// Drives smooth switch thumb sliding/morphing, color crossfades, progress bars, and dialogs.
    /// </summary>
    public sealed class ImlMotionState
    {
        private struct FloatAnim
        {
            public float Current;
            public float Start;
            public float Target;
            public float Elapsed;
            public float Duration;
            public Md3Easing Easing;
            public bool Active;
        }

        private struct ColorAnim
        {
            public Color Current;
            public Color Start;
            public Color Target;
            public float Elapsed;
            public float Duration;
            public Md3Easing Easing;
            public bool Active;
        }

        private readonly Dictionary<string, FloatAnim> _floats = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ColorAnim> _colors = new(StringComparer.Ordinal);
        private readonly List<string> _floatKeys = new();
        private readonly List<string> _colorKeys = new();

        public bool HasActiveAnimations { get; private set; }

        public float AnimateFloat(string key, float target, float durationSec = 0.20f, Md3Easing easing = Md3Easing.Emphasized)
        {
            float speed = Md3Theme.AnimationSpeed;
            if (speed <= 0.01f || durationSec <= 0.001f)
            {
                _floats[key] = new FloatAnim { Current = target, Start = target, Target = target, Active = false };
                return target;
            }

            if (!_floats.TryGetValue(key, out var anim))
            {
                anim = new FloatAnim { Current = target, Start = target, Target = target, Active = false };
                _floats[key] = anim;
                return target;
            }

            if (Mathf.Abs(anim.Target - target) > 0.0005f)
            {
                anim.Start = anim.Current;
                anim.Target = target;
                anim.Elapsed = 0f;
                anim.Duration = durationSec / speed;
                anim.Easing = easing;
                anim.Active = true;
                _floats[key] = anim;
                HasActiveAnimations = true;
            }
            return anim.Current;
        }

        public Color AnimateColor(string key, Color target, float durationSec = 0.18f, Md3Easing easing = Md3Easing.Standard)
        {
            float speed = Md3Theme.AnimationSpeed;
            if (speed <= 0.01f || durationSec <= 0.001f)
            {
                _colors[key] = new ColorAnim { Current = target, Start = target, Target = target, Active = false };
                return target;
            }

            if (!_colors.TryGetValue(key, out var anim))
            {
                anim = new ColorAnim { Current = target, Start = target, Target = target, Active = false };
                _colors[key] = anim;
                return target;
            }

            if (!Approximately(anim.Target, target))
            {
                anim.Start = anim.Current;
                anim.Target = target;
                anim.Elapsed = 0f;
                anim.Duration = durationSec / speed;
                anim.Easing = easing;
                anim.Active = true;
                _colors[key] = anim;
                HasActiveAnimations = true;
            }
            return anim.Current;
        }

        public bool Tick(float dt)
        {
            if (dt <= 0f) return HasActiveAnimations;
            bool anyActive = false;

            if (_floats.Count > 0)
            {
                _floatKeys.Clear();
                foreach (var k in _floats.Keys) _floatKeys.Add(k);
                for (int i = 0; i < _floatKeys.Count; i++)
                {
                    var key = _floatKeys[i];
                    var a = _floats[key];
                    if (!a.Active) continue;
                    a.Elapsed += dt;
                    if (a.Elapsed >= a.Duration)
                    {
                        a.Current = a.Target;
                        a.Active = false;
                    }
                    else
                    {
                        float t = Evaluate(a.Easing, a.Elapsed / a.Duration);
                        a.Current = Mathf.LerpUnclamped(a.Start, a.Target, t);
                        anyActive = true;
                    }
                    _floats[key] = a;
                }
            }

            if (_colors.Count > 0)
            {
                _colorKeys.Clear();
                foreach (var k in _colors.Keys) _colorKeys.Add(k);
                for (int i = 0; i < _colorKeys.Count; i++)
                {
                    var key = _colorKeys[i];
                    var a = _colors[key];
                    if (!a.Active) continue;
                    a.Elapsed += dt;
                    if (a.Elapsed >= a.Duration)
                    {
                        a.Current = a.Target;
                        a.Active = false;
                    }
                    else
                    {
                        float t = Evaluate(a.Easing, a.Elapsed / a.Duration);
                        a.Current = Color.LerpUnclamped(a.Start, a.Target, t);
                        anyActive = true;
                    }
                    _colors[key] = a;
                }
            }

            HasActiveAnimations = anyActive;
            return anyActive;
        }

        public void Clear()
        {
            _floats.Clear();
            _colors.Clear();
            _floatKeys.Clear();
            _colorKeys.Clear();
            HasActiveAnimations = false;
        }

        public static float Evaluate(Md3Easing easing, float t)
        {
            t = Mathf.Clamp01(t);
            return easing switch
            {
                Md3Easing.Linear => t,
                // MD3 Standard: cubic-bezier(0.2, 0.0, 0.0, 1.0)
                Md3Easing.Standard => CubicBezier(t, 0.2f, 0.0f, 0.0f, 1.0f),
                // MD3 Emphasized: smooth spring-like settle cubic-bezier(0.2, 0.0, 0.0, 1.0) -> crisp
                Md3Easing.Emphasized => CubicBezier(t, 0.05f, 0.7f, 0.1f, 1.0f),
                // MD3 Emphasized Decelerate: cubic-bezier(0.05, 0.7, 0.1, 1.0)
                Md3Easing.EmphasizedDecelerate => CubicBezier(t, 0.05f, 0.7f, 0.1f, 1.0f),
                // MD3 Emphasized Accelerate: cubic-bezier(0.3, 0.0, 0.8, 0.15)
                Md3Easing.EmphasizedAccelerate => CubicBezier(t, 0.3f, 0.0f, 0.8f, 0.15f),
                _ => t
            };
        }

        /// <summary>Solves 1D cubic bezier X(u) = t with 6 Newton-Raphson iterations and returns Y(u).</summary>
        private static float CubicBezier(float t, float x1, float y1, float x2, float y2)
        {
            float u = t;
            for (int i = 0; i < 6; i++)
            {
                float x = SampleCurve(u, x1, x2) - t;
                float dx = SampleCurveDerivative(u, x1, x2);
                if (Mathf.Abs(x) < 1e-4f || Mathf.Abs(dx) < 1e-5f) break;
                u = Mathf.Clamp01(u - x / dx);
            }
            return SampleCurve(u, y1, y2);
        }

        private static float SampleCurve(float u, float p1, float p2)
        {
            float inv = 1f - u;
            return 3f * inv * inv * u * p1 + 3f * inv * u * u * p2 + u * u * u;
        }

        private static float SampleCurveDerivative(float u, float p1, float p2)
        {
            float inv = 1f - u;
            return 3f * inv * inv * p1 + 6f * inv * u * (p2 - p1) + 3f * u * u * (1f - p2);
        }

        private static bool Approximately(Color a, Color b)
            => Mathf.Abs(a.r - b.r) < 0.004f
            && Mathf.Abs(a.g - b.g) < 0.004f
            && Mathf.Abs(a.b - b.b) < 0.004f
            && Mathf.Abs(a.a - b.a) < 0.004f;
    }
}
