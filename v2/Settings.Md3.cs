using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Iris.Iml;
using Iridium.Config;
using Iridium.Patches;
using Iridium.UI;
using UnityEngine;
using static Iridium.UI.IridiumLayout;

namespace Iridium
{
    public partial class Settings
    {
        public const string UiImplementationPanel = "panel";
        public const string UiImplementationUmm = "umm";

        public static bool UmmAvailable
        {
            get
            {
                var handler = Main.Handler;
                return handler != null && handler.GetType().Name == "UmmHandler";
            }
        }

        public string EffectiveUiImplementation =>
            ui.uiImplementation == UiImplementationUmm && UmmAvailable
                ? UiImplementationUmm
                : UiImplementationPanel;

        private string _activeUiImplementation = UiImplementationPanel;
        public string ActiveUiImplementation => _activeUiImplementation;
        public void LatchUiImplementation() => _activeUiImplementation = EffectiveUiImplementation;
        public string uiImplementation => EffectiveUiImplementation;
        public bool ummAvailable => UmmAvailable;
        public bool uiImplementationPending => ActiveUiImplementation != EffectiveUiImplementation;

        private int _ummPageLastFrame = -1000;
        public bool IsUmmPageVisible => Time.frameCount - _ummPageLastFrame <= 1;

        private string _currentTab = "core";
        public string currentTab => _currentTab;
        private string _optimizerSubTab = "basics";
        public string optimizerSubTab => _optimizerSubTab;

        private string _searchQuery = "";
        public string searchQuery => _searchQuery;
        public bool IsSearching => _searchQuery.Trim().Length > 0;

        public void SetSearchQuery(string value) => _searchQuery = value ?? "";

        public sealed class SearchResultItem
        {
            public string LabelKey = "";
            public string TabKey = "";
            public string TabName = "";
            public string SubTabKey = "";
            public string SubTabName = "";
            public string JumpKey = "";
        }

        private const int SearchLocFontSize = 11;

        private static string HighlightMatch(string label, string q)
        {
            if (string.IsNullOrEmpty(label)) return label ?? "";
            label = System.Security.SecurityElement.Escape(label);
            if (string.IsNullOrEmpty(q)) return label;
            int idx = label.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return label;
            return label.Substring(0, idx) + "<color=#D973A5>" + label.Substring(idx, q.Length) + "</color>" + label.Substring(idx + q.Length);
        }

        public List<SearchResultItem> GetSearchResults()
        {
            var results = new List<SearchResultItem>();
            string q = _searchQuery.Trim();
            if (q.Length == 0) return results;
            foreach (var entry in SettingsSearchIndex.Entries)
            {
                if (!MatchesKey(entry.LabelKey, q)) continue;
                results.Add(new SearchResultItem
                {
                    LabelKey = Localization.Get(entry.LabelKey),
                    TabKey = entry.Tab,
                    TabName = Localization.Get(TabDisplayNameKey(entry.Tab)),
                    SubTabKey = entry.SubTab ?? "",
                    SubTabName = entry.SubTab != null ? Localization.Get(SubTabDisplayNameKey(entry.SubTab)) : "",
                    JumpKey = entry.LabelKey,
                });
                if (results.Count >= 30) break;
            }
            return results;
        }

        private static string TabDisplayNameKey(string tab) => tab switch
        {
            "core" => "NavCore",
            "workflow" => "NavWorkflow",
            "experience" => "NavExperience",
            "appearance" => "NavAppearance",
            "general" => "NavExperience",
            "optimizer" => "NavCore",
            "editor" => "NavWorkflow",
            "compatibility" => "NavCompat",
            "audio" => "NavExperience",
            _ => tab,
        };

        public static string SubTabDisplayNameKey(string subTab) => subTab switch
        {
            "basics" => "SubTabBasics",
            "gameplay" => "SubTabGameplay",
            "fx" => "SubTabFx",
            "advanced" => "SubTabAdvanced",
            _ => subTab,
        };

        public void JumpToSearchResult(string labelKey)
        {
            foreach (var entry in SettingsSearchIndex.Entries)
            {
                if (entry.LabelKey != labelKey) continue;
                _currentTab = entry.Tab switch
                {
                    "optimizer" => "core",
                    "editor" => "workflow",
                    "general" => "experience",
                    "audio" => "experience",
                    _ => entry.Tab
                };
                if (entry.SubTab != null) _optimizerSubTab = entry.SubTab;
                if (entry.Tab == "optimizer" && !optimizer.enableOptimizer)
                {
                    optimizer.enableOptimizer = true;
                    if (optimizer.disableShadows) QualitySettings.shadows = ShadowQuality.Disable;
                    AsyncPatchManager.UpdateOptimizerPatchesAsync();
                }
                if (entry.Tab == "optimizer")
                {
                    foreach (string s in new[] { "image", "rendering", "easing", "particle", "scene", "loading", "tween", "extreme", "memory", "advancedMemory", "hitchGuard", "microTuning" })
                        _sectionExpanded[s] = true;
                }
                string infoKey = entry.InfoKey ?? entry.LabelKey + "Info";
                if (Localization.Get(infoKey) != infoKey) _infoExpanded.Add(infoKey);
                _highlightedKey = labelKey;
                _highlightExpireTime = Time.unscaledTime + 6f;
                _searchQuery = "";
                return;
            }
        }

        private string _highlightedKey = "";
        private float _highlightExpireTime;
        public string highlightedKey => (Time.unscaledTime < _highlightExpireTime) ? _highlightedKey : "";
        public bool IsHighlighted(string labelKey) => highlightedKey == labelKey;

