using System;
using UnityEngine;

namespace Iridium.Config
{
    public class OptimizerSettings
    {
        public bool enableOptimizer = false;
        public bool enableRenderScale = false;   // 帧缓冲降分辨率（世界画面以较低分辨率渲染后放大）
        public int renderScalePercent = 75;      // 30-100，越低越流畅
        public bool optimizeMoveTrack = false;
        public bool optimizeRecolorTrack = false;
        public bool optimizeFilters = false; // 装饰物滤镜 RT 缓存（参数/事件变化自动失效）
		public int divideBy = 1;
        public bool dontShowSavedMemory = false;
        public bool dontCompress = false;
        public bool enableHybridCompression = false; // 混合压缩：小纹理走 Unity GPU 通道，大纹理走 System.Drawing CPU 通道
        public bool dontResizeMultipleOf4 = false;
        public bool dontResizeCollider = false;
        public bool useLossyCompression = false;
        public int lossyQuality = 90;
        public bool disableShadows = false;
        public bool optimizeDecorationUpdate = false;
        public bool optimizeHitboxDetection = false; // 命中框判定热路径优化
        public bool optimizeTileUpdate = false;
        public bool fastLoading = false;
        public bool skipEventIfPaused = false;
        public bool optimizeEventIcons = false;
        public bool optimizeScnGameUpdate = false;
        public bool optimizePlayerInputAllocations = false;
        public bool optimizeRDInputAllocations = false;
        public bool optimizeGameplayAllocations = false;
        public bool optimizeMoveDecorations = false;
        public bool optimizeFloorMesh = false;
        public bool optimizeFfxDecorations = false;
        public bool optimizeDecorationShaderCache = false; // 装饰物渲染脏检查缓存
        public bool enableStaticDecorationBatching = false; // 静态装饰物合批渲染（实验性，需缓速引擎）

        // Particle Optimization Patches
        public bool optimizeParticle = false;             // 主开关
        public bool optimizeParticleInactive = false;     // 跳过非活跃粒子 + 对象池
        public bool optimizeParticleCulling = false;      // 离屏暂停模拟
        public bool optimizeParticleLod = false;          // LOD 跳过

        // Scene Optimization Patches
        public bool optimizeEventProcessing = false;
        public bool optimizeEditorMouseDetection = false;
        public bool optimizeEditorEventIndicators = false;

        // Loading Optimization Patches
        public bool optimizeMoveTrackTweens = false;
        public bool batchMoveDecorations = false;

        // DOTween Optimization Patches
        public bool optimizeDOTweenGlobal = false;
        public int dotweenTweenerCapacity = 500;
        public int dotweenSequenceCapacity = 100;
        public bool dotweenDefaultRecyclable = true;
        public bool dotweenDisableSafeMode = false;

        // Extreme-case optimizations
        public bool enableExtremeOptimization = false; // 启用极端优化（分帧处理）
        public int maxTweensPerFrame = 100; // 每帧最多创建的Tween数量

        // Frame-Spread Loading
        public bool frameSpreadDecorationLoading = false; // 启用装饰物分帧加载
        public int decorationsPerFrame = 50; // 每帧加载的装饰物数量

        // JSON Deserialize Optimization
        public bool customLevelReadOptimization = false; // 自定义关卡谱面读取优化

        public bool enableCustomEasingEngine = false; // 自定义缓速引擎（替代 DOTween）

        // HitchGuard：防卡顿三件套（shader 预热 / hitch watchdog / JIT 预热）
        public bool enableShaderWarmup = false;       // 关卡切换后渐进预热本关 shader（消除首次渲染编译突刺）
        public bool enableHitchWatchdog = false;      // 帧耗时超阈值时记录 GC/内存快照（只观察不干预）
        public int hitchThresholdMs = 33;             // watchdog 阈值（毫秒，超过即记录）
        public bool enableJitWarmup = false;          // 进 gameplay 前 JIT 预热热路径方法

