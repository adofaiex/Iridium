using System.Collections.Generic;

namespace Iridium
{
	public static class OptimizerLayout
	{
		private static readonly Dictionary<string, string[]> _options = new()
		{
			["basics"] = new[]
			{
				"EnableOptimizer", "RenderScale", "RenderScalePercent",
				"CompressImage", "EnableHybridCompression", "ShowSavedMemory", "UseLossyCompression", "LossyQuality",
				"MultipleOf4", "DivideImageBy", "DontResizeCollider", "DisableShadows",
			},
			["gameplay"] = new[]
			{
				"OptimizeDecorationUpdate", "CacheGameObjectReferences", "OptimizeTileUpdate",
				"OptimizeMoveDecorations", "OptimizeFfxDecorations", "OptimizeDecorationShaderCache",
				"OptimizeHoldRenderer",
				"OptimizeDeathReset", "OptimizeDecorationReset",
				"OptimizeScnGameUpdate", "OptimizePlayerInputAllocations", "OptimizeRDInputAllocations",
				"OptimizeGameplayAllocations", "SkipEventIfPaused",
			},
			["fx"] = new[]
			{
				"EnableCustomEasingEngine", "OptimizeFilters",
				"EnableDOTweenOptimization", "TweenerCapacity", "SequenceCapacity",
				"DOTweenDefaultRecyclable", "DOTweenDisableSafeMode",
				"OptimizeParticle", "OptimizeParticleInactive", "OptimizeParticleCulling", "OptimizeParticleLod",
			},
			["advanced"] = new[]
			{
				"OptimizeLargeLevelLoading", "ChunkedFloorSpawn",
				"FrameSpreadDecorationLoading", "DecorationsPerFrame",
				"CacheFloorEvents", "OptimizeCLSAsyncScan", "CustomLevelReadOptimization",
				"OptimizeEventProcessing", "OptimizeEditorMouseDetection", "OptimizeEditorEventIndicators",
				"OptimizeEditorInteractions", "OptimizeEditorPlayTransition", "EnableTrackAnimationTimeline",
				"EnableFastChartLoading", "EnableCustomPlaybackEngine",
				"EnableExtremeOptimization", "MaxTweensPerFrame",
				"OptimizeMoveTrackTweens", "BatchMoveDecorations",
			},
		};

		public static IEnumerable<string> GetOptionKeys(string subTab)
		{
			return _options.TryGetValue(subTab, out var keys) ? keys : System.Array.Empty<string>();
		}

		public static IEnumerable<string> AllSubTabs => _options.Keys;
	}
}
