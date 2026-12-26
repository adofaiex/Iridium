using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Iridium.Config;
using UnityEngine;
using UnityEngine.Rendering;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// Turns off shadow receiving and light/reflection probes for floor MeshRenderers.
	/// The flags are written once on the floor prefab before floors are spawned, so every new
	/// floor inherits them and no live floor renderer is touched. The old version wrote them in
	/// scrFloor.Awake, which also runs from scrFloor.Reset when scrLevelMaker.ResetFloor reuses a
	/// floor already on screen; with it on, track disappear / MoveTrack opacity failed at the start
	/// of charts (scrFloor.LateUpdate only syncs opacity to the material while the floor is enabled
	/// by its visibility callbacks).
	/// </summary>
	[IriPatch(Path = "optimizer/scene", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,optimizeTileUpdate")]
	[HarmonyPatch]
	public static class TileUpdateOptimizationPatch
	{
		private struct RendererFlags
		{
			public bool receiveShadows;
			public LightProbeUsage lightProbeUsage;
			public ReflectionProbeUsage reflectionProbeUsage;
		}

		// Original prefab values, so turning the option off restores vanilla for floors spawned afterwards.
		private static readonly Dictionary<MeshRenderer, RendererFlags> _originals = new();
		private static RendererFlags? _vanilla;

		private static IEnumerable<MethodBase> TargetMethods()
		{
			var t = typeof(scrLevelMaker);
			foreach (var name in new[] { nameof(scrLevelMaker.InstantiateFloatFloors), nameof(scrLevelMaker.InstantiateStringFloors), nameof(scrLevelMaker.MakeFreeroamGrid) })
			{
				var m = AccessTools.Method(t, name);
				if (m != null) yield return m;
			}
		}

		// Last among prefixes: LazyFloorNumber / ChunkedFloorSpawn may swap meshFloor for a cached stripped
		// template in their own prefix, and the flags must land on whatever is actually instantiated.
		[HarmonyPrefix]
		[HarmonyPriority(Priority.Last)]
		public static void Prefix(scrLevelMaker __instance)
		{
			if (__instance == null) return;
			bool enable = Main.Settings.optimizer.enableOptimizer && Main.Settings.optimizer.optimizeTileUpdate;
			ApplyToPrefab(__instance.meshFloor, enable);
			ApplyToPrefab(__instance.spriteFloor, enable);
		}

		private static void ApplyToPrefab(GameObject? prefab, bool enable)
		{
			if (prefab == null) return;
			var mr = prefab.GetComponent<MeshRenderer>();
			if (mr == null) return;

			if (enable)
			{
				if (!_originals.ContainsKey(mr))
				{
					var current = new RendererFlags
					{
						receiveShadows = mr.receiveShadows,
						lightProbeUsage = mr.lightProbeUsage,
						reflectionProbeUsage = mr.reflectionProbeUsage,
					};
					// A template cloned from an already-optimized prefab (LazyFloorNumber's stripped floor) carries our
					// values, not vanilla ones: reuse the vanilla values recorded from the first prefab instead.
					bool alreadyOptimized = !current.receiveShadows && current.lightProbeUsage == LightProbeUsage.Off && current.reflectionProbeUsage == ReflectionProbeUsage.Off;
					if (alreadyOptimized && _vanilla.HasValue) current = _vanilla.Value;
					else if (!alreadyOptimized) _vanilla ??= current;
					_originals[mr] = current;
				}
				if (mr.receiveShadows) mr.receiveShadows = false;
				if (mr.lightProbeUsage != LightProbeUsage.Off) mr.lightProbeUsage = LightProbeUsage.Off;
				if (mr.reflectionProbeUsage != ReflectionProbeUsage.Off) mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
			}
			else
			{
				// The field may point at another prefab/template than the one(s) changed earlier: restore all of them.
				RestorePrefabs();
			}
		}

		/// <summary>Put every changed prefab/template back; called when this option or the optimizer master switch is turned off, since the patch is removed then and its prefix no longer runs.</summary>
		public static void RestorePrefabs()
		{
			foreach (var kv in _originals)
				if (kv.Key != null) Restore(kv.Key, kv.Value);
			_originals.Clear();
		}

		private static void Restore(MeshRenderer mr, RendererFlags orig)
		{
			mr.receiveShadows = orig.receiveShadows;
			mr.lightProbeUsage = orig.lightProbeUsage;
			mr.reflectionProbeUsage = orig.reflectionProbeUsage;
		}
	}
}