        public bool enableEditorFloorOptimization = false; // 主开关
        public bool incrementalFloorInsert = false;        // 增量式砖块插入/删除
        public bool rangeBasedRedraw = false;              // 范围式重绘(Holds/Planets/Nums)
        public bool skipRedundantRemakePath = false;       // 跳过重复的RemakePath调用
        public bool optimizeOffsetFloorEvents = false;     // 优化 OffsetFloorIDsInEvents
        public bool skipApplyEventsOnInsert = false;       // 已废弃：会导致砖块变白/事件状态丢失，保留字段仅用于旧配置兼容

        // 大谱面加载优化（几十万砖）：跳过无特效砖块的 GetComponents 扫描 + 加载阶段计时日志
        public bool optimizeLargeLevelLoading = false;
        // 大谱面加载优化 B：分帧激活砖块（实验性；关闭则退回一次性激活）
        public bool chunkedFloorSpawn = true;

        // 编辑器交互优化：SaveState 冗余全谱拷贝、备份编码、装饰/事件查找索引与搜索
        public bool optimizeEditorInteractions = false;
        // 编辑器进出打谱加速：跳过纹理缓存清空/重复装饰物复位/冗余 RemakePath，虚拟化 MoveDecorations/MoveTrack/Appear/Disappear
        public bool optimizeEditorPlayTransition = false;
        // 视野拖动流畅优化：拖动/缩放编辑器视野时跳过视野外装饰物的每帧更新
        public bool optimizeEditorCameraDrag = false;
        // 点击选中与属性面板加速：常驻砖块-事件索引、复用事件指示器、属性启用状态单次刷新
        public bool optimizeEditorSelection = false;
        // 轨道动画时间轴优化（仿 ADOKTL）：将 MoveTrack 与砖块出现/消失编译为扁平时间索引数组
        public bool enableTrackAnimationTimeline = false;
        // 极速谱面加载：并行事件解码、O(1) 纹理装饰物字典、并行预取/缩放图片、跳过加载期 UnloadUnusedAssets
        public bool enableFastChartLoading = false;
        // 自定义播放引擎（实验性，Rust timeline_kernel + C# 回退，v2/v3 共享；禁止在运行谱面/编辑器试玩时热切换）
        public bool enableCustomPlaybackEngine = false;
        // 死亡重开复位优化：跳过未变化砖块的 ResetToLevelStart、复用 Hold/Planet 对象
        public bool optimizeDeathReset = false;
        // 装饰物复位优化：只对播放期被改动过的装饰物重跑 Setup
        public bool optimizeDecorationReset = false;
        // Hold 渲染器每帧脏检查：几何未变时只更新完成度
        public bool optimizeHoldRenderer = false;
        // 每拍 OnBeat 去重：砖块只执行一次 OnBeat
        public bool optimizeOnBeat = false;
        // 频谱 FFT 每帧缓存：多消费者共享同一次 GetSpectrumData
        public bool optimizeSpectrum = false;
        // 命中文本池按需分配：不再每关预建约 1400 个对象
        public bool optimizeHitTextPool = false;
        public bool trimEngineLoop = true; // 游玩谱面时裁掉 PlayerLoop 中游戏用不到的子系统（XR/AR/3D 物理等）
    }

    public class UISettings
    {
        public bool removeNews = false;
        // Settings window geometry (canvas units, CanvasScaler reference 1920x1080).
        // windowRectSaved stays false until the user drags/resizes the panel.
        public bool windowRectSaved = false;
        public float windowX = 0f;
        public float windowY = 0f;
        public float windowWidth = 0f;
        public float windowHeight = 0f;
        // Where the settings UI is rendered: "panel" = the standalone UGUI panel
        // (default), "umm" = painted with IMGUI inside UnityModManager's own settings
        // page. "umm" is only selectable when UMM loaded the mod; on other loaders the
        // stored value is ignored at runtime (see Settings.EffectiveUiImplementation).
        public string uiImplementation = "panel";
        public bool hideBetaWatermark = false;
        public bool moveAutoplayText = false;
        public float autoplayTextX = 0f;
        public float autoplayTextY = 0f;
        public bool forceDifficultyUI = false;
        public bool enableCircleArc = false;
        // Turn-angle band (degrees) where CircleArcPatch applies the big arc.
        // Defaults keep old configs right-angle-only.
        public float circleArcMinAngle = 90f;
        public float circleArcMaxAngle = 105f;
        public bool alwaysCountdown = false;
        public bool enablePausePlanetTrail = false;
        public bool showAutoplayHintUI = true;
        public bool customAutoplayHint = false;
        public string autoplayHintTemplate = "{autoplay}: {status}, press {key} to toggle";
    }

