using DG.Tweening;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Iridium.Patches
{
    /// <summary>
/// Cuts per-frame allocations on the gameplay hot path: OverlapCircleAll in
/// scrPlanet.Update becomes NonAlloc, and the filter's OnRenderImage reflection
/// call becomes a cached compiled delegate.
/// </summary>
    public static class GameplayAllocationOptimizationPatches
    {
        // scrPlanet.Update: non-alloc hitbox overlap

        private static readonly Collider2D[] _overlapBuffer = new Collider2D[64];
        private static readonly Collider2D[] _emptyColliders = new Collider2D[0];

        public static Collider2D[] OverlapCircleAllTrimmed(Vector2 pos, float radius)
        {
            if (Main.Settings?.optimizer.optimizeGameplayAllocations != true)
                return Physics2D.OverlapCircleAll(pos, radius);
            int count;
            try
            {
                count = Physics2D.OverlapCircleNonAlloc(pos, radius, _overlapBuffer);
            }
            catch (Exception)
            {
                return Physics2D.OverlapCircleAll(pos, radius);
            }
            if (count == 0) return _emptyColliders;
            // NonAlloc APIs cap the reported count at the supplied buffer size, so
            // equality means the result may be truncated. Preserve vanilla hit
            // ordering and completeness instead of silently dropping colliders.
            if (count >= _overlapBuffer.Length)
                return Physics2D.OverlapCircleAll(pos, radius);
            var result = new Collider2D[count];
            Array.Copy(_overlapBuffer, result, count);
            return result;
        }

        [HarmonyPatch(typeof(scrPlanet), "Update")]
        public static class PlanetOverlapAllocPatch
        {
            private static readonly MethodInfo? _vanillaOverlap = AccessTools.Method(
                typeof(Physics2D), nameof(Physics2D.OverlapCircleAll),
                new[] { typeof(Vector2), typeof(float) });
            private static readonly MethodInfo? _trimmedOverlap = AccessTools.Method(
                typeof(GameplayAllocationOptimizationPatches), nameof(OverlapCircleAllTrimmed));

            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                if (_vanillaOverlap == null || _trimmedOverlap == null)
                {
                    Main.Logger?.Error("[GameplayAlloc] OverlapCircleAll overload not found, skipping");
                    return instructions;
                }
                var replaced = 0;
                var codes = instructions.ToList();
                for (int i = 0; i < codes.Count; i++)
                {
                    if (codes[i].operand is MethodInfo mi && mi.MethodSignatureEquals(_vanillaOverlap))
                    {
                        codes[i].operand = _trimmedOverlap;
                        replaced++;
                    }
                }
                if (replaced == 0)
                    Main.Logger?.Error("[GameplayAlloc] OverlapCircleAll call site not found in scrPlanet.Update");
                return codes;
            }
        }

        // scrVisualDecoration.UpdateShader: reflection-free invoke

        private static readonly Dictionary<MethodInfo, Action<object, RenderTexture, RenderTexture>?> _invokeCache
            = new Dictionary<MethodInfo, Action<object, RenderTexture, RenderTexture>?>();

        // Returns object like the Invoke it replaces: the transpiler swaps only the call target, so the
        // instruction that consumes Invoke's result (a pop in UpdateShader) stays and needs a value.
        public static object? FastInvoke(MethodInfo? mi, object target, object[] args)
        {
            if (mi == null) return null;
            if (Main.Settings?.optimizer.optimizeGameplayAllocations != true
                || args == null || args.Length != 2
                || !(args[0] is RenderTexture) || !(args[1] is RenderTexture))
            {
                return mi.Invoke(target, args);
            }
            if (!_invokeCache.TryGetValue(mi, out var dlg))
            {
                try
                {
                    dlg = FastDelegate.Open<Action<object, RenderTexture, RenderTexture>>(mi);
                }
                catch (Exception)
                {
                    dlg = null;
                }
                _invokeCache[mi] = dlg;
            }
            if (dlg == null)
                return mi.Invoke(target, args);
            dlg(target, (RenderTexture)args[0], (RenderTexture)args[1]);
            return null; // OnRenderImage returns void, so Invoke would have returned null too
        }

        [HarmonyPatch(typeof(scrVisualDecoration), "UpdateShader")]
        public static class DecorationFilterInvokePatch
        {
            private static readonly MethodInfo? _fastInvoke = AccessTools.Method(
                typeof(GameplayAllocationOptimizationPatches), nameof(FastInvoke));

            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                // A throwing transpiler aborts the whole patch, so every failure (different
                // IL, unresolvable operand types) degrades to "no optimisation" instead.
                try
                {
                    if (_fastInvoke == null)
                    {
                        Main.Logger?.Warning("[GameplayAlloc] FastInvoke missing, skipping");
                        return instructions;
                    }

                    var codes = instructions.ToList();
                    int replaced = 0;
                    foreach (var code in codes)
                    {
                        if (code.operand is not MethodInfo mi) continue;
                        if (!IsReflectionInvoke(mi)) continue;

                        // FastInvoke is static: a callvirt against it is invalid IL, so the opcode changes with the operand
                        code.opcode = OpCodes.Call;
                        code.operand = _fastInvoke;
                        replaced++;
                    }

                    if (replaced == 0)
                        Main.Logger?.Log("[GameplayAlloc] no reflection Invoke in UpdateShader (already avoided by this game version)");
                    else
                        Main.Logger?.Log($"[GameplayAlloc] replaced {replaced} reflection Invoke call(s) in UpdateShader");

                    return codes;
                }
                catch (Exception ex)
                {
                    Main.Logger?.Warning($"[GameplayAlloc] UpdateShader transpile skipped: {ex.Message}");
                    return instructions;
                }
            }

            /// <summary>MethodInfo/MethodBase.Invoke(object, object[]) — matched without touching
            /// <see cref="MemberInfo.DeclaringType"/>, which may be unresolvable at patch time.</summary>
            private static bool IsReflectionInvoke(MethodInfo method)
            {
                try
                {
                    if (method.Name != nameof(MethodInfo.Invoke)) return false;
                    var parameters = method.GetParameters();
                    return parameters.Length == 2
                        && parameters[0].ParameterType == typeof(object)
                        && parameters[1].ParameterType == typeof(object[]);
                }
                catch
                {
                    return false;
                }
            }
        }
    }

    internal static class MethodInfoSignatureExtensions
    {
        public static bool MethodSignatureEquals(this MethodInfo a, MethodInfo b)
        {
            // Operand comparison can throw when a referenced type is not resolvable on the
            // current game build; treat that as "no match" so the patch keeps working.
            try
            {
                if (a.DeclaringType != b.DeclaringType || a.Name != b.Name) return false;
                var pa = a.GetParameters();
                var pb = b.GetParameters();
                if (pa.Length != pb.Length) return false;
                for (int i = 0; i < pa.Length; i++)
                    if (pa[i].ParameterType != pb[i].ParameterType) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
