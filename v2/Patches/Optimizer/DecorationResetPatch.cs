using ADOFAI;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Iridium.Patches
{
	/// <summary>
/// On death-restart, dirty decorations still get the full original Setup; clean
/// ones only reset hitOnce and re-register tag indices. Note scrDecoration.tags is
/// string[] on 2.9.8 (HashSet on 3.x).
/// </summary>
	[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations))]
	public static class DecorationResetPatch
	{
		// 不经 eventTweens 改过状态的装饰物（零时长/直接写入）；弱引用键，装饰物销毁后随 GC 自动清除，不跨关卡残留
		private static readonly ConditionalWeakTable<scrDecoration, object> Touched = new ConditionalWeakTable<scrDecoration, object>();
		private static readonly object Marker = new object();
		private static readonly ConditionalWeakTable<scrDecoration, object>.CreateValueCallback MarkerFactory = _ => Marker;

		/// <summary>登记一个被优化路径直接改过状态、且没留下 tween 的装饰物，下次 ResetDecorations 时按脏装饰物完整 Setup。</summary>
		public static void MarkTouched(scrDecoration dec) => Touched.GetValue(dec, MarkerFactory);

		[HarmonyPrefix]
		public static bool Prefix(scrDecorationManager __instance)
		{
			try
			{
				var decorations = __instance.allDecorations;
				if (decorations == null)
					return true;
				if (!Application.isPlaying || ADOBase.isLevelEditor)
					return true;

				__instance.taggedDecorations?.Clear();
				__instance.hitboxEventTags.Clear();
				__instance.hitboxEventTagDecorations?.Clear();

				var tagged = __instance.taggedDecorations;
				var hitboxTags = __instance.hitboxEventTags;
				var hitboxTagDecos = __instance.hitboxEventTagDecorations;

				foreach (var dec in decorations)
				{
					if (dec == null)
						continue;

					bool touched = Touched.TryGetValue(dec, out _);
					bool dirty = touched
						|| (dec.eventTweens != null && dec.eventTweens.Count > 0)
						|| (dec.hitboxEvents != null && dec.hitboxEvents.Count > 0);

					if (dirty)
					{
						if (touched)
							Touched.Remove(dec);
						// The manager's index was cleared. Setup mustn't remove previous
						// tags from it after adding the synthetic "NO TAG" entry.
						dec.tags = Array.Empty<string>();
						dec.Setup(dec.sourceLevelEvent, out _);
						dec.hitOnce = false;
						continue;
					}

					dec.hitOnce = false;

					if (tagged != null)
					{
						// tags 为 string[]；空数组按 Setup 语义归入 NO TAG
						string[] tags = dec.tags;
						if (tags == null || tags.Length == 0)
							dec.tags = tags = new[] { "NO TAG" };
						foreach (string tag in tags)
						{
							if (string.IsNullOrEmpty(tag))
								continue;
							if (!tagged.TryGetValue(tag, out var list))
								tagged[tag] = list = new List<scrDecoration>();
							list.Add(dec);
						}
					}

					var decHitboxTags = dec.hitboxEventTags;
					if (decHitboxTags != null && decHitboxTags.Count > 0)
					{
						hitboxTags.UnionWith(decHitboxTags);
						if (hitboxTagDecos != null)
						{
							foreach (string hbTag in decHitboxTags)
							{
								if (!hitboxTagDecos.TryGetValue(hbTag, out var list))
									hitboxTagDecos[hbTag] = list = new List<scrDecoration>();
								list.Add(dec);
							}
						}
					}
				}
				return false;
			}
			catch (Exception)
			{
				return true;
			}
		}
	}
}