    public class LobbyMusicSettings
    {
        public bool enableLobbyMusicPatch = false;
        public bool enableCustomBpm = false;
        public float customBpm = 120f;
        public bool fastMusic = false;
        public bool customMusic = false;
        public string defaultMusicPath = string.Empty;
        public string fastMusicPath = string.Empty;
    }

    public class MemorySettings
    {
        public bool fixTextureUnload = true;
        /// <summary>
        /// 基础优化：整合旧“内存优化”系列与 FerriteCore 引擎调优的单一开关。
        /// 具体调优项在 FerriteCore 的 Config/FerriteCore.json 中微调。
        /// </summary>
        public bool enableBasicOptimization = false;

        /// <summary>
        /// 进阶优化：虚拟内存优化（原理同 PCL2）。仅在 Windows 上执行
        /// 工作集裁剪；其他平台自动降级为仅托管侧清理。
        /// </summary>
        public bool enableVirtualMemoryOptimization = false;
        public bool vmTrimOnLevelLoad = false;
        public bool vmTrimOnEditorEnter = false;

        // Legacy master switch, kept only to migrate old Settings.xml files.
        public bool enableFerriteCore = false;
    }

    public class CompatibilitySettings
    {
        public bool enableLegacyPauseFix = false;
        public bool enableNoFailTooEarly = false;
        public bool forceAngleData = false;
        public bool scaleFilterSpeedWithPitch = false;
        public bool fixCameraRelativeDrag = false;
        public bool portalTravelFix = false;
        public bool fixEditorPlayResetMistakes = true;
        public bool fixTurnaroundCondition = true;
        public bool fixDecorationPlaceholderTree = true;
        public bool editorPauseEnabled = false;
        public bool editorPauseAllowed = true; // Master switch: allow pause in editor auto-play
        public int editorPauseKey = 32; // KeyCode.Space
        public int editorPauseModifiers = 0; // bit: 1=Ctrl 2=Alt 4=Shift 8=Win
        public bool fixCoopPauseLock = true;
        public bool fixJudgeRotation = true;
        public bool ignoreRequiredMods = false;
        public LegacyBehaviorMode legacyFlashMode = LegacyBehaviorMode.Default;
        public LegacyBehaviorMode legacyCamRelativeToMode = LegacyBehaviorMode.Default;

        private static readonly bool _supportsDecorationPlaceholderTreeFix = DetectReleaseAtLeast(148);

        /// <summary>运行中的游戏是否为 3.3.1 (r148) 及以上版本。</summary>
        public bool supportsDecorationPlaceholderTreeFix => _supportsDecorationPlaceholderTreeFix;

        private static bool DetectReleaseAtLeast(int minRelease)
        {
            try
            {
                var field = typeof(Releases).GetField("releaseNumber", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (field == null) return false;
                object? val = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
                return val is int releaseNum && releaseNum >= minRelease;
            }
            catch
            {
                return false;
            }
        }
    }

    public enum LegacyBehaviorMode
    {
        Default,
        AlwaysOff,
        AlwaysOn
    }

    public class HitSoundSettings
    {
        public bool enableHitSoundPitch = false;
    }

    public class JudgeTextSettings
    {
        public bool enableJudgeTextCustomization = false;

