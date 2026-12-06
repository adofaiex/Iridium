using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Iridium.Config;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Profiling;

namespace Iridium.Patches.Optimizer
{
	public static class OptimizerShared
	{
		public static ConcurrentDictionary<string, Vector3> decorRatios = new();
		public static ConditionalWeakTable<Texture2D, string> textureNameMap = new();

		/// <summary>
		/// Ratio per texture instance. The name-keyed table is wiped on every LoadLevel, but
		/// the game keeps its resized textures cached — without this the second play of the
		/// same level finds no ratio and draws decorations at the reduced texture's native
		/// (smaller) size. Entries disappear with the texture (weak table).
		/// </summary>
		private sealed class RatioBox
		{
			public Vector3 Value;
		}

		private static readonly ConditionalWeakTable<Texture2D, RatioBox> _ratioByTexture = new();

		public static void RecordDecorRatio(Texture2D? texture, string? name, Vector3 ratio)
		{
			if (texture != null)
			{
				_ratioByTexture.Remove(texture);
				try { _ratioByTexture.Add(texture, new RatioBox { Value = ratio }); } catch { }
			}
			if (!string.IsNullOrEmpty(name)) decorRatios[name] = ratio;
		}
		private static ConcurrentDictionary<int, byte> _prefixCompletedTextures = new();
		// Hybrid compression: textures routed to the Unity/GPU lane in Prefix, consumed by Postfix.
		private static readonly ConcurrentDictionary<string, byte> _hybridGpuPaths = new();
		private const int HybridGpuPathCap = 512;
		public static float savedVRAM_MB = 0f;
		private static int processedTextureCount = 0;
		private const int GC_INTERVAL = 50;

		public static void MarkHybridGpuPath(string filePath)
		{
			if (string.IsNullOrEmpty(filePath)) return;
			if (_hybridGpuPaths.Count >= HybridGpuPathCap) _hybridGpuPaths.Clear();
			_hybridGpuPaths[filePath] = 0;
		}

		public static bool ConsumeHybridGpuPath(string? filePath)
		{
			if (string.IsNullOrEmpty(filePath)) return false;
			return _hybridGpuPaths.TryRemove(filePath, out _);
		}

		private static Func<scrVisualDecoration, Vector2>? _getSpriteUnscaledSize;
		private static Action<scrVisualDecoration, Vector2>? _setSpriteUnscaledSize;
		private static bool _decorScaleInit;

		public static void ResetDecorOptimization(bool fullReset)
		{
			decorRatios.Clear();
			_prefixCompletedTextures.Clear();
			_hybridGpuPaths.Clear();
			textureNameMap = new ConditionalWeakTable<Texture2D, string>();
			savedVRAM_MB = 0f;
			processedTextureCount = 0;
			VRAMNotificationPatch.isFinished = false;
			if (fullReset)
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
				Resources.UnloadUnusedAssets();
			}
		}

		public static void ResetTextureOptimizationState()
		{
			decorRatios.Clear();
			_prefixCompletedTextures.Clear();
			_hybridGpuPaths.Clear();
			textureNameMap = new ConditionalWeakTable<Texture2D, string>();
			savedVRAM_MB = 0f;
			processedTextureCount = 0;
		}

		private static bool TryGetDecorRatio(string id, out Vector3 scale)
		{
			if (!decorRatios.TryGetValue(id, out scale))
			{
				scale = Vector3.one;
				return false;
			}
			return true;
		}

		internal static bool TryGetDecorRatioForTexture(Texture2D tex, out Vector3 scale)
		{
			if (tex == null)
			{
				scale = Vector3.one;
				return false;
			}

			// Instance first: survives renames and the per-level reset of the name table.
			if (_ratioByTexture.TryGetValue(tex, out var box))
			{
				scale = box.Value;
				return true;
			}

			if (!string.IsNullOrEmpty(tex.name) && decorRatios.TryGetValue(tex.name, out scale))
			{
				return true;
			}

			if (textureNameMap.TryGetValue(tex, out string originalName) && !string.IsNullOrEmpty(originalName))
			{
				return TryGetDecorRatio(originalName, out scale);
			}

			scale = Vector3.one;
			return false;
		}

		public static Texture2D? CreateProcessedTexture(Texture2D source, int targetW, int targetH)
		{
			if (targetW <= 0 || targetH <= 0)
			{
				Main.Logger?.Log($"[Optimizer] Invalid target dimensions: {targetW}x{targetH}");
				return null;
			}

			if (!Main.IsMainThread)
			{
				return ResizeTextureCPU(source, targetW, targetH);
			}

			RenderTexture? rt = null;
			try
			{
				rt = RenderTexture.GetTemporary(targetW, targetH, 0, RenderTextureFormat.ARGB32);
				if (rt == null)
				{
					Main.Logger?.Log($"[Optimizer] Failed to create RenderTexture for {targetW}x{targetH}");
					return null;
				}

				rt.filterMode = FilterMode.Bilinear;
				Graphics.Blit(source, rt);

				Texture2D result = new(targetW, targetH, TextureFormat.RGBA32, false);
				RenderTexture.active = rt;
				result.ReadPixels(new Rect(0, 0, targetW, targetH), 0, 0);
				result.Apply(false);
				RenderTexture.active = null;
				result.name = source.name;
				return result;
			}
			catch (Exception e)
			{
				Main.Logger?.Log($"[Optimizer] Error in CreateProcessedTexture: {e.Message}");
				return null;
			}
			finally
			{
				if (rt != null) RenderTexture.ReleaseTemporary(rt);
			}
		}

