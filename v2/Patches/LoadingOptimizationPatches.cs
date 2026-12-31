using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using ADOFAI;
using DG.Tweening;
using Iridium.UI;

namespace Iridium.Patches
{
    public static class LoadingOptimizationPatches
    {
        #region Shared State

        // Tween 对象池
        private static readonly Stack<Tween> _tweenPool = new(100);
        private static readonly object _tweenPoolLock = new();

        // 装饰物批处理状态
        private static bool _isBatchCreating = false;

        // 事件预处理缓存
        private static Dictionary<int, List<LevelEvent>>? _floorEventsCache = null;

        #endregion

        #region Event Processing Optimization

        [HarmonyPatch(typeof(scnGame), "ApplyEventsToFloors",
            typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>))]
        public static class EventPreprocessingPatch
        {
            [HarmonyPrefix]
            public static void Prefix(List<scrFloor> floors, List<LevelEvent> events)
            {
                DecorationLoad.Current?.BeginApplyingEvents(floors);
                if (!Main.Settings.optimizer.cacheFloorEvents) return;

                try
                {
                    _floorEventsCache = new Dictionary<int, List<LevelEvent>>(floors.Count);

                    foreach (var evt in events)
                    {
                        int floorIndex = evt.floor;
                        if (floorIndex < 0 || floorIndex >= floors.Count) continue;

                        if (!_floorEventsCache.TryGetValue(floorIndex, out var list))
                        {
                            list = new List<LevelEvent>();
                            _floorEventsCache[floorIndex] = list;
                        }

                        list.Add(evt);
                    }

                    Main.Logger?.Log($"[LoadingOptimization] Cached events for {_floorEventsCache.Count} floors");
                }
                catch (Exception e)
                {
                    Main.Logger?.Error($"[LoadingOptimization] Event preprocessing failed: {e}");
                    _floorEventsCache = null;
                }
            }

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (!Main.Settings.optimizer.cacheFloorEvents) return;

                _floorEventsCache = null;
            }

