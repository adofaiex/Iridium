using System;
using System.Collections.Generic;
using System.IO;

namespace Iridium.Config
{
    /// <summary>
    /// Unified YAML configuration store for Iridium v2.
    /// Core features &amp; appearance live in <c>config/core.yaml</c>; extra tweaks/compat/editor live in <c>config/extra.yaml</c>.
    /// Automatically migrates legacy <c>Settings.xml</c> on first load.
    /// </summary>
    public static class IridiumConfigStore
    {
        public const int CurrentSchemaVersion = 1;

        public static string GetConfigDir(string modPath) => Path.Combine(modPath, "config");
        public static string GetCorePath(string modPath) => Path.Combine(GetConfigDir(modPath), "core.yaml");
        public static string GetExtraPath(string modPath) => Path.Combine(GetConfigDir(modPath), "extra.yaml");

        public static Settings Load(string modPath, Func<Settings> fallbackLegacyLoader)
        {
            LegacyDirectoryMigrator.EnsureLowercaseDirectory(
                modPath,
                "Config",
                "config",
                preferLegacyOnConflict: true,
                msg => Main.Logger?.Log(msg));

            var corePath = GetCorePath(modPath);
            var extraPath = GetExtraPath(modPath);

            if (File.Exists(corePath))
            {
                var settings = new Settings();
                try
                {
                    var coreDoc = new MiniYamlParser(File.ReadAllText(corePath)).ParseObjectDocument();
                    if (coreDoc != null) ReadCore(settings, coreDoc);
                }
                catch (Exception ex)
                {
                    Main.Logger?.Error($"[Config] Failed to parse core.yaml: {ex.Message}");
                }

                if (File.Exists(extraPath))
                {
                    try
                    {
                        var extraDoc = new MiniYamlParser(File.ReadAllText(extraPath)).ParseObjectDocument();
                        if (extraDoc != null) ReadExtra(settings, extraDoc);
                    }
                    catch (Exception ex)
                    {
                        Main.Logger?.Error($"[Config] Failed to parse extra.yaml: {ex.Message}");
                    }
                }
                else
                {
                    WriteExtra(extraPath, settings);
                }

                return settings;
            }

            bool hadLegacyXml = File.Exists(Path.Combine(modPath, "Settings.xml"));
            var migrated = fallbackLegacyLoader() ?? new Settings();

            Save(modPath, migrated);

            if (hadLegacyXml)
            {
                TryBackupLegacy(Path.Combine(modPath, "Settings.xml"));
                Main.Logger?.Log("[Config] Migrated legacy Settings.xml -> config/core.yaml & config/extra.yaml");
            }

            return migrated;
        }

        public static void Save(string modPath, Settings settings)
        {
            try
            {
                var dir = GetConfigDir(modPath);
                Directory.CreateDirectory(dir);
                WriteCore(GetCorePath(modPath), settings);
                WriteExtra(GetExtraPath(modPath), settings);
            }
            catch (Exception ex)
            {
                Main.Logger?.Error($"[Config] Failed to save YAML config: {ex.Message}");
            }
        }

        private static void TryBackupLegacy(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var bak = path + ".migrated.bak";
                if (File.Exists(bak)) return;
                File.Move(path, bak);
            }
            catch
            {
                // Non-fatal if locked or read-only.
            }
        }