		private static Texture2D? ResizeTextureCPU(Texture2D source, int targetW, int targetH)
		{
			try
			{
				Color32[] sourcePixels = source.GetPixels32();
				Color32[] targetPixels = new Color32[targetW * targetH];
				int sourceW = source.width;
				int sourceH = source.height;

				if (sourceW < 2 || sourceH < 2 || targetW <= 0 || targetH <= 0)
				{
					// The loop below indexes (yFloor+1)*sourceW and xFloor+1 unconditionally, so a source under 2px would read past the array.
					Main.Logger?.Log($"[Optimizer] ResizeTextureCPU: bad size {sourceW}x{sourceH} -> {targetW}x{targetH}");
					return null;
				}

				// Bit-exact with the managed loop below (same int-then-float delta, truncating u8 cast, byte quantization between the lerp stages).
				if (Iridium.Native.IridiumNative.HasResizeBilinear &&
					Iridium.Native.IridiumNative.ResizeBilinearPinned(
						sourcePixels, sourceW, sourceH, targetPixels, targetW, targetH))
				{
					return FinishResize(source, targetPixels, targetW, targetH);
				}

				float xRatio = (float)(sourceW - 1) / targetW;
				float yRatio = (float)(sourceH - 1) / targetH;

				for (int y = 0; y < targetH; y++)
				{
					int yFloor = (int)(y * yRatio);
					float yLerp = (y * yRatio) - yFloor;
					int y1 = yFloor * sourceW;
					int y2 = (yFloor + 1) * sourceW;

					for (int x = 0; x < targetW; x++)
					{
						int xFloor = (int)(x * xRatio);
						float xLerp = (x * xRatio) - xFloor;

						int index = y * targetW + x;

						Color32 c1 = sourcePixels[y1 + xFloor];
						Color32 c2 = sourcePixels[y1 + xFloor + 1];
						Color32 c3 = sourcePixels[y2 + xFloor];
						Color32 c4 = sourcePixels[y2 + xFloor + 1];

						targetPixels[index] = Color32.Lerp(
							Color32.Lerp(c1, c2, xLerp),
							Color32.Lerp(c3, c4, xLerp),
							yLerp
						);
					}
				}

				Texture2D result = new(targetW, targetH, source.format, source.mipmapCount > 1);
				result.SetPixels32(targetPixels);
				result.Apply(false, false);
				result.name = source.name;
				return result;
			}
			catch (Exception e)
			{
				Main.Logger?.Log($"[Optimizer] CPU Resize Error: {e.Message}");
				return null;
			}
		}

		/// <summary>Wrap an already-resampled buffer into a Texture2D; shared so both resize paths produce identical textures.</summary>
		private static Texture2D? FinishResize(Texture2D source, Color32[] targetPixels, int targetW, int targetH)
		{
			try
			{
				Texture2D result = new(targetW, targetH, source.format, source.mipmapCount > 1);
				result.SetPixels32(targetPixels);
				result.Apply(false, false);
				result.name = source.name;
				return result;
			}
			catch (Exception e)
			{
				Main.Logger?.Log($"[Optimizer] CPU Resize Error: {e.Message}");
				return null;
			}
		}

		internal static void ApplyDecorRatioScaling(scrVisualDecoration __instance, Vector3 ratio)
		{
			if (__instance.spriteRenderer != null)
				__instance.spriteRenderer.transform.localScale = ratio;

			if (!Main.Settings.optimizer.dontResizeCollider)
			{
				__instance.editorCollider.size = Vector2.Scale(__instance.editorCollider.size, ratio);

				if (!_decorScaleInit) InitDecorScale();
				if (_getSpriteUnscaledSize != null && _setSpriteUnscaledSize != null && __instance.spriteRenderer.sprite != null)
				{
					var uncompressedSize = Vector2.Scale((Vector2)__instance.spriteRenderer.sprite.bounds.size, ratio);
					_setSpriteUnscaledSize(__instance, uncompressedSize);
				}
			}
		}

		private static void InitDecorScale()
		{
			var prop = AccessTools.Property(typeof(scrVisualDecoration), "spriteUnscaledSize");
			if (prop != null)
			{
				if (prop.GetMethod != null)
					_getSpriteUnscaledSize = FastDelegate.Open<Func<scrVisualDecoration, Vector2>>(prop.GetMethod);
				if (prop.SetMethod != null)
					_setSpriteUnscaledSize = FastDelegate.Open<Action<scrVisualDecoration, Vector2>>(prop.SetMethod);
			}
			_decorScaleInit = true;
		}

