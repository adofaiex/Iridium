using DG.Tweening;
using HarmonyLib;
using Iridium.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
    /// <summary>Kills the per-frame allocations in the gameplay hot paths (planet overlap, dead tween sequence, reflection filter invoke).</summary>
    public static class GameplayAllocationOptimizationPatches
    {
        // Each nested patch class carries its own [IriPatch]: annotating only the outer class makes the
        // Harmony container skip them and the whole group reports NotFound.

        private static Collider2D[] _overlapBuffer = new Collider2D[64];
        private static readonly Collider2D[] _emptyColliders = new Collider2D[0];

        /// <summary>Zero-allocation OverlapCircleAll: shared empty array when there is no hit, exact-size array otherwise, vanilla call on buffer overflow.</summary>
        public static Collider2D[] OverlapCircleAllTrimmed(Vector2 pos, float radius, int layerMask)
        {
            // 双保险：补丁应用状态下设置被外部改动时仍回退原版
            if (Main.Settings?.optimizer.optimizeGameplayAllocations != true)
                return Physics2D.OverlapCircleAll(pos, radius, layerMask);
            int count;
            try
            {
                // Unity returns exactly the buffer length when the result is truncated.
                // Grow and retry instead of treating that value as a complete result.
                while (true)
                {
                    count = Physics2D.OverlapCircleNonAlloc(pos, radius, _overlapBuffer, layerMask);
                    if (count < _overlapBuffer.Length) break;
                    if (_overlapBuffer.Length >= 1 << 20)
                        return Physics2D.OverlapCircleAll(pos, radius, layerMask);
                    Array.Resize(ref _overlapBuffer, _overlapBuffer.Length * 2);
                }
            }
            catch (Exception)
            {
                return Physics2D.OverlapCircleAll(pos, radius, layerMask);
            }
            if (count == 0) return _emptyColliders;
            var result = new Collider2D[count];
            Array.Copy(_overlapBuffer, result, count);
            return result;
        }

        [IriPatch(Path = "optimizer/gameplayAlloc", Pre = typeof(OptimizerSettings), Condition = "optimizeGameplayAllocations")]
        [HarmonyPatch(typeof(scrPlanet), "Update")]
        private static class PlanetOverlapAllocPatch
        {
            private static readonly MethodInfo? _vanillaOverlap = AccessTools.Method(
                typeof(Physics2D), nameof(Physics2D.OverlapCircleAll),
                new[] { typeof(Vector2), typeof(float), typeof(int) });
            private static readonly MethodInfo? _trimmedOverlap = AccessTools.Method(
                typeof(GameplayAllocationOptimizationPatches), nameof(OverlapCircleAllTrimmed));

            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                if (_vanillaOverlap == null || _trimmedOverlap == null)
                {
                    Main.Logger?.Error("[GameplayAlloc] OverlapCircleAll method not found, skipping transpile");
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
                else
                    Main.Logger?.Log($"[GameplayAlloc] replaced {replaced} OverlapCircleAll call(s) in scrPlanet.Update");
                return codes;
            }
        }

        /// <summary>pulse == None means vanilla creates the Sequence and immediately breaks without using it, so null is equivalent.</summary>
        public static Sequence? VolumeSequenceOrNull(scrFloor floor)
        {
            if (Main.Settings?.optimizer.optimizeGameplayAllocations != true)
                return DOTween.Sequence();
            return floor.specialColorPulse == TrackColorPulse.None ? null : DOTween.Sequence();
        }

        [IriPatch(Path = "optimizer/gameplayAlloc", Pre = typeof(OptimizerSettings), Condition = "optimizeGameplayAllocations")]
        [HarmonyPatch(typeof(scrFloor), "Update")]
        private static class FloorVolumeSequencePatch
        {
            private static readonly MethodInfo? _vanillaSequence = AccessTools.Method(
                typeof(DOTween), nameof(DOTween.Sequence), Type.EmptyTypes);
            private static readonly MethodInfo? _volumeSequence = AccessTools.Method(
                typeof(GameplayAllocationOptimizationPatches), nameof(VolumeSequenceOrNull));

            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                if (_vanillaSequence == null || _volumeSequence == null)
                {
                    Main.Logger?.Error("[GameplayAlloc] DOTween.Sequence method not found, skipping transpile");
                    return instructions;
                }
                var codes = instructions.ToList();
                for (int i = 0; i < codes.Count; i++)
                {
                    if (codes[i].operand is MethodInfo mi && mi.MethodSignatureEquals(_vanillaSequence))
                    {
                        // 静态调用改为实例调用：先压入 this，再调 helper
                        // 原调用指令原地改成调 helper，前面插入的 this 接住它的标签，跳到这里的路径才会先压参数
                        var loadFloor = new CodeInstruction(OpCodes.Ldarg_0);
                        loadFloor.labels.AddRange(codes[i].labels);
                        codes[i].labels.Clear();
                        codes[i].opcode = OpCodes.Call;
                        codes[i].operand = _volumeSequence;
                        codes.Insert(i, loadFloor);
                        Main.Logger?.Log("[GameplayAlloc] patched dead Volume Sequence allocation in scrFloor.Update");
                        return codes;
                    }
                }
                Main.Logger?.Error("[GameplayAlloc] DOTween.Sequence call site not found in scrFloor.Update");
                return codes;
            }
        }

        private static readonly Dictionary<MethodInfo, Action<object, RenderTexture, RenderTexture>?> _invokeCache
            = new Dictionary<MethodInfo, Action<object, RenderTexture, RenderTexture>?>();

        /// <summary>Delegate-cached stand-in for MethodInfo.Invoke; wrong signatures fall back to the reflective call.
        /// Returns object like the Invoke it replaces: the transpiler swaps only the call target, so the
        /// instruction that consumes Invoke's result (a pop in UpdateShader) stays and needs a value.</summary>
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

        [IriPatch(Path = "optimizer/gameplayAlloc", Pre = typeof(OptimizerSettings), Condition = "optimizeGameplayAllocations")]
        [HarmonyPatch(typeof(scrVisualDecoration), "UpdateShader")]
        private static class DecorationFilterInvokePatch
        {
            private static readonly MethodInfo? _fastInvoke = AccessTools.Method(
                typeof(GameplayAllocationOptimizationPatches), nameof(FastInvoke));

            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                // This method's IL differs between game versions, and inspecting an operand
                // whose type cannot be resolved throws. A throwing transpiler aborts the
                // whole patch ("Patching exception in method ..."), so any problem here must
                // degrade to "no optimisation" instead.
                try
                {
                    if (_fastInvoke == null)
                    {
                        Main.Logger?.Warning("[GameplayAlloc] FastInvoke missing, skipping transpile");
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
                        Main.Logger?.Log("[GameplayAlloc] no reflection Invoke in scrVisualDecoration.UpdateShader (this game version already avoids it)");
                    else
                        Main.Logger?.Log($"[GameplayAlloc] replaced {replaced} reflection Invoke call(s) in scrVisualDecoration.UpdateShader");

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
        /// <summary>参数类型逐一比较的签名匹配（重载区分用）。</summary>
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