        private static void AtomicWrite(string path, string content)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
        }

        private static void WriteCore(string path, Settings s)
        {
            var o = s.optimizer;

            var doc = new Dictionary<string, object?>
            {
                ["schemaVersion"] = CurrentSchemaVersion,
                ["general"] = new Dictionary<string, object?>
                {
                    ["language"] = s.language,
                    ["firstRun"] = s.firstRun,
                    ["lastVersion"] = s.lastVersion,
                    ["lastUpgradeMessageSeen_106_beta5"] = s.lastUpgradeMessageSeen_106_beta5,
                    ["lastUpgradeMessageSeen_2_1_3_snapshot2"] = s.lastUpgradeMessageSeen_2_1_3_snapshot2,
                    ["panelToggleHotkey"] = s.panelToggleHotkey
                },
                ["appearance"] = new Dictionary<string, object?>
                {
                    ["uiImplementation"] = s.ui.uiImplementation,
                    ["themeMode"] = s.appearance.themeMode,
                    ["seedColor"] = s.appearance.seedColor,
                    ["uiScale"] = s.appearance.uiScale,
                    ["cornerScale"] = s.appearance.cornerScale,
                    ["animationSpeed"] = s.appearance.animationSpeed,
                    ["windowRect"] = new Dictionary<string, object?>
                    {
                        ["saved"] = s.ui.windowRectSaved,
                        ["x"] = s.ui.windowX,
                        ["y"] = s.ui.windowY,
                        ["width"] = s.ui.windowWidth,
                        ["height"] = s.ui.windowHeight
                    },
                    ["customColors"] = YamlHelper.ToObjectMap(s.appearance.customColors)
                },
                ["compression"] = new Dictionary<string, object?>
                {
                    ["enableTextureCompression"] = !o.dontCompress,
                    ["divideBy"] = o.divideBy,
                    ["enableHybridCompression"] = o.enableHybridCompression,
                    ["useLossyCompression"] = o.useLossyCompression,
                    ["lossyQuality"] = o.lossyQuality,
                    ["dontResizeMultipleOf4"] = o.dontResizeMultipleOf4,
                    ["dontResizeCollider"] = o.dontResizeCollider,
                    ["dontShowSavedMemory"] = o.dontShowSavedMemory,
                    ["disableShadows"] = o.disableShadows,
                    ["enableRenderScale"] = o.enableRenderScale,
                    ["renderScalePercent"] = o.renderScalePercent
                },
                ["customEasing"] = new Dictionary<string, object?>
                {
                    ["enableCustomEasingEngine"] = o.enableCustomEasingEngine,
                    ["optimizeDOTweenGlobal"] = o.optimizeDOTweenGlobal,
                    ["dotweenTweenerCapacity"] = o.dotweenTweenerCapacity,
                    ["dotweenSequenceCapacity"] = o.dotweenSequenceCapacity,
                    ["dotweenDefaultRecyclable"] = o.dotweenDefaultRecyclable,
                    ["dotweenDisableSafeMode"] = o.dotweenDisableSafeMode
                },
                ["customPlayback"] = new Dictionary<string, object?>
                {
                    ["enableCustomPlaybackEngine"] = o.enableCustomPlaybackEngine,
                    ["enableTrackAnimationTimeline"] = o.enableTrackAnimationTimeline
                },
                ["ferriteCore"] = new Dictionary<string, object?>
                {
                    ["enableMemoryOptimization"] = s.memory.enableMemoryOptimization,
                    ["enableSmartGC"] = s.memory.enableSmartGC,
                    ["gcInterval"] = s.memory.gcInterval,
                    ["gcInGame"] = s.memory.gcInGame
                },
                ["loading"] = new Dictionary<string, object?>
                {
                    ["enableFastChartLoading"] = o.enableFastChartLoading,
                    ["optimizeLargeLevelLoading"] = o.optimizeLargeLevelLoading,
                    ["chunkedFloorSpawn"] = o.chunkedFloorSpawn,
                    ["frameSpreadDecorationLoading"] = o.frameSpreadDecorationLoading,
                    ["decorationsPerFrame"] = o.decorationsPerFrame,
                    ["customLevelReadOptimization"] = o.customLevelReadOptimization,
                    ["cacheFloorEvents"] = o.cacheFloorEvents,
                    ["optimizeCLSAsyncScan"] = o.optimizeCLSAsyncScan,
                    ["fastLoading"] = o.fastLoading
                },
                ["runtime"] = new Dictionary<string, object?>
                {
                    ["enableOptimizer"] = o.enableOptimizer,
                    ["trimEngineLoop"] = o.trimEngineLoop,
                    ["useILPatch"] = s.patchMode.useILPatch,
                    ["gameplayMicro"] = new Dictionary<string, object?>
                    {
                        ["optimizeMoveTrack"] = o.optimizeMoveTrack,
                        ["optimizeRecolorTrack"] = o.optimizeRecolorTrack,
                        ["optimizeFilters"] = o.optimizeFilters,
                        ["optimizeDecorationUpdate"] = o.optimizeDecorationUpdate,
                        ["optimizeDecorationShaderCache"] = o.optimizeDecorationShaderCache,
                        ["optimizeGameplayAllocations"] = o.optimizeGameplayAllocations,
                        ["optimizeRDInputAllocations"] = o.optimizeRDInputAllocations,
                        ["optimizePlayerInputAllocations"] = o.optimizePlayerInputAllocations,
                        ["optimizeTileUpdate"] = o.optimizeTileUpdate,
                        ["skipEventIfPaused"] = o.skipEventIfPaused,
                        ["optimizeEventIcons"] = o.optimizeEventIcons,
                        ["optimizeScnGameUpdate"] = o.optimizeScnGameUpdate,
                        ["optimizeMoveDecorations"] = o.optimizeMoveDecorations,
                        ["optimizeFloorMesh"] = o.optimizeFloorMesh,
                        ["optimizeFfxDecorations"] = o.optimizeFfxDecorations,
                        ["optimizeParticle"] = o.optimizeParticle,
                        ["optimizeParticleInactive"] = o.optimizeParticleInactive,
                        ["optimizeParticleCulling"] = o.optimizeParticleCulling,
                        ["optimizeParticleLod"] = o.optimizeParticleLod,
                        ["cacheGameObjectReferences"] = o.cacheGameObjectReferences,
                        ["optimizeEventProcessing"] = o.optimizeEventProcessing,
                        ["optimizeMoveTrackTweens"] = o.optimizeMoveTrackTweens,
                        ["batchMoveDecorations"] = o.batchMoveDecorations,
                        ["enableExtremeOptimization"] = o.enableExtremeOptimization,
                        ["maxTweensPerFrame"] = o.maxTweensPerFrame,
                        ["optimizeDeathReset"] = o.optimizeDeathReset,
                        ["optimizeDecorationReset"] = o.optimizeDecorationReset,
                        ["optimizeHoldRenderer"] = o.optimizeHoldRenderer
                    }
                }
            };

            AtomicWrite(path, MiniYamlWriter.Serialize(doc, "Iridium Core Configuration (v2)\nCore optimization pillars, FerriteCore memory tuning, and Material You appearance."));
        }

        private static void WriteExtra(string path, Settings s)
        {
            var o = s.optimizer;
            var u = s.ui;
            var lm = s.lobbyMusic;
            var j = s.judgeText;
            var c = s.compatibility;
            var sc = s.editorShortcuts;

            var doc = new Dictionary<string, object?>
            {
                ["schemaVersion"] = CurrentSchemaVersion,
                ["editor"] = new Dictionary<string, object?>
                {
                    ["enableEditorFloorOptimization"] = o.enableEditorFloorOptimization,
                    ["incrementalFloorInsert"] = o.incrementalFloorInsert,
                    ["rangeBasedRedraw"] = o.rangeBasedRedraw,
                    ["skipRedundantRemakePath"] = o.skipRedundantRemakePath,
                    ["optimizeOffsetFloorEvents"] = o.optimizeOffsetFloorEvents,
                    ["skipApplyEventsOnInsert"] = o.skipApplyEventsOnInsert,
                    ["optimizeEditorInteractions"] = o.optimizeEditorInteractions,
                    ["optimizeEditorPlayTransition"] = o.optimizeEditorPlayTransition,
                    ["optimizeEditorCameraDrag"] = o.optimizeEditorCameraDrag,
                    ["optimizeEditorSelection"] = o.optimizeEditorSelection,
                    ["optimizeEditorMouseDetection"] = o.optimizeEditorMouseDetection,
                    ["optimizeEditorEventIndicators"] = o.optimizeEditorEventIndicators,
                    ["shortcuts"] = new Dictionary<string, object?>
                    {
                        ["enableEditorShortcuts"] = sc.enableEditorShortcuts,
                        ["selectAllKey"] = sc.selectAllKey,
                        ["selectAllModifiers"] = sc.selectAllModifiers,
                        ["deselectAllKey"] = sc.deselectAllKey,
                        ["deselectAllModifiers"] = sc.deselectAllModifiers,
                        ["toggleVisibilityKey"] = sc.toggleVisibilityKey,
                        ["toggleVisibilityModifiers"] = sc.toggleVisibilityModifiers,
                        ["focusDecorationKey"] = sc.focusDecorationKey,
                        ["focusDecorationModifiers"] = sc.focusDecorationModifiers,
                        ["goToFloorKey"] = sc.goToFloorKey,
                        ["goToFloorModifiers"] = sc.goToFloorModifiers,
                        ["cameraFollowOnFloorSelect"] = sc.cameraFollowOnFloorSelect,
                        ["selectAllFloorsKey"] = sc.selectAllFloorsKey,
                        ["selectAllFloorsModifiers"] = sc.selectAllFloorsModifiers,
                        ["popupSaveKey"] = sc.popupSaveKey,
                        ["popupSaveModifiers"] = sc.popupSaveModifiers,
                        ["popupDiscardKey"] = sc.popupDiscardKey,
                        ["popupDiscardModifiers"] = sc.popupDiscardModifiers
                    }
                },
                ["uiTweaks"] = new Dictionary<string, object?>
                {
                    ["removeNews"] = u.removeNews,
                    ["hideBetaWatermark"] = u.hideBetaWatermark,
                    ["moveAutoplayText"] = u.moveAutoplayText,
                    ["autoplayTextX"] = u.autoplayTextX,
                    ["autoplayTextY"] = u.autoplayTextY,
                    ["forceDifficultyUI"] = u.forceDifficultyUI,
                    ["enableCircleArc"] = u.enableCircleArc,
                    ["circleArcMinAngle"] = u.circleArcMinAngle,
                    ["circleArcMaxAngle"] = u.circleArcMaxAngle,
                    ["alwaysCountdown"] = u.alwaysCountdown,
                    ["enablePausePlanetTrail"] = u.enablePausePlanetTrail
                },
                ["audio"] = new Dictionary<string, object?>
                {
                    ["lobbyMusic"] = new Dictionary<string, object?>
                    {
                        ["enableLobbyMusicPatch"] = lm.enableLobbyMusicPatch,
                        ["enableCustomBpm"] = lm.enableCustomBpm,
                        ["customBpm"] = lm.customBpm,
                        ["fastMusic"] = lm.fastMusic,
                        ["customMusic"] = lm.customMusic,
                        ["defaultMusicPath"] = lm.defaultMusicPath,
                        ["fastMusicPath"] = lm.fastMusicPath
                    },
                    ["hitSound"] = new Dictionary<string, object?>
                    {
                        ["enableHitSoundPitch"] = s.hitSound.enableHitSoundPitch
                    }
                },
                ["judgeText"] = new Dictionary<string, object?>
                {
                    ["enableJudgeTextCustomization"] = j.enableJudgeTextCustomization,
                    ["showAsOffset"] = j.showAsOffset,
                    ["tooEarly"] = j.tooEarly,
                    ["veryEarly"] = j.veryEarly,
                    ["earlyPerfect"] = j.earlyPerfect,
                    ["perfect"] = j.perfect,
                    ["latePerfect"] = j.latePerfect,
                    ["veryLate"] = j.veryLate,
                    ["tooLate"] = j.tooLate,
                    ["multipress"] = j.multipress,
                    ["failMiss"] = j.failMiss,
                    ["failOverload"] = j.failOverload
                },
                ["compatibility"] = new Dictionary<string, object?>
                {
                    ["enableLegacyPauseFix"] = c.enableLegacyPauseFix,
                    ["enableNoFailTooEarly"] = c.enableNoFailTooEarly,
                    ["forceAngleData"] = c.forceAngleData,
                    ["scaleFilterSpeedWithPitch"] = c.scaleFilterSpeedWithPitch,
                    ["fixCameraRelativeDrag"] = c.fixCameraRelativeDrag,
                    ["ignoreRequiredMods"] = c.ignoreRequiredMods,
                    ["enableV3LevelCompat"] = c.enableV3LevelCompat,
                    ["legacyFlashMode"] = c.legacyFlashMode.ToString(),
                    ["legacyCamRelativeToMode"] = c.legacyCamRelativeToMode.ToString()
                },
                ["asyncInput"] = new Dictionary<string, object?>
                {
                    ["enableAIO"] = s.asyncInput.enableAIO
                }
            };

            AtomicWrite(path, MiniYamlWriter.Serialize(doc, "Iridium Extra Configuration (v2)\nEditor workflow, UI tweaks, audio, judge text, compatibility fixes, and AIO."));
        }

        private static void ReadCore(Settings s, Dictionary<string, object?> doc)
        {
            var o = s.optimizer;

            var gen = YamlHelper.GetDict(doc, "general");
            if (gen != null)
            {
                s.language = YamlHelper.GetString(gen, "language", s.language);
                s.firstRun = YamlHelper.GetBool(gen, "firstRun", s.firstRun);
                s.lastVersion = gen.TryGetValue("lastVersion", out var lv) ? lv as string : s.lastVersion;
                s.lastUpgradeMessageSeen_106_beta5 = gen.TryGetValue("lastUpgradeMessageSeen_106_beta5", out var lu) ? lu as string : s.lastUpgradeMessageSeen_106_beta5;
                s.lastUpgradeMessageSeen_2_1_3_snapshot2 = gen.TryGetValue("lastUpgradeMessageSeen_2_1_3_snapshot2", out var lu2) ? lu2 as string : s.lastUpgradeMessageSeen_2_1_3_snapshot2;
                s.panelToggleHotkey = YamlHelper.GetString(gen, "panelToggleHotkey", s.panelToggleHotkey);
            }

            var app = YamlHelper.GetDict(doc, "appearance");
            if (app != null)
            {
                s.ui.uiImplementation = YamlHelper.GetString(app, "uiImplementation", s.ui.uiImplementation);
                if (s.ui.uiImplementation == "ugui") s.ui.uiImplementation = "panel";
                s.appearance.themeMode = YamlHelper.GetString(app, "themeMode", s.appearance.themeMode);
                s.appearance.seedColor = YamlHelper.GetString(app, "seedColor", s.appearance.seedColor);
                s.appearance.uiScale = YamlHelper.GetFloat(app, "uiScale", s.appearance.uiScale);
                s.appearance.cornerScale = YamlHelper.GetFloat(app, "cornerScale", s.appearance.cornerScale);
                s.appearance.animationSpeed = YamlHelper.GetFloat(app, "animationSpeed", s.appearance.animationSpeed);
                s.appearance.customColors = YamlHelper.GetStringMap(app, "customColors");
                var wr = YamlHelper.GetDict(app, "windowRect");
                if (wr != null)
                {
                    s.ui.windowRectSaved = YamlHelper.GetBool(wr, "saved", s.ui.windowRectSaved);
                    s.ui.windowX = YamlHelper.GetFloat(wr, "x", s.ui.windowX);
                    s.ui.windowY = YamlHelper.GetFloat(wr, "y", s.ui.windowY);
                    s.ui.windowWidth = YamlHelper.GetFloat(wr, "width", s.ui.windowWidth);
                    s.ui.windowHeight = YamlHelper.GetFloat(wr, "height", s.ui.windowHeight);
                }
            }

            var comp = YamlHelper.GetDict(doc, "compression");
            if (comp != null)
            {
                if (comp.ContainsKey("enableTextureCompression"))
                    o.dontCompress = !YamlHelper.GetBool(comp, "enableTextureCompression", !o.dontCompress);
                else if (comp.ContainsKey("dontCompress"))
                    o.dontCompress = YamlHelper.GetBool(comp, "dontCompress", o.dontCompress);
                o.divideBy = YamlHelper.GetDouble(comp, "divideBy", o.divideBy);
                o.enableHybridCompression = YamlHelper.GetBool(comp, "enableHybridCompression", o.enableHybridCompression);
                o.useLossyCompression = YamlHelper.GetBool(comp, "useLossyCompression", o.useLossyCompression);
                o.lossyQuality = YamlHelper.GetInt(comp, "lossyQuality", o.lossyQuality);
                o.dontResizeMultipleOf4 = YamlHelper.GetBool(comp, "dontResizeMultipleOf4", o.dontResizeMultipleOf4);
                o.dontResizeCollider = YamlHelper.GetBool(comp, "dontResizeCollider", o.dontResizeCollider);
                o.dontShowSavedMemory = YamlHelper.GetBool(comp, "dontShowSavedMemory", o.dontShowSavedMemory);
                o.disableShadows = YamlHelper.GetBool(comp, "disableShadows", o.disableShadows);
                o.enableRenderScale = YamlHelper.GetBool(comp, "enableRenderScale", o.enableRenderScale);
                o.renderScalePercent = YamlHelper.GetInt(comp, "renderScalePercent", o.renderScalePercent);
            }

            var ease = YamlHelper.GetDict(doc, "customEasing");
            if (ease != null)
            {
                o.enableCustomEasingEngine = YamlHelper.GetBool(ease, "enableCustomEasingEngine", o.enableCustomEasingEngine);
                o.optimizeDOTweenGlobal = YamlHelper.GetBool(ease, "optimizeDOTweenGlobal", o.optimizeDOTweenGlobal);
                o.dotweenTweenerCapacity = YamlHelper.GetInt(ease, "dotweenTweenerCapacity", o.dotweenTweenerCapacity);
                o.dotweenSequenceCapacity = YamlHelper.GetInt(ease, "dotweenSequenceCapacity", o.dotweenSequenceCapacity);
                o.dotweenDefaultRecyclable = YamlHelper.GetBool(ease, "dotweenDefaultRecyclable", o.dotweenDefaultRecyclable);
                o.dotweenDisableSafeMode = YamlHelper.GetBool(ease, "dotweenDisableSafeMode", o.dotweenDisableSafeMode);
            }

            var pb = YamlHelper.GetDict(doc, "customPlayback");
            if (pb != null)
            {
                o.enableCustomPlaybackEngine = YamlHelper.GetBool(pb, "enableCustomPlaybackEngine", o.enableCustomPlaybackEngine);
                o.enableTrackAnimationTimeline = YamlHelper.GetBool(pb, "enableTrackAnimationTimeline", o.enableTrackAnimationTimeline);
            }

            var fcDict = YamlHelper.GetDict(doc, "ferriteCore");
            if (fcDict != null)
            {
                s.memory.enableMemoryOptimization = YamlHelper.GetBool(fcDict, "enableMemoryOptimization", s.memory.enableMemoryOptimization);
                s.memory.enableSmartGC = YamlHelper.GetBool(fcDict, "enableSmartGC", s.memory.enableSmartGC);
                s.memory.gcInterval = YamlHelper.GetFloat(fcDict, "gcInterval", s.memory.gcInterval);
                s.memory.gcInGame = YamlHelper.GetBool(fcDict, "gcInGame", s.memory.gcInGame);
            }

            var load = YamlHelper.GetDict(doc, "loading");
            if (load != null)
            {
                o.enableFastChartLoading = YamlHelper.GetBool(load, "enableFastChartLoading", o.enableFastChartLoading);
                o.optimizeLargeLevelLoading = YamlHelper.GetBool(load, "optimizeLargeLevelLoading", o.optimizeLargeLevelLoading);
                o.chunkedFloorSpawn = YamlHelper.GetBool(load, "chunkedFloorSpawn", o.chunkedFloorSpawn);
                o.frameSpreadDecorationLoading = YamlHelper.GetBool(load, "frameSpreadDecorationLoading", o.frameSpreadDecorationLoading);
                o.decorationsPerFrame = YamlHelper.GetInt(load, "decorationsPerFrame", o.decorationsPerFrame);
                o.customLevelReadOptimization = YamlHelper.GetBool(load, "customLevelReadOptimization", o.customLevelReadOptimization);
                o.cacheFloorEvents = YamlHelper.GetBool(load, "cacheFloorEvents", o.cacheFloorEvents);
                o.optimizeCLSAsyncScan = YamlHelper.GetBool(load, "optimizeCLSAsyncScan", o.optimizeCLSAsyncScan);
                o.fastLoading = YamlHelper.GetBool(load, "fastLoading", o.fastLoading);
            }

            var rt = YamlHelper.GetDict(doc, "runtime");
            if (rt != null)
            {
                o.enableOptimizer = YamlHelper.GetBool(rt, "enableOptimizer", o.enableOptimizer);
                o.trimEngineLoop = YamlHelper.GetBool(rt, "trimEngineLoop", o.trimEngineLoop);
                s.patchMode.useILPatch = YamlHelper.GetBool(rt, "useILPatch", s.patchMode.useILPatch);
                var gm = YamlHelper.GetDict(rt, "gameplayMicro");
                if (gm != null)
                {
                    o.optimizeMoveTrack = YamlHelper.GetBool(gm, "optimizeMoveTrack", o.optimizeMoveTrack);
                    o.optimizeRecolorTrack = YamlHelper.GetBool(gm, "optimizeRecolorTrack", o.optimizeRecolorTrack);
                    o.optimizeFilters = YamlHelper.GetBool(gm, "optimizeFilters", o.optimizeFilters);
                    o.optimizeDecorationUpdate = YamlHelper.GetBool(gm, "optimizeDecorationUpdate", o.optimizeDecorationUpdate);
                    o.optimizeDecorationShaderCache = YamlHelper.GetBool(gm, "optimizeDecorationShaderCache", o.optimizeDecorationShaderCache);
                    o.optimizeGameplayAllocations = YamlHelper.GetBool(gm, "optimizeGameplayAllocations", o.optimizeGameplayAllocations);
                    o.optimizeRDInputAllocations = YamlHelper.GetBool(gm, "optimizeRDInputAllocations", o.optimizeRDInputAllocations);
                    o.optimizePlayerInputAllocations = YamlHelper.GetBool(gm, "optimizePlayerInputAllocations", o.optimizePlayerInputAllocations);
                    o.optimizeTileUpdate = YamlHelper.GetBool(gm, "optimizeTileUpdate", o.optimizeTileUpdate);
                    o.skipEventIfPaused = YamlHelper.GetBool(gm, "skipEventIfPaused", o.skipEventIfPaused);
                    o.optimizeEventIcons = YamlHelper.GetBool(gm, "optimizeEventIcons", o.optimizeEventIcons);
                    o.optimizeScnGameUpdate = YamlHelper.GetBool(gm, "optimizeScnGameUpdate", o.optimizeScnGameUpdate);
                    o.optimizeMoveDecorations = YamlHelper.GetBool(gm, "optimizeMoveDecorations", o.optimizeMoveDecorations);
                    o.optimizeFloorMesh = YamlHelper.GetBool(gm, "optimizeFloorMesh", o.optimizeFloorMesh);
                    o.optimizeFfxDecorations = YamlHelper.GetBool(gm, "optimizeFfxDecorations", o.optimizeFfxDecorations);
                    o.optimizeParticle = YamlHelper.GetBool(gm, "optimizeParticle", o.optimizeParticle);
                    o.optimizeParticleInactive = YamlHelper.GetBool(gm, "optimizeParticleInactive", o.optimizeParticleInactive);
                    o.optimizeParticleCulling = YamlHelper.GetBool(gm, "optimizeParticleCulling", o.optimizeParticleCulling);
                    o.optimizeParticleLod = YamlHelper.GetBool(gm, "optimizeParticleLod", o.optimizeParticleLod);
                    o.cacheGameObjectReferences = YamlHelper.GetBool(gm, "cacheGameObjectReferences", o.cacheGameObjectReferences);
                    o.optimizeEventProcessing = YamlHelper.GetBool(gm, "optimizeEventProcessing", o.optimizeEventProcessing);
                    o.optimizeMoveTrackTweens = YamlHelper.GetBool(gm, "optimizeMoveTrackTweens", o.optimizeMoveTrackTweens);
                    o.batchMoveDecorations = YamlHelper.GetBool(gm, "batchMoveDecorations", o.batchMoveDecorations);
                    o.enableExtremeOptimization = YamlHelper.GetBool(gm, "enableExtremeOptimization", o.enableExtremeOptimization);
                    o.maxTweensPerFrame = YamlHelper.GetInt(gm, "maxTweensPerFrame", o.maxTweensPerFrame);
                    o.optimizeDeathReset = YamlHelper.GetBool(gm, "optimizeDeathReset", o.optimizeDeathReset);
                    o.optimizeDecorationReset = YamlHelper.GetBool(gm, "optimizeDecorationReset", o.optimizeDecorationReset);
                    o.optimizeHoldRenderer = YamlHelper.GetBool(gm, "optimizeHoldRenderer", o.optimizeHoldRenderer);
                }
            }
        }

        private static void ReadExtra(Settings s, Dictionary<string, object?> doc)
        {
            var o = s.optimizer;
            var u = s.ui;
            var lm = s.lobbyMusic;
            var j = s.judgeText;
            var c = s.compatibility;
            var sc = s.editorShortcuts;

            var ed = YamlHelper.GetDict(doc, "editor");
            if (ed != null)
            {
                o.enableEditorFloorOptimization = YamlHelper.GetBool(ed, "enableEditorFloorOptimization", o.enableEditorFloorOptimization);
                o.incrementalFloorInsert = YamlHelper.GetBool(ed, "incrementalFloorInsert", o.incrementalFloorInsert);
                o.rangeBasedRedraw = YamlHelper.GetBool(ed, "rangeBasedRedraw", o.rangeBasedRedraw);
                o.skipRedundantRemakePath = YamlHelper.GetBool(ed, "skipRedundantRemakePath", o.skipRedundantRemakePath);
                o.optimizeOffsetFloorEvents = YamlHelper.GetBool(ed, "optimizeOffsetFloorEvents", o.optimizeOffsetFloorEvents);
                o.skipApplyEventsOnInsert = YamlHelper.GetBool(ed, "skipApplyEventsOnInsert", o.skipApplyEventsOnInsert);
                o.optimizeEditorInteractions = YamlHelper.GetBool(ed, "optimizeEditorInteractions", o.optimizeEditorInteractions);
                o.optimizeEditorPlayTransition = YamlHelper.GetBool(ed, "optimizeEditorPlayTransition", o.optimizeEditorPlayTransition);
                o.optimizeEditorCameraDrag = YamlHelper.GetBool(ed, "optimizeEditorCameraDrag", o.optimizeEditorCameraDrag);
                o.optimizeEditorSelection = YamlHelper.GetBool(ed, "optimizeEditorSelection", o.optimizeEditorSelection);
                o.optimizeEditorMouseDetection = YamlHelper.GetBool(ed, "optimizeEditorMouseDetection", o.optimizeEditorMouseDetection);
                o.optimizeEditorEventIndicators = YamlHelper.GetBool(ed, "optimizeEditorEventIndicators", o.optimizeEditorEventIndicators);
                var sd = YamlHelper.GetDict(ed, "shortcuts");
                if (sd != null)
                {
                    sc.enableEditorShortcuts = YamlHelper.GetBool(sd, "enableEditorShortcuts", sc.enableEditorShortcuts);
                    sc.selectAllKey = YamlHelper.GetInt(sd, "selectAllKey", sc.selectAllKey);
                    sc.selectAllModifiers = YamlHelper.GetInt(sd, "selectAllModifiers", sc.selectAllModifiers);
                    sc.deselectAllKey = YamlHelper.GetInt(sd, "deselectAllKey", sc.deselectAllKey);
                    sc.deselectAllModifiers = YamlHelper.GetInt(sd, "deselectAllModifiers", sc.deselectAllModifiers);
                    sc.toggleVisibilityKey = YamlHelper.GetInt(sd, "toggleVisibilityKey", sc.toggleVisibilityKey);
                    sc.toggleVisibilityModifiers = YamlHelper.GetInt(sd, "toggleVisibilityModifiers", sc.toggleVisibilityModifiers);
                    sc.focusDecorationKey = YamlHelper.GetInt(sd, "focusDecorationKey", sc.focusDecorationKey);
                    sc.focusDecorationModifiers = YamlHelper.GetInt(sd, "focusDecorationModifiers", sc.focusDecorationModifiers);
                    sc.goToFloorKey = YamlHelper.GetInt(sd, "goToFloorKey", sc.goToFloorKey);
                    sc.goToFloorModifiers = YamlHelper.GetInt(sd, "goToFloorModifiers", sc.goToFloorModifiers);
                    sc.cameraFollowOnFloorSelect = YamlHelper.GetBool(sd, "cameraFollowOnFloorSelect", sc.cameraFollowOnFloorSelect);
                    sc.selectAllFloorsKey = YamlHelper.GetInt(sd, "selectAllFloorsKey", sc.selectAllFloorsKey);
                    sc.selectAllFloorsModifiers = YamlHelper.GetInt(sd, "selectAllFloorsModifiers", sc.selectAllFloorsModifiers);
                    sc.popupSaveKey = YamlHelper.GetInt(sd, "popupSaveKey", sc.popupSaveKey);
                    sc.popupSaveModifiers = YamlHelper.GetInt(sd, "popupSaveModifiers", sc.popupSaveModifiers);
                    sc.popupDiscardKey = YamlHelper.GetInt(sd, "popupDiscardKey", sc.popupDiscardKey);
                    sc.popupDiscardModifiers = YamlHelper.GetInt(sd, "popupDiscardModifiers", sc.popupDiscardModifiers);
                }
            }

            var ui = YamlHelper.GetDict(doc, "uiTweaks");
            if (ui != null)
            {
                u.removeNews = YamlHelper.GetBool(ui, "removeNews", u.removeNews);
                u.hideBetaWatermark = YamlHelper.GetBool(ui, "hideBetaWatermark", u.hideBetaWatermark);
                u.moveAutoplayText = YamlHelper.GetBool(ui, "moveAutoplayText", u.moveAutoplayText);
                u.autoplayTextX = YamlHelper.GetFloat(ui, "autoplayTextX", u.autoplayTextX);
                u.autoplayTextY = YamlHelper.GetFloat(ui, "autoplayTextY", u.autoplayTextY);
                u.forceDifficultyUI = YamlHelper.GetBool(ui, "forceDifficultyUI", u.forceDifficultyUI);
                u.enableCircleArc = YamlHelper.GetBool(ui, "enableCircleArc", u.enableCircleArc);
                u.circleArcMinAngle = YamlHelper.GetFloat(ui, "circleArcMinAngle", u.circleArcMinAngle);
                u.circleArcMaxAngle = YamlHelper.GetFloat(ui, "circleArcMaxAngle", u.circleArcMaxAngle);
                u.alwaysCountdown = YamlHelper.GetBool(ui, "alwaysCountdown", u.alwaysCountdown);
                u.enablePausePlanetTrail = YamlHelper.GetBool(ui, "enablePausePlanetTrail", u.enablePausePlanetTrail);
            }

            var audio = YamlHelper.GetDict(doc, "audio");
            if (audio != null)
            {
                var lmd = YamlHelper.GetDict(audio, "lobbyMusic");
                if (lmd != null)
                {
                    lm.enableLobbyMusicPatch = YamlHelper.GetBool(lmd, "enableLobbyMusicPatch", lm.enableLobbyMusicPatch);
                    lm.enableCustomBpm = YamlHelper.GetBool(lmd, "enableCustomBpm", lm.enableCustomBpm);
                    lm.customBpm = YamlHelper.GetFloat(lmd, "customBpm", lm.customBpm);
                    lm.fastMusic = YamlHelper.GetBool(lmd, "fastMusic", lm.fastMusic);
                    lm.customMusic = YamlHelper.GetBool(lmd, "customMusic", lm.customMusic);
                    lm.defaultMusicPath = YamlHelper.GetString(lmd, "defaultMusicPath", lm.defaultMusicPath);
                    lm.fastMusicPath = YamlHelper.GetString(lmd, "fastMusicPath", lm.fastMusicPath);
                }
                var hs = YamlHelper.GetDict(audio, "hitSound");
                if (hs != null)
                    s.hitSound.enableHitSoundPitch = YamlHelper.GetBool(hs, "enableHitSoundPitch", s.hitSound.enableHitSoundPitch);
            }

            var jd = YamlHelper.GetDict(doc, "judgeText");
            if (jd != null)
            {
                j.enableJudgeTextCustomization = YamlHelper.GetBool(jd, "enableJudgeTextCustomization", j.enableJudgeTextCustomization);
                j.showAsOffset = YamlHelper.GetBool(jd, "showAsOffset", j.showAsOffset);
                j.tooEarly = YamlHelper.GetString(jd, "tooEarly", j.tooEarly);
                j.veryEarly = YamlHelper.GetString(jd, "veryEarly", j.veryEarly);
                j.earlyPerfect = YamlHelper.GetString(jd, "earlyPerfect", j.earlyPerfect);
                j.perfect = YamlHelper.GetString(jd, "perfect", j.perfect);
                j.latePerfect = YamlHelper.GetString(jd, "latePerfect", j.latePerfect);
                j.veryLate = YamlHelper.GetString(jd, "veryLate", j.veryLate);
                j.tooLate = YamlHelper.GetString(jd, "tooLate", j.tooLate);
                j.multipress = YamlHelper.GetString(jd, "multipress", j.multipress);
                j.failMiss = YamlHelper.GetString(jd, "failMiss", j.failMiss);
                j.failOverload = YamlHelper.GetString(jd, "failOverload", j.failOverload);
            }

            var cd = YamlHelper.GetDict(doc, "compatibility");
            if (cd != null)
            {
                c.enableLegacyPauseFix = YamlHelper.GetBool(cd, "enableLegacyPauseFix", c.enableLegacyPauseFix);
                c.enableNoFailTooEarly = YamlHelper.GetBool(cd, "enableNoFailTooEarly", c.enableNoFailTooEarly);
                c.forceAngleData = YamlHelper.GetBool(cd, "forceAngleData", c.forceAngleData);
                c.scaleFilterSpeedWithPitch = YamlHelper.GetBool(cd, "scaleFilterSpeedWithPitch", c.scaleFilterSpeedWithPitch);
                c.fixCameraRelativeDrag = YamlHelper.GetBool(cd, "fixCameraRelativeDrag", c.fixCameraRelativeDrag);
                c.ignoreRequiredMods = YamlHelper.GetBool(cd, "ignoreRequiredMods", c.ignoreRequiredMods);
                c.enableV3LevelCompat = YamlHelper.GetBool(cd, "enableV3LevelCompat", c.enableV3LevelCompat);
                c.legacyFlashMode = YamlHelper.GetEnum(cd, "legacyFlashMode", c.legacyFlashMode);
                c.legacyCamRelativeToMode = YamlHelper.GetEnum(cd, "legacyCamRelativeToMode", c.legacyCamRelativeToMode);
            }

            var aio = YamlHelper.GetDict(doc, "asyncInput");
            if (aio != null)
                s.asyncInput.enableAIO = YamlHelper.GetBool(aio, "enableAIO", s.asyncInput.enableAIO);
        }
    }
}