		internal static void RuntimeSetSprite(scrVisualDecoration dec, TextureManager.CustomSprite customSprite)
		{
			if (customSprite == null) return;

			var method2 = AccessTools.Method(typeof(scrVisualDecoration), "SetSprite",
				new Type[] { typeof(TextureManager.CustomSprite), typeof(bool) });
			if (method2 != null)
			{
				method2.Invoke(dec, new object[] { customSprite, false });
				return;
			}

			var method1 = AccessTools.Method(typeof(scrVisualDecoration), "SetSprite",
				new Type[] { typeof(Sprite) });
			method1?.Invoke(dec, new object[] { customSprite.sprite });
		}

		/// <summary>
		/// ffxRecolorFloorPlus.StartEffect 逐地板部分（样式 / 贴图 / ColorFloor），逐句对齐 3.3.x 原版：
		/// 事件里没勾选的属性（used* == false）沿用地板当前值，而不是被事件的默认值覆盖。
		/// 不含 glow tween，由调用方按 usedGlowMult 处理。
		/// </summary>
		internal static void RecolorFloorApply(ffxRecolorFloorPlus e, scrFloor target)
		{
			target.styleNum = (int)e.style;
			target.UpdateAngle(false);
			bool textureTouched = false;
			if (e.usedTrackTexture && !string.IsNullOrEmpty(e.trackTexture))
			{
				var customTextures = scrDecorationManager.instance.imageHolder.customTextures;
				customTextures.TryGetValue(e.trackTexture, out var customTexture);
				target.customTexture = customTexture?.texture;
				textureTouched = true;
			}
			if (e.usedTrackTextureScale)
			{
				target.customTextureScale = e.trackTextureScale;
				textureTouched = true;
			}
			if (textureTouched || e.usedStyle)
				target.SetTrackStyle(e.style);

			// 原版先 Kill(complete) 掉 Color / Glow 两个 tween 再 ColorFloor
			var mt = target.moveTweens;
			if (mt.TryGetValue(TweenType.Color, out var colorTween)) colorTween.Kill(true);
			if (mt.TryGetValue(TweenType.Glow, out var glowTween)) glowTween.Kill(true);

			TrackColorType colorType = e.usedColorType ? e.colorType : target.specialColorType;
			int startOfColorChange = e.usedColorType ? e.start : target.specialColorTypeStart;
			Color color1 = e.usedColor1 ? e.color1 : target.specialColor1;
			Color color2 = e.usedColor2 ? e.color2 : target.specialColor2;
			float animDuration = e.usedColorAnimDuration ? e.colorAnimDuration : target.specialAnimDuration;
			TrackColorPulse pulseType = e.usedPulseType ? e.pulseType : target.specialColorPulse;
			float pulseLength = e.usedPulseLength ? (float)e.pulseLength : target.specialPulseLength;
			target.ColorFloor(colorType, color1, color2, animDuration / e.cond.song.pitch,
				pulseType, pulseLength, startOfColorChange, e.duration, e.ease);
		}

		/// <summary>
		/// ffxMoveDecorationsPlus.StartEffect 里 3.3.x 新增、旧补丁没有实现的非动画属性：原始尺寸、平滑。
		/// </summary>
		internal static void MoveDecorationsApplyVisualProps(ffxMoveDecorationsPlus e, scrVisualDecoration visual)
		{
			if (e.originalSizeUsed)
				visual.SetTextureScaleMultiplier(e.targetOriginalSize);
			if (e.smoothingUsed)
			{
				visual.smoothing = e.targetSmoothing;
				visual.SetSprite(null, sameSprite: true);
			}
		}

		/// <summary>
		/// 对齐原版：decorationImage 为空（或找不到）时原版会 SetSprite(null) 清掉图片，
		/// RuntimeSetSprite 遇到 null 直接返回，所以事件里"清空图片"会被吞掉。
		/// </summary>
		internal static void RuntimeSetSpriteOrClear(scrVisualDecoration dec, TextureManager.CustomSprite? customSprite)
		{
			if (customSprite != null)
			{
				RuntimeSetSprite(dec, customSprite);
				return;
			}
			var method = AccessTools.Method(typeof(scrVisualDecoration), "SetSprite",
				new Type[] { typeof(TextureManager.CustomSprite), typeof(bool) });
			if (method != null)
				method.Invoke(dec, new object?[] { null, false });
			else
				dec.SetSprite((Sprite?)null);
		}

		public static bool TryGetPrefixCompleted(Texture2D tex) => _prefixCompletedTextures.ContainsKey(tex.GetInstanceID());
		public static void MarkPrefixCompleted(Texture2D tex) => _prefixCompletedTextures[tex.GetInstanceID()] = 1;
		public static void IncrementProcessedTextureCount() => processedTextureCount++;
		public static int GetProcessedTextureCount() => processedTextureCount;
		public static int GetGcInterval() => GC_INTERVAL;
	}
}
