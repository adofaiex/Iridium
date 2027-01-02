using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Iridium.Core;
using Iridium.Playback;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// ADOFAI 2.9.8 mirror of CustomPlaybackEnginePatch (shares Rust/managed backend in `shared/Playback/`).
	/// Implements zero-GameObject virtual decorations (`VirtualDecoStore` + `VirtualDecoRenderer`),
	/// auto-hydration escape hatch, exact `ffxMoveFloorPlus`/`ffxMoveDecorationsPlus` parity,
	/// windowed floor Transform sync, and Rust `SpatialGrid` frustum culling.
	/// </summary>
	public static class CustomPlaybackEnginePatch
	{
		private const int FloorCullThreshold = 500;
		private const int FloorSyncWindow = 64;
		private const int FloorKeepBehind = 16;

		private static readonly HashSet<ffxMoveFloorPlus> _compiledFloorEffects = new();
		private static readonly HashSet<ffxMoveDecorationsPlus> _compiledDecoEffects = new();
		private static readonly HashSet<string> _vanillaRequiredTags = new(StringComparer.Ordinal);
		private static readonly HashSet<string> _virtualHandledTags = new(StringComparer.Ordinal);
		private static readonly HashSet<string> _spriteVerifiedThisLoad = new(StringComparer.Ordinal);
		private static readonly VirtualDecoStore _virtualDecoStore = new();
		private static readonly HydrationPool<scrDecoration> _decoPool = new();
		private static readonly SpatialGrid _floorSpatialGrid = new();

		private static List<scrFloor>? _floors;
		private static FloorSoA? _floorSoA;
		private static VirtualFloorStore? _virtualFloors;
		private static DecorationSoA? _decoSoA;
		private static bool[]? _animatedFloors;
		private static bool[]? _floorRendererVisible;
		private static bool[]? _floorDeferredDirty;
		private static uint[] _spatialOutBuf = Array.Empty<uint>();
		private static int[] _floorVisStamp = Array.Empty<int>();
		private static int _floorVisStampGen;
		private static List<int> _floorVisibleList = new();
		private static List<int> _floorVisibleScratch = new();
		private static List<int> _animatedFloorList = new();
		private static readonly List<int> _pinnedFloorList = new();
		private static readonly HashSet<int> _pinnedFloorSet = new();
		private static byte[]? _floorRendererMask;
		private static bool _floorCullingActive;
		private static bool _hasCompiled;
		private static int _vfxPreparationDepth;
		private static bool _compilePending;
		private static bool _isHydrating;
		private static bool _preScanArmed;

		public static int CompiledFloorEffectCount => _compiledFloorEffects.Count;
		public static int CompiledDecoEffectCount => _compiledDecoEffects.Count;
		public static int CompiledFloorCount => _floorSoA?.Count ?? 0;
		public static int CompiledDecorationCount => _decoSoA?.Count ?? 0;
		public static int VirtualDecorationCount => _virtualDecoStore.Count;
		public static int HydratedDecorationCount => _decoPool.HydratedCount;
		public static int VirtualDecoHydratedCount => _virtualDecoStore.HydratedCount;
		public static int VirtualFloorPageCount => _virtualFloors?.PageCount ?? 0;
		public static VirtualDecoStore VirtualStore => _virtualDecoStore;

		private static bool IsDesiredEnabled =>
			Main.Settings.optimizer.enableOptimizer && Main.Settings.optimizer.enableCustomPlaybackEngine;

		// Follows the session latch only: a mid-chart toggle-off is deferred to the next chart load,
		// so the live virtual decorations / compiled timeline keep running until then.
		internal static bool IsEngineActiveNow => PlaybackSessionManager.IsSessionEngineActive;

		/// <summary>Once the session no longer holds the engine, let a patch refresh drop the held patches.</summary>
		private static void ReleaseHeldPatchesIfDisabled()
		{
			if (!IsDesiredEnabled && !PlaybackSessionManager.IsSessionEngineActive)
				AsyncPatchManager.UpdateOptimizerPatchesAsync();
		}

		private static bool IsVirtualizationAllowed =>
			PlaybackSessionManager.IsSessionEngineActive
			&& !ADOBase.isOfficialLevel
			&& ADOBase.customLevel != null;

		private static float ManagedEase(int easeId, float elapsed, float duration) =>
			CustomEasingEngine.Evaluate((Ease)easeId, elapsed, duration);

		private static bool CanCompileDecoEffect(ffxMoveDecorationsPlus md)
		{
			if (!md.enabled) return false;
			if (md.movementTypeUsed && md.movementType != DecPlacementType.LastPosition) return false;
			if (md.parallaxUsed || HasParallaxOffsetChange(md)) return false;
			if (md.maskingTypeUsed || md.maskingTargetUsed) return false;
			if (md.useMaskingDepthUsed || md.maskingFrontDepthUsed || md.maskingBackDepthUsed) return false;
			return true;
		}

		// Vanilla ffxMoveDecorationsPlus applies parallaxOffset per component and skips NaN ones,
		// so an enabled parallaxOffset of [null, null] (very common in charts) changes nothing and
		// must not force the event's tags back to real GameObjects. (parallax itself is not
		// skipped that way: vanilla tweens the whole multiplier, so it stays a hard blocker.)
		private static bool HasParallaxOffsetChange(ffxMoveDecorationsPlus md)
		{
			return md.parallaxOffsetUsed
				&& (!float.IsNaN(md.targetParallaxOffset.x) || !float.IsNaN(md.targetParallaxOffset.y));
		}

		private static bool IsParallaxOffsetEffective(LevelEvent ev)
		{
			if (!IsPropertyEnabled(ev, "parallaxOffset")) return false;
			if (ev.data != null && ev.data.TryGetValue("parallaxOffset", out var obj) && obj is Vector2 po)
				return !float.IsNaN(po.x) || !float.IsNaN(po.y);
			return true;
		}

		/// <summary>Integer AddDecoration tile counts the virtual renderer can draw as cells; anything else stays vanilla.</summary>
		private static bool TryGetIntegerTile(Vector2 tile, out byte tileX, out byte tileY)
		{
			tileX = tileY = 1;
			if (float.IsNaN(tile.x) || float.IsNaN(tile.y)) return false;
			int tx = Mathf.RoundToInt(tile.x), ty = Mathf.RoundToInt(tile.y);
			if (tx < 1 || ty < 1 || Mathf.Abs(tile.x - tx) > 1e-4f || Mathf.Abs(tile.y - ty) > 1e-4f) return false;
			if (tx > 16 || ty > 16 || tx * ty > 64) return false;
			tileX = (byte)tx;
			tileY = (byte)ty;
			return true;
		}

		private static bool IsPropertyEnabled(LevelEvent ev, string key)
		{
			return ev.disabled != null && ev.disabled.TryGetValue(key, out bool dis) && !dis;
		}

		private static bool CanCompileDecoLevelEvent(LevelEvent ev, bool allowImageSwap = false)
		{
			if (ev == null) return false;
			if (!allowImageSwap && IsPropertyEnabled(ev, "decorationImage")) return false;
			if (IsPropertyEnabled(ev, "originalSize")) return false;
			if (IsPropertyEnabled(ev, "cropPivotOffset")) return false;
			if (IsPropertyEnabled(ev, "imageSmoothing")) return false;
			if (IsPropertyEnabled(ev, "maskingType")) return false;
			if (IsPropertyEnabled(ev, "maskingTarget")) return false;
			if (IsPropertyEnabled(ev, "useMaskingDepth")) return false;
			if (IsPropertyEnabled(ev, "maskingFrontDepth")) return false;
			if (IsPropertyEnabled(ev, "maskingBackDepth")) return false;
			if (IsPropertyEnabled(ev, "parallax")) return false;
			if (IsParallaxOffsetEffective(ev)) return false;
			if (IsPropertyEnabled(ev, "relativeTo") && ev.data != null && ev.data.TryGetValue("relativeTo", out var relObj))
			{
				if (relObj is DecPlacementType rel && rel != DecPlacementType.LastPosition)
					return false;
			}
			return true;
		}

		private static string[] ParseTags(object? rawTag)
		{
			string? s = rawTag as string;
			if (string.IsNullOrEmpty(s))
				return new[] { "NO TAG" };
			var arr = s!.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			return arr.Length == 0 ? new[] { "NO TAG" } : arr;
		}

		private static Color ParseColorData(Dictionary<string, object>? data, string key, Color fallback)
		{
			if (data != null && data.TryGetValue(key, out var obj))
			{
				if (obj is Color c) return c;
				if (obj is string s && !string.IsNullOrEmpty(s))
				{
					string hex = s.StartsWith("#") ? s : "#" + s;
					if (ColorUtility.TryParseHtmlString(hex, out var parsed))
						return parsed;
				}
			}
			return fallback;
		}

		private static void PreScanEventsForVanillaTags(scnGame? game)
		{
			_vanillaRequiredTags.Clear();
			_preScanArmed = true;
			if (game == null || game.events == null)
				return;

			var events = game.events;
			for (int i = 0; i < events.Count; i++)
			{
				var ev = events[i];
				if (ev == null || !ev.active || ev.data == null) continue;

				if (ev.eventType == LevelEventType.SetFilterAdvanced)
				{
					if (ev.data.TryGetValue("targetTag", out var tt) && tt is string tts && !string.IsNullOrEmpty(tts))
					{
						var tags = ParseTags(tts);
						for (int t = 0; t < tags.Length; t++) _vanillaRequiredTags.Add(tags[t]);
					}
					else if (ev.data.TryGetValue("tag", out var tObj) && tObj is string tStr && !string.IsNullOrEmpty(tStr))
					{
						var tags = ParseTags(tStr);
						for (int t = 0; t < tags.Length; t++) _vanillaRequiredTags.Add(tags[t]);
					}
				}
				else if (ev.eventType == LevelEventType.MoveDecorations)
				{
					if (!CanCompileDecoLevelEvent(ev, allowImageSwap: ADOBase.isLevelEditor))
					{
						ev.data.TryGetValue("tag", out var tagObj);
						var tags = ParseTags(tagObj);
						for (int t = 0; t < tags.Length; t++) _vanillaRequiredTags.Add(tags[t]);
					}
				}
			}
		}

		private static bool TryVirtualizeDecoration(scrDecorationManager mgr, LevelEvent ev)
		{
			if (ev == null || ev.eventType != LevelEventType.AddDecoration || ev.data == null)
				return false;

			var data = ev.data;
			data.TryGetValue("decorationImage", out var imgObj);
			string? imgName = imgObj as string;
			if (ADOBase.IsNotAMikoSkipMandatorySprite(imgName))
				return false;
			if (!string.IsNullOrEmpty(imgName) && imgName!.StartsWith("prefab:", StringComparison.CurrentCultureIgnoreCase))
				return false;

			if (data.TryGetValue("components", out var compObj) && compObj is string comp && !string.IsNullOrEmpty(comp))
				return false;

			if (data.TryGetValue("blendMode", out var bmObj) && bmObj is DecorationBlendMode bm && bm != DecorationBlendMode.None)
				return false;

			if (data.TryGetValue("maskingType", out var mtObj) && mtObj is MaskingType mt && mt != MaskingType.None)
				return false;

			if (data.TryGetValue("hitbox", out var hbObj) && hbObj is HitboxType hb && hb != HitboxType.None)
				return false;

			byte tileX = 1, tileY = 1;
			if (data.TryGetValue("tile", out var tileObj) && tileObj is Vector2 tile && tile != Vector2.one
				&& !TryGetIntegerTile(tile, out tileX, out tileY))
				return false;

			if (data.TryGetValue("stickToFloor", out var stfObj) && stfObj is bool stf && stf)
				return false;

			if (data.TryGetValue("syncFloorDepth", out var sfdObj) && sfdObj is bool sfd && sfd)
				return false;

			byte placement = VirtualPlacement.Tile;
			if (data.TryGetValue("relativeTo", out var relObj) && relObj is DecPlacementType rel)
			{
				switch (rel)
				{
					case DecPlacementType.Tile: placement = VirtualPlacement.Tile; break;
					case DecPlacementType.Global: placement = VirtualPlacement.Global; break;
					case DecPlacementType.Camera: placement = VirtualPlacement.Camera; break;
					case DecPlacementType.CameraAspect: placement = VirtualPlacement.CameraAspect; break;
					default: return false;
				}
			}

			data.TryGetValue("tag", out var tagObj);
			string[] tags = ParseTags(tagObj);
			for (int t = 0; t < tags.Length; t++)
			{
				if (_vanillaRequiredTags.Contains(tags[t]))
					return false;
			}

			bool smoothing = data.TryGetValue("imageSmoothing", out var smObj) && smObj is bool sm && sm;
			Sprite? sprite = null;
			bool hasImg = !string.IsNullOrEmpty(imgName);
			if (hasImg && ADOBase.customLevel != null && mgr.imageHolder != null)
			{
				string levelDir = Path.GetDirectoryName(ADOBase.levelPath) ?? string.Empty;
				string filePath = Path.Combine(levelDir, imgName!);
				if (!mgr.imageHolder.customSprites.TryGetValue(imgName!, out var cs) || cs == null
					|| !_spriteVerifiedThisLoad.Contains(imgName!))
				{
					mgr.imageHolder.AddSprite(imgName, filePath, out _);
					mgr.imageHolder.customSprites.TryGetValue(imgName!, out cs);
					_spriteVerifiedThisLoad.Add(imgName!);
				}
				else
				{
					cs.inUse = true;
				}

				if (cs != null)
				{
					var opts = smoothing ? TextureManager.ImageOptions.Smooth : TextureManager.ImageOptions.None;
					sprite = cs.GetSprite(opts);
				}
				else if (hasImg)
				{
					sprite = mgr.notFoundSprite;
				}
			}
			else
			{
				sprite = mgr.defaultSprite;
			}

			int slotId = VirtualDecoRenderer.RegisterSprite(sprite, smoothing);
			if (slotId < 0)
				return false;

			float tileSize = ADOBase.controller != null ? ADOBase.controller.tileSize : 1f;
			Vector2 posRaw = data.TryGetValue("position", out var pObj) && pObj is Vector2 pv ? pv : Vector2.zero;
			Vector2 startPos = posRaw * tileSize;
			int parentFloorNum = 0;
			var listFloors = scrLevelMaker.instance != null ? scrLevelMaker.instance.listFloors : null;
			if (listFloors != null && listFloors.Count > 0)
				parentFloorNum = Mathf.Clamp(ev.floor, 0, listFloors.Count - 1);

			if (placement == VirtualPlacement.Tile && listFloors != null && listFloors.Count > 0)
			{
				Vector3 fp = listFloors[parentFloorNum].transform.position;
				startPos += new Vector2(fp.x, fp.y);
			}
			else if (placement == VirtualPlacement.Camera || placement == VirtualPlacement.CameraAspect)
			{
				startPos /= tileSize;
			}

			bool isCam = placement == VirtualPlacement.Camera || placement == VirtualPlacement.CameraAspect;
			Vector2 pivRaw = data.TryGetValue("pivotOffset", out var pivObj) && pivObj is Vector2 pivV ? pivV : Vector2.zero;
			Vector2 pivotOffset = pivRaw * (isCam ? 1f : tileSize);
			Vector2 cropPivotOffset = data.TryGetValue("cropPivotOffset", out var cpObj) && cpObj is Vector2 cpV ? cpV / 100f : Vector2.zero;
			float rot = data.TryGetValue("rotation", out var rObj) ? Convert.ToSingle(rObj) : 0f;
			Vector2 scaleRaw = data.TryGetValue("scale", out var scObj) && scObj is Vector2 scV ? scV : new Vector2(100f, 100f);
			Vector2 scale = scaleRaw / 100f;
			int depth = data.TryGetValue("depth", out var dObj) ? Convert.ToInt32(dObj) : 0;
			Vector2 parallax = data.TryGetValue("parallax", out var pxObj) && pxObj is Vector2 pxV ? pxV : Vector2.zero;
			Vector2 parallaxOff = Vector2.zero;
			if (parallax != Vector2.zero && data.TryGetValue("parallaxOffset", out var poObj) && poObj is Vector2 poV)
				parallaxOff = poV * tileSize;

			bool lockRot = data.TryGetValue("lockRotation", out var lrObj) && lrObj is bool lr && lr;
			bool lockScale = data.TryGetValue("lockScale", out var lsObj) && lsObj is bool ls && ls;
			float scaleMult = data.TryGetValue("scaleMultiplier", out var smuObj) ? Convert.ToSingle(smuObj) : 1f;

			Color color = ParseColorData(data, "color", Color.white);
			float opacity = data.TryGetValue("opacity", out var opObj) ? Convert.ToSingle(opObj) / 100f : 1f;

			Vector2 decorRatio = Vector2.one;
			if (sprite != null && sprite.texture != null
				&& Iridium.Patches.OptimizerPatches.TryGetDecorRatioForTexture(sprite.texture, out var ratioVec))
				decorRatio = new Vector2(
					ratioVec.x > 0.0001f ? ratioVec.x : 1f,
					ratioVec.y > 0.0001f ? ratioVec.y : 1f);

			var meta = new VirtualDecoMeta
			{
				StartPosX = startPos.x,
				StartPosY = startPos.y,
				StartRot = rot,
				BaseScaleX = scale.x,
				BaseScaleY = scale.y,
				BasePivotX = pivotOffset.x,
				BasePivotY = pivotOffset.y,
				CropPivotOffX = cropPivotOffset.x,
				CropPivotOffY = cropPivotOffset.y,
				BaseColorR = color.r,
				BaseColorG = color.g,
				BaseColorB = color.b,
				BaseColorA = color.a,
				BaseOpacity = opacity,
				ParallaxX = parallax.x * 0.01f,
				ParallaxY = parallax.y * 0.01f,
				ParallaxOffsetX = parallaxOff.x,
				ParallaxOffsetY = parallaxOff.y,
				ScaleMultiplier = scaleMult,
				TexScaleMultX = 1f,
				TexScaleMultY = 1f,
				DecorRatioX = decorRatio.x,
				DecorRatioY = decorRatio.y,
				BaseDepth = depth,
				ParentFloorNum = parentFloorNum,
				TextureSlotId = slotId,
				PlacementType = placement,
				BaseVisible = (byte)(ev.visible ? 1 : 0),
				LockRotation = (byte)(lockRot ? 1 : 0),
				LockScale = (byte)(lockScale ? 1 : 0),
				Smoothing = (byte)(smoothing ? 1 : 0),
				TileX = tileX,
				TileY = tileY
			};

			_virtualDecoStore.Add(in meta, ev, tags);
			VirtualDecoRenderer.MarkStructuralDirty();
			return true;
		}

		private static scrDecoration? HydrateVirtualDecoration(scrDecorationManager mgr, int vIdx)
		{
			if (mgr == null || (uint)vIdx >= (uint)_virtualDecoStore.Count)
				return null;

			uint vid = PlaybackEntitySpace.VirtualDecoId(vIdx);
			if (_decoPool.TryGet(vid, out var existing) && existing != null)
				return existing;

			if (_virtualDecoStore.States[vIdx].Hydrated != 0)
				return null;

			var ev = _virtualDecoStore.SourceEvents[vIdx] as LevelEvent;
			if (ev == null)
				return null;

			scrDecoration? created = null;
			_isHydrating = true;
			try
			{
				mgr.CreateDecoration(ev, out _);
				if (mgr.allDecorations != null && mgr.allDecorations.Count > 0)
				{
					var last = mgr.allDecorations[mgr.allDecorations.Count - 1];
					if (last != null && last.sourceLevelEvent == ev)
						created = last;
				}
			}
			finally
			{
				_isHydrating = false;
			}

			if (created != null)
			{
				ref var s = ref _virtualDecoStore.States[vIdx];
				created.SetPosition(new Vector2(s.PosX, s.PosY), new Vector2(s.PivotX, s.PivotY));
				created.SetRotation(s.RotZ);
				created.SetScale(new Vector2(s.ScaleX, s.ScaleY));
				created.SetColor(new Color(s.ColorR, s.ColorG, s.ColorB, s.ColorA));
				created.SetOpacity(s.Opacity);
				created.SetDepth(s.Depth);
				created.SetVisible(s.Visible != 0 && !created.forceHide);
				if (s.TextureSlot != -1 && created is scrVisualDecoration vis)
				{
					var imgOpts = _virtualDecoStore.Metas[vIdx].Smoothing != 0
						? TextureManager.ImageOptions.Smooth : TextureManager.ImageOptions.None;
					if (s.TextureSlot == VirtualDecoRenderer.ImageSlotHidden)
						vis.SetSprite((Sprite?)null!, imgOpts);
					else
					{
						var curSprite = VirtualDecoRenderer.GetSpriteForSlot(s.TextureSlot);
						if (curSprite != null) vis.SetSprite(curSprite, imgOpts);
					}
				}

				_virtualDecoStore.MarkHydrated(vIdx);
				_decoPool.RegisterExisting(vid, created, pin: true);
				VirtualDecoRenderer.MarkStructuralDirty();
			}
			return created;
		}

		private static void HydrateTagList(scrDecorationManager mgr, IEnumerable<string>? tags)
		{
			if (mgr == null || tags == null || _virtualDecoStore.Count == 0 || _isHydrating)
				return;

			foreach (var tag in tags)
			{
				if (string.IsNullOrEmpty(tag) || _virtualHandledTags.Contains(tag) || !_virtualDecoStore.TryGetTagIndices(tag, out var indices))
					continue;
				for (int i = 0; i < indices.Count; i++)
				{
					int vIdx = indices[i];
					if (_virtualDecoStore.States[vIdx].Hydrated == 0)
						HydrateVirtualDecoration(mgr, vIdx);
				}
			}
		}

		private static void ClearVirtualState()
		{
			_virtualDecoStore.Clear();
			_virtualHandledTags.Clear();
			_spriteVerifiedThisLoad.Clear();
			VirtualDecoRenderer.Clear();
		}

		private static byte CaptureOwnedSpriteBits(SpriteRenderer? sr, scrFloor owner, byte bit)
		{
			if (sr == null) return 0;
			var t = sr.transform;
			if (!ReferenceEquals(t, owner.transform) && !t.IsChildOf(owner.transform))
				return 0;
			return sr.enabled ? bit : (byte)0;
		}

		private static void ApplyOwnedSpriteMask(SpriteRenderer? sr, scrFloor owner, byte mask, byte bit)
		{
			if (sr == null) return;
			var t = sr.transform;
			if (!ReferenceEquals(t, owner.transform) && !t.IsChildOf(owner.transform))
				return;
			sr.enabled = (mask & bit) != 0;
		}

		private static byte CaptureFloorRendererMask(scrFloor? f)
		{
			if (f == null) return 0x80 | 0x3F;
			byte mask = 0x80;
			if (f.floorRenderer != null && f.floorRenderer.renderer != null && f.floorRenderer.renderer.enabled) mask |= 1;
			if (f.legacyFloorSpriteRenderer != null && f.legacyFloorSpriteRenderer.enabled) mask |= 2;
			if (f.iconsprite != null && f.iconsprite.enabled) mask |= 4;
			if (f.outlineSprite != null && f.outlineSprite.enabled) mask |= 8;
			mask |= CaptureOwnedSpriteBits(f.topGlow, f, 16);
			mask |= CaptureOwnedSpriteBits(f.bottomGlow, f, 32);
			return mask;
		}

		private static void ApplyFloorRendererMask(scrFloor? f, byte mask)
		{
			if (f == null) return;
			if (f.floorRenderer != null && f.floorRenderer.renderer != null)
				f.floorRenderer.renderer.enabled = (mask & 1) != 0;
			if (f.legacyFloorSpriteRenderer != null)
				f.legacyFloorSpriteRenderer.enabled = (mask & 2) != 0;
			if (f.iconsprite != null)
				f.iconsprite.enabled = (mask & 4) != 0;
			if (f.outlineSprite != null)
				f.outlineSprite.enabled = (mask & 8) != 0;
			ApplyOwnedSpriteMask(f.topGlow, f, mask, 16);
			ApplyOwnedSpriteMask(f.bottomGlow, f, mask, 32);
		}

		private static void HydrateFloorRenderers(int index, scrFloor? f)
		{
			byte mask = 0x3F;
			if (_floorRendererMask != null && (uint)index < (uint)_floorRendererMask.Length && (_floorRendererMask[index] & 0x80) != 0)
				mask = (byte)(_floorRendererMask[index] & 0x3F);
			ApplyFloorRendererMask(f, mask);
		}

		private static void DehydrateFloorRenderers(int index, scrFloor? f)
		{
			if (f == null) return;
			byte mask = CaptureFloorRendererMask(f);
			if (_floorRendererMask != null && (uint)index < (uint)_floorRendererMask.Length)
				_floorRendererMask[index] = mask;
			ApplyFloorRendererMask(f, 0);
		}

		public static void HydrateFloor(int floorIndex)
		{
			var floors = _floors;
			if (floors == null || (uint)floorIndex >= (uint)floors.Count) return;
			if (_pinnedFloorSet.Add(floorIndex))
				_pinnedFloorList.Add(floorIndex);
			if (_floorRendererVisible != null && floorIndex < _floorRendererVisible.Length)
				_floorRendererVisible[floorIndex] = true;
			HydrateFloorRenderers(floorIndex, floors[floorIndex]);
		}

		public static void ReleaseHydratedFloor(int floorIndex)
		{
			if (!_pinnedFloorSet.Remove(floorIndex)) return;
			_pinnedFloorList.Remove(floorIndex);
		}

		private static void RestoreAllFloorRenderers()
		{
			var floors = _floors;
			var vis = _floorRendererVisible;
			if (floors == null || vis == null) return;
			int n = Math.Min(floors.Count, vis.Length);
			for (int i = 0; i < n; i++)
			{
				if (vis[i]) continue;
				HydrateFloorRenderers(i, floors[i]);
				vis[i] = true;
			}
		}

		private static void FlushSingleFloor(scrFloor floor, ref FloorState s)
		{
			byte flags = s.DirtyFlags;
			if (flags == 0) return;
			var tr = floor.transform;

			if ((flags & FloorState.DirtyPos) != 0)
			{
				var p = tr.position;
				tr.position = new Vector3(s.PosX, s.PosY, p.z);
			}
			if ((flags & FloorState.DirtyRot) != 0)
			{
				var r = tr.eulerAngles;
				tr.eulerAngles = new Vector3(r.x, r.y, s.RotZ);
			}
			if ((flags & FloorState.DirtyScale) != 0)
			{
				var sc = tr.localScale;
				tr.localScale = new Vector3(s.ScaleX, s.ScaleY, sc.z);
			}
			if ((flags & FloorState.DirtyOpacity) != 0)
			{
				floor.opacity = s.Opacity;
			}
			s.DirtyFlags = 0;
		}

		private static void UpdateFloorCullingAndDeferredSync(int currSeq)
		{
			var floors = _floors;
			var floorSoA = _floorSoA;
			if (floors == null) return;
			int floorCount = floors.Count;

			if (floorSoA != null && _floorDeferredDirty != null)
			{
				int wStart = Math.Max(0, currSeq - FloorSyncWindow);
				int wEnd = Math.Min(floorCount - 1, currSeq + FloorSyncWindow);
				for (int i = wStart; i <= wEnd; i++)
				{
					if (!_floorDeferredDirty[i]) continue;
					var f = floors[i];
					if (f != null)
						FlushSingleFloor(f, ref floorSoA.States[i]);
					_floorDeferredDirty[i] = false;
				}
			}

			if (!_floorCullingActive || _floorRendererVisible == null)
				return;

			var scrCam = scrCamera.instance;
			var cam = scrCam != null ? scrCam.camobj : null;
			if (cam == null) return;

			var camPos = cam.transform.position;
			float ortho = cam.orthographicSize;
			float aspect = cam.aspect > 1e-4f ? cam.aspect : 1.7777f;
			float halfW = ortho * aspect;
			float diag = (float)Math.Sqrt(halfW * halfW + ortho * ortho);
			float tileSize = ADOBase.controller != null ? ADOBase.controller.tileSize : 1f;
			float pad = diag + 8f * tileSize;

			if (_spatialOutBuf.Length < floorCount)
				_spatialOutBuf = new uint[floorCount];

			int hits = _floorSpatialGrid.Query(camPos.x - pad, camPos.y - pad, camPos.x + pad, camPos.y + pad, _spatialOutBuf);
			int clampedHits = Math.Min(hits, _spatialOutBuf.Length);

			// Allocation-free visibility update: stamp this frame's visible floors, only touch
			// renderers whose state changed, and avoid scanning all floors every frame.
			if (_floorVisStamp.Length < floorCount)
				_floorVisStamp = new int[floorCount];
			if (++_floorVisStampGen <= 0)
			{
				Array.Clear(_floorVisStamp, 0, _floorVisStamp.Length);
				_floorVisStampGen = 1;
			}
			int gen = _floorVisStampGen;
			for (int h = 0; h < clampedHits; h++)
			{
				uint id = _spatialOutBuf[h];
				if (id < (uint)floorCount)
					_floorVisStamp[id] = gen;
			}
			int keepStart = Math.Max(0, currSeq - FloorKeepBehind);
			int keepEnd = Math.Min(floorCount - 1, currSeq + FloorSyncWindow);
			for (int i = keepStart; i <= keepEnd; i++)
				_floorVisStamp[i] = gen;
			for (int a = 0; a < _animatedFloorList.Count; a++)
			{
				int idx = _animatedFloorList[a];
				if ((uint)idx < (uint)floorCount)
					_floorVisStamp[idx] = gen;
			}
			for (int p = 0; p < _pinnedFloorList.Count; p++)
			{
				int idx = _pinnedFloorList[p];
				if ((uint)idx < (uint)floorCount)
					_floorVisStamp[idx] = gen;
			}

			for (int i = 0; i < _floorVisibleList.Count; i++)
			{
				int idx = _floorVisibleList[i];
				if (_floorVisStamp[idx] == gen) continue;
				_floorRendererVisible[idx] = false;
				DehydrateFloorRenderers(idx, floors[idx]);
			}

			_floorVisibleScratch.Clear();
			for (int h = 0; h < clampedHits; h++)
			{
				uint id = _spatialOutBuf[h];
				if (id >= (uint)floorCount) continue;
				int idx = (int)id;
				if (_floorVisStamp[idx] != gen) continue;
				_floorVisStamp[idx] = -gen;
				_floorVisibleScratch.Add(idx);
				if (!_floorRendererVisible[idx])
				{
					_floorRendererVisible[idx] = true;
					HydrateFloorRenderers(idx, floors[idx]);
				}
			}
			for (int i = keepStart; i <= keepEnd; i++)
			{
				if (_floorVisStamp[i] != gen) continue;
				_floorVisStamp[i] = -gen;
				_floorVisibleScratch.Add(i);
				if (!_floorRendererVisible[i])
				{
					_floorRendererVisible[i] = true;
					HydrateFloorRenderers(i, floors[i]);
				}
			}
			for (int a = 0; a < _animatedFloorList.Count; a++)
			{
				int idx = _animatedFloorList[a];
				if ((uint)idx >= (uint)floorCount || _floorVisStamp[idx] != gen) continue;
				_floorVisStamp[idx] = -gen;
				_floorVisibleScratch.Add(idx);
				if (!_floorRendererVisible[idx])
				{
					_floorRendererVisible[idx] = true;
					HydrateFloorRenderers(idx, floors[idx]);
				}
			}
			for (int p = 0; p < _pinnedFloorList.Count; p++)
			{
				int idx = _pinnedFloorList[p];
				if ((uint)idx >= (uint)floorCount || _floorVisStamp[idx] != gen) continue;
				_floorVisStamp[idx] = -gen;
				_floorVisibleScratch.Add(idx);
				if (!_floorRendererVisible[idx])
				{
					_floorRendererVisible[idx] = true;
					HydrateFloorRenderers(idx, floors[idx]);
				}
			}
			var tmp = _floorVisibleList;
			_floorVisibleList = _floorVisibleScratch;
			_floorVisibleScratch = tmp;
		}

		private static void CompileFromCurrentScene(scnGame? game)
		{
			_compiledFloorEffects.Clear();
			_compiledDecoEffects.Clear();
			_virtualHandledTags.Clear();
			_decoPool.Clear();
			_decoSoA = null;
			_floorSoA = null;
			_virtualFloors = null;
			_animatedFloors = null;
			_floorRendererVisible = null;
			_floorRendererMask = null;
			_floorDeferredDirty = null;
			_floorCullingActive = false;
			_floorVisibleList.Clear();
			_floorVisibleScratch.Clear();
			_animatedFloorList.Clear();
			_pinnedFloorList.Clear();
			_pinnedFloorSet.Clear();
			_hasCompiled = false;
			_floors = null;

			if (!PlaybackSessionManager.IsSessionEngineActive)
				return;

			var lm = ADOBase.lm;
			var floors = lm != null ? lm.listFloors : null;
			if (floors == null || floors.Count == 0)
				return;

			int floorCount = floors.Count;
			var curX = new float[floorCount];
			var curY = new float[floorCount];
			var curRot = new float[floorCount];
			var curScaleX = new float[floorCount];
			var curScaleY = new float[floorCount];
			var curOpacity = new float[floorCount];
			var baseX = new float[floorCount];
			var baseY = new float[floorCount];
			var baseRot = new float[floorCount];

			var floorSoA = new FloorSoA(floorCount);
			var virtualFloors = new VirtualFloorStore(floorCount);
			var animatedFloors = new bool[floorCount];
			var deferredDirty = new bool[floorCount];
			float tileSize = ADOBase.controller != null ? ADOBase.controller.tileSize : 1f;

			bool buildSpatial = floorCount >= FloorCullThreshold && !ADOBase.isEditingLevel;
			float[]? packedRects = buildSpatial ? new float[floorCount * 4] : null;
			float pad = 1.5f * tileSize;

			for (int i = 0; i < floorCount; i++)
			{
				var f = floors[i];
				if (f == null) continue;
				baseX[i] = curX[i] = f.startPos.x;
				baseY[i] = curY[i] = f.startPos.y;
				baseRot[i] = curRot[i] = f.startRot.z;
				curScaleX[i] = f.transform.localScale.x;
				curScaleY[i] = f.transform.localScale.y;
				curOpacity[i] = f.opacity;
				var fs = new FloorState
				{
					PosX = curX[i],
					PosY = curY[i],
					RotZ = curRot[i],
					ScaleX = curScaleX[i],
					ScaleY = curScaleY[i],
					Opacity = curOpacity[i],
					Hydrated = 1,
					Pinned = 0,
					DirtyFlags = 0
				};
				floorSoA.States[i] = fs;
				virtualFloors.SetState(i, fs);

				if (packedRects != null)
				{
					int rb = i * 4;
					packedRects[rb] = curX[i] - pad;
					packedRects[rb + 1] = curY[i] - pad;
					packedRects[rb + 2] = curX[i] + pad;
					packedRects[rb + 3] = curY[i] + pad;
				}
			}
			virtualFloors.ClearDirtyPages();

			if (packedRects != null)
			{
				_floorSpatialGrid.Rebuild(packedRects, floorCount);
				var vis = new bool[floorCount];
				for (int i = 0; i < floorCount; i++) vis[i] = true;
				_floorRendererVisible = vis;
				_floorRendererMask = new byte[floorCount];
				_floorCullingActive = true;
			}

			var decManager = scrDecorationManager.instance;
			var allDecos = decManager != null ? decManager.allDecorations : null;
			int decoCount = allDecos != null ? allDecos.Count : 0;
			var decoIndexMap = decoCount > 0 ? new Dictionary<scrDecoration, int>(decoCount) : null;
			var decoSoA = decoCount > 0 ? new DecorationSoA(decoCount) : null;

			if (allDecos != null && decoSoA != null && decoIndexMap != null)
			{
				for (int i = 0; i < decoCount; i++)
				{
					var dec = allDecos[i];
					if (dec == null) continue;
					decoIndexMap[dec] = i;
					Color c = Color.white;
					int depth = 0;
					bool visible = true;
					if (dec.sourceLevelEvent != null)
					{
						c = ParseColorData(dec.sourceLevelEvent.data, "color", Color.white);
						if (dec.sourceLevelEvent.data != null && dec.sourceLevelEvent.data.TryGetValue("depth", out var dObj))
							depth = Convert.ToInt32(dObj);
						visible = dec.sourceLevelEvent.visible;
					}
					decoSoA.States[i] = new DecoState
					{
						PosX = dec.startPos.x,
						PosY = dec.startPos.y,
						PivotX = dec.pivotOffsetVec.x,
						PivotY = dec.pivotOffsetVec.y,
						RotZ = 0f,
						ScaleX = dec.scaleVec.x,
						ScaleY = dec.scaleVec.y,
						ColorR = c.r,
						ColorG = c.g,
						ColorB = c.b,
						ColorA = c.a,
						Opacity = dec.opacity,
						Depth = depth,
						Visible = (byte)(visible && !dec.forceHide ? 1 : 0),
						Hydrated = 1,
						Pinned = 0,
						DirtyFlags = 0
					};
					_decoPool.RegisterExisting(PlaybackEntitySpace.DecoId(i), dec, pin: false);
				}
			}

			int vDecoCount = _virtualDecoStore.Count;
			var vCurX = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurY = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurPivX = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurPivY = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurRot = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurSX = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurSY = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurR = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurG = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurB = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurA = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurOp = vDecoCount > 0 ? new float[vDecoCount] : Array.Empty<float>();
			var vCurSlot = vDecoCount > 0 ? new int[vDecoCount] : Array.Empty<int>();

			for (int vi = 0; vi < vDecoCount; vi++)
			{
				ref var m = ref _virtualDecoStore.Metas[vi];
				ref var st = ref _virtualDecoStore.States[vi];
				vCurSlot[vi] = st.TextureSlot == -1 ? m.TextureSlotId : st.TextureSlot;
				if (st.Hydrated != 0)
				{
					vCurX[vi] = st.PosX;
					vCurY[vi] = st.PosY;
					vCurPivX[vi] = st.PivotX;
					vCurPivY[vi] = st.PivotY;
					vCurRot[vi] = st.RotZ;
					vCurSX[vi] = st.ScaleX;
					vCurSY[vi] = st.ScaleY;
					vCurR[vi] = st.ColorR;
					vCurG[vi] = st.ColorG;
					vCurB[vi] = st.ColorB;
					vCurA[vi] = st.ColorA;
					vCurOp[vi] = st.Opacity;
				}
				else
				{
					vCurX[vi] = m.StartPosX;
					vCurY[vi] = m.StartPosY;
					vCurPivX[vi] = m.BasePivotX;
					vCurPivY[vi] = m.BasePivotY;
					vCurRot[vi] = 0f;
					vCurSX[vi] = m.BaseScaleX;
					vCurSY[vi] = m.BaseScaleY;
					vCurR[vi] = m.BaseColorR;
					vCurG[vi] = m.BaseColorG;
					vCurB[vi] = m.BaseColorB;
					vCurA[vi] = m.BaseColorA;
					vCurOp[vi] = m.BaseOpacity;
				}
			}

			var segs = new List<TimelineSegment>(Math.Min(16384, floorCount * 2 + decoCount + vDecoCount));
			var conductor = scrConductor.instance;
			float pitch = conductor != null && conductor.song != null ? conductor.song.pitch : 1f;
			if (!(pitch > 0f) || float.IsInfinity(pitch)) pitch = 1f;
			var quality = ADOBase.customLevel == null || ADOBase.isInternalLevel
				? ADOBase.controller.visualQuality : VisualQuality.High;
			var visuals = ADOBase.customLevel == null ? ADOBase.controller.visualEffects : VisualEffects.Full;
			var schedule = new List<(double Time, int Floor, int Order, ffxPlusBase? Effect, int VirtualIndex)>();

			for (int fi = 0; fi < floorCount; fi++)
			{
				var floor = floors[fi];
				if (floor == null) continue;
				var effects = floor.plusEffects;
				if (effects == null || effects.Count == 0) continue;

				for (int ei = 0; ei < effects.Count; ei++)
				{
					var fx = effects[ei];
					if (fx == null || !fx.enabled || fx.runManually || fx.runOnHit) continue;
					if (fx.conditionalInfo != null && Array.IndexOf(fx.conditionalInfo, true) >= 0) continue;
					if (fx is not ffxMoveFloorPlus && fx is not ffxMoveDecorationsPlus) continue;
					if (!EditorPlayTransitionPatch.IsAllowed(fx, quality, visuals)) continue;
					double time = fx.startTime - fx.startEffectOffset;
					if (double.IsNaN(time) || double.IsInfinity(time)) continue;
					schedule.Add((time, fi, schedule.Count, fx, -1));
				}
			}

			var vTimeline = EditorPlayTransitionPatch._virtualTimeline;
			if (ADOBase.isLevelEditor && Main.Settings.optimizer.optimizeEditorPlayTransition)
			{
				int vCount = Math.Min(EditorPlayTransitionPatch._virtualCount, vTimeline.Length);
				for (int vi = 0; vi < vCount; vi++)
				{
					ref var entry = ref vTimeline[vi];
					if (entry.Kind != EditorPlayTransitionPatch.KindMoveTrack && entry.Kind != EditorPlayTransitionPatch.KindMoveDeco) continue;
					entry.OwnedByCustomEngine = false;
					if (entry.Event != null && !double.IsNaN(entry.StartTime) && !double.IsInfinity(entry.StartTime))
						schedule.Add((entry.StartTime, entry.SeqID, schedule.Count, null, vi));
				}
			}
			schedule.Sort(static (a, b) =>
			{
				int cmp = a.Time.CompareTo(b.Time);
				if (cmp == 0) cmp = a.Floor.CompareTo(b.Floor);
				return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
			});
			foreach (var item in schedule)
			{
				double startTime = item.Time;
				if (item.VirtualIndex >= 0)
				{
					ref var entry = ref vTimeline[item.VirtualIndex];
					var host = EditorPlayTransitionPatch.PrepareVirtualHost(ref entry, floors, ignoreOwnership: true);
					if (host == null || !EditorPlayTransitionPatch.IsAllowed(host, quality, visuals)) continue;
					if (host is ffxMoveFloorPlus vmt)
						entry.OwnedByCustomEngine = CompileVirtualMoveFloor(vmt, startTime, false);
					else if (host is ffxMoveDecorationsPlus vmd)
						entry.OwnedByCustomEngine = CompileVirtualMoveDeco(vmd, startTime, false, out bool hasRealTargets) && !hasRealTargets;
				}
				else if (item.Effect is { } fx)
				{

					if (fx is ffxMoveFloorPlus mt)
					{
						int s = mt.start;
						int e = mt.end;
						if (e < s) { int tmp = s; s = e; e = tmp; }
						if (s < 0) s = 0;
						if (e >= floorCount) e = floorCount - 1;
						int step = Math.Max(1, 1 + mt.gapLength);

						float dur = ToSongDuration(mt.duration);
						double endTime = startTime + dur;
						int easeId = (int)mt.ease;

						Vector2 targetScale = !float.IsNaN(mt.targetScale)
							? new Vector2(mt.targetScale, mt.targetScale)
							: mt.targetScaleV2;

						for (int idx = s; idx <= e; idx += step)
						{
							animatedFloors[idx] = true;
							uint eid = PlaybackEntitySpace.FloorId(idx);
							if (mt.positionUsed)
							{
								if (!float.IsNaN(mt.targetPos.x))
								{
									float endVal = baseX[idx] + mt.targetPos.x;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, curX[idx], endVal, easeId));
									curX[idx] = endVal;
								}
								if (!float.IsNaN(mt.targetPos.y))
								{
									float endVal = baseY[idx] + mt.targetPos.y;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, curY[idx], endVal, easeId));
									curY[idx] = endVal;
								}
							}
							if (mt.rotationUsed && !float.IsNaN(mt.targetRot))
							{
								float endVal = baseRot[idx] + mt.targetRot;
								segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, curRot[idx], endVal, easeId));
								curRot[idx] = endVal;
							}
							if (mt.scaleUsed)
							{
								if (!float.IsNaN(targetScale.x))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, curScaleX[idx], targetScale.x, easeId));
									curScaleX[idx] = targetScale.x;
								}
								if (!float.IsNaN(targetScale.y))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, curScaleY[idx], targetScale.y, easeId));
									curScaleY[idx] = targetScale.y;
								}
							}
							if (mt.opacityUsed && !float.IsNaN(mt.targetOpacity))
							{
								float endVal = mt.targetOpacity;
								segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, curOpacity[idx], endVal, easeId));
								curOpacity[idx] = endVal;
							}
						}

						_compiledFloorEffects.Add(mt);
					}
					else if (fx is ffxMoveDecorationsPlus md && decManager != null && !md.imageFilenameUsed && CanCompileDecoEffect(md))
					{
						float dur = ToSongDuration(md.duration);
						double endTime = startTime + dur;
						int easeId = (int)md.ease;
						bool isRelative = md.movementType == DecPlacementType.LastPosition;

						Vector2 targetScale = !float.IsNaN(md.targetScale)
							? new Vector2(md.targetScale, md.targetScale)
							: md.targetScaleV2;

						bool anyTarget = false;

						// A. Vanilla decorations via decManager.taggedDecorations.
						var taggedDict = decManager.taggedDecorations;
						if (decoSoA != null && decoIndexMap != null && taggedDict != null && md.targetTags != null && md.targetTags.Count > 0)
						{
							var seen = new HashSet<scrDecoration>();
							for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
							{
								string tag = md.targetTags[tgi];
								if (string.IsNullOrEmpty(tag) || !taggedDict.TryGetValue(tag, out var list) || list == null)
									continue;
								for (int li = 0; li < list.Count; li++)
								{
									var dec = list[li];
									if (dec == null || !seen.Add(dec) || !decoIndexMap.TryGetValue(dec, out int dIdx))
										continue;
									anyTarget = true;

									uint eid = PlaybackEntitySpace.DecoId(dIdx);
									ref var ds = ref decoSoA.States[dIdx];
									float posBaseX = isRelative ? ds.PosX : dec.startPos.x;
									float posBaseY = isRelative ? ds.PosY : dec.startPos.y;

									if (md.positionUsed)
									{
										if (!float.IsNaN(md.targetPos.x))
										{
											float endVal = posBaseX + md.targetPos.x;
											segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, ds.PosX, endVal, easeId));
											ds.PosX = endVal;
										}
										if (!float.IsNaN(md.targetPos.y))
										{
											float endVal = posBaseY + md.targetPos.y;
											segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, ds.PosY, endVal, easeId));
											ds.PosY = endVal;
										}
									}
									if (md.pivotUsed)
									{
										if (!float.IsNaN(md.targetPivot.x))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.PivotX, startTime, endTime, dur, ds.PivotX, md.targetPivot.x, easeId));
											ds.PivotX = md.targetPivot.x;
										}
										if (!float.IsNaN(md.targetPivot.y))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.PivotY, startTime, endTime, dur, ds.PivotY, md.targetPivot.y, easeId));
											ds.PivotY = md.targetPivot.y;
										}
									}
									if (md.rotationUsed && !float.IsNaN(md.targetRot))
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, ds.RotZ, md.targetRot, easeId));
										ds.RotZ = md.targetRot;
									}
									if (md.scaleUsed)
									{
										if (!float.IsNaN(targetScale.x))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, ds.ScaleX, targetScale.x, easeId));
											ds.ScaleX = targetScale.x;
										}
										if (!float.IsNaN(targetScale.y))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, ds.ScaleY, targetScale.y, easeId));
											ds.ScaleY = targetScale.y;
										}
									}
									if (md.colorUsed)
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorR, startTime, endTime, dur, ds.ColorR, md.targetColor.r, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorG, startTime, endTime, dur, ds.ColorG, md.targetColor.g, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorB, startTime, endTime, dur, ds.ColorB, md.targetColor.b, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorA, startTime, endTime, dur, ds.ColorA, md.targetColor.a, easeId));
										ds.ColorR = md.targetColor.r;
										ds.ColorG = md.targetColor.g;
										ds.ColorB = md.targetColor.b;
										ds.ColorA = md.targetColor.a;
									}
									if (md.opacityUsed && !float.IsNaN(md.targetOpacity))
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, ds.Opacity, md.targetOpacity, easeId));
										ds.Opacity = md.targetOpacity;
									}
									if (md.depthUsed)
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.Depth, startTime, startTime, 0f, ds.Depth, md.targetDepth, easeId));
										ds.Depth = md.targetDepth;
									}
									if (md.visibleUsed)
									{
										float visVal = md.visible && !dec.forceHide ? 1f : 0f;
										segs.Add(new TimelineSegment(eid, TimelineChannel.Visible, startTime, startTime, 0f, ds.Visible, visVal, easeId));
										ds.Visible = (byte)(visVal >= 0.5f ? 1 : 0);
									}
								}
							}
						}

						// B. GameObject-free virtual decorations.
						if (vDecoCount > 0 && md.targetTags != null && md.targetTags.Count > 0)
						{
							HashSet<int>? seenV = md.targetTags.Count > 1 ? new HashSet<int>() : null;
							for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
							{
								string tag = md.targetTags[tgi];
								if (string.IsNullOrEmpty(tag) || !_virtualDecoStore.TryGetTagIndices(tag, out var vIndices))
									continue;
								for (int li = 0; li < vIndices.Count; li++)
								{
									int vIdx = vIndices[li];
									if (seenV != null && !seenV.Add(vIdx))
										continue;
									anyTarget = true;

									uint eid = PlaybackEntitySpace.VirtualDecoId(vIdx);
									ref var m = ref _virtualDecoStore.Metas[vIdx];
									float posBaseX = isRelative ? vCurX[vIdx] : m.StartPosX;
									float posBaseY = isRelative ? vCurY[vIdx] : m.StartPosY;

									if (md.positionUsed)
									{
										if (!float.IsNaN(md.targetPos.x))
										{
											float endVal = posBaseX + md.targetPos.x;
											segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, vCurX[vIdx], endVal, easeId));
											vCurX[vIdx] = endVal;
										}
										if (!float.IsNaN(md.targetPos.y))
										{
											float endVal = posBaseY + md.targetPos.y;
											segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, vCurY[vIdx], endVal, easeId));
											vCurY[vIdx] = endVal;
										}
									}
									if (md.pivotUsed)
									{
										if (!float.IsNaN(md.targetPivot.x))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.PivotX, startTime, endTime, dur, vCurPivX[vIdx], md.targetPivot.x, easeId));
											vCurPivX[vIdx] = md.targetPivot.x;
										}
										if (!float.IsNaN(md.targetPivot.y))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.PivotY, startTime, endTime, dur, vCurPivY[vIdx], md.targetPivot.y, easeId));
											vCurPivY[vIdx] = md.targetPivot.y;
										}
									}
									if (md.rotationUsed && !float.IsNaN(md.targetRot))
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, vCurRot[vIdx], md.targetRot, easeId));
										vCurRot[vIdx] = md.targetRot;
									}
									if (md.scaleUsed)
									{
										if (!float.IsNaN(targetScale.x))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, vCurSX[vIdx], targetScale.x, easeId));
											vCurSX[vIdx] = targetScale.x;
										}
										if (!float.IsNaN(targetScale.y))
										{
											segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, vCurSY[vIdx], targetScale.y, easeId));
											vCurSY[vIdx] = targetScale.y;
										}
									}
									if (md.colorUsed)
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorR, startTime, endTime, dur, vCurR[vIdx], md.targetColor.r, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorG, startTime, endTime, dur, vCurG[vIdx], md.targetColor.g, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorB, startTime, endTime, dur, vCurB[vIdx], md.targetColor.b, easeId));
										segs.Add(new TimelineSegment(eid, TimelineChannel.ColorA, startTime, endTime, dur, vCurA[vIdx], md.targetColor.a, easeId));
										vCurR[vIdx] = md.targetColor.r;
										vCurG[vIdx] = md.targetColor.g;
										vCurB[vIdx] = md.targetColor.b;
										vCurA[vIdx] = md.targetColor.a;
									}
									if (md.opacityUsed && !float.IsNaN(md.targetOpacity))
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, vCurOp[vIdx], md.targetOpacity, easeId));
										vCurOp[vIdx] = md.targetOpacity;
									}
									if (md.depthUsed)
									{
										segs.Add(new TimelineSegment(eid, TimelineChannel.Depth, startTime, startTime, 0f, m.BaseDepth, md.targetDepth, easeId));
									}
									if (md.visibleUsed)
									{
										float visVal = md.visible ? 1f : 0f;
										segs.Add(new TimelineSegment(eid, TimelineChannel.Visible, startTime, startTime, 0f, m.BaseVisible, visVal, easeId));
									}
								}
							}
						}

						if (anyTarget)
							_compiledDecoEffects.Add(md);
					}
				}
			}

			// Custom-chart durations use a pitch-adjusted crotchet (real seconds).
			// On hardbaked charts vanilla divides duration by pitch at StartEffect.
			float ToSongDuration(float duration) => Math.Max(0f, ADOBase.customLevel != null ? duration * pitch : duration);

			bool CompileVirtualMoveFloor(ffxMoveFloorPlus mt, double startTime, bool registerCompiled)
			{
				int s = mt.start;
				int e = mt.end;
				if (e < s) { int tmp = s; s = e; e = tmp; }
				if (s < 0) s = 0;
				if (e >= floorCount) e = floorCount - 1;
				int step = Math.Max(1, 1 + mt.gapLength);
				for (int idx = s; idx <= e; idx += step)
				{
					var tf = floors[idx];
					if (tf != null && tf.freeroamArea != null)
						return false;
				}
				float dur = ToSongDuration(mt.duration);
				double endTime = startTime + dur;
				int easeId = (int)mt.ease;
				Vector2 targetScale = !float.IsNaN(mt.targetScale)
					? new Vector2(mt.targetScale, mt.targetScale)
					: mt.targetScaleV2;
				for (int idx = s; idx <= e; idx += step)
				{
					animatedFloors[idx] = true;
					uint eid = PlaybackEntitySpace.FloorId(idx);
					if (mt.positionUsed)
					{
						if (!float.IsNaN(mt.targetPos.x))
						{
							float endVal = baseX[idx] + mt.targetPos.x;
							segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, curX[idx], endVal, easeId));
							curX[idx] = endVal;
						}
						if (!float.IsNaN(mt.targetPos.y))
						{
							float endVal = baseY[idx] + mt.targetPos.y;
							segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, curY[idx], endVal, easeId));
							curY[idx] = endVal;
						}
					}
					if (mt.rotationUsed && !float.IsNaN(mt.targetRot))
					{
						float endVal = baseRot[idx] + mt.targetRot;
						segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, curRot[idx], endVal, easeId));
						curRot[idx] = endVal;
					}
					if (mt.scaleUsed)
					{
						if (!float.IsNaN(targetScale.x))
						{
							segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, curScaleX[idx], targetScale.x, easeId));
							curScaleX[idx] = targetScale.x;
						}
						if (!float.IsNaN(targetScale.y))
						{
							segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, curScaleY[idx], targetScale.y, easeId));
							curScaleY[idx] = targetScale.y;
						}
					}
					if (mt.opacityUsed && !float.IsNaN(mt.targetOpacity))
					{
						float endVal = mt.targetOpacity;
						segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, curOpacity[idx], endVal, easeId));
						curOpacity[idx] = endVal;
					}
				}
				if (registerCompiled) _compiledFloorEffects.Add(mt);
				return true;
			}

			bool CompileVirtualMoveDeco(ffxMoveDecorationsPlus md, double startTime, bool registerCompiled, out bool hasRealTargets)
			{
				hasRealTargets = false;
				if (decManager == null || !CanCompileDecoEffect(md))
					return false;
				float dur = ToSongDuration(md.duration);
				double endTime = startTime + dur;
				int easeId = (int)md.ease;
				bool isRelative = md.movementType == DecPlacementType.LastPosition;
				Vector2 targetScale = !float.IsNaN(md.targetScale)
					? new Vector2(md.targetScale, md.targetScale)
					: md.targetScaleV2;
				bool anyTarget = false;
				bool anyVirtualTarget = false;

				var taggedDict = decManager.taggedDecorations;
				if (md.imageFilenameUsed)
				{
					if (taggedDict != null && md.targetTags != null)
					{
						for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
						{
							string tag = md.targetTags[tgi];
							if (!string.IsNullOrEmpty(tag) && taggedDict.TryGetValue(tag, out var tl) && tl != null && tl.Count > 0)
							{
								hasRealTargets = true;
								break;
							}
						}
					}
				}
				else if (decoSoA != null && decoIndexMap != null && taggedDict != null && md.targetTags != null && md.targetTags.Count > 0)
				{
					var seenDec = new HashSet<scrDecoration>();
					for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
					{
						string tag = md.targetTags[tgi];
						if (string.IsNullOrEmpty(tag) || !taggedDict.TryGetValue(tag, out var tagList) || tagList == null)
							continue;
						for (int li = 0; li < tagList.Count; li++)
						{
							var dec = tagList[li];
							if (dec == null || !seenDec.Add(dec) || !decoIndexMap.TryGetValue(dec, out int dIdx))
								continue;
							anyTarget = true;
							uint eid = PlaybackEntitySpace.DecoId(dIdx);
							ref var ds = ref decoSoA.States[dIdx];
							float posBaseX = isRelative ? ds.PosX : dec.startPos.x;
							float posBaseY = isRelative ? ds.PosY : dec.startPos.y;
							if (md.positionUsed)
							{
								if (!float.IsNaN(md.targetPos.x))
								{
									float endVal = posBaseX + md.targetPos.x;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, ds.PosX, endVal, easeId));
									ds.PosX = endVal;
								}
								if (!float.IsNaN(md.targetPos.y))
								{
									float endVal = posBaseY + md.targetPos.y;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, ds.PosY, endVal, easeId));
									ds.PosY = endVal;
								}
							}
							if (md.pivotUsed)
							{
								if (!float.IsNaN(md.targetPivot.x))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.PivotX, startTime, endTime, dur, ds.PivotX, md.targetPivot.x, easeId));
									ds.PivotX = md.targetPivot.x;
								}
								if (!float.IsNaN(md.targetPivot.y))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.PivotY, startTime, endTime, dur, ds.PivotY, md.targetPivot.y, easeId));
									ds.PivotY = md.targetPivot.y;
								}
							}
							if (md.rotationUsed && !float.IsNaN(md.targetRot))
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, ds.RotZ, md.targetRot, easeId));
								ds.RotZ = md.targetRot;
							}
							if (md.scaleUsed)
							{
								if (!float.IsNaN(targetScale.x))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, ds.ScaleX, targetScale.x, easeId));
									ds.ScaleX = targetScale.x;
								}
								if (!float.IsNaN(targetScale.y))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, ds.ScaleY, targetScale.y, easeId));
									ds.ScaleY = targetScale.y;
								}
							}
							if (md.colorUsed)
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorR, startTime, endTime, dur, ds.ColorR, md.targetColor.r, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorG, startTime, endTime, dur, ds.ColorG, md.targetColor.g, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorB, startTime, endTime, dur, ds.ColorB, md.targetColor.b, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorA, startTime, endTime, dur, ds.ColorA, md.targetColor.a, easeId));
								ds.ColorR = md.targetColor.r; ds.ColorG = md.targetColor.g; ds.ColorB = md.targetColor.b; ds.ColorA = md.targetColor.a;
							}
							if (md.opacityUsed && !float.IsNaN(md.targetOpacity))
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, ds.Opacity, md.targetOpacity, easeId));
								ds.Opacity = md.targetOpacity;
							}
							if (md.depthUsed)
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.Depth, startTime, startTime, 0f, ds.Depth, md.targetDepth, easeId));
								ds.Depth = md.targetDepth;
							}
							if (md.visibleUsed)
							{
								float visVal = md.visible && !dec.forceHide ? 1f : 0f;
								segs.Add(new TimelineSegment(eid, TimelineChannel.Visible, startTime, startTime, 0f, ds.Visible, visVal, easeId));
								ds.Visible = (byte)(visVal >= 0.5f ? 1 : 0);
							}
						}
					}
				}

				if (vDecoCount > 0 && md.targetTags != null && md.targetTags.Count > 0)
				{
					Sprite? swapSprite = null;
					if (md.imageFilenameUsed && !string.IsNullOrEmpty(md.targetImageFilename))
					{
						var holder = decManager.imageHolder;
						if (holder != null && holder.customSprites != null
							&& holder.customSprites.TryGetValue(md.targetImageFilename!, out var swapCs)
							&& swapCs != null)
							swapSprite = swapCs.GetSprite(TextureManager.ImageOptions.None);
					}
					HashSet<int>? seen = md.targetTags.Count > 1 ? new HashSet<int>() : null;
					for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
					{
						string tag = md.targetTags[tgi];
						if (string.IsNullOrEmpty(tag) || !_virtualDecoStore.TryGetTagIndices(tag, out var vIndices))
							continue;
						for (int li = 0; li < vIndices.Count; li++)
						{
							int vIdx = vIndices[li];
							if (seen != null && !seen.Add(vIdx)) continue;
							anyTarget = true;
							anyVirtualTarget = true;
							uint eid = PlaybackEntitySpace.VirtualDecoId(vIdx);
							ref var m = ref _virtualDecoStore.Metas[vIdx];
							if (md.imageFilenameUsed)
							{
								int targetSlot = swapSprite != null
									? VirtualDecoRenderer.RegisterSprite(swapSprite, m.Smoothing != 0)
									: VirtualDecoRenderer.ImageSlotHidden;
								int curSlot = vCurSlot[vIdx];
								if (curSlot != targetSlot)
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ImageSlot, startTime, startTime, 0f, curSlot, targetSlot, easeId));
									vCurSlot[vIdx] = targetSlot;
								}
							}
							float posBaseX = isRelative ? vCurX[vIdx] : m.StartPosX;
							float posBaseY = isRelative ? vCurY[vIdx] : m.StartPosY;
							if (md.positionUsed)
							{
								if (!float.IsNaN(md.targetPos.x))
								{
									float endVal = posBaseX + md.targetPos.x;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosX, startTime, endTime, dur, vCurX[vIdx], endVal, easeId));
									vCurX[vIdx] = endVal;
								}
								if (!float.IsNaN(md.targetPos.y))
								{
									float endVal = posBaseY + md.targetPos.y;
									segs.Add(new TimelineSegment(eid, TimelineChannel.PosY, startTime, endTime, dur, vCurY[vIdx], endVal, easeId));
									vCurY[vIdx] = endVal;
								}
							}
							if (md.pivotUsed)
							{
								if (!float.IsNaN(md.targetPivot.x))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.PivotX, startTime, endTime, dur, vCurPivX[vIdx], md.targetPivot.x, easeId));
									vCurPivX[vIdx] = md.targetPivot.x;
								}
								if (!float.IsNaN(md.targetPivot.y))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.PivotY, startTime, endTime, dur, vCurPivY[vIdx], md.targetPivot.y, easeId));
									vCurPivY[vIdx] = md.targetPivot.y;
								}
							}
							if (md.rotationUsed && !float.IsNaN(md.targetRot))
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.RotZ, startTime, endTime, dur, vCurRot[vIdx], md.targetRot, easeId));
								vCurRot[vIdx] = md.targetRot;
							}
							if (md.scaleUsed)
							{
								if (!float.IsNaN(targetScale.x))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleX, startTime, endTime, dur, vCurSX[vIdx], targetScale.x, easeId));
									vCurSX[vIdx] = targetScale.x;
								}
								if (!float.IsNaN(targetScale.y))
								{
									segs.Add(new TimelineSegment(eid, TimelineChannel.ScaleY, startTime, endTime, dur, vCurSY[vIdx], targetScale.y, easeId));
									vCurSY[vIdx] = targetScale.y;
								}
							}
							if (md.colorUsed)
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorR, startTime, endTime, dur, vCurR[vIdx], md.targetColor.r, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorG, startTime, endTime, dur, vCurG[vIdx], md.targetColor.g, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorB, startTime, endTime, dur, vCurB[vIdx], md.targetColor.b, easeId));
								segs.Add(new TimelineSegment(eid, TimelineChannel.ColorA, startTime, endTime, dur, vCurA[vIdx], md.targetColor.a, easeId));
								vCurR[vIdx] = md.targetColor.r; vCurG[vIdx] = md.targetColor.g; vCurB[vIdx] = md.targetColor.b; vCurA[vIdx] = md.targetColor.a;
							}
							if (md.opacityUsed && !float.IsNaN(md.targetOpacity))
							{
								segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, vCurOp[vIdx], md.targetOpacity, easeId));
								vCurOp[vIdx] = md.targetOpacity;
							}
							if (md.depthUsed)
								segs.Add(new TimelineSegment(eid, TimelineChannel.Depth, startTime, startTime, 0f, m.BaseDepth, md.targetDepth, easeId));
							if (md.visibleUsed)
							{
								float visVal = md.visible ? 1f : 0f;
								segs.Add(new TimelineSegment(eid, TimelineChannel.Visible, startTime, startTime, 0f, m.BaseVisible, visVal, easeId));
							}
						}
					}
				}
				if (md.imageFilenameUsed && anyVirtualTarget && md.targetTags != null)
				{
					for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
					{
						string tag = md.targetTags[tgi];
						if (!string.IsNullOrEmpty(tag))
							_virtualHandledTags.Add(tag);
					}
				}
				if (anyTarget && registerCompiled) _compiledDecoEffects.Add(md);
				return anyTarget;
			}

			_floors = floors;
			_floorSoA = floorSoA;
			_virtualFloors = virtualFloors;
			_decoSoA = decoSoA;
			_animatedFloors = animatedFloors;
			_floorDeferredDirty = deferredDirty;
			_animatedFloorList.Clear();
			if (ADOBase.isLevelEditor && Main.Settings.optimizer.optimizeEditorPlayTransition)
			{
				int trackAnimatedCount = EditorPlayTransitionPatch.TrackAnimatedFloorCount;
				for (int i = 0; i < trackAnimatedCount; i++)
				{
					int idx = EditorPlayTransitionPatch.GetTrackAnimatedFloorIndex(i);
					if ((uint)idx < (uint)floorCount)
						animatedFloors[idx] = true;
				}
			}
			for (int i = 0; i < floorCount; i++)
				if (animatedFloors[i]) _animatedFloorList.Add(i);

			if (segs.Count > 0)
			{
				var segments = PlaybackSessionManager.ToArray(segs);
				TruncateSupersededSegments(segments);
				var eng = PlaybackSessionManager.InstallTimeline(segments, managedEaseEval: ManagedEase);
				_hasCompiled = true;
				Main.Logger?.Log($"[PlaybackEngine] Compiled floors={floorCount} (pages={virtualFloors.PageCount}, culling={_floorCullingActive}), floorFx={_compiledFloorEffects.Count}, decoFx={_compiledDecoEffects.Count}, vanillaDecos={decoCount}, virtualDecos={vDecoCount}, segs={segs.Count}, backend={(eng.UsingNative ? "rust" : "managed")}");
			}
			else if (vDecoCount > 0 || _floorCullingActive)
			{
				Main.Logger?.Log($"[PlaybackEngine] Active without timeline segs: floors={floorCount} (culling={_floorCullingActive}), virtualDecos={vDecoCount}");
			}
		}

		// Replacing a DOTween channel completes and kills the previous tween.
		// Its old tail must not resume when the replacement is shorter or instant.
		private static void TruncateSupersededSegments(TimelineSegment[] segments)
		{
			var previous = new Dictionary<ulong, int>();
			for (int i = 0; i < segments.Length; i++)
			{
				ref var next = ref segments[i];
				ulong key = ((ulong)next.EntityId << 8) | next.Channel;
				if (previous.TryGetValue(key, out int index) && segments[index].EndTime > next.StartTime)
					segments[index].EndTime = next.StartTime; // Keep the original easing duration.
				previous[key] = i;
			}
		}

		private static void ApplyDeltas(PlaybackTimelineEngine engine, int count)
		{
			var floors = _floors;
			var floorSoA = _floorSoA;
			var virtualFloors = _virtualFloors;
			var decoSoA = _decoSoA;
			if (count <= 0) return;

			var ids = engine.OutEntityIds;
			var chs = engine.OutChannels;
			var vals = engine.OutValues;
			int floorCount = floors != null ? floors.Count : 0;
			int currSeq = ADOBase.controller != null ? ADOBase.controller.currentSeqID : 0;
			bool depthDirty = false;

			for (int i = 0; i < count; i++)
			{
				uint eid = ids[i];
				byte ch = chs[i];
				float v = vals[i];

				if (PlaybackEntitySpace.IsVirtualDecoration(eid))
				{
					int vIdx = PlaybackEntitySpace.ToVirtualDecoIndex(eid);
					if (_virtualDecoStore.ApplyChannel(vIdx, ch, v))
						depthDirty = true;
					else
						VirtualDecoRenderer.MarkItemDirty(vIdx);

					if ((uint)vIdx < (uint)_virtualDecoStore.Count
						&& _virtualDecoStore.States[vIdx].Hydrated != 0
						&& _decoPool.TryGet(eid, out var hDec)
						&& hDec != null)
					{
						ref var vs = ref _virtualDecoStore.States[vIdx];
						switch (ch)
						{
							case TimelineChannel.PosX:
							case TimelineChannel.PosY:
							case TimelineChannel.PivotX:
							case TimelineChannel.PivotY:
								hDec.SetPosition(new Vector2(vs.PosX, vs.PosY), new Vector2(vs.PivotX, vs.PivotY));
								break;
							case TimelineChannel.RotZ: hDec.SetRotation(vs.RotZ); break;
							case TimelineChannel.ScaleX:
							case TimelineChannel.ScaleY:
								hDec.SetScale(new Vector2(vs.ScaleX, vs.ScaleY));
								break;
							case TimelineChannel.ColorR:
							case TimelineChannel.ColorG:
							case TimelineChannel.ColorB:
							case TimelineChannel.ColorA:
								hDec.SetColor(new Color(vs.ColorR, vs.ColorG, vs.ColorB, vs.ColorA));
								break;
							case TimelineChannel.Opacity: hDec.SetOpacity(vs.Opacity); break;
							case TimelineChannel.Depth: hDec.SetDepth(vs.Depth); break;
							case TimelineChannel.Visible: hDec.SetVisible(vs.Visible != 0 && !hDec.forceHide); break;
							case TimelineChannel.ImageSlot:
								if (hDec is scrVisualDecoration hVis)
								{
									var hOpts = _virtualDecoStore.Metas[vIdx].Smoothing != 0
										? TextureManager.ImageOptions.Smooth : TextureManager.ImageOptions.None;
									if (vs.TextureSlot == VirtualDecoRenderer.ImageSlotHidden)
										hVis.SetSprite((Sprite?)null!, hOpts);
									else
									{
										var hSpr = VirtualDecoRenderer.GetSpriteForSlot(vs.TextureSlot);
										if (hSpr != null) hVis.SetSprite(hSpr, hOpts);
									}
								}
								break;
						}
					}
					continue;
				}

				if (PlaybackEntitySpace.IsVanillaDecoration(eid))
				{
					decoSoA?.ApplyChannel(PlaybackEntitySpace.ToDecoIndex(eid), ch, v);
					continue;
				}

				if (!PlaybackEntitySpace.IsFloor(eid))
					continue;

				int fIdx = (int)eid;
				if ((uint)fIdx >= (uint)floorCount) continue;
				floorSoA?.ApplyChannel(fIdx, ch, v);
				virtualFloors?.ApplyChannel(fIdx, ch, v);
			}

			if (depthDirty)
				VirtualDecoRenderer.MarkStructuralDirty();

			if (floorSoA != null && floors != null && floorSoA.DirtyCount > 0)
			{
				var fDirty = floorSoA.DirtyIndices;
				int fDirtyCount = floorSoA.DirtyCount;
				for (int d = 0; d < fDirtyCount; d++)
				{
					int fIdx = fDirty[d];
					if ((uint)fIdx >= (uint)floorCount) continue;
					var floor = floors[fIdx];
					if (floor == null) continue;

					if (_floorCullingActive
						&& Math.Abs(fIdx - currSeq) > FloorSyncWindow
						&& (_floorRendererVisible == null || !_floorRendererVisible[fIdx]))
					{
						if (_floorDeferredDirty != null)
							_floorDeferredDirty[fIdx] = true;
						continue;
					}

					FlushSingleFloor(floor, ref floorSoA.States[fIdx]);
					if (_floorDeferredDirty != null)
						_floorDeferredDirty[fIdx] = false;
				}
				floorSoA.ClearDirtyList(resetFlags: false);
			}

			if (decoSoA == null || decoSoA.DirtyCount == 0) return;
			var dirtyList = decoSoA.DirtyIndices;
			int dirtyCount = decoSoA.DirtyCount;
			for (int d = 0; d < dirtyCount; d++)
			{
				int dIdx = dirtyList[d];
				ref var s = ref decoSoA.States[dIdx];
				if (!_decoPool.TryGet(PlaybackEntitySpace.DecoId(dIdx), out var dec) || dec == null)
					continue;

				byte flags = s.DirtyFlags;
				if ((flags & (DecoState.DirtyPos | DecoState.DirtyPivot)) != 0)
					dec.SetPosition(new Vector2(s.PosX, s.PosY), new Vector2(s.PivotX, s.PivotY));
				if ((flags & DecoState.DirtyRot) != 0)
					dec.SetRotation(s.RotZ);
				if ((flags & DecoState.DirtyScale) != 0)
					dec.SetScale(new Vector2(s.ScaleX, s.ScaleY));
				if ((flags & DecoState.DirtyColor) != 0)
					dec.SetColor(new Color(s.ColorR, s.ColorG, s.ColorB, s.ColorA));
				if ((flags & DecoState.DirtyOpacity) != 0)
					dec.SetOpacity(s.Opacity);
				if ((flags & DecoState.DirtyDepth) != 0)
					dec.SetDepth(s.Depth);
				if ((flags & DecoState.DirtyVisible) != 0)
					dec.SetVisible(s.Visible != 0 && !dec.forceHide);
			}
			decoSoA.ClearDirtyList();
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
		public static class SessionBeginPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				PlaybackSessionManager.BeginSession(IsDesiredEnabled);
			}
		}

		[HarmonyPatch(typeof(scnGame), "LoadLevel")]
		[HarmonyPriority(Priority.First)]
		public static class LoadLevelSessionPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				_preScanArmed = false;
				_vanillaRequiredTags.Clear();
				ClearVirtualState();
				PlaybackSessionManager.BeginSession(IsDesiredEnabled);
				ReleaseHeldPatchesIfDisabled();
			}
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects))]
		[HarmonyPriority(Priority.First)]
		public static class PreScanDecorationsPatch
		{
			[HarmonyPrefix]
			public static void Prefix(scnGame __instance, bool reloadDecorations)
			{
				if (!reloadDecorations) return;
				if (!PlaybackSessionManager.Guard.IsSessionActive)
					PlaybackSessionManager.BeginSession(IsDesiredEnabled);
				if (!IsVirtualizationAllowed)
				{
					_vanillaRequiredTags.Clear();
					_preScanArmed = false;
					return;
				}
				PreScanEventsForVanillaTags(__instance);
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations))]
		public static class VirtualClearDecorationsPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				ClearVirtualState();
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration))]
		public static class VirtualCreateDecorationPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecorationManager __instance, LevelEvent levelEvent, ref bool spritesLoaded)
			{
				if (!IsVirtualizationAllowed || _isHydrating || !_preScanArmed || __instance == null)
					return true;

				if (TryVirtualizeDecoration(__instance, levelEvent))
				{
					spritesLoaded = false;
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations))]
		public static class VirtualResetDecorationsPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (_virtualDecoStore.Count > 0)
				{
					_virtualDecoStore.ResetToInitial(preserveHydrated: true);
					VirtualDecoRenderer.MarkStructuralDirty();
				}
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.GetDecoration), typeof(LevelEvent))]
		public static class VirtualGetDecorationByEventPatch
		{
			[HarmonyPostfix]
			public static void Postfix(LevelEvent source, ref scrDecoration? __result)
			{
				if (__result != null || source == null || _virtualDecoStore.Count == 0)
					return;
				if (_virtualDecoStore.TryGetIndexByEvent(source, out int vIdx))
				{
					var mgr = scrDecorationManager.instance;
					if (mgr != null)
						__result = HydrateVirtualDecoration(mgr, vIdx);
				}
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), "LateUpdate")]
		public static class VirtualRenderLateUpdatePatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				TryTickSession();
				if (_virtualDecoStore.Count == 0 || !PlaybackSessionManager.IsSessionEngineActive)
					return;
				VirtualDecoRenderer.RenderFrame(_virtualDecoStore);
			}
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.PrepVfx), new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) })]
		public static class CompileOnPlayPatch
		{
			[HarmonyPrefix]
			[HarmonyPriority(Priority.First)]
			public static void Prefix(out bool __state)
			{
				__state = false;
				if (!PlaybackSessionManager.Guard.IsSessionActive)
					PlaybackSessionManager.BeginSession(IsDesiredEnabled);
				if (!PlaybackSessionManager.IsSessionEngineActive) return;
				RestoreAllFloorRenderers();
				_hasCompiled = false;
				_lastTickFrame = -1;
				_compilePending = true;
				_vfxPreparationDepth++;
				__state = true;
			}

			[HarmonyPostfix]
			public static void Postfix(bool __state)
			{
				// Checkpoint preparation has no initial scrub, so compile here as well.
				if (__state) CompilePendingTimeline();
			}

			[HarmonyFinalizer]
			public static void Finalizer(bool __state)
			{
				if (__state && --_vfxPreparationDepth == 0) _compilePending = false;
			}
		}

		// PrepVfx sets manual conditions and decoration origins before its initial
		// scrub. Compile at that boundary so neither is captured too early.
		[HarmonyPatch(typeof(scrVfxPlus), nameof(scrVfxPlus.ScrubToTime))]
		public static class CompileBeforeInitialScrubPatch
		{
			[HarmonyPrefix]
			[HarmonyPriority(Priority.First)]
			public static void Prefix()
			{
				if (_vfxPreparationDepth > 0) CompilePendingTimeline();
			}
		}

		private static void CompilePendingTimeline()
		{
			if (!_compilePending) return;
			_compilePending = false;
			if (PlaybackSessionManager.IsSessionEngineActive)
				CompileFromCurrentScene(ADOBase.customLevel);
		}

		[HarmonyPatch(typeof(ffxPlusBase), nameof(ffxPlusBase.ScrubToTime))]
		public static class SkipCompiledScrubPatch
		{
			[HarmonyPrefix, HarmonyPriority(Priority.First)]
			public static bool Prefix(ffxPlusBase __instance, float t)
			{
				if (!_hasCompiled || !PlaybackSessionManager.IsSessionEngineActive) return true;
				bool compiled = __instance is ffxMoveFloorPlus mt && _compiledFloorEffects.Contains(mt)
					|| __instance is ffxMoveDecorationsPlus md && _compiledDecoEffects.Contains(md);
				if (!compiled) return true;
				// The timeline owns these channels. Vanilla's eventTweens getter can
				// otherwise seek or complete an unrelated manual tween on the target.
				if (t >= __instance.startTime) __instance.triggered = true;
				return false;
			}
		}

		[HarmonyPatch(typeof(ffxMoveFloorPlus), nameof(ffxMoveFloorPlus.StartEffect))]
		public static class SkipCompiledMoveFloorPatch
		{
			[HarmonyPrefix, HarmonyPriority(Priority.First)]
			public static bool Prefix(ffxMoveFloorPlus __instance)
			{
				if (!_hasCompiled || !PlaybackSessionManager.IsSessionEngineActive)
					return true;
				return !_compiledFloorEffects.Contains(__instance);
			}
		}

		[HarmonyPatch(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.StartEffect))]
		public static class SkipCompiledMoveDecoPatch
		{
			[HarmonyPrefix, HarmonyPriority(Priority.First)]
			public static bool Prefix(ffxMoveDecorationsPlus __instance)
			{
				if (!PlaybackSessionManager.IsSessionEngineActive)
					return true;
				if (_hasCompiled && _compiledDecoEffects.Contains(__instance))
					return false;

				if (_virtualDecoStore.Count > 0 && __instance != null && __instance.targetTags != null)
				{
					var mgr = __instance.decManager ?? scrDecorationManager.instance;
					if (mgr != null)
						HydrateTagList(mgr, __instance.targetTags);
				}
				return true;
			}
		}

		private static int _lastTickFrame = -1;

		private static void TryTickSession()
		{
			if (!PlaybackSessionManager.IsSessionEngineActive)
				return;
			var controller = ADOBase.controller;
			if (controller == null) return;
			if (_lastTickFrame == Time.frameCount) return;
			_lastTickFrame = Time.frameCount;

			if (_hasCompiled && !controller.paused)
			{
				var engine = PlaybackSessionManager.ActiveEngine;
				var conductor = scrConductor.instance;
				if (engine != null && conductor != null)
				{
					int dirty = engine.Tick(conductor.songposition_minusi);
					if (dirty > 0)
						ApplyDeltas(engine, dirty);
				}
			}

			if (ADOBase.isEditingLevel)
			{
				if (_floorRendererVisible != null)
					RestoreAllFloorRenderers();
			}
			else if (_hasCompiled && !controller.paused && (_floorCullingActive || _floorDeferredDirty != null))
				UpdateFloorCullingAndDeferredSync(controller.currentSeqID);
		}

		[HarmonyPatch(typeof(scrController), "Update")]
		public static class TickPlaybackPatch
		{
			[HarmonyPostfix]
			public static void Postfix(scrController __instance)
			{
				TryTickSession();
			}
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ResetScene))]
		public static class ResetPlaybackPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (!PlaybackSessionManager.IsSessionEngineActive)
					return;

				RestoreAllFloorRenderers();
				if (_virtualDecoStore.Count > 0)
				{
					_virtualDecoStore.ResetToInitial(preserveHydrated: true);
					VirtualDecoRenderer.MarkStructuralDirty();
				}

				if (!_hasCompiled) return;
				var engine = PlaybackSessionManager.ActiveEngine;
				if (engine == null) return;
				engine.Reset();
				int dirty = engine.Scrub(0.0);
				if (dirty > 0)
					ApplyDeltas(engine, dirty);
			}
		}

		[HarmonyPatch(typeof(scnGame), "OnDestroy")]
		public static class SessionEndPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				RestoreAllFloorRenderers();
				_compiledFloorEffects.Clear();
				_compiledDecoEffects.Clear();
				_vanillaRequiredTags.Clear();
				_decoPool.Clear();
				ClearVirtualState();
				_decoSoA = null;
				_floorSoA = null;
				_virtualFloors = null;
				_animatedFloors = null;
				_floorRendererVisible = null;
				_floorRendererMask = null;
				_floorDeferredDirty = null;
				_floorVisibleList.Clear();
				_floorVisibleScratch.Clear();
				_animatedFloorList.Clear();
				_pinnedFloorList.Clear();
				_pinnedFloorSet.Clear();
				_floorSpatialGrid.ReleaseQueryBuffer();
				_floorCullingActive = false;
				_hasCompiled = false;
				_preScanArmed = false;
				_floors = null;
				PlaybackSessionManager.EndSession();
				ReleaseHeldPatchesIfDisabled();
			}
		}

		private static AccessTools.FieldRef<scnEditor, GameObject[]>? _foundObjectsRef;
		private static int _lastVirtualPickFrame = -1;

		private static int GetObjectSortScore(GameObject go)
		{
			var r = go.GetComponentInParent<Renderer>();
			if (r == null) r = go.GetComponentInChildren<Renderer>();
			if (r != null) return r.sortingOrder;
			var c = go.GetComponentInParent<Canvas>();
			if (c == null) c = go.GetComponentInChildren<Canvas>();
			return c != null ? c.sortingOrder : go.layer;
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.GetDecoration), new[] { typeof(int) })]
		public static class VirtualGetDecorationByIndexPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(int index, ref scrDecoration? __result)
			{
				if (_virtualDecoStore.Count == 0) return true;
				var list = ADOBase.customLevel != null ? ADOBase.customLevel.decorations : null;
				if (list == null) return true;
				int activeIndex = 0;
				for (int i = 0; i < list.Count; i++)
				{
					var d = list[i];
					if (d == null || !d.active) continue;
					if (activeIndex == index)
					{
						__result = scrDecorationManager.GetDecoration(d);
						return false;
					}
					activeIndex++;
				}
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.GetDecorationIndex))]
		public static class VirtualGetDecorationIndexPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(LevelEvent dec, ref int __result)
			{
				if (_virtualDecoStore.Count == 0 || dec == null) return true;
				var list = ADOBase.customLevel != null ? ADOBase.customLevel.decorations : null;
				if (list == null) return true;
				int activeIndex = 0;
				for (int i = 0; i < list.Count; i++)
				{
					var d = list[i];
					if (d == null || !d.active) continue;
					if (ReferenceEquals(d, dec))
					{
						__result = activeIndex;
						return false;
					}
					activeIndex++;
				}
				__result = -1;
				return false;
			}
		}

		[HarmonyPatch(typeof(scnEditor), "UpdateEventVisibility")]
		public static class VirtualUpdateEventVisibilityPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(LevelEvent e)
			{
				if (e == null || _virtualDecoStore.Count == 0) return true;
				if (!_virtualDecoStore.TryGetIndexByEvent(e, out int vIdx) || (uint)vIdx >= (uint)_virtualDecoStore.Count)
					return true;
				ref var s = ref _virtualDecoStore.States[vIdx];
				if (s.Hydrated != 0 && _decoPool.TryGet(PlaybackEntitySpace.VirtualDecoId(vIdx), out var hDec) && hDec != null)
				{
					hDec.SetVisible(e.visible && !hDec.forceHide);
					s.Visible = (byte)(e.visible ? 1 : 0);
					return false;
				}
				s.Visible = (byte)(e.visible ? 1 : 0);
				VirtualDecoRenderer.MarkStructuralDirty();
				return false;
			}
		}

		[HarmonyPatch(typeof(scnEditor), "ObjectsAtMouse")]
		public static class VirtualObjectsAtMousePatch
		{
			[HarmonyPostfix]
			public static void Postfix(scnEditor __instance, ref GameObject[] __result)
			{
				if (_virtualDecoStore.Count == 0 || !ADOBase.isLevelEditor || !ADOBase.isEditingLevel)
					return;
				if (_lastVirtualPickFrame == Time.frameCount)
				{
					__result = _foundObjectsRef != null ? _foundObjectsRef(__instance) : __result;
					return;
				}
				var cam = scrCamera.instance != null ? scrCamera.instance.camobj : null;
				if (cam == null) return;
				Vector3 mouse = Input.mousePosition;
				Vector3 world3 = cam.ScreenToWorldPoint(mouse);
				if (!VirtualDecoRenderer.TryPick(_virtualDecoStore, new Vector2(world3.x, world3.y), out int vIdx))
					return;
				_lastVirtualPickFrame = Time.frameCount;
				var dec = HydrateVirtualDecoration(scrDecorationManager.instance, vIdx);
				var go = dec != null ? dec.gameObject : null;
				if (go == null) return;
				var list = new List<GameObject>();
				if (__result != null)
				{
					for (int i = 0; i < __result.Length; i++)
						if (__result[i] != null) list.Add(__result[i]);
				}
				if (!list.Contains(go)) list.Add(go);
				list.Sort((a, b) => GetObjectSortScore(b).CompareTo(GetObjectSortScore(a)));
				var merged = list.ToArray();
				try
				{
					_foundObjectsRef ??= AccessTools.FieldRefAccess<scnEditor, GameObject[]>("foundObjects");
					_foundObjectsRef(__instance) = merged;
				}
				catch { }
				__result = merged;
			}
		}
	}
}