        // 自定义判定文本（支持 {offset} / {offset:x} 占位符）
        public string tooEarly = "TooEarly";
        public string veryEarly = "VeryEarly";
        public string earlyPerfect = "EarlyPerfect";
        public string perfect = "Perfect";
        public string latePerfect = "LatePerfect";
        public string veryLate = "VeryLate";
        public string tooLate = "TooLate";
        public string multipress = "Multipress";
        public string failMiss = "FailMiss";
        public string failOverload = "FailOverload";

        // 3.4.0 新增/拆分的判定（旧版本不显示、不生效）
        public string perfectMinus = "PerfectMinus";
        public string xPerfect = "XPerfect";
        public string perfectPlus = "PerfectPlus";
        public string midspin = "Midspin";
        public string failedFloor = "FailedFloor";

        private static readonly bool _extendedHitMargins = DetectExtendedHitMargins();

        /// <summary>运行中的游戏是否具有 3.4.0 的扩展判定类型（XPerfect 等）。</summary>
        public bool extendedHitMargins => _extendedHitMargins;

        private static bool DetectExtendedHitMargins()
        {
            try { return Enum.IsDefined(typeof(HitMargin), "XPerfect"); }
            catch { return false; }
        }

        // 按枚举名映射判定文本。禁止按数值/索引映射：3.4.0 重排了 HitMargin
        // 的值（Perfect=3 在 4.0 变成 PerfectMinus），编译期常量与 (int) 转换
        // 会在跨版本运行时静默指向错误的判定类型。
        public string GetTextForHitMarginName(string name)
        {
            return name switch
            {
                "TooEarly" => tooEarly,
                "VeryEarly" => veryEarly,
                "EarlyPerfect" => earlyPerfect,
                "Perfect" => perfect,
                "PerfectMinus" => perfectMinus,
                "XPerfect" => xPerfect,
                "PerfectPlus" => perfectPlus,
                "LatePerfect" => latePerfect,
                "VeryLate" => veryLate,
                "TooLate" => tooLate,
                "Multipress" => multipress,
                "FailMiss" => failMiss,
                "FailOverload" => failOverload,
                "Midspin" => midspin,
                "FailedFloor" => failedFloor,
                _ => ""
            };
        }

        public static string ReplaceOffset(string template, double offsetMs)
        {
            if (double.IsNaN(offsetMs) || double.IsInfinity(offsetMs))
                offsetMs = 0;

            return System.Text.RegularExpressions.Regex.Replace(template, @"\{offset(?::(\d+))?\}", match =>
            {
                double abs = Math.Abs(offsetMs);
                bool isZero;
                string formatted;
                if (match.Groups[1].Success)
                {
                    int decimals = int.TryParse(match.Groups[1].Value, out var parsed)
                        ? Math.Min(Math.Max(parsed, 0), 15)
                        : 15;
                    formatted = abs.ToString("F" + decimals);
                    isZero = Math.Round(abs, decimals) == 0;
                }
                else
                {
                    formatted = Math.Round(abs).ToString();
                    isZero = Math.Round(abs) == 0;
                }
                string sign = offsetMs < 0 && !isZero ? "-" : "";
                return sign + formatted;
            });
        }

        public void ConvertAllToOffset()
        {
            tooEarly = "{offset}ms";
            veryEarly = "{offset}ms";
            earlyPerfect = "{offset}ms";
            perfect = "{offset}ms";
            latePerfect = "{offset}ms";
            veryLate = "{offset}ms";
            tooLate = "{offset}ms";
            multipress = "{offset}ms";
            failMiss = "{offset}ms";
            failOverload = "{offset}ms";
            perfectMinus = "{offset}ms";
            xPerfect = "{offset}ms";
            perfectPlus = "{offset}ms";
            midspin = "{offset}ms";
            failedFloor = "{offset}ms";
        }

