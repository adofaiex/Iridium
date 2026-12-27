using System;
using System.Collections.Generic;
using HarmonyLib;
using Iridium.Config;
using Iridium.Core;
using UnityEngine;
using UnityEngine.LowLevel;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// Trims Unity PlayerLoop subsystems that ADOFAI gameplay never uses (XR / AR / AI / wind /
	/// 3D physics / legacy mouse-event dispatch) while a chart is actively running, and restores
	/// the exact original loop on pause, editor exit or level unload. Physics2D, UI, video,
	/// audio, coroutines and rendering stay untouched.
	/// </summary>
	[IriPatch(Path = "optimizer/engineLoop", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,trimEngineLoop")]
	[HarmonyPatch(typeof(scrDecorationManager), "LateUpdate")]
	public static class EngineLoopTrimPatch
	{
		private static readonly HashSet<string> Unused = new(StringComparer.Ordinal)
		{
			"XREarlyUpdate", "XRUpdate", "XRFixedUpdate", "XRPostLateUpdate", "XRPreEndFrame",
			"ARCoreUpdate", "UpdateKinect", "DeliverIosPlatformEvents", "ExecuteGameCenterCallbacks",
			"PollPlayerConnection", "AIUpdate", "AIUpdatePostScript", "WindUpdate",
			"EnlightenRuntimeUpdate", "UpdateLightProbeProxyVolumes", "SendMouseEvents",
			"PhysicsResetInterpolatedTransformPosition", "PhysicsFixedUpdate", "PhysicsClothFixedUpdate",
			"PhysicsUpdate", "PhysicsClothUpdate", "PhysicsLateUpdate",
			"PhysicsSkinnedClothBeginUpdate", "PhysicsSkinnedClothFinishUpdate"
		};

		private static PlayerLoopSystem _originalLoop;
		private static bool _hasOriginal;
		private static bool _stripped;

		[HarmonyPostfix]
		public static void Postfix()
		{
			try
			{
				var opt = Main.Settings.optimizer;
				if (!opt.enableOptimizer || !opt.trimEngineLoop)
				{
					Restore();
					return;
				}
				var controller = ADOBase.controller;
				bool active = controller != null && controller.gameworld && !controller.paused
					&& ADOBase.customLevel != null;
				if (active)
				{
					if (!_stripped) Strip();
				}
				else if (_stripped)
				{
					Restore();
				}
			}
			catch (Exception ex)
			{
				Main.Logger?.Warning($"[EngineLoop] trim skipped: {ex.Message}");
				try { Restore(); } catch { }
			}
		}

		private static int FilterSubSystems(ref PlayerLoopSystem node)
		{
			var subs = node.subSystemList;
			if (subs == null || subs.Length == 0) return 0;
			int removed = 0;
			List<PlayerLoopSystem>? kept = null;
			for (int i = 0; i < subs.Length; i++)
			{
				var child = subs[i];
				string name = child.type?.Name ?? string.Empty;
				if (Unused.Contains(name))
				{
					removed++;
					if (kept == null)
					{
						kept = new List<PlayerLoopSystem>(subs.Length - 1);
						for (int k = 0; k < i; k++) kept.Add(subs[k]);
					}
					continue;
				}
				int childRemoved = FilterSubSystems(ref child);
				if (childRemoved > 0) removed += childRemoved;
				if (kept != null) kept.Add(child);
				else if (childRemoved > 0) subs[i] = child;
			}
			if (kept != null)
				node.subSystemList = kept.ToArray();
			return removed;
		}

		private static void Strip()
		{
			if (_stripped) return;
			if (!_hasOriginal)
			{
				_originalLoop = PlayerLoop.GetCurrentPlayerLoop();
				_hasOriginal = true;
			}
			var current = PlayerLoop.GetCurrentPlayerLoop();
			int removed = FilterSubSystems(ref current);
			if (removed == 0) return;
			PlayerLoop.SetPlayerLoop(current);
			_stripped = true;
			Main.Logger?.Log($"[EngineLoop] trimmed {removed} unused PlayerLoop subsystem(s)");
		}

		/// <summary>Puts the original PlayerLoop back. Also called from the settings toggles, because
		/// once the switch is off this patch is unloaded and its own postfix can no longer restore.</summary>
		public static void Restore()
		{
			if (!_stripped || !_hasOriginal) return;
			PlayerLoop.SetPlayerLoop(_originalLoop);
			_stripped = false;
		}

		[IriPatch(Path = "optimizer/engineLoop", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,trimEngineLoop")]
		[HarmonyPatch(typeof(scnGame), "OnDestroy")]
		public static class EngineLoopRestoreOnDestroy
		{
			[HarmonyPrefix]
			public static void Prefix() => Restore();
		}
	}
}