        private static bool MatchesKey(string key, string q)
        {
            string label = Localization.Get(key);
            if (label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return key.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private readonly Dictionary<string, bool> _sectionExpanded = new();
        public bool expandImageOpts => IsSectionExpanded("image");
        public bool expandRenderingOpts => IsSectionExpanded("rendering");
        public bool expandEasingOpts => IsSectionExpanded("easing");
        public bool expandParticleOpts => IsSectionExpanded("particle");
        public bool expandSceneOpts => IsSectionExpanded("scene");
        public bool expandLoadingOpts => IsSectionExpanded("loading");
        public bool expandTweenOpts => IsSectionExpanded("tween");
        public bool expandExtremeOpts => IsSectionExpanded("extreme");
        public bool expandMemoryOpts => IsSectionExpanded("memory");
        public bool expandMicroTuning => IsSectionExpanded("microTuning");
        public bool expandAdvancedMemoryOpts => IsSectionExpanded("advancedMemory");
        public bool expandHitchGuardOpts => IsSectionExpanded("hitchGuard");
        private bool IsSectionExpanded(string key) => _sectionExpanded.TryGetValue(key, out var v) && v;
        private void ToggleSection(string key) => _sectionExpanded[key] = !IsSectionExpanded(key);

        private readonly HashSet<string> _infoExpanded = new();
        public bool IsInfoExpanded(string key) => _infoExpanded.Contains(key);
        private void ToggleInfo(string key)
        {
            if (!_infoExpanded.Remove(key)) _infoExpanded.Add(key);
        }

        private DateTime _versionCopiedUntil = DateTime.MinValue;
        private bool _isBindingPauseKey = false;
        private string? _bindingTarget = null;
        private string? _bindingPreview = null;
        private int _bindingOldKey, _bindingOldMods;
        private int _pendingKey;
        private int _pendingMods;
        private float _bindingFinishedTime = -99f;

        private IrisGoRenderer? _renderer;
        private bool _rendererInitialized;
        private IrisGuiRenderer? _guiRenderer;
        private bool _guiRendererInitialized;
        private IImlRenderer? _registrationTarget;
        private IImlRenderer Target => _registrationTarget ?? _renderer!;

        private void RegisterTargetHandler<T>(string name, Action<T> handler)
        {
            if (Target is IrisGoRenderer go) go.RegisterHandler(name, handler);
            else if (Target is IrisGuiRenderer gui) gui.RegisterHandler(name, handler);
        }

        public IrisGoRenderer UI
        {
            get
            {
                InitializeRenderer();
                return _renderer!;
            }
        }

        public bool AttachUi(Transform parent)
        {
            InitializeRenderer();
            if (parent == null) return false;
            _renderer!.ParentTransform = parent;
            _renderer.UiScale = 1.25f;
            _renderer.Fit = IrisGoRenderer.WrapperFit.StretchWidth;
            _renderer.AutoRebuildOnChange = true;
            _renderer.OnHandlerInvoked = () => _renderer.MarkDirty();
            _renderer.Visible = true;

            string imlPath = Path.Combine(ResourceLoader.ResourcesPath, "ui", "Settings.iml");
            if (!File.Exists(imlPath))
            {
                Main.Logger?.Error($"[Settings] IML file not found: {imlPath}");
                return false;
            }
            _renderer.LoadFile(imlPath);
            _renderer.Rebuild();
            return true;
        }

        private void InitializeRenderer()
        {
            if (_rendererInitialized) return;
            _renderer = new IrisGoRenderer();
            _registrationTarget = _renderer;
            try { BindRenderer(); }
            finally { _registrationTarget = null; }
            _rendererInitialized = true;
        }

        private void InitializeGuiRenderer()
        {
            if (_guiRendererInitialized) return;
            _guiRenderer = new IrisGuiRenderer();
            _registrationTarget = _guiRenderer;
            try { BindRenderer(); }
            finally { _registrationTarget = null; }
            _guiRenderer.SetLayout(new IridiumLayoutAdapter());
            _guiRendererInitialized = true;
        }

        private void BindRenderer()
        {
            if (Main.Logger != null)
                Target.LogDelegate = msg => Main.Logger.Log(msg);
            Target.SetHotReload(false);
            Target.SetDataContext(new { settings = this });

            Target.RegisterFunction("localize", args =>
                args.Length > 0 && args[0] is string key ? Localization.Get(key) : "");

            Target.RegisterFunction("getVersion", args =>
                DateTime.UtcNow < _versionCopiedUntil
                    ? "✓ " + Localization.Get("VersionCopied")
                    : VersionManager.GetDisplayVersionString());
            Target.RegisterFunction("isVersionCopied", args => DateTime.UtcNow < _versionCopiedUntil);
            Target.RegisterHandler("OnCopyVersion", () =>
            {
                try { GUIUtility.systemCopyBuffer = VersionManager.GetFullVersionString(); }
                catch { }
                _versionCopiedUntil = DateTime.UtcNow.AddSeconds(1.8);
            });
            Target.RegisterFunction("getSavedVramText", args =>
                OptimizerPatches.savedVRAM_MB > 0.1f
                    ? Localization.Get("SavedMemoryMsg", OptimizerPatches.savedVRAM_MB.ToString("F2"))
                    : Localization.Get("CompressImageInfo"));
            Target.RegisterFunction("isSeedActive", args =>
                args.Length > 0 && args[0] is string hex
                && string.Equals(appearance.seedColor, hex, StringComparison.OrdinalIgnoreCase));

            Target.RegisterHandler("OnThemeModeToggled", obj =>
            {
                appearance.themeMode = (obj is bool b && b) ? "light" : "dark";
                ApplyAppearanceLive();
            });
            Target.RegisterHandler("OnSeedColorClick", obj =>
            {
                if (obj is string hex && !string.IsNullOrWhiteSpace(hex))
                {
                    appearance.seedColor = hex.Trim().ToUpperInvariant();
                    ApplyAppearanceLive();
                }
            });
            Target.RegisterHandler("OnSeedColorChanged", obj =>
            {
                string raw = obj as string ?? "";
                if (string.IsNullOrWhiteSpace(raw)) return;
                if (!raw.StartsWith("#")) raw = "#" + raw;
                if (raw.Length >= 7 && ColorUtility.TryParseHtmlString(raw, out _))
                {
                    appearance.seedColor = raw.ToUpperInvariant();
                    ApplyAppearanceLive();
                }
            });
            Target.RegisterHandler("OnUiScaleChanged", obj =>
            {
                float v = obj is float f ? f : (obj is double d ? (float)d : appearance.uiScale);
                appearance.uiScale = Mathf.Clamp(v, 0.75f, 1.5f);
                ApplyAppearanceLive();
            });
            Target.RegisterHandler("OnCornerScaleChanged", obj =>
            {
                float v = obj is float f ? f : (obj is double d ? (float)d : appearance.cornerScale);
                appearance.cornerScale = Mathf.Clamp(v, 0f, 1.5f);
                ApplyAppearanceLive();
            });
            Target.RegisterHandler("OnAnimationSpeedChanged", obj =>
            {
                float v = obj is float f ? f : (obj is double d ? (float)d : appearance.animationSpeed);
                appearance.animationSpeed = Mathf.Clamp(v, 0f, 2f);
                ApplyAppearanceLive();
            });
            Target.RegisterHandler("OnOpenConfigFolder", () =>
            {
                try
                {
                    if (Main.Handler != null)
                    {
                        string dir = Iridium.Config.IridiumConfigStore.GetConfigDir(Main.Handler.ModPath);
                        Directory.CreateDirectory(dir);
                        Application.OpenURL("file://" + dir.Replace('\\', '/'));
                    }
                }
                catch (Exception ex) { Main.Logger?.Warning($"[Config] Failed to open config dir: {ex.Message}"); }
            });
            Target.RegisterFunction("getAsyncStatus", args =>
                AsyncPatchManager.IsProcessing ? "⏳ " + Localization.Get("AsyncPatchProcessing") : "");
            Target.RegisterFunction("getLanguages", args =>
            {
                var result = new List<object>();
                foreach (var l in Localization.AvailableLanguages)
                    result.Add(new { key = l, displayName = Localization.GetDisplayName(l) });
                return result;
            });
            Target.RegisterFunction("getShortcutDisplay", args =>
            {
                if (args.Length >= 2 && args[0] is int key && args[1] is int mods)
                {
                    if (IsRecordingRow(key, mods)) return _bindingPreview;
                    return ShortcutDisplay(key, mods);
                }
                return "";
            });

            RegisterTargetHandler<string>("OnTabClick", key => { _currentTab = key; });
            RegisterTargetHandler<string>("OnOptimizerSubTabClick", key => { _optimizerSubTab = key; });
            RegisterTargetHandler<string>("OnSearchChanged", value => SetSearchQuery(value));
            Target.RegisterHandler("OnSearchClear", () => SetSearchQuery(""));
            RegisterTargetHandler<string>("OnSearchResultClick", key => JumpToSearchResult(key));
            Target.RegisterFunction("getSearchResults", args =>
            {
                var list = new List<object>();
                string q = _searchQuery.Trim();
                foreach (var r in GetSearchResults())
                {
                    string loc = r.SubTabName.Length > 0 ? $"{r.TabName} / {r.SubTabName}" : r.TabName;
                    string nameHtml = HighlightMatch(r.LabelKey, q);
                    string title = nameHtml + "\n" + $"<size={SearchLocFontSize}><color=#8A9097>{loc}</color></size>";
                    list.Add(new
                    {
                        label = r.LabelKey,
                        name = r.LabelKey,
                        loc = loc,
                        title = title,
                        tab = r.TabName,
                        subTab = r.SubTabName,
                        jumpKey = r.JumpKey,
                    });
                }
                return list;
            });
            RegisterTargetHandler<string>("OnSectionToggle", key => ToggleSection(key));
            Target.RegisterFunction("getPanelHotkey", args =>
                _isBindingPauseKey && !string.IsNullOrEmpty(_bindingPreview) ? _bindingPreview : panelToggleHotkey);
            Target.RegisterHandler("OnBindPanelHotkey", () => ToggleBinding("panelToggle"));
            RegisterTargetHandler<string>("OnLanguageClick", lang =>
            {
                if (string.IsNullOrEmpty(lang) || lang == language) return;
                language = lang;
                Save();
            });
            RegisterTargetHandler<string>("OnInfoToggle", key => ToggleInfo(key));
            Target.RegisterFunction("isInfoExpanded", args =>
                args.Length > 0 && args[0] is string key && IsInfoExpanded(key));
            Target.RegisterFunction("isHighlighted", args =>
                args.Length > 0 && args[0] is string key && IsHighlighted(key));
            Target.RegisterFunction("optLabel", args =>
            {
                if (args.Length < 1 || args[0] is not string key) return "";
                string label = Localization.Get(key);
                if (IsHighlighted(key)) return $"<color=#D973A5>{label}</color>";
                return label;
            });
            Target.RegisterFunction("getLegacyFlashModeText", args => Localization.Get(LegacyModeKey(compatibility.legacyFlashMode)));
            Target.RegisterFunction("getLegacyCamRelativeToModeText", args => Localization.Get(LegacyModeKey(compatibility.legacyCamRelativeToMode)));

            RegisterShortcutHandlers();
            RegisterOptimizerHandlers();
            RegisterUIHandlers();
            RegisterLevelSelectHandlers();
            RegisterCompatibilityHandlers();
            RegisterHitSoundHandlers();
            RegisterEditorShortcutsHandlers();
            RegisterAsyncInputHandlers();
        }

        private static string LegacyModeKey(LegacyBehaviorMode mode) => mode switch
        {
            LegacyBehaviorMode.AlwaysOff => "ModeAlwaysOff",
            LegacyBehaviorMode.AlwaysOn => "ModeAlwaysOn",
            _ => "ModeDefault",
        };

        private void RegisterShortcutHandlers()
        {
            var keys = new[] {
                ("selectAll",       (Action)(() => ToggleBinding("selectAll"))),
                ("deselectAll",     () => ToggleBinding("deselectAll")),
                ("toggleVisibility",() => ToggleBinding("toggleVisibility")),
                ("focusDecoration", () => ToggleBinding("focusDecoration")),
                ("goToFloor",       () => ToggleBinding("goToFloor")),
                ("selectAllFloors", () => ToggleBinding("selectAllFloors")),
                ("popupSave",       () => ToggleBinding("popupSave")),
                ("popupDiscard",    () => ToggleBinding("popupDiscard")),
            };
            foreach (var (name, handler) in keys)
            {
                var cap = char.ToUpper(name[0]) + name.Substring(1);
                Target.RegisterHandler($"OnBind{cap}Key", (obj) => handler());
            }
        }

        private void RegisterOptimizerHandlers()
        {
            Target.RegisterHandler("OnOptimizerToggled", obj =>
            {
                bool value = obj is bool b && b;
                optimizer.enableOptimizer = value;
                if (value)
                {
                    if (optimizer.disableShadows) QualitySettings.shadows = ShadowQuality.Disable;
                }
                else
                {
                    LoadingOptimizationPatches.FrameSpreadDecorationLoadingPatch.OnSettingDisabled();
                    Iridium.Patches.Optimizer.FastChartLoadingPatch.OnSettingDisabled();
                    QualitySettings.shadows = ShadowQuality.All;
                    OptimizerPatches.TileUpdateOptimizationPatch.RestorePrefabs();
                    Iridium.Patches.Optimizer.EngineLoopTrimPatch.Restore();
                }
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnCompressToggled", obj =>
            {
                optimizer.dontCompress = !(obj is bool b && b);
                OptimizerPatches.ResetTextureOptimizationState();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnHybridCompressionToggled", obj =>
            {
                optimizer.enableHybridCompression = obj is bool b && b;
                OptimizerPatches.ResetTextureOptimizationState();
                Save();
            });
            Target.RegisterHandler("OnShowSavedMemoryToggled", obj =>
            {
                optimizer.dontShowSavedMemory = !(obj is bool b && b);
                Save();
            });
            Target.RegisterHandler("OnLossyCompressionToggled", obj =>
            {
                optimizer.useLossyCompression = obj is bool b && b;
                OptimizerPatches.ResetTextureOptimizationState();
                Save();
            });
            Target.RegisterHandler("OnLossyQualityChanged", obj =>
            {
                if (obj is float f) optimizer.lossyQuality = Mathf.Clamp((int)f, 10, 100);
                else if (obj is double d) optimizer.lossyQuality = Mathf.Clamp((int)Math.Round(d), 10, 100);
                OptimizerPatches.ResetTextureOptimizationState();
                Save();
            });
            Target.RegisterHandler("OnMultipleOf4Toggled", obj =>
            {
                optimizer.dontResizeMultipleOf4 = !(obj is bool b && b);
                OptimizerPatches.ResetTextureOptimizationState();
                Save();
            });
            Target.RegisterHandler("OnDivideByChanged", obj =>
            {
                if (obj is float f) optimizer.divideBy = Math.Round(f, 1);
                else if (obj is double d) optimizer.divideBy = Math.Round(d, 1);
                OptimizerPatches.ResetTextureOptimizationState();
                Save();
            });
            Target.RegisterHandler("OnDontResizeColliderToggled", obj =>
            {
                optimizer.dontResizeCollider = !(obj is bool b && b);
                Save();
            });
            Target.RegisterHandler("OnDisableShadowsToggled", obj =>
            {
                bool value = obj is bool b && b;
                optimizer.disableShadows = value;
                QualitySettings.shadows = (optimizer.enableOptimizer && value) ? ShadowQuality.Disable : ShadowQuality.All;
                Save();
            });
            Target.RegisterHandler("OnRenderScaleToggled", obj =>
            {
                optimizer.enableRenderScale = obj is bool b && b;
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnRenderScalePercentChanged", obj =>
            {
                if (obj is float f) optimizer.renderScalePercent = Mathf.Clamp((int)f, 30, 100);
                else if (obj is double d) optimizer.renderScalePercent = Mathf.Clamp((int)Math.Round(d), 30, 100);
                Save();
            });
            Target.RegisterHandler("OnCustomEasingEngineToggled", obj =>
            {
                bool value = obj is bool b && b;
                optimizer.enableCustomEasingEngine = value;
                if (!value) Iridium.Core.CustomEasingEngine.KillAll();
                ApplyCustomEasingMutualExclusion(optimizer);
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnEnableCustomPlaybackEngineToggled", obj =>
            {
                bool value = obj is bool b && b;
                optimizer.enableCustomPlaybackEngine = value;
                if (value && !optimizer.enableCustomEasingEngine) optimizer.enableCustomEasingEngine = true;
                bool appliedNow = Iridium.Playback.PlaybackSessionManager.NotifyToggle(value);
                if (!appliedNow)
                    Iridium.UI.VRAMNotificationUI.Show(Localization.Get("CustomPlaybackPendingReloadMsg"));
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
                _renderer?.MarkDirty();
            });
            Target.RegisterHandler("OnTrimEngineLoopToggled", obj =>
            {
                optimizer.trimEngineLoop = obj is bool b && b;
                if (!optimizer.trimEngineLoop) Iridium.Patches.Optimizer.EngineLoopTrimPatch.Restore();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });

            Target.RegisterHandler("OnOptimizeFiltersToggled", obj => { optimizer.optimizeFilters = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeDecorationUpdateToggled", obj => { optimizer.optimizeDecorationUpdate = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnCacheGameObjectReferencesToggled", obj => { optimizer.cacheGameObjectReferences = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeTileUpdateToggled", obj => { bool v = obj is bool b && b; optimizer.optimizeTileUpdate = v; if (!v) OptimizerPatches.TileUpdateOptimizationPatch.RestorePrefabs(); AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeMoveTrackToggled", obj => { optimizer.optimizeMoveTrack = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeRecolorTrackToggled", obj => { optimizer.optimizeRecolorTrack = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnSkipEventIfPausedToggled", obj => { optimizer.skipEventIfPaused = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeEventIconsToggled", obj => { optimizer.optimizeEventIcons = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeScnGameUpdateToggled", obj => { optimizer.optimizeScnGameUpdate = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizePlayerInputAllocationsToggled", obj => { optimizer.optimizePlayerInputAllocations = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeRDInputAllocationsToggled", obj => { optimizer.optimizeRDInputAllocations = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeMoveDecorationsToggled", obj => { optimizer.optimizeMoveDecorations = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeFfxDecorationsToggled", obj => { optimizer.optimizeFfxDecorations = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnDecorationShaderCacheToggled", obj => { optimizer.optimizeDecorationShaderCache = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeFloorMeshToggled", obj => { optimizer.optimizeFloorMesh = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeGameplayAllocationsToggled", obj => { optimizer.optimizeGameplayAllocations = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnFastLoadingToggled", obj => { optimizer.fastLoading = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeParticleToggled", obj => { optimizer.optimizeParticle = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeParticleInactiveToggled", obj => { optimizer.optimizeParticleInactive = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeParticleCullingToggled", obj => { optimizer.optimizeParticleCulling = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeParticleLodToggled", obj => { optimizer.optimizeParticleLod = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeEventProcessingToggled", obj => { optimizer.optimizeEventProcessing = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeEditorMouseDetectionToggled", obj => { optimizer.optimizeEditorMouseDetection = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeEditorEventIndicatorsToggled", obj => { optimizer.optimizeEditorEventIndicators = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeMoveTrackTweensToggled", obj => { optimizer.optimizeMoveTrackTweens = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnBatchMoveDecorationsToggled", obj => { optimizer.batchMoveDecorations = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnCacheFloorEventsToggled", obj => { optimizer.cacheFloorEvents = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnOptimizeCLSAsyncScanToggled", obj => { optimizer.optimizeCLSAsyncScan = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnCustomLevelReadOptimizationToggled", obj =>
            {
                optimizer.customLevelReadOptimization = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JsonPatches.PatchLevelDataCLSLoadLevel));
                Save();
            });
            Target.RegisterHandler("OnFrameSpreadDecorationLoadingToggled", obj =>
            {
                bool v = obj is bool b && b;
                optimizer.frameSpreadDecorationLoading = v;
                if (!v) LoadingOptimizationPatches.FrameSpreadDecorationLoadingPatch.OnSettingDisabled();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnDecorationsPerFrameChanged", obj =>
            {
                if (obj is float f) optimizer.decorationsPerFrame = Mathf.Clamp((int)f, 10, 500);
                else if (obj is double d) optimizer.decorationsPerFrame = Mathf.Clamp((int)Math.Round(d), 10, 500);
                Save();
            });
            Target.RegisterHandler("OnLargeLevelLoadingToggled", obj =>
            {
                bool v = obj is bool b && b;
                Iridium.Patches.ChunkedFloorSpawnPatch.FlushAll();
                optimizer.optimizeLargeLevelLoading = v;
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnChunkedFloorSpawnToggled", obj =>
            {
                Iridium.Patches.ChunkedFloorSpawnPatch.FlushAll();
                optimizer.chunkedFloorSpawn = obj is bool b && b;
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnOptimizeEditorInteractionsToggled", obj => { optimizer.optimizeEditorInteractions = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeEditorPlayTransitionToggled", obj =>
            {
                bool v = obj is bool b && b;
                optimizer.optimizeEditorPlayTransition = v;
                if (!v) Iridium.Patches.Optimizer.EditorPlayTransitionPatch.OnSettingDisabled();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnOptimizeEditorCameraDragToggled", obj => { optimizer.optimizeEditorCameraDrag = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeEditorSelectionToggled", obj =>
            {
                optimizer.optimizeEditorSelection = obj is bool b && b;
                Iridium.Patches.Optimizer.EditorSelectionOptimizationPatch.OnSettingChanged();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnEnableTrackAnimationTimelineToggled", obj =>
            {
                optimizer.enableTrackAnimationTimeline = obj is bool b && b;
                Iridium.Patches.Optimizer.EditorPlayTransitionPatch.OnTrackTimelineToggled();
                Save();
            });
            Target.RegisterHandler("OnEnableFastChartLoadingToggled", obj =>
            {
                bool v = obj is bool b && b;
                optimizer.enableFastChartLoading = v;
                if (!v) Iridium.Patches.Optimizer.FastChartLoadingPatch.OnSettingDisabled();
                AsyncPatchManager.UpdateOptimizerPatchesAsync();
                Save();
            });
            Target.RegisterHandler("OnOptimizeDeathResetToggled", obj => { optimizer.optimizeDeathReset = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeDecorationResetToggled", obj => { optimizer.optimizeDecorationReset = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeHoldRendererToggled", obj => { optimizer.optimizeHoldRenderer = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnDOTweenGlobalToggled", obj =>
            {
                optimizer.optimizeDOTweenGlobal = obj is bool b && b;
                if (optimizer.optimizeDOTweenGlobal) DOTweenOptimizationPatches.ApplyRuntimeSettings();
                else DOTweenOptimizationPatches.ResetRuntimeSettings();
                Save();
            });
            Target.RegisterHandler("OnTweenerCapacityChanged", obj =>
            {
                if (obj is float f) optimizer.dotweenTweenerCapacity = Mathf.Clamp((int)f, 200, 2000);
                else if (obj is double d) optimizer.dotweenTweenerCapacity = Mathf.Clamp((int)Math.Round(d), 200, 2000);
                DOTweenOptimizationPatches.ApplyRuntimeSettings();
                Save();
            });
            Target.RegisterHandler("OnSequenceCapacityChanged", obj =>
            {
                if (obj is float f) optimizer.dotweenSequenceCapacity = Mathf.Clamp((int)f, 50, 500);
                else if (obj is double d) optimizer.dotweenSequenceCapacity = Mathf.Clamp((int)Math.Round(d), 50, 500);
                DOTweenOptimizationPatches.ApplyRuntimeSettings();
                Save();
            });
            Target.RegisterHandler("OnDOTweenDefaultRecyclableToggled", obj =>
            {
                optimizer.dotweenDefaultRecyclable = obj is bool b && b;
                DOTweenOptimizationPatches.ApplyRuntimeSettings();
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(TweenSafetyPatches.ClearPausedTweensOnReset));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(TweenSafetyPatches.SafeDecorationOnDestroy));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(TweenSafetyPatches.SafeFfxPlusBaseKill));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(TweenSafetyPatches.SafeFfxPlusBaseScrubToTime));
                Save();
            });
            Target.RegisterHandler("OnDOTweenDisableSafeModeToggled", obj =>
            {
                optimizer.dotweenDisableSafeMode = obj is bool b && b;
                DOTweenOptimizationPatches.ApplyRuntimeSettings();
                Save();
            });
            Target.RegisterHandler("OnExtremeOptimizationToggled", obj => { optimizer.enableExtremeOptimization = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnMaxTweensPerFrameChanged", obj =>
            {
                if (obj is float f) optimizer.maxTweensPerFrame = Mathf.Clamp((int)f, 50, 500);
                else if (obj is double d) optimizer.maxTweensPerFrame = Mathf.Clamp((int)Math.Round(d), 50, 500);
                Save();
            });
            Target.RegisterHandler("OnMemoryOptToggled", obj =>
            {
                memory.enableMemoryOptimization = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.SmartGCPatch));
                Save();
            });
            Target.RegisterHandler("OnSmartGCToggled", obj =>
            {
                memory.enableSmartGC = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.SmartGCPatch));
                Save();
            });
            Target.RegisterHandler("OnGCIntervalChanged", obj =>
            {
                if (obj is float f) memory.gcInterval = f;
                else if (obj is double d) memory.gcInterval = (float)d;
                Save();
            });
            Target.RegisterHandler("OnGCInGameToggled", obj => { memory.gcInGame = obj is bool b && b; Save(); });

            Target.RegisterHandler("OnEditorFloorOptimizationToggled", obj => { optimizer.enableEditorFloorOptimization = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnIncrementalFloorInsertToggled", obj => { optimizer.incrementalFloorInsert = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnRangeBasedRedrawToggled", obj => { optimizer.rangeBasedRedraw = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnSkipRedundantRemakePathToggled", obj => { optimizer.skipRedundantRemakePath = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnOptimizeOffsetFloorEventsToggled", obj => { optimizer.optimizeOffsetFloorEvents = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
            Target.RegisterHandler("OnSkipApplyEventsOnInsertToggled", obj => { optimizer.skipApplyEventsOnInsert = obj is bool b && b; AsyncPatchManager.UpdateOptimizerPatchesAsync(); Save(); });
        }

        private void RegisterUIHandlers()
        {
            RegisterTargetHandler<string>("OnUiImplementationClick", key =>
            {
                if (key == UiImplementationUmm && !UmmAvailable) return;
                if (key != UiImplementationPanel && key != UiImplementationUmm) return;
                if (ui.uiImplementation == key) return;
                ui.uiImplementation = key;
                Save();
                _renderer?.MarkDirty();
            });
            Target.RegisterHandler("OnRemoveNewsToggled", obj =>
            {
                ui.removeNews = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.RemoveNewsPatch));
                MiscPatches.RemoveNewsPatch.UpdateNews();
                Save();
            });
            Target.RegisterHandler("OnHideBetaWatermarkToggled", obj =>
            {
                ui.hideBetaWatermark = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.HideBetaWatermarkPatch));
                MiscPatches.RefreshBetaWatermark();
                Save();
            });
            Target.RegisterHandler("OnForceDifficultyUIToggled", obj =>
            {
                ui.forceDifficultyUI = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.ForceDifficultyUIPatch));
                Save();
            });
            Target.RegisterHandler("OnAlwaysCountdownToggled", obj =>
            {
                ui.alwaysCountdown = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.AlwaysCountdownPatch));
                Save();
            });
            Target.RegisterHandler("OnEnablePausePlanetTrailToggled", obj =>
            {
                ui.enablePausePlanetTrail = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.PausePlanetTrailPatch));
                Save();
            });
            Target.RegisterHandler("OnMoveAutoplayTextToggled", obj =>
            {
                ui.moveAutoplayText = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.AutoplayTextPositionPatch));
                MiscPatches.RefreshAutoplayTextPosition();
                Save();
            });
            Target.RegisterHandler("OnAutoplayTextXChanged", obj =>
            {
                if (obj is float f) { ui.autoplayTextX = f; MiscPatches.RefreshAutoplayTextPosition(); Save(); }
            });
            Target.RegisterHandler("OnAutoplayTextYChanged", obj =>
            {
                if (obj is float f) { ui.autoplayTextY = f; MiscPatches.RefreshAutoplayTextPosition(); Save(); }
            });
            Target.RegisterHandler("OnEnableCircleArcToggled", obj =>
            {
                ui.enableCircleArc = obj is bool b && b;
                PatchManager.UpdatePatchByType(typeof(MiscPatches.CircleArcPatch));
                PatchManager.UpdatePatchByType(typeof(MiscPatches.AllAngleArcCornersPatch));
                RefreshFloorMeshCache();
                Save();
            });
            Target.RegisterHandler("OnCircleArcMinAngleChanged", obj =>
            {
                if (obj is float f)
                {
                    ui.circleArcMinAngle = Mathf.Clamp(f, 0f, 180f);
                    if (ui.circleArcMaxAngle < ui.circleArcMinAngle) ui.circleArcMaxAngle = ui.circleArcMinAngle;
                    RefreshFloorMeshCache();
                    Save();
                }
            });
            Target.RegisterHandler("OnCircleArcMaxAngleChanged", obj =>
            {
                if (obj is float f)
                {
                    ui.circleArcMaxAngle = Mathf.Clamp(f, 0f, 180f);
                    if (ui.circleArcMaxAngle < ui.circleArcMinAngle) ui.circleArcMinAngle = ui.circleArcMaxAngle;
                    RefreshFloorMeshCache();
                    Save();
                }
            });
        }

        private void RegisterLevelSelectHandlers()
        {
            Target.RegisterHandler("OnLobbyMusicPatchToggled", obj =>
            {
                lobbyMusic.enableLobbyMusicPatch = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(MiscPatches.LobbyMusicPatch));
                MiscPatches.LobbyMusicPatch.ReloadFromSettings();
                Save();
            });
            Target.RegisterHandler("OnEnableCustomBpmToggled", obj => { lobbyMusic.enableCustomBpm = obj is bool b && b; Save(); });
            Target.RegisterHandler("OnCustomBpmChanged", obj =>
            {
                if (obj is float f) lobbyMusic.customBpm = f;
                else if (obj is double d) lobbyMusic.customBpm = (float)d;
                Save();
            });
            Target.RegisterHandler("OnLobbyFastMusicToggled", obj => { lobbyMusic.fastMusic = obj is bool b && b; MiscPatches.LobbyMusicPatch.ReloadFromSettings(); Save(); });
            Target.RegisterHandler("OnLobbyCustomMusicToggled", obj => { lobbyMusic.customMusic = obj is bool b && b; MiscPatches.LobbyMusicPatch.ReloadFromSettings(); Save(); });
            Target.RegisterHandler("OnDefaultMusicPathChanged", obj => { if (obj is string s) lobbyMusic.defaultMusicPath = s; });
            Target.RegisterHandler("OnApplyDefaultMusic", () =>
            {
                lobbyMusic.defaultMusicPath = (lobbyMusic.defaultMusicPath ?? string.Empty).Trim();
                MiscPatches.LobbyMusicPatch.StartLoad(true, lobbyMusic.defaultMusicPath);
                Save();
            });
            Target.RegisterHandler("OnFastMusicPathChanged", obj => { if (obj is string s) lobbyMusic.fastMusicPath = s; });
            Target.RegisterHandler("OnApplyFastMusic", () =>
            {
                lobbyMusic.fastMusicPath = (lobbyMusic.fastMusicPath ?? string.Empty).Trim();
                MiscPatches.LobbyMusicPatch.StartLoad(false, lobbyMusic.fastMusicPath);
                Save();
            });
            Target.RegisterHandler("OnLobbyReloadMusic", () => MiscPatches.LobbyMusicPatch.ReloadFromSettings());
        }

        private void RegisterCompatibilityHandlers()
        {
            if (_compatFlashMode < 0) _compatFlashMode = (int)compatibility.legacyFlashMode;
            if (_compatCamRelMode < 0) _compatCamRelMode = (int)compatibility.legacyCamRelativeToMode;

            Target.RegisterHandler("OnEnableLegacyPauseFixToggled", obj =>
            {
                compatibility.enableLegacyPauseFix = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(CompatibilityPatches.LegacyPauseFixPatch_Play));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(CompatibilityPatches.LegacyPauseFixPatch_Apply));
                Save();
            });
            Target.RegisterHandler("OnEnableNoFailTooEarlyToggled", obj =>
            {
                compatibility.enableNoFailTooEarly = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(CompatibilityPatches.NoFailTooEarlyPatch));
                Save();
            });
            Target.RegisterHandler("OnScaleFilterSpeedWithPitchToggled", obj =>
            {
                compatibility.scaleFilterSpeedWithPitch = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(CompatibilityPatches.ScaleFilterSpeedWithPitchPatch));
                Save();
            });
            Target.RegisterHandler("OnFixCameraRelativeDragToggled", obj =>
            {
                compatibility.fixCameraRelativeDrag = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(CameraRelativeDragPatches));
                Save();
            });
            Target.RegisterHandler("OnForceAngleDataToggled", obj =>
            {
                compatibility.forceAngleData = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JsonPatches.ForceAngleDataPatch));
                Save();
            });
            Target.RegisterHandler("OnUseILPatchToggled", obj =>
            {
                patchMode.useILPatch = obj is bool b && b;
                Core.BasePatchMethod.SyncILModeFromSettings();
                Save();
            });
            Target.RegisterHandler("OnIgnoreRequiredModsToggled", obj =>
            {
                compatibility.ignoreRequiredMods = obj is bool b && b;
                Patches.PatchManager.UpdatePatchByType(typeof(RequiredModsClearPatches.LevelDataClearPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(RequiredModsClearPatches.LevelDataCLSClearPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(RequiredModsClearPatches.EncodeRestorePatch));
                Patches.PatchManager.UpdatePatchByType(typeof(RequiredModsClearPatches.LevelLoadNotifyPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ScanRegisterPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ScanRegisterCLSPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.FakeEventDecodePatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.FakeEventEncodePatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ReadOnlyPanelPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ListItemEventPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.EventIndicatorPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ShowPanelFakeEventPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.ShowTabsForFloorPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.FakeTabSetSelectedPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.FakeTabClickPatch));
                Patches.PatchManager.UpdatePatchByType(typeof(CustomEventsPatches.RemoveEventAtSelectedPatch));
                Save();
            });
            Target.RegisterHandler("OnV3CompatToggled", obj =>
            {
                compatibility.enableV3LevelCompat = obj is bool b && b;
                V3LevelCompatPatches.UpdatePatches();
                CustomEventsPatches.UpdatePatches();
                Save();
            });
            Target.RegisterHandler("OnLegacyFlashModeClick", () =>
            {
                _compatFlashMode = (_compatFlashMode + 1) % 3;
                ApplyLegacyBehavior();
                Save();
            });
            Target.RegisterHandler("OnLegacyCamRelativeToModeClick", () =>
            {
                _compatCamRelMode = (_compatCamRelMode + 1) % 3;
                ApplyLegacyBehavior();
                Save();
            });
        }

        private void RegisterHitSoundHandlers()
        {
            Target.RegisterHandler("OnEnableHitSoundPitchToggled", obj =>
            {
                hitSound.enableHitSoundPitch = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(HitSoundPatch));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(HitSoundPatch.NewSourcePitchPatch));
                Save();
            });
            Target.RegisterHandler("OnJudgeTextCustomizationToggled", obj =>
            {
                judgeText.enableJudgeTextCustomization = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JudgeTextPatches.HitTextMeshInitPatch));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JudgeTextPatches.HitTextMeshShowPatch));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JudgeTextPatches.ResetTimingOnRewindPatch));
                Save();
            });
            Target.RegisterHandler("OnShowAsOffsetToggled", obj =>
            {
                judgeText.showAsOffset = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(JudgeTextPatches.HitTextMeshShowPatch));
                Save();
            });
            Target.RegisterHandler("OnJudgeTextChanged", obj => Save());
            Target.RegisterHandler("OnResetJudgeText", () => { judgeText.ResetToDefault(); Save(); });
            Target.RegisterHandler("OnConvertJudgeTextToOffset", () => { judgeText.ConvertAllToOffset(); Save(); });
        }

        private void RegisterEditorShortcutsHandlers()
        {
            Target.RegisterHandler("OnEnableEditorShortcutsToggled", obj =>
            {
                editorShortcuts.enableEditorShortcuts = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(EditorShortcutPatches.EditorShortcutUpdatePatch));
                Save();
            });
            Target.RegisterHandler("OnCameraFollowOnFloorSelectToggled", obj =>
            {
                editorShortcuts.cameraFollowOnFloorSelect = obj is bool b && b;
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(EditorShortcutPatches.FloorSelectCameraJumpPatch));
                Save();
            });
        }

        private void RegisterAsyncInputHandlers()
        {
            Target.RegisterHandler("OnAsyncInputToggled", obj =>
            {
                asyncInput.enableAIO = obj is bool b && b;
                if (asyncInput.enableAIO) Modules.AsyncInputOptimize.Main.Enable();
                else Modules.AsyncInputOptimize.Main.Disable();
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(Modules.AsyncInputOptimize.Patch.UnityEngine__SceneManagement__SceneManager));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(Modules.AsyncInputOptimize.Patch.__scnGame));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(Modules.AsyncInputOptimize.Patch.__scrConductor));
                AsyncPatchManager.UpdatePatchByTypeAsync(typeof(Modules.AsyncInputOptimize.Patch.__scrCountdown));
                Save();
            });
        }

        private bool IsRecordingRow(int key, int mods)
        {
            if (!_isBindingPauseKey || string.IsNullOrEmpty(_bindingTarget)) return false;
            if (string.IsNullOrEmpty(_bindingPreview)) return false;
            GetBinding(_bindingTarget, out int currentKey, out int currentMods);
            return currentKey == key && currentMods == mods;
        }

        private void StartBinding(string target)
        {
            GetBinding(target, out _bindingOldKey, out _bindingOldMods);
            _bindingTarget = target;
            _bindingPreview = null;
            _pendingKey = 0;
            _pendingMods = 0;
            _isBindingPauseKey = true;
            _bindKeyStartFrame = Time.frameCount;
            var eventSystem = UnityEngine.EventSystems.EventSystem.current;
            if (eventSystem != null) eventSystem.SetSelectedGameObject(null);
        }

        private void GetBinding(string target, out int key, out int mods)
        {
            key = 0; mods = 0;
            switch (target)
            {
                case "selectAll": key = editorShortcuts.selectAllKey; mods = editorShortcuts.selectAllModifiers; break;
                case "deselectAll": key = editorShortcuts.deselectAllKey; mods = editorShortcuts.deselectAllModifiers; break;
                case "toggleVisibility": key = editorShortcuts.toggleVisibilityKey; mods = editorShortcuts.toggleVisibilityModifiers; break;
                case "focusDecoration": key = editorShortcuts.focusDecorationKey; mods = editorShortcuts.focusDecorationModifiers; break;
                case "goToFloor": key = editorShortcuts.goToFloorKey; mods = editorShortcuts.goToFloorModifiers; break;
                case "selectAllFloors": key = editorShortcuts.selectAllFloorsKey; mods = editorShortcuts.selectAllFloorsModifiers; break;
                case "popupSave": key = editorShortcuts.popupSaveKey; mods = editorShortcuts.popupSaveModifiers; break;
                case "popupDiscard": key = editorShortcuts.popupDiscardKey; mods = editorShortcuts.popupDiscardModifiers; break;
                case "panelToggle": ParseHotkey(panelToggleHotkey, out key, out mods); break;
            }
        }

        private static void ParseHotkey(string hotkey, out int key, out int mods)
        {
            key = 0; mods = 0;
            if (string.IsNullOrEmpty(hotkey)) return;
            foreach (var raw in hotkey.Split('+'))
            {
                var part = raw.Trim();
                if (part.Length == 0) continue;
                switch (part.ToLowerInvariant())
                {
                    case "ctrl": mods |= 1; break;
                    case "alt": mods |= 2; break;
                    case "shift": mods |= 4; break;
                    case "win": mods |= 8; break;
                    default:
                        if (Enum.TryParse<KeyCode>(part, ignoreCase: true, out var code)) key = (int)code;
                        break;
                }
            }
        }

        private static string FormatHotkey(int key, int mods)
        {
            var text = "";
            if ((mods & 1) != 0) text += "Ctrl+";
            if ((mods & 2) != 0) text += "Alt+";
            if ((mods & 4) != 0) text += "Shift+";
            if ((mods & 8) != 0) text += "Win+";
            if (key == 0) return text.TrimEnd('+');
            return text + ((KeyCode)key).ToString();
        }

        private void ApplyBinding(string target, int key, int mods)
        {
            switch (target)
            {
                case "selectAll": editorShortcuts.selectAllKey = key; editorShortcuts.selectAllModifiers = mods; break;
                case "deselectAll": editorShortcuts.deselectAllKey = key; editorShortcuts.deselectAllModifiers = mods; break;
                case "toggleVisibility": editorShortcuts.toggleVisibilityKey = key; editorShortcuts.toggleVisibilityModifiers = mods; break;
                case "focusDecoration": editorShortcuts.focusDecorationKey = key; editorShortcuts.focusDecorationModifiers = mods; break;
                case "goToFloor": editorShortcuts.goToFloorKey = key; editorShortcuts.goToFloorModifiers = mods; break;
                case "selectAllFloors": editorShortcuts.selectAllFloorsKey = key; editorShortcuts.selectAllFloorsModifiers = mods; break;
                case "popupSave": editorShortcuts.popupSaveKey = key; editorShortcuts.popupSaveModifiers = mods; break;
                case "popupDiscard": editorShortcuts.popupDiscardKey = key; editorShortcuts.popupDiscardModifiers = mods; break;
                case "panelToggle": panelToggleHotkey = FormatHotkey(key, mods); break;
            }
            Save();
        }

        private static string ShortcutDisplay(int key, int modifiers)
        {
            var modStr = "";
            if ((modifiers & 1) != 0) modStr += "Ctrl+";
            if ((modifiers & 2) != 0) modStr += "Alt+";
            if ((modifiers & 4) != 0) modStr += "Shift+";
            if ((modifiers & 8) != 0) modStr += "Win+";
            if (key == 0 && modStr != "") return modStr.TrimEnd('+');
            if (key == 0) return "—";
            var keyName = key >= 32 && key <= 126 ? ((char)key).ToString() :
                          Enum.IsDefined(typeof(KeyCode), key) ? ((KeyCode)key).ToString() : "?";
            return modStr + keyName;
        }

        public bool IsCapturingHotkey => _isBindingPauseKey;

        public void OnGUI()
        {
            if (!IsUmmPageVisible) LatchUiImplementation();
            _ummPageLastFrame = Time.frameCount;

            if (ActiveUiImplementation == UiImplementationUmm)
            {
                DrawUmmSettingsPage();
                return;
            }
            DrawPanelModeHint();
        }

        private void DrawPanelModeHint()
        {
            var hotkey = string.IsNullOrEmpty(panelToggleHotkey) ? "Ctrl+F9" : panelToggleHotkey;
            var highlighted = $"[<color=#D973A5><b>{hotkey}</b></color>]";
            var hint = Localization.Get("PanelHotkeyHint", highlighted);
            var textStyle = new GUIStyle(IridiumLayout.SecondaryText) { richText = true, wordWrap = true };
            GUILayout.Label(hint, textStyle);
            if (LinkButton(Localization.Get("PanelHotkeyOpenLink", language)))
                Iridium.UI.PanelShell.Show();
        }

        private void DrawUmmSettingsPage()
        {
            if (Iridium.UI.PanelShell.IsVisible)
            {
                var noticeStyle = new GUIStyle(IridiumLayout.SecondaryText) { richText = true, wordWrap = true };
                GUILayout.Label(Localization.Get("UiUmmClosePanelFirst"), noticeStyle);
                if (GUILayout.Button(Localization.Get("UiUmmClosePanelButton"), IridiumLayout.PrimaryButton, GUILayout.ExpandWidth(false)))
                    Iridium.UI.PanelShell.SetVisible(false);
                return;
            }
            try
            {
                IridiumLayout.EnsureTexturesAlive();
                InitializeGuiRenderer();
                _guiRenderer!.Render(Path.Combine(ResourceLoader.ResourcesPath, "ui", "Settings.iml"));
            }
            catch (Exception ex)
            {
                Main.Logger?.Error($"[Settings] Failed to render UMM settings page: {ex}");
            }
        }

        private static GUIStyle? _linkStyle;

        private static bool LinkButton(string text)
        {
            var accent = new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f, 1f);
            _linkStyle ??= new GUIStyle(IridiumLayout.SecondaryText)
            {
                richText = false,
                wordWrap = false,
                alignment = TextAnchor.MiddleLeft,
            };
            _linkStyle.normal.textColor = accent;
            _linkStyle.hover.textColor = Color.white;
            _linkStyle.active.textColor = Color.white;
            bool clicked = GUILayout.Button(text, _linkStyle, GUILayout.ExpandWidth(false));
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                var rect = GUILayoutUtility.GetLastRect();
                if (rect.height > 0f)
                {
                    var previous = GUI.color;
                    GUI.color = accent;
                    GUI.DrawTexture(new Rect(rect.x, rect.yMax - 1f, rect.width, 1f), Texture2D.whiteTexture);
                    GUI.color = previous;
                }
            }
            return clicked;
        }

        public void ApplyAppearanceLive()
        {
            Md3Theme.Apply(
                appearance.themeMode,
                appearance.seedColor,
                appearance.uiScale,
                appearance.cornerScale,
                appearance.animationSpeed,
                appearance.customColors);
            Save();
            _renderer?.MarkDirty();
        }

        public void TickUI()
        {
            try
            {
                ApplyPendingCaret();
                if (_isBindingPauseKey)
                {
                    PollBindingCapture();
                    _renderer?.RefreshTexts();
                    return;
                }
                if (!_rendererInitialized || _renderer == null) return;

                string? focusName = null;
                string? focusId = null;
                int caret = 0;
                var eventSystem = UnityEngine.EventSystems.EventSystem.current;
                if (eventSystem != null)
                {
                    var selected = eventSystem.currentSelectedGameObject;
                    if (selected != null)
                    {
                        var field = selected.GetComponent<UnityEngine.UI.InputField>();
                        if (field != null)
                        {
                            focusName = field.gameObject.name;
                            focusId = selected.GetComponent<Iris.Iml.IrisGoRenderer.SuppressOnDestroy>()?.FieldId;
                            caret = field.caretPosition;
                        }
                    }
                }
                int rebuildBefore = _renderer.RebuildVersion;
                _renderer.Tick();
                if (_renderer.RebuildVersion == rebuildBefore || focusName == null) return;
                if (eventSystem != null)
                {
                    var current = eventSystem.currentSelectedGameObject;
                    if (current != null && current.activeInHierarchy && current.GetComponent<UnityEngine.UI.InputField>() != null)
                    {
                        bool alreadyFocused = !string.IsNullOrEmpty(focusId)
                            ? current.GetComponent<Iris.Iml.IrisGoRenderer.SuppressOnDestroy>()?.FieldId == focusId
                            : current.name == focusName;
                        if (alreadyFocused) return;
                    }
                }
                foreach (var candidate in Resources.FindObjectsOfTypeAll<UnityEngine.UI.InputField>())
                {
                    if (candidate == null || candidate.gameObject == null) continue;
                    bool match;
                    if (!string.IsNullOrEmpty(focusId))
                    {
                        var marker = candidate.GetComponent<Iris.Iml.IrisGoRenderer.SuppressOnDestroy>();
                        match = marker != null && marker.FieldId == focusId;
                    }
                    else match = candidate.gameObject.name == focusName;
                    if (!match || !candidate.gameObject.activeInHierarchy) continue;
                    eventSystem?.SetSelectedGameObject(candidate.gameObject);
                    candidate.ActivateInputField();
                    int length = candidate.text != null ? candidate.text.Length : 0;
                    int clamped = Mathf.Clamp(caret, 0, length);
                    candidate.caretPosition = clamped;
                    candidate.selectionAnchorPosition = clamped;
                    candidate.selectionFocusPosition = clamped;
                    _caretField = candidate;
                    _caretIndex = clamped;
                    _caretFramesLeft = 3;
                    break;
                }
            }
            catch (Exception ex)
            {
                if (!_tickUiErrorLogged)
                {
                    _tickUiErrorLogged = true;
                    Main.Logger?.Error($"[Settings] TickUI failed (further errors suppressed): {ex}");
                }
            }
        }

        private bool _tickUiErrorLogged;
        private UnityEngine.UI.InputField? _caretField;
        private int _caretIndex;
        private int _caretFramesLeft;

        private void ApplyPendingCaret()
        {
            if (_caretField == null || _caretFramesLeft <= 0) return;
            if (Input.GetMouseButtonDown(0) || Input.GetMouseButton(0) || Input.anyKeyDown)
            {
                _caretField = null;
                return;
            }
            var eventSystem = UnityEngine.EventSystems.EventSystem.current;
            if (eventSystem == null || eventSystem.currentSelectedGameObject != _caretField.gameObject)
            {
                _caretField = null;
                return;
            }
            int length = _caretField.text != null ? _caretField.text.Length : 0;
            int caret = Mathf.Clamp(_caretIndex, 0, length);
            _caretField.caretPosition = caret;
            _caretField.selectionAnchorPosition = caret;
            _caretField.selectionFocusPosition = caret;
            if (--_caretFramesLeft <= 0) _caretField = null;
        }

        private void PollBindingCapture()
        {
            if (Time.frameCount <= _bindKeyStartFrame) return;
            if (Input.GetMouseButtonDown(0)) { FinishBinding(); return; }
            int mods = 0;
            if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) mods |= 1;
            if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) mods |= 4;
            if (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) mods |= 2;
            bool win = Input.GetKey(KeyCode.LeftWindows) || Input.GetKey(KeyCode.RightWindows);
            if (Application.platform == RuntimePlatform.OSXPlayer)
                win |= Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand);
            if (win) mods |= 8;
            foreach (var key in AllKeys)
            {
                if (key == KeyCode.None || IsModifierKey(key) || IsMouseKey(key)) continue;
                if (!Input.GetKeyDown(key)) continue;
                if (key == KeyCode.Escape) { CancelBinding(); return; }
                _pendingKey = (int)key;
                _pendingMods = mods;
                _bindingPreview = _bindingTarget == "panelToggle"
                    ? FormatHotkey(_pendingKey, _pendingMods)
                    : ShortcutDisplay(_pendingKey, _pendingMods);
                return;
            }
            if (mods != 0)
            {
                _bindingPreview = _bindingTarget == "panelToggle"
                    ? FormatHotkey(0, mods)
                    : ShortcutDisplay(0, mods);
            }
        }

        private void ToggleBinding(string target)
        {
            if (_isBindingPauseKey) { FinishBinding(); return; }
            if (Time.unscaledTime - _bindingFinishedTime < 0.25f) return;
            StartBinding(target);
        }

        private void FinishBinding()
        {
            var target = _bindingTarget;
            if (!string.IsNullOrEmpty(target) && _pendingKey != 0)
                ApplyBinding(target, _pendingKey, _pendingMods);
            ResetBindingState();
            _bindingFinishedTime = Time.unscaledTime;
            _renderer?.RequestRebuild();
        }

        private void CancelBinding()
        {
            if (!string.IsNullOrEmpty(_bindingTarget))
                ApplyBinding(_bindingTarget, _bindingOldKey, _bindingOldMods);
            ResetBindingState();
            _bindingFinishedTime = Time.unscaledTime;
            _renderer?.RequestRebuild();
        }

        private void ResetBindingState()
        {
            _isBindingPauseKey = false;
            _bindingTarget = null;
            _bindingPreview = null;
            _pendingKey = 0;
            _pendingMods = 0;
        }

        private static readonly KeyCode[] AllKeys = (KeyCode[])Enum.GetValues(typeof(KeyCode));
        private static bool IsMouseKey(KeyCode key) => key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6;
        private static bool IsModifierKey(KeyCode key) => key switch
        {
            KeyCode.LeftControl or KeyCode.RightControl => true,
            KeyCode.LeftShift or KeyCode.RightShift => true,
            KeyCode.LeftAlt or KeyCode.RightAlt => true,
            KeyCode.LeftCommand or KeyCode.RightCommand => true,
            KeyCode.LeftWindows or KeyCode.RightWindows => true,
            _ => false,
        };

        public static void ValidatePanelHotkey(Settings settings)
        {
            ParseHotkey(settings.panelToggleHotkey, out int key, out _);
            if (key != 0) return;
            settings.panelToggleHotkey = "Ctrl+F9";
            settings.Save();
        }

        public static void ValidateUiImplementation(Settings settings)
        {
            if (settings.ui.uiImplementation != UiImplementationUmm
                && settings.ui.uiImplementation != UiImplementationPanel)
                settings.ui.uiImplementation = UiImplementationPanel;
            settings.LatchUiImplementation();
        }

        public bool HasWindowRect => ui.windowRectSaved && ui.windowWidth > 0f && ui.windowHeight > 0f;
        public void GetWindowRect(out float x, out float y, out float width, out float height)
        {
            x = ui.windowX; y = ui.windowY; width = ui.windowWidth; height = ui.windowHeight;
        }
        public void SetWindowRect(float x, float y, float width, float height)
        {
            ui.windowRectSaved = true;
            ui.windowX = x; ui.windowY = y; ui.windowWidth = width; ui.windowHeight = height;
        }
    }

    public class IridiumLayoutAdapter : Iris.Iml.IIrrLayout
    {
        public void BeginHorizontal(Iris.Iml.IrrContStyle style, GUILayoutOption[] options)
            => IridiumLayout.Engine.Begin(ContainerDirection.Horizontal, (ContainerStyle)(int)style, null, options);
        public void BeginVertical(Iris.Iml.IrrContStyle style, GUILayoutOption[] options)
            => IridiumLayout.Engine.Begin(ContainerDirection.Vertical, (ContainerStyle)(int)style, null, options);
        public void End() => IridiumLayout.Engine.End();
        public bool Button(string text, Iris.Iml.IrrButStyle style)
            => IridiumLayout.Engine.Button(text, (ButtonStyle)(int)style);
        public void Text(string text, Iris.Iml.IrrTextStyle style)
            => IridiumLayout.Engine.Text(text, (TextStyle)(int)style);
        public bool? Switch(bool on) => IridiumLayout.Engine.Switch(on);
        public bool? Checkbox(bool on) => IridiumLayout.Engine.Checkbox(on);
        public void Separator() => IridiumLayout.Engine.Separator();
        public void Space(double size) => IridiumLayout.Engine.Space(size);
        public void Fill() => IridiumLayout.Engine.Fill();
        public string? TextField(string content) => IridiumLayout.Engine.TextField(content);
        public string? TextField(string content, string? hint, int? width)
            => IridiumLayout.Engine.TextField(content, hint, width);
        public bool Icon(Iris.Iml.IrrIconStyle style)
            => IridiumLayout.Engine.Icon((IconStyle)(int)style);
        public void Link(string text, string url)
        {
            if (IridiumLayout.Engine.Link(text)) Application.OpenURL(url);
        }
    }
}