        public void ResetToDefault()
        {
            tooEarly = "TooEarly";
            veryEarly = "VeryEarly";
            earlyPerfect = "EarlyPerfect";
            perfect = "Perfect";
            latePerfect = "LatePerfect";
            veryLate = "VeryLate";
            tooLate = "TooLate";
            multipress = "Multipress";
            failMiss = "FailMiss";
            failOverload = "FailOverload";
            perfectMinus = "PerfectMinus";
            xPerfect = "XPerfect";
            perfectPlus = "PerfectPlus";
            midspin = "Midspin";
            failedFloor = "FailedFloor";
        }
    }

    /// <summary>
    /// 补丁模式设置 — 控制 Transpiler / PrefixPostfix 切换
    /// </summary>
    public class PatchModeSettings
    {
        /// <summary>
        /// true = 使用 Transpiler（IL注入，性能优先）
        /// false = 使用 Prefix/Postfix（兼容性优先）
        /// </summary>
        public bool useILPatch = false;
    }

	public class EditorShortcutSettings
	{
		public bool enableEditorShortcuts = false;

		// Key codes must be UnityEngine.KeyCode values, NOT ASCII: Unity letter keys
		// start at A=97, so 65..90 are holes Input.GetKeyDown can never match.

		public int selectAllKey = 97; // KeyCode.A
		public int selectAllModifiers = 5; // Ctrl+Shift

		public int deselectAllKey = 100; // KeyCode.D
		public int deselectAllModifiers = 5; // Ctrl+Shift

		public int toggleVisibilityKey = 101; // KeyCode.E
		public int toggleVisibilityModifiers = 1; // Ctrl

		public int focusDecorationKey = 103; // KeyCode.G
		public int focusDecorationModifiers = 1; // Ctrl

		public int goToFloorKey = 110; // KeyCode.N
		public int goToFloorModifiers = 5; // Ctrl+Shift
		public bool cameraFollowOnFloorSelect = true; // SelectFloor 附带镜头跟随

		public int selectAllFloorsKey = 119; // KeyCode.W
		public int selectAllFloorsModifiers = 5; // Ctrl+Shift

		public int popupSaveKey = 13; // KeyCode.Return
		public int popupSaveModifiers = 0;

		public int popupDiscardKey = 100; // KeyCode.D
		public int popupDiscardModifiers = 0;

		/// <summary>
		/// 早期版本的默认键码误用 ASCII 大写字母（'A'=65 等）。这些值不是有效的
		/// Unity KeyCode，永远不会触发，且会随设置一起被序列化进用户配置。
		/// 加载时把已知的无效遗留值迁移为正确的键码；由于这些数值不对应任何
		/// 物理键，用户不可能有意绑定它们，无条件迁移是安全的。
		/// </summary>
		public void MigrateLegacyAsciiKeyCodes()
		{
			if (selectAllKey == 65) selectAllKey = 97;          // 'A' -> A
			if (deselectAllKey == 68) deselectAllKey = 100;     // 'D' -> D
			if (toggleVisibilityKey == 69) toggleVisibilityKey = 101; // 'E' -> E
			if (focusDecorationKey == 71) focusDecorationKey = 103;   // 'G' -> G
			if (goToFloorKey == 78) goToFloorKey = 110;         // 'N' -> N
			if (selectAllFloorsKey == 87) selectAllFloorsKey = 119;   // 'W' -> W
			if (popupDiscardKey == 68) popupDiscardKey = 100;   // 'D' -> D
		}
	}

	public class AsyncInputSettings
	{
		public bool enableAIO = false;
	}

	/// <summary>Material Design 3 / Material You visual &amp; motion settings shared across all UI surfaces.</summary>
	public class AppearanceSettings
	{
		public string themeMode = "dark";          // "dark" | "light"
		public string seedColor = "#6750A4";       // Material You seed hex
		public float uiScale = 0.95f;              // 0.75 - 1.5
		public float cornerScale = 1.0f;           // 0.0 - 1.5
		public float animationSpeed = 1.0f;        // 0.0 (off) - 2.0
		[System.Xml.Serialization.XmlIgnore]
		public System.Collections.Generic.Dictionary<string, string> customColors = new();
	}
}
