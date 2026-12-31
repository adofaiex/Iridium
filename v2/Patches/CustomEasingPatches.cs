using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Iridium.Core;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace Iridium.Patches
{
    /// <summary>
/// When enableCustomEasingEngine is on, MoveTrack/RecolorTrack/MoveDecoration StartEffect
/// use CustomEasingEngine instead of DOTween. Mutually exclusive with the
/// optimizeMoveTrack / optimizeRecolorTrack / optimizeMoveDecorations patches.
/// </summary>
    public static class CustomEasingPatches
    {
        private static int _checkpointPreparationDepth;

        // Only WaitForStartCo explicitly pauses the tweens collected while
        // scrubbing. Editor preview uses Goto(andPlay: true) and keeps moving.
        [HarmonyPatch(typeof(scrController), nameof(scrController.WaitForStartCo))]
        public static class CheckpointPreparationPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ref IEnumerator __result)
                => __result = TrackPreparation(__result);

            private static IEnumerator TrackPreparation(IEnumerator routine)
            {
                try
                {
                    while (true)
                    {
                        bool moved;
                        _checkpointPreparationDepth++;
                        try { moved = routine.MoveNext(); }
                        finally { _checkpointPreparationDepth--; }
                        if (!moved) yield break;
                        yield return routine.Current;
                    }
                }
                finally { (routine as System.IDisposable)?.Dispose(); }
            }
        }

        [HarmonyPatch(typeof(ffxPlusBase), nameof(ffxPlusBase.ScrubToTime))]
        public static class ScrubPatch
        {
            private static readonly TweenType[] FloorChannels = {
                TweenType.PositionX, TweenType.PositionY, TweenType.Rotation, TweenType.ScaleX, TweenType.ScaleY, TweenType.Glow
            };
            private static readonly TweenType[] DecorationChannels = {
                TweenType.PositionX, TweenType.PositionY, TweenType.ParallaxOffsetX, TweenType.ParallaxOffsetY,
                TweenType.PivotX, TweenType.PivotY, TweenType.Rotation, TweenType.ScaleX, TweenType.ScaleY,
                TweenType.Color, TweenType.Opacity, TweenType.Parallax
            };

            [HarmonyPostfix]
            public static void Postfix(ffxPlusBase __instance, float t)
            {
                if (!__instance.triggered || t < __instance.startTime) return;
                double end = __instance.startTime + __instance.duration;
                float elapsed = (float)(t - __instance.startTime);
                bool complete = t >= end || Mathf.Approximately(t, (float)end);
                bool wait = !complete && !Mathf.Approximately(elapsed, 0f)
                    && _checkpointPreparationDepth > 0 && GCS.checkpointNum != 0;

                // Match the game's eventTweens getters. Reused editor hosts can address
                // different objects on every call; older channels on the same target count.
                if (__instance is ffxMoveFloorPlus move)
                {
                    var floors = ADOBase.lm.listFloors;
                    for (int i = move.start; i <= move.end; i += 1 + move.gapLength)
                        foreach (var channel in FloorChannels)
                            CustomEasingEngine.ScrubChannel(floors[i], (int)channel, elapsed, complete, wait);
                }
                else if (__instance is ffxMoveDecorationsPlus deco)
                {
                    foreach (string tag in deco.targetTags)
                        if (deco.decManager.taggedDecorations.TryGetValue(tag, out var targets))
                            foreach (var target in targets)
                                foreach (var channel in DecorationChannels)
                                    CustomEasingEngine.ScrubChannel(target, (int)channel, elapsed, complete, wait);
                }
                else if (__instance is ffxRecolorFloorPlus recolor)
                {
                    // Recolor's getter includes the full range, even gap tiles. Color stays in DOTween.
                    var floors = ADOBase.lm.listFloors;
                    for (int i = recolor.start; i <= recolor.end; i++)
                        CustomEasingEngine.ScrubChannel(floors[i], (int)TweenType.Glow, elapsed, complete, wait);
                }
            }
        }

        [HarmonyPatch(typeof(scrController), "PlayerControl_Enter")]
        public static class ResumePatch
        {
            [HarmonyPostfix]
            public static void Postfix() => CustomEasingEngine.ResumeAfterCheckpoint();
        }

        [HarmonyPatch]
        public static class ClearScenePatch
        {
            [HarmonyTargetMethods]
            public static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(scnGame), nameof(scnGame.ResetScene));
                yield return AccessTools.Method(typeof(scnGame), "OnDestroy");
                yield return AccessTools.Method(typeof(scrVfxPlus), nameof(scrVfxPlus.Reset));
            }

            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            public static void Prefix() => CustomEasingEngine.ClearAll();
        }

        private static void Complete(object target, Dictionary<TweenType, Tween> tweens, TweenType type)
        {
            if (tweens.TryGetValue(type, out var old))
            {
                tweens.Remove(type);
                old?.Kill(true);
            }
            CustomEasingEngine.CompleteChannel(target, (int)type);
        }

        [HarmonyPatch(typeof(ffxMoveFloorPlus), "StartEffect")]
        public static class MoveFloorPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(ffxMoveFloorPlus __instance)
            {
                if (!Main.Settings.optimizer.enableCustomEasingEngine)
                    return true; // 未启用，走原逻辑

                __instance.AdjustDurationForHardbake();

                if (__instance.end < __instance.start)
                {
                    int tmp = __instance.end;
                    __instance.end = __instance.start;
                    __instance.start = tmp;
                }

                Vector3 targetPosV3 = new Vector3(__instance.targetPos.x, __instance.targetPos.y, 0f);
                Vector3 targetRotVec = new Vector3(0f, 0f, __instance.targetRot);
                Vector3 targetScaleVec = new Vector3(__instance.targetScaleV2.x, __instance.targetScaleV2.y, 1f);

                List<scrFloor> listFloors = ADOBase.lm.listFloors;

                for (int i = __instance.start; i <= __instance.end; i += 1 + __instance.gapLength)
                    TweenFloor(listFloors[i]);

                return false; // 跳过原始方法

                void TweenFloor(scrFloor target)
                {
                    Transform tform = ((Component)target).transform;
                    Dictionary<TweenType, Tween> moveTweens = target.moveTweens;
                    Vector3 posTarget = target.startPos + targetPosV3;
                    float rotZ = (target.startRot + targetRotVec).z;
                    float dur = __instance.duration;
                    Ease ease = __instance.ease;

                    if (__instance.positionUsed && !float.IsNaN(posTarget.x))
                    {
                        Complete(target, moveTweens, TweenType.PositionX);
                        if (!Mathf.Approximately(tform.position.x, posTarget.x))
                        {
                            float startX = tform.position.x;
                            CustomEasingEngine.ToFrom(startX, x => tform.MoveX(x), posTarget.x, dur, ease,
                                owner: target, channel: (int)TweenType.PositionX);
                        }
                    }

                    if (__instance.positionUsed && !float.IsNaN(posTarget.y))
                    {
                        Complete(target, moveTweens, TweenType.PositionY);
                        if (!Mathf.Approximately(tform.position.y, posTarget.y))
                        {
                            float startY = tform.position.y;
                            CustomEasingEngine.ToFrom(startY, y => tform.MoveY(y), posTarget.y, dur, ease,
                                owner: target, channel: (int)TweenType.PositionY);
                        }
                    }

                    // 每帧同步 tweenRot → transform（同原始 DOTween OnUpdate）
                    if (__instance.rotationUsed)
                    {
                        Complete(target, moveTweens, TweenType.Rotation);
                        if (!Mathf.Approximately(tform.eulerAngles.z, rotZ))
                        {
                            float startRot = target.tweenRot.z;
                            CustomEasingEngine.ToFrom(startRot,
                                r => { target.tweenRot.z = r; tform.eulerAngles = target.tweenRot; },
                                rotZ, dur, ease, owner: target, channel: (int)TweenType.Rotation);
                        }
                    }

                    // 只改 X 轴，Y/Z 从 localScale 实时读取（同原始 AxisConstraint.X）
                    if (__instance.scaleUsed && !float.IsNaN(targetScaleVec.x))
                    {
                        Complete(target, moveTweens, TweenType.ScaleX);
                        float sx = tform.localScale.x;
                        if (!Mathf.Approximately(sx, targetScaleVec.x))
                        {
                            CustomEasingEngine.ToFrom(sx,
                                x => tform.localScale = new Vector3(x, tform.localScale.y, tform.localScale.z),
                                targetScaleVec.x, dur, ease, owner: target, channel: (int)TweenType.ScaleX);
                        }
                    }

                    // 只改 Y 轴
                    if (__instance.scaleUsed && !float.IsNaN(targetScaleVec.y))
                    {
                        Complete(target, moveTweens, TweenType.ScaleY);
                        float sy = tform.localScale.y;
                        if (!Mathf.Approximately(sy, targetScaleVec.y))
                        {
                            CustomEasingEngine.ToFrom(sy,
                                y => tform.localScale = new Vector3(tform.localScale.x, y, tform.localScale.z),
                                targetScaleVec.y, dur, ease, owner: target, channel: (int)TweenType.ScaleY);
                        }
                    }

                    if (__instance.opacityUsed)
                    {
                        Complete(target, moveTweens, TweenType.Opacity);
                        if (!Mathf.Approximately(target.opacity, __instance.targetOpacity))
                        {
                            var opacityTween = target.TweenOpacity(__instance.targetOpacity, dur, ease);
                            if (opacityTween != null)
                                moveTweens[TweenType.Opacity] = opacityTween;
                        }
                    }
                }
            }
        }

        // RecolorTrack

        [HarmonyPatch(typeof(ffxRecolorFloorPlus), "StartEffect")]
        public static class RecolorFloorPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(ffxRecolorFloorPlus __instance)
            {
                if (!Main.Settings.optimizer.enableCustomEasingEngine)
                    return true;

                __instance.AdjustDurationForHardbake();

                if (__instance.end < __instance.start)
                {
                    int tmp = __instance.end;
                    __instance.end = __instance.start;
                    __instance.start = tmp;
                }

                for (int i = __instance.start; i <= __instance.end; i += 1 + __instance.gapLength)
                {
                    scrFloor target = ADOBase.lm.listFloors[i];
                    ((Behaviour)__instance).enabled = false;
                    target.styleNum = (int)__instance.style;
                    target.UpdateAngle(false);
                    target.SetTrackStyle(__instance.style);

                    Complete(target, target.moveTweens, TweenType.Color);
                    Complete(target, target.moveTweens, TweenType.Glow);

                    // ColorFloor 含脉冲动画等复杂逻辑，保持原样
                    target.ColorFloor(__instance.colorType, __instance.color1, __instance.color2,
                        __instance.colorAnimDuration / __instance.cond.song.pitch,
                        __instance.pulseType, __instance.pulseLength, __instance.start,
                        __instance.duration, __instance.ease);

                    // 只替换 glowMultiplier 的 DOTween tween
                    float startGlow = target.glowMultiplier;
                    CustomEasingEngine.ToFrom(startGlow, x => target.glowMultiplier = x,
                        __instance.glowMult, __instance.duration, __instance.ease,
                        owner: target, channel: (int)TweenType.Glow);
                }

                return false;
            }
        }

        // MoveDecoration

        [HarmonyPatch(typeof(ffxMoveDecorationsPlus), "StartEffect")]
        public static class MoveDecorationPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(ffxMoveDecorationsPlus __instance)
            {
                if (!Main.Settings.optimizer.enableCustomEasingEngine)
                    return true;

                // 低画质官方关卡跳过（与原逻辑一致）
                if (ADOBase.controller.visualQuality == VisualQuality.Low
                    && ADOBase.isOfficialLevel && !ADOBase.levelIsMikoSkip)
                    return false;

                if (!float.IsNaN(__instance.targetScale))
                    __instance.targetScaleV2 = new Vector2(__instance.targetScale, __instance.targetScale);

                __instance.AdjustDurationForHardbake();
                float dur = __instance.duration;
                Ease ease = __instance.ease;

                // 2.9.8 兼容：按 targetTags 从 taggedDecorations 取装饰物
                var processed = __instance.targetTags.Count > 1 ? new HashSet<scrDecoration>() : null;
                foreach (string tag in __instance.targetTags)
                {
                    if (!__instance.decManager.taggedDecorations.TryGetValue(tag, out var taggedList))
                        continue;
                    foreach (scrDecoration dec in taggedList)
                    {
                    if (dec == null || (processed != null && !processed.Add(dec))) continue;
                    // visible/depth 等是直接写入、不留 tween，登记供 ResetDecorations 判脏
                    DecorationResetPatch.MarkTouched(dec);

                    Dictionary<TweenType, Tween> tweens = dec.eventTweens;

                    if ((bool)ADOBase.customLevel && __instance.movementTypeUsed
                        && __instance.movementType != DecPlacementType.LastPosition)
                        dec.SetPlacementType(__instance.movementType);

                    Vector2 endScale = new Vector2(__instance.targetScaleV2.x, __instance.targetScaleV2.y);

                    if (!__instance.forceDontTweenMovement)
                    {
                        // Position
                        if (__instance.positionUsed)
                        {
                            Vector2 startPos = (__instance.movementType == DecPlacementType.LastPosition)
                                ? dec.pivotPosVec : dec.startPos;

                            if (!float.IsNaN(__instance.targetPos.x))
                            {
                                Complete(dec, tweens, TweenType.PositionX);
                                float tx = startPos.x + __instance.targetPos.x;
                                float sx = dec.pivotPosVec.x;
                                CustomEasingEngine.ToFrom(sx, x => dec.SetPositionX(x, dec.pivotOffsetVec),
                                    tx, dur, ease, owner: dec, channel: (int)TweenType.PositionX);
                            }

                            if (!float.IsNaN(__instance.targetPos.y))
                            {
                                Complete(dec, tweens, TweenType.PositionY);
                                float ty = startPos.y + __instance.targetPos.y;
                                float sy = dec.pivotPosVec.y;
                                CustomEasingEngine.ToFrom(sy, y => dec.SetPositionY(y, dec.pivotOffsetVec),
                                    ty, dur, ease, owner: dec, channel: (int)TweenType.PositionY);
                            }
                        }

                        // Parallax Offset
                        if (__instance.parallaxOffsetUsed)
                        {
                            if (!float.IsNaN(__instance.targetParallaxOffset.x))
                            {
                                Complete(dec, tweens, TweenType.ParallaxOffsetX);
                                float sx = dec.parallaxOffset.x;
                                CustomEasingEngine.ToFrom(sx, x => dec.SetParallaxOffsetX(x),
                                    __instance.targetParallaxOffset.x, dur, ease, owner: dec, channel: (int)TweenType.ParallaxOffsetX);
                            }

                            if (!float.IsNaN(__instance.targetParallaxOffset.y))
                            {
                                Complete(dec, tweens, TweenType.ParallaxOffsetY);
                                float sy = dec.parallaxOffset.y;
                                CustomEasingEngine.ToFrom(sy, y => dec.SetParallaxOffsetY(y),
                                    __instance.targetParallaxOffset.y, dur, ease, owner: dec, channel: (int)TweenType.ParallaxOffsetY);
                            }
                        }

                        // Pivot
                        if (__instance.pivotUsed)
                        {
                            if (!float.IsNaN(__instance.targetPivot.x))
                            {
                                Complete(dec, tweens, TweenType.PivotX);
                                float sx = dec.pivotOffsetVec.x;
                                CustomEasingEngine.ToFrom(sx, x => dec.SetPivotX(x),
                                    __instance.targetPivot.x, dur, ease, owner: dec, channel: (int)TweenType.PivotX);
                            }

                            if (!float.IsNaN(__instance.targetPivot.y))
                            {
                                Complete(dec, tweens, TweenType.PivotY);
                                float sy = dec.pivotOffsetVec.y;
                                CustomEasingEngine.ToFrom(sy, y => dec.SetPivotY(y),
                                    __instance.targetPivot.y, dur, ease, owner: dec, channel: (int)TweenType.PivotY);
                            }
                        }

                        // 每帧调 SetRotation 同步到 transform
                        if (__instance.rotationUsed)
                        {
                            Complete(dec, tweens, TweenType.Rotation);
                            float sr = dec.rotAngle;
                            CustomEasingEngine.ToFrom(sr, r => dec.SetRotation(r),
                                __instance.targetRot, dur, ease, owner: dec, channel: (int)TweenType.Rotation);
                        }

                    // Scale：逐轴 float tween，每个回调从 dec.scaleVec 读另一轴当前值，
                    // 避免 X/Y 两条独立 tween 互相覆盖
                    if (__instance.scaleUsed)
                    {
                        if (!float.IsNaN(endScale.x))
                        {
                            Complete(dec, tweens, TweenType.ScaleX);
                            float sx = dec.scaleVec.x;
                            CustomEasingEngine.ToFrom(sx,
                                x => dec.SetScale(new Vector2(x, dec.scaleVec.y)),
                                endScale.x, dur, ease, owner: dec, channel: (int)TweenType.ScaleX);
                        }

                        if (!float.IsNaN(endScale.y))
                        {
                            Complete(dec, tweens, TweenType.ScaleY);
                            float sy = dec.scaleVec.y;
                            CustomEasingEngine.ToFrom(sy,
                                y => dec.SetScale(new Vector2(dec.scaleVec.x, y)),
                                endScale.y, dur, ease, owner: dec, channel: (int)TweenType.ScaleY);
                        }
                    }
                    }

                    // Color
                    if (__instance.colorUsed)
                    {
                        Complete(dec, tweens, TweenType.Color);
                        CustomEasingEngine.ToColor(
                            () => dec.color, c => dec.SetColor(c),
                            __instance.targetColor, dur, ease,
                            owner: dec, channel: (int)TweenType.Color);
                    }

                    // Opacity
                    if (__instance.opacityUsed)
                    {
                        Complete(dec, tweens, TweenType.Opacity);
                        float so = dec.opacity;
                        CustomEasingEngine.ToFrom(so, a => dec.SetOpacity(a),
                            __instance.targetOpacity, dur, ease,
                            owner: dec, channel: (int)TweenType.Opacity);
                    }

                    // Parallax：原版 DOTween.To 插的是整个 Vector2，x/y 各自独立
                    if (__instance.parallaxUsed)
                    {
                        Complete(dec, tweens, TweenType.Parallax);
                        Vector2 sp = dec.parallax.multiplier;
                        Vector2 tp = __instance.targetParallax / 100f;
                        CustomEasingEngine.ToVector3(
                            () => new Vector3(sp.x, sp.y, 0),
                            v => dec.parallax.multiplier = new Vector2(v.x, v.y),
                            new Vector3(tp.x, tp.y, 0), dur, ease, owner: dec, channel: (int)TweenType.Parallax);
                    }

                    // 非动画属性直接设置
                    if (__instance.visibleUsed)
                        dec.SetVisible(__instance.visible && !dec.forceHide);
                    if (__instance.depthUsed)
                        dec.SetDepth(__instance.targetDepth);
                    if (dec is scrParticleDecoration particle && __instance.imageFilenameUsed)
                    {
                        bool hasImg = !string.IsNullOrEmpty(__instance.targetImageFilename);
                        var sprites = scrDecorationManager.instance.imageHolder.customSprites;
                        TextureManager.CustomSprite? cs = null;
                        if (hasImg)
                            sprites.TryGetValue(__instance.targetImageFilename, out cs);
                        particle.SetSprite(cs);
                    }
                    if (dec is scrVisualDecoration visual)
                    {
                        if (__instance.imageFilenameUsed)
                        {
                            var sprites = scrDecorationManager.instance.imageHolder.customSprites;
                            sprites.TryGetValue(__instance.targetImageFilename ?? string.Empty, out var sprite);
                            visual.SetSprite(sprite, TextureManager.ImageOptions.None);
                        }
                        if (__instance.maskingTypeUsed) visual.SetMaskingType(__instance.targetMaskingType);
                        if (__instance.maskingTargetUsed) visual.SetMaskingTarget(__instance.targetmaskingTarget);
                        if (__instance.useMaskingDepthUsed) visual.SetMaskingDepth(__instance.targetUseMaskingDepth);
                        if (__instance.maskingFrontDepthUsed || __instance.maskingBackDepthUsed)
                            visual.SetMaskingDepth(__instance.maskingFrontDepthUsed ? __instance.targetMaskingFrontDepth : (int?)null,
                                __instance.maskingBackDepthUsed ? __instance.targetMaskingBackDepth : (int?)null);
                    }
                    } // end foreach dec
                } // end foreach tag

                return false;
            }
        }
    }
}
