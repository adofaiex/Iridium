using Iridium.Config;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using ADOFAI;

namespace Iridium.Patches.Compatibility
{
	/// <summary>
	/// Third-party required mods handling ("Ignore required third-party mods").
	///
	/// Instead of patching the dependency check, the chart's settings.requiredMods is
	/// emptied to [] right before the game decodes the level, so every reader sees an
	/// empty list. The original follows LevelData copies and is restored only while
	/// encoding, so saves and editor undo history retain requiredMods.
	/// </summary>
	public static class RequiredModsClearPatches
	{
		private static ConditionalWeakTable<LevelData, object> OriginalRequiredMods = new();
		private static readonly List<WeakReference<LevelData>> TrackedLevels = new();
		private static readonly List<string> CurrentRequiredMods = new();

		private static void RememberRequiredMods(LevelData level, object raw)
		{
			if (OriginalRequiredMods.TryGetValue(level, out _))
				OriginalRequiredMods.Remove(level);
			else
			{
				TrackedLevels.Add(new WeakReference<LevelData>(level));
				if (TrackedLevels.Count % 256 == 0)
					TrackedLevels.RemoveAll(reference => !reference.TryGetTarget(out _));
			}
			OriginalRequiredMods.Add(level, raw);
		}

		private static object CopyRequiredMods(object raw)
		{
			if (raw is object[] array) return array.Clone();
			if (raw is List<object> objects) return new List<object>(objects);
			if (raw is List<string> strings) return new List<string>(strings);
			return raw;
		}

		private static void ForgetRequiredMods(LevelData level)
		{
			OriginalRequiredMods.Remove(level);
			TrackedLevels.RemoveAll(reference => !reference.TryGetTarget(out var target) || ReferenceEquals(target, level));
		}

		public static void RestoreAllRequiredMods()
		{
			foreach (var reference in TrackedLevels)
			{
				if (reference.TryGetTarget(out var level) && level.levelSettings != null &&
					OriginalRequiredMods.TryGetValue(level, out var raw))
					level.levelSettings["requiredMods"] = raw;
			}
			OriginalRequiredMods = new ConditionalWeakTable<LevelData, object>();
			TrackedLevels.Clear();
			CurrentRequiredMods.Clear();
		}

		private static object? ClearRequiredMods(Dictionary<string, object> settings)
		{
			CurrentRequiredMods.Clear();
			if (settings == null || !settings.TryGetValue("requiredMods", out var raw)) return null;
			if (raw is object[] arr)
			{
				foreach (var item in arr)
					if (item is string s && !string.IsNullOrEmpty(s)) CurrentRequiredMods.Add(s);
			}
			else if (raw is List<object> list)
			{
				foreach (var item in list)
					if (item is string s && !string.IsNullOrEmpty(s)) CurrentRequiredMods.Add(s);
			}

			settings["requiredMods"] = new List<object>();
			return raw;
		}

		/// <summary>清空解码路径的 requiredMods，并暂存原值供 encode 还原。</summary>
		[HarmonyPatch(typeof(LevelData), nameof(LevelData.Decode))]
		[IriPatch(Path = "compatibility/requiredMods", Pre = typeof(CompatibilitySettings), Condition = "ignoreRequiredMods")]
		public static class LevelDataClearPatch
		{
			[HarmonyPrefix]
			public static void Prefix(LevelData __instance, Dictionary<string, object> dict)
			{
				if (!Main.Settings.compatibility.ignoreRequiredMods) return;
				if (dict != null && dict.TryGetValue("settings", out var s) && s is Dictionary<string, object> settings)
				{
					var raw = ClearRequiredMods(settings);
					if (raw != null) RememberRequiredMods(__instance, raw);
					else ForgetRequiredMods(__instance);
				}
				else ForgetRequiredMods(__instance);
			}
		}

		/// <summary>保留编辑器快照中的依赖原值，包括多次复制与撤销/重做。</summary>
		[HarmonyPatch(typeof(LevelData), nameof(LevelData.Copy))]
		[IriPatch(Path = "compatibility/requiredMods", Pre = typeof(CompatibilitySettings), Condition = "ignoreRequiredMods")]
		public static class LevelDataCopyPatch
		{
			[HarmonyPostfix]
			public static void Postfix(LevelData __instance, LevelData __result)
			{
				if (!Main.Settings.compatibility.ignoreRequiredMods || __result?.levelSettings == null) return;
				if (!OriginalRequiredMods.TryGetValue(__instance, out var raw)) return;
				RememberRequiredMods(__result, CopyRequiredMods(raw));
				__result.levelSettings["requiredMods"] = new List<object>();
			}
		}

		/// <summary>Level select 解码路径（LevelDataCLS.Decode）。</summary>
		[HarmonyPatch(typeof(LevelDataCLS), nameof(LevelDataCLS.Decode))]
		[IriPatch(Path = "compatibility/requiredMods", Pre = typeof(CompatibilitySettings), Condition = "ignoreRequiredMods")]
		public static class LevelDataCLSClearPatch
		{
			[HarmonyPrefix]
			public static void Prefix(Dictionary<string, object> rootDict)
			{
				if (!Main.Settings.compatibility.ignoreRequiredMods) return;
				if (rootDict != null && rootDict.TryGetValue("settings", out var s) && s is Dictionary<string, object> settings)
					ClearRequiredMods(settings);
			}
		}

		/// <summary>Encode 前还原原 requiredMods，保存/导出时不丢。</summary>
		[HarmonyPatch(typeof(LevelData), nameof(LevelData.EncodeToDictionary))]
		[IriPatch(Path = "compatibility/requiredMods", Pre = typeof(CompatibilitySettings), Condition = "ignoreRequiredMods")]
		public static class EncodeRestorePatch
		{
			[HarmonyPrefix]
			public static void Prefix(LevelData __instance, out object? __state)
			{
				__state = null;
				if (!Main.Settings.compatibility.ignoreRequiredMods) return;
				if (__instance?.levelSettings == null) return;
				if (!OriginalRequiredMods.TryGetValue(__instance, out var raw) || raw == null) return;

				__state = __instance.levelSettings["requiredMods"];
				__instance.levelSettings["requiredMods"] = raw;
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(LevelData __instance, object? __state, Exception? __exception)
			{
				// A disable/restore during encode clears the cache and must stay restored.
				if (__state != null && __instance?.levelSettings != null && OriginalRequiredMods.TryGetValue(__instance, out _))
					__instance.levelSettings["requiredMods"] = __state;
				return __exception;
			}
		}

		/// <summary>关卡加载完成后（编辑器打开或开始游玩）提示被忽略的缺失 mod。</summary>
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadLevel))]
		[IriPatch(Path = "compatibility/requiredMods", Pre = typeof(CompatibilitySettings), Condition = "ignoreRequiredMods")]
		public static class LevelLoadNotifyPatch
		{
			[HarmonyPostfix]
			public static void Postfix(LoadResult status)
			{
				try
				{
					if (!Main.Settings.compatibility.ignoreRequiredMods) return;
					if (status != LoadResult.Successful) return;
					if (CurrentRequiredMods.Count == 0) return;

					var mods = CurrentRequiredMods.ToArray();
					CurrentRequiredMods.Clear();

					if (mods.Length == 1)
						Iridium.UI.VRAMNotificationUI.Show(Localization.Get("MissingModsNoticeSingle", mods[0]));
					else
						Iridium.UI.VRAMNotificationUI.Show(Localization.Get("MissingModsNotice", mods[0], mods.Length - 1));
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[RequiredMods] notify error: {e}");
				}
			}
		}
	}
}