            public static List<LevelEvent>? GetCachedEvents(int floorIndex)
            {
                return _floorEventsCache?.TryGetValue(floorIndex, out var list) == true ? list : null;
            }
        }

        #endregion

        #region Tween Optimization

        /// <summary>
        /// Tween 对象池 - 减少 MoveTrack/MoveDecoration 的 GC 压力
        /// </summary>
        public static class TweenPoolManager
        {
            public static Tween? GetTween()
            {
                lock (_tweenPoolLock)
                {
                    if (_tweenPool.Count > 0)
                    {
                        return _tweenPool.Pop();
                    }
                }

                return null; // 池空，DOTween 会自动创建
            }

            public static void ReturnTween(Tween tween)
            {
                if (tween == null) return;

                try
                {
                    tween.Kill(false); // 停止但不完成

                    lock (_tweenPoolLock)
                    {
                        if (_tweenPool.Count < 1000) // 限制池大小
                        {
                            _tweenPool.Push(tween);
                        }
                    }
                }
                catch (Exception e)
                {
                    Main.Logger?.Error($"[LoadingOptimization] Failed to return tween: {e}");
                }
            }

            public static void ClearPool()
            {
                lock (_tweenPoolLock)
                {
                    while (_tweenPool.Count > 0)
                    {
                        var tween = _tweenPool.Pop();
                        tween?.Kill();
                    }
                }
            }
        }

        [HarmonyPatch(typeof(ffxMoveFloorPlus), "StartEffect")]
        public static class MoveTrackTweenOptimizationPatch
        {
            [HarmonyPrefix]
            public static void Prefix(ffxMoveFloorPlus __instance)
            {
                if (!Main.Settings.optimizer.optimizeMoveTrackTweens) return;
            }
        }

        [HarmonyPatch(typeof(ffxMoveDecorationsPlus), "StartEffect")]
        public static class MoveDecorationBatchOptimizationPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ffxMoveDecorationsPlus __instance)
            {
                if (!Main.Settings.optimizer.batchMoveDecorations) return;

                Main.Logger?.Log($"[LoadingOptimization] MoveDecoration effect started");
            }
        }

        #endregion

        #region Frame-Spread Decoration Loading

        // LoadAndPlayLevel calls ApplyEventsToFloors, ResetDecorations and Play as
        // soon as UpdateDecorationObjects returns, even if the loader yielded.
        internal sealed class DecorationLoad
        {
            internal static DecorationLoad? Current { get; private set; }
            internal readonly scnGame Game;
            private bool _reset;
            private (int seqID, bool isRestart)? _play;
            private readonly Action _cancel;
            private readonly List<ffxPlusBase> _hitboxEvents = new();

            internal DecorationLoad(scnGame game, Action cancel)
            {
                Game = game;
                _cancel = cancel;
                Current = this;
            }

            internal static void CancelCurrent() => Current?._cancel();

            internal void BeginApplyingEvents(List<scrFloor> floors)
            {
                if (ReferenceEquals(Game.levelMaker.listFloors, floors)) _hitboxEvents.Clear();
            }

            internal void Finish(bool resume)
            {
                if (Current != this) return;
                Current = null;
                if (!resume || Game == null || Game.decManager == null) return;

                // Synchronous completion leaves the original reset and play intact.
                if (_reset)
                {
                    try
                    {
                        var manager = Game.decManager;
                        // Setup removes stale tags after synthesizing the NO TAG entry.
                        foreach (var dec in manager.allDecorations)
                            if (dec != null && dec.tags is { Length: 1 } && dec.tags[0] == "NO TAG")
                                dec.tags = Array.Empty<string>();
                        manager.ResetDecorations();
                        BindHitboxEvents(manager);
                    }
                    catch (Exception ex)
                    {
                        Main.Logger?.Error($"[LoadingOptimization] Failed to rebuild decoration event bindings: {ex}");
                        return;
                    }
                }
                if (_play is { } play) Game.Play(play.seqID, play.isRestart);
            }

            private void BindHitboxEvents(scrDecorationManager manager)
            {
                manager.ResetDecorationHitboxEvents();
                if (manager.hitboxEventTagDecorations.Count == 0) return;

                // Repeat only ApplyEvent's tag lookup. Reapplying all events would
                // destroy and recreate the effects already attached to the floors.
                foreach (var effect in _hitboxEvents)
                {
                    if (effect == null || effect.sourceLevelEvent == null ||
                        !effect.sourceLevelEvent.data.ContainsKey("eventTag")) continue;
                    string tags = effect.sourceLevelEvent.GetString("eventTag");
                    if (string.IsNullOrEmpty(tags)) continue;
                    foreach (string tag in tags.Split(' '))
                    {
                        if (!manager.hitboxEventTagDecorations.TryGetValue(tag, out var targets)) continue;
                        foreach (var target in targets)
                            if (target != null) target.hitboxEvents.Add(effect);
                        effect.runManually = true;
                    }
                }
            }

            // The original pass expands each source event and its repeats before
            // moving to the next event. A floor scan would reorder those effects.
            [HarmonyPatch(typeof(scnGame), nameof(scnGame.ApplyEvent))]
            public static class CaptureHitboxEventPatch
            {
                [HarmonyPostfix]
                public static void Postfix(List<scrFloor> floors, ffxPlusBase __result)
                {
                    var load = Current;
                    if (load != null && __result != null &&
                        ReferenceEquals(load.Game.levelMaker.listFloors, floors))
                        load._hitboxEvents.Add(__result);
                }
            }

            [HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations))]
            public static class ResetDecorationsPatch
            {
                [HarmonyPrefix, HarmonyPriority(Priority.First)]
                public static bool Prefix(scrDecorationManager __instance)
                {
                    if (Current is not { } load || !ReferenceEquals(load.Game.decManager, __instance)) return true;
                    load._reset = true;
                    return false;
                }
            }

            [HarmonyPatch(typeof(scnGame), nameof(scnGame.Play), typeof(int), typeof(bool))]
            public static class PlayPatch
            {
                [HarmonyPrefix, HarmonyPriority(Priority.First)]
                public static bool Prefix(scnGame __instance, int __0, bool __1)
                {
                    if (Current is not { } load || !ReferenceEquals(load.Game, __instance)) return true;
                    load._play = (__0, __1);
                    return false;
                }
            }
        }

        /// <summary>
        /// Spread CreateDecoration across frames using a per-frame count + time budget
        /// rather than a fixed count, so a few thousand decorations in one frame cannot hang.
        /// </summary>
        [HarmonyPatch(typeof(scnGame), "UpdateDecorationObjects")]
        public static class FrameSpreadDecorationLoadingPatch
        {
            private static readonly Queue<LevelEvent> _pendingDecorations = new();
            private static DecorationLoad? _load;
            private static IEnumerator? _work;
            private static readonly List<GraphicRaycaster> _disabledRaycasters = new();
            private static bool _cancelled = false;
            private static bool _uiCompleted;
            private static GameObject? _loadingTextObj;
            private static Text? _loadingText;

            public static bool IsLoading => _load != null;

            private const float TIME_BUDGET_PER_FRAME = 0.012f;

            [HarmonyPrefix]
            public static bool Prefix(scnGame __instance, bool reloadDecorations)
            {
                DecorationLoad.CancelCurrent();
                if (!Main.Settings.optimizer.enableOptimizer || !Main.Settings.optimizer.frameSpreadDecorationLoading)
                    return true;

                if (ADOBase.isOfficialLevel) return true;

                if (!reloadDecorations) return true;

                try
                {
                    var decorations = __instance.decorations;
                    if (decorations == null || decorations.Count == 0)
                        return true;

                    int totalActive = 0;
                    foreach (var dec in decorations)
                    {
                        if (dec.active) totalActive++;
                    }

                    if (totalActive < 100)
                        return true;

                    Main.Logger?.Log($"[LoadingOptimization] Frame-spread loading {totalActive} decorations ({decorations.Count} total)");

                    _pendingDecorations.Clear();
                    _disabledRaycasters.Clear();

                    foreach (var dec in decorations)
                    {
                        if (dec.active)
                            _pendingDecorations.Enqueue(dec);
                    }

                    BlockUIInput();

                    ShowLoadingText();

                    _load = new DecorationLoad(__instance, CancelForReload);
                    _work = FrameSpreadLoadCoroutine(_load);
                    __instance.StartCoroutine(_work);
                    return false;
                }
                catch (System.Exception ex)
                {
                    Main.Logger?.Error($"[LoadingOptimization] FrameSpreadDecorationLoading failed: {ex}");
                    CleanupState(resume: false);
                    return true;
                }
            }

            private static void BlockUIInput()
            {
                try
                {
                    var canvases = Resources.FindObjectsOfTypeAll<Canvas>();
                    foreach (var canvas in canvases)
                    {
                        var raycaster = canvas.GetComponent<GraphicRaycaster>();
                        if (raycaster != null && raycaster.enabled)
                        {
                            raycaster.enabled = false;
                            _disabledRaycasters.Add(raycaster);
                        }
                    }
                    Main.Logger?.Log($"[LoadingOptimization] Blocked UI input: disabled {_disabledRaycasters.Count} raycaster(s)");
                }
                catch (Exception ex)
                {
                    Main.Logger?.Error($"[LoadingOptimization] Failed to block UI input: {ex}");
                }
            }

            private static void RestoreUIInput()
            {
                foreach (var raycaster in _disabledRaycasters)
                {
                    try
                    {
                        if (raycaster != null)
                            raycaster.enabled = true;
                    }
                    catch (Exception ex)
                    {
                        Main.Logger?.Error($"[LoadingOptimization] Failed to restore UI input: {ex}");
                    }
                }
                _disabledRaycasters.Clear();
            }

            public static void Cancel()
            {
                OnSettingDisabled();
            }

            internal static void OnSettingDisabled()
            {
                var load = _load;
                var work = _work;
                if (load == null || work == null) return;
                try
                {
                    // UpdateDecorationObjects was skipped. Finish its work before
                    // unpatching or releasing the deferred Play call.
                    while (_load == load && work.MoveNext()) { }
                }
                catch (Exception ex)
                {
                    Main.Logger?.Error($"[LoadingOptimization] Failed to finish loading: {ex}");
                }
                finally
                {
                    if (_load == load) CleanupState(resume: false);
                }
            }

            private static void CancelForReload()
            {
                _cancelled = true;
                CleanupState(resume: false);
            }

            private static System.Collections.IEnumerator FrameSpreadLoadCoroutine(DecorationLoad load)
            {
                var instance = load.Game;
                bool completed = false;
                try
                {
                    int maxPerFrame = Main.Settings.optimizer.decorationsPerFrame;
                    if (maxPerFrame < 1) maxPerFrame = 50;

                    if (instance == null || instance.decManager == null)
                    {
                        yield break;
                    }

                    instance.decManager.ClearDecorations();

                    int processed = 0;
                    int total = _pendingDecorations.Count;

                    UI.VRAMNotificationUI.ShowPersistent(Localization.Get("LoadingDecorationsProgress", 0, total));
                    UpdateLoadingText(0, total);
                    Main.Logger?.Log($"[LoadingOptimization] Starting frame-spread loading: {total} decorations");

                    while (_pendingDecorations.Count > 0 && !_cancelled)
                    {
                        if (instance == null || instance.decManager == null)
                        {
                            Main.Logger?.Log($"[LoadingOptimization] scnGame destroyed during loading, aborting");
                            yield break;
                        }

                        float frameStart = Time.realtimeSinceStartup;
                        int batchLimit = Mathf.Min(maxPerFrame, _pendingDecorations.Count);
                        for (int i = 0; i < batchLimit && _pendingDecorations.Count > 0; i++)
                        {
                            var ev = _pendingDecorations.Dequeue();
                            try
                            {
                                bool spritesLoaded = false;
                                instance.decManager.CreateDecoration(ev, out spritesLoaded, -1);
                            }
                            catch (System.Exception ex)
                            {
                                Main.Logger?.Error($"[LoadingOptimization] Failed to create decoration: {ex}");
                                throw;
                            }
                            if (_load != load) yield break;
                            processed++;

                            // 超过帧时间预算则提前退出本帧
                            if (Time.realtimeSinceStartup - frameStart > TIME_BUDGET_PER_FRAME)
                                break;
                        }

                        if (_pendingDecorations.Count > 0 && !_cancelled)
                        {
                            UI.VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingDecorationsProgress", processed, total));
                            yield return null;
                            if (_load != load) yield break;
                        }
                    }

                    if (_cancelled)
                    {
                        Main.Logger?.Log($"[LoadingOptimization] Loading cancelled by user");
                        yield break;
                    }

                    // MoveDecoration image preloading — collect unique paths first, then load with
                    // a per-frame time budget instead of one yield per event.
                    var moveDecImages = new List<(string name, string path)>();
                    var seenMoveDecImages = new HashSet<string>(StringComparer.Ordinal);
                    string levelDir = System.IO.Path.GetDirectoryName(instance.levelPath) ?? string.Empty;
                    foreach (var evt in instance.events)
                    {
                        if (evt.eventType != LevelEventType.MoveDecorations) continue;
                        try
                        {
                            object obj2;
                            if (evt.data.TryGetValue("decorationImage", out obj2))
                            {
                                string? text3 = obj2 as string;
                                if (!string.IsNullOrEmpty(text3) && seenMoveDecImages.Add(text3!))
                                {
                                    string filePath2 = System.IO.Path.Combine(levelDir, text3!);
                                    moveDecImages.Add((text3!, filePath2));
                                }
                            }
                        }
                        catch { }
                    }

                    if (_cancelled)
                    {
                        Main.Logger?.Log($"[LoadingOptimization] Loading cancelled by user");
                        yield break;
                    }

                    int loadedImages = 0;
                    if (moveDecImages.Count > 0)
                    {
                        // Image preloads are not decorations: keep the decoration counter untouched.
                        UI.VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingMoveDecImagesProgress", 0, moveDecImages.Count));
                        UpdateLoadingText(0, moveDecImages.Count, "LoadingMoveDecImagesProgress");

                        while (loadedImages < moveDecImages.Count && !_cancelled)
                        {
                            float frameStart = Time.realtimeSinceStartup;
                            do
                            {
                                if (_cancelled) break;
                                var (name, path) = moveDecImages[loadedImages];
                                try
                                {
                                    LoadResult status;
                                    instance.imgHolder.AddSprite(name, path, out status);
                                    if (ADOBase.editor != null)
                                        ADOBase.editor.UpdateImageLoadResult(name, status);
                                }
                                catch (System.Exception ex)
                                {
                                    Main.Logger?.Error($"[LoadingOptimization] Failed to load MoveDecoration image: {ex}");
                                    throw;
                                }
                                if (_load != load) yield break;
                                loadedImages++;
                            }
                            while (loadedImages < moveDecImages.Count && Time.realtimeSinceStartup - frameStart <= TIME_BUDGET_PER_FRAME);

                            if (_cancelled) break;

                            UI.VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingMoveDecImagesProgress", loadedImages, moveDecImages.Count));
                            UpdateLoadingText(loadedImages, moveDecImages.Count, "LoadingMoveDecImagesProgress");
                            yield return null;
                            if (_load != load) yield break;
                        }

                        Main.Logger?.Log($"[LoadingOptimization] Preloaded {loadedImages}/{moveDecImages.Count} unique MoveDecoration images");
                    }

                    if (_cancelled)
                    {
                        Main.Logger?.Log($"[LoadingOptimization] Loading cancelled by user");
                        UI.VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingDecorationsProgress", processed, total));
                        UI.VRAMNotificationUI.Complete();
                        _uiCompleted = true;
                        yield break;
                    }

                    Main.Logger?.Log($"[LoadingOptimization] Finished loading {processed}/{total} decorations and {loadedImages}/{moveDecImages.Count} unique images across multiple frames");

                    if (!Main.Settings.optimizer.dontShowSavedMemory)
                    {
                        if (OptimizerPatches.savedVRAM_MB > 0.1f)
                        {
                            UI.VRAMNotificationUI.UpdateProgress(Localization.Get("SavedMemoryMsg", OptimizerPatches.savedVRAM_MB.ToString("F2")));
                            Main.Logger?.Log(Localization.Get("SavedMemoryLog", OptimizerPatches.savedVRAM_MB.ToString("F2")));
                        }
                        else
                        {
                            UI.VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingDecorationsProgress", processed, total));
                        }
                        UI.VRAMNotificationUI.Complete();
                        _uiCompleted = true;
                        OptimizerPatches.VRAMNotificationPatch.isFinished = true;
                    }
                    else
                    {
                        UI.VRAMNotificationUI.Complete();
                        _uiCompleted = true;
                    }

                    completed = true;
                }
                finally
                {
                    if (_load == load) CleanupState(resume: completed);
                }
            }

            private static void CleanupState(bool resume)
            {
                var load = _load;
                _load = null;
                _work = null;
                bool completeNotification = !_uiCompleted;
                _cancelled = false;
                _uiCompleted = false;
                _pendingDecorations.Clear();
                RestoreUIInput();
                try
                {
                    HideLoadingText();
                }
                catch (Exception ex)
                {
                    Main.Logger?.Error($"[LoadingOptimization] Failed to remove loading text: {ex}");
                }
                if (completeNotification)
                {
                    try
                    {
                        UI.VRAMNotificationUI.Complete();
                    }
                    catch (Exception ex)
                    {
                        Main.Logger?.Error($"[LoadingOptimization] Failed to complete loading notification: {ex}");
                    }
                }
                load?.Finish(resume);
            }

            internal static void CleanupAfterSceneDestroy(scnGame game)
            {
                if (ReferenceEquals(_load?.Game, game)) CleanupState(resume: false);
            }

            private static void ShowLoadingText()
            {
                var tp = scrUIController.instance?.transitionPanel;
                if (tp == null) return;

                _loadingTextObj = new GameObject("FrameSpreadLoadingText");
                _loadingTextObj.transform.SetParent(tp.transform, false);
                var rt = _loadingTextObj.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 0.35f);
                rt.anchorMax = new Vector2(0.5f, 0.35f);
                rt.sizeDelta = new Vector2(600, 60);

                _loadingText = _loadingTextObj.AddComponent<Text>();
                _loadingText.font = RDConstants.data.latinFont;
                _loadingText.fontSize = 28;
                _loadingText.alignment = TextAnchor.MiddleCenter;
                _loadingText.color = Color.white;
                _loadingText.text = Localization.Get("LoadingDecorationsProgress", 0, 0);
            }

            private static void UpdateLoadingText(int current, int total, string key = "LoadingDecorationsProgress")
            {
                if (_loadingText != null)
                    _loadingText.text = Localization.Get(key, current, total);
            }

            private static void HideLoadingText()
            {
                var loadingTextObj = _loadingTextObj;
                _loadingTextObj = null;
                _loadingText = null;
                if (loadingTextObj != null)
                    UnityEngine.Object.Destroy(loadingTextObj);
            }
        }

        #endregion

        #region Cleanup

        [HarmonyPatch(typeof(scnGame), "OnDestroy")]
        public static class LoadingOptimizationCleanupPatch
        {
            [HarmonyPrefix]
            public static void Prefix(scnGame __instance) =>
                FrameSpreadDecorationLoadingPatch.CleanupAfterSceneDestroy(__instance);

            [HarmonyPostfix]
            public static void Postfix()
            {
                if (!Main.Settings.optimizer.enableOptimizer) return;

                _floorEventsCache?.Clear();
                _floorEventsCache = null;
                _isBatchCreating = false;

                TweenPoolManager.ClearPool();

                Main.Logger?.Log("[LoadingOptimization] Cleaned up caches and pools");
            }
        }

        #endregion

        #region Utility Methods

        /// <summary>检查是否正在批处理创建装饰物</summary>
        public static bool IsBatchCreating => _isBatchCreating;

        /// <summary>获取缓存的地板事件</summary>
        public static List<LevelEvent>? GetFloorEvents(int floorIndex)
        {
            return EventPreprocessingPatch.GetCachedEvents(floorIndex);
        }

        #endregion
    }
}
