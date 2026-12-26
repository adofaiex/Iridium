using System;
using System.IO;
using ADOFAI;
using HarmonyLib;
using Iridium.Config;
using UnityEngine;

namespace Iridium.Patches.Bugfix
{
	/// <summary>
	/// Fixes decoration images turning into the default placeholder tree sprite after death/restart
	/// on ADOFAI 3.3.1+ (Releases.releaseNumber >= 148).
	///
	/// Two protections:
	/// 1. Prevents scnGame.ResetScene() -> ReloadAssets(false, false) from wiping imgHolder.customSprites
	///    via MarkAllUnused() + Unload(onlyIfUnused: true) before ResetDecorations() runs.
	/// 2. In scrDecoration.Setup Postfix, if an image decoration still fell back to manager.defaultSprite
	///    despite having a valid decorationImage path (e.g. rich-tag key mismatch or transient load failure),
	///    looks up the raw key or retries GetOrAddSprite once and reapplies the sprite.
	/// </summary>
	public static class DecorationPlaceholderTreeFixPatch
	{
		private static int _inResetSceneDepth;

		private static bool IsActive =>
			Main.Settings.compatibility.supportsDecorationPlaceholderTreeFix
			&& Main.Settings.compatibility.fixDecorationPlaceholderTree;

		[IriPatch(Path = "bugfix/decorationPlaceholderTree", Pre = typeof(CompatibilitySettings), Condition = "fixDecorationPlaceholderTree,supportsDecorationPlaceholderTreeFix")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ResetScene))]
		public static class ResetSceneScopePatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (IsActive)
					_inResetSceneDepth++;
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				if (_inResetSceneDepth > 0)
					_inResetSceneDepth--;
				return __exception;
			}
		}

		[IriPatch(Path = "bugfix/decorationPlaceholderTree", Pre = typeof(CompatibilitySettings), Condition = "fixDecorationPlaceholderTree,supportsDecorationPlaceholderTreeFix")]
		[HarmonyPatch(typeof(TextureManager), nameof(TextureManager.MarkAllUnused))]
		public static class SkipMarkAllUnusedInResetPatch
		{
			[HarmonyPrefix]
			public static bool Prefix()
			{
				return !(_inResetSceneDepth > 0 && IsActive);
			}
		}

		[IriPatch(Path = "bugfix/decorationPlaceholderTree", Pre = typeof(CompatibilitySettings), Condition = "fixDecorationPlaceholderTree,supportsDecorationPlaceholderTreeFix")]
		[HarmonyPatch(typeof(TextureManager), nameof(TextureManager.Unload))]
		public static class SkipUnloadUnusedInResetPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(bool onlyIfUnused)
			{
				if (_inResetSceneDepth > 0 && onlyIfUnused && IsActive)
					return false;
				return true;
			}
		}

		[IriPatch(Path = "bugfix/decorationPlaceholderTree", Pre = typeof(CompatibilitySettings), Condition = "fixDecorationPlaceholderTree,supportsDecorationPlaceholderTreeFix")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.Setup))]
		public static class SetupFallbackRestorePatch
		{
			[HarmonyPostfix]
			public static void Postfix(scrDecoration __instance, LevelEvent ev)
			{
				if (!IsActive || __instance is not scrVisualDecoration vis || __instance.decType != DecorationType.Image)
					return;
				var manager = __instance.manager;
				if (manager == null || vis.spriteRenderer == null)
					return;
				if (vis.spriteRenderer.sprite != manager.defaultSprite)
					return;
				if (!ADOBase.customLevel || ev == null)
					return;
				if (!ev.TryGet<string>("decorationImage", out var rawKey) || string.IsNullOrEmpty(rawKey))
					return;
				if (rawKey.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase))
					return;

				var holder = manager.imageHolder;
				if (holder == null || holder.customSprites == null)
					return;

				TextureManager.CustomSprite? cs = null;
				if (!holder.customSprites.TryGetValue(rawKey, out cs) || cs == null || cs.sprite == null)
				{
					try
					{
						string levelDir = Path.GetDirectoryName(ADOBase.levelPath) ?? string.Empty;
						string filePath = Path.Combine(levelDir, rawKey);
						cs = holder.GetOrAddSprite(rawKey, filePath, out var status);
						if (status != LoadResult.Successful || cs == null || cs.sprite == null)
							return;
					}
					catch (Exception ex)
					{
						Main.Logger?.Warning($"[DecoTreeFix] Failed to recover sprite '{rawKey}': {ex.Message}");
						return;
					}
				}

				vis.SetSprite(cs);
				if (ev.TryGet<Vector2>("tile", out var tile))
					vis.SetTile(tile);
			}
		}
	}
}
