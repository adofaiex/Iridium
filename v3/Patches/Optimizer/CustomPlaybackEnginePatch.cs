using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Iridium.Config;
using Iridium.Core;
using Iridium.Playback;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// ADOKTL-inspired custom playback engine backed by Rust `iridium_core`
	/// (`timeline` + `quad_batch` + `spatial` kernels, with pure C# fallbacks, shared across v2 and v3).
	///
	/// Session-latched: cannot be toggled while a chart is running or during editor playMode.
	/// Capabilities:
	/// - Zero-GameObject virtual decorations: eligible `AddDecoration` events skip `Instantiate`
	///   and live in `VirtualDecoStore`, rendered by `VirtualDecoRenderer` (alpha-trimmed, frustum-culled).
	/// - Auto-hydration escape hatch: if vanilla code or a third-party mod calls `GetDecoration`,
	///   `GetTaggedDecorations`, or fires an uncompiled `ffxMoveDecorationsPlus`, virtual decorations
	///   transparently materialize into real `scrDecoration`s at their live `DecoState`.
	/// - Exact `ffxMoveFloorPlus` / `ffxMoveDecorationsPlus` parity compiled into one flat CSR timeline.
	/// - Windowed floor Transform sync + Rust `SpatialGrid` frustum culling on large charts.
	/// </summary>
	public static class CustomPlaybackEnginePatch
	{
		private const int FloorCullThreshold = 500;
		private const int FloorSyncWindow = 64;
		private const int FloorKeepBehind = 16;

		private static readonly HashSet<ffxMoveFloorPlus> _compiledFloorEffects = new();
		private static readonly HashSet<ffxMoveDecorationsPlus> _compiledDecoEffects = new();
		private static readonly HashSet<string> _vanillaRequiredTags = new(StringComparer.Ordinal);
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
		private static bool _floorCullingActive;
		private static bool _hasCompiled;
		private static bool _isHydrating;
		private static bool _inInternalCompile;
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

		private static bool IsVirtualizationAllowed =>
			PlaybackSessionManager.IsSessionEngineActive
			&& !ADOBase.isEditingLevel
			&& !ADOBase.isOfficialLevel
			&& ADOBase.customLevel != null;

		private static float ManagedEase(int easeId, float elapsed, float duration) =>
			CustomEasingEngine.Evaluate((Ease)easeId, elapsed, duration);

		private static readonly FieldInfo? _cropPivotOffsetUsedField =
			AccessTools.Field(typeof(ffxMoveDecorationsPlus), "cropPivotOffsetUsed");

		private static bool CanCompileDecoEffect(ffxMoveDecorationsPlus md)
		{
			if (!md.enabled) return false;
			if (md.movementTypeUsed && md.movementType != DecPlacementType.LastPosition) return false;
			if (md.parallaxUsed || md.parallaxOffsetUsed) return false;
			if (md.imageFilenameUsed || md.originalSizeUsed) return false;
			if (_cropPivotOffsetUsedField != null && _cropPivotOffsetUsedField.GetValue(md) is bool cpUsed && cpUsed) return false;
			if (md.smoothingUsed || md.maskingTypeUsed || md.maskingTargetUsed) return false;
			if (md.useMaskingDepthUsed || md.maskingFrontDepthUsed || md.maskingBackDepthUsed) return false;
			return true;
		}

		private static bool IsPropertyEnabled(LevelEvent ev, string key)
		{
			return ev.disabled != null && ev.disabled.TryGetValue(key, out bool dis) && !dis;
		}

		private static bool CanCompileDecoLevelEvent(LevelEvent ev)
		{
			if (ev == null) return false;
			if (IsPropertyEnabled(ev, "decorationImage")) return false;
			if (IsPropertyEnabled(ev, "originalSize")) return false;
			if (IsPropertyEnabled(ev, "cropPivotOffset")) return false;
			if (IsPropertyEnabled(ev, "imageSmoothing")) return false;
			if (IsPropertyEnabled(ev, "maskingType")) return false;
			if (IsPropertyEnabled(ev, "maskingTarget")) return false;
			if (IsPropertyEnabled(ev, "useMaskingDepth")) return false;
			if (IsPropertyEnabled(ev, "maskingFrontDepth")) return false;
			if (IsPropertyEnabled(ev, "maskingBackDepth")) return false;
			if (IsPropertyEnabled(ev, "parallax")) return false;
			if (IsPropertyEnabled(ev, "parallaxOffset")) return false;
			if (IsPropertyEnabled(ev, "relativeTo"))
			{
				if (ev.TryGet<DecPlacementType>("relativeTo", out var rel) && rel != DecPlacementType.LastPosition)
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
				if (ev == null || !ev.active) continue;

				if (ev.eventType == LevelEventType.SetFilterAdvanced)
				{
					string? targetTag = ev.GetString("targetTag");
					if (!string.IsNullOrEmpty(targetTag))
					{
						var tags = ParseTags(targetTag);
						for (int t = 0; t < tags.Length; t++)
							_vanillaRequiredTags.Add(tags[t]);
					}
					else if (ev.TryGet<string>("tag", out var tStr) && !string.IsNullOrEmpty(tStr))
					{
						var tags = ParseTags(tStr);
						for (int t = 0; t < tags.Length; t++)
							_vanillaRequiredTags.Add(tags[t]);
					}
				}
				else if (ev.eventType == LevelEventType.MoveDecorations)
				{
					if (!CanCompileDecoLevelEvent(ev))
					{
						ev.TryGet<string>("tag", out var tagStr);
						var tags = ParseTags(tagStr);
						for (int t = 0; t < tags.Length; t++)
							_vanillaRequiredTags.Add(tags[t]);
					}
				}
			}
		}

		private static bool TryVirtualizeDecoration(scrDecorationManager mgr, LevelEvent ev)
		{
			if (ev == null || ev.eventType != LevelEventType.AddDecoration)
				return false;

			ev.TryGet<string>("decorationImage", out var imgName);
			if (ADOBase.IsNotAMikoSkipMandatorySprite(imgName))
				return false;
			if (!string.IsNullOrEmpty(imgName) && imgName!.StartsWith("prefab:", StringComparison.CurrentCultureIgnoreCase))
				return false;

			string comp = "";
			ev.TryGetAndSet("components", ref comp);
			if (!string.IsNullOrEmpty(comp))
				return false;

			if (ev.TryGet<DecorationBlendMode>("blendMode", out var blendMode) && blendMode != DecorationBlendMode.None)
				return false;

			if (ev.TryGet<MaskingType>("maskingType", out var maskingType) && maskingType != MaskingType.None)
				return false;

			if (ev.TryGet<HitboxType>("hitbox", out var hb) && hb != HitboxType.None)
				return false;

			if (ev.TryGet<Vector2>("tile", out var tile) && tile != Vector2.one)
				return false;

			bool stickToFloor = false;
			bool syncFloorDepth = false;
			ev.TryGetAndSet("stickToFloor", ref stickToFloor);
			ev.TryGetAndSet("syncFloorDepth", ref syncFloorDepth);
			if (stickToFloor || syncFloorDepth)
				return false;

			var rel = ev.TryGet<DecPlacementType>("relativeTo", out var relVal) ? relVal : DecPlacementType.Tile;
			byte placement;
			switch (rel)
			{
				case DecPlacementType.Tile: placement = VirtualPlacement.Tile; break;
				case DecPlacementType.Global: placement = VirtualPlacement.Global; break;
				case DecPlacementType.Camera: placement = VirtualPlacement.Camera; break;
				case DecPlacementType.CameraAspect: placement = VirtualPlacement.CameraAspect; break;
				default: return false;
			}

			ev.TryGet<string>("tag", out var rawTag);
			string[] tags = ParseTags(rawTag);
			for (int t = 0; t < tags.Length; t++)
			{
				if (_vanillaRequiredTags.Contains(tags[t]))
					return false;
			}

			// Resolve sprite using the exact same TextureManager path as scrDecoration.Setup.
			Sprite? sprite = null;
			bool hasImg = !string.IsNullOrEmpty(imgName);
			if (hasImg && ADOBase.customLevel != null && mgr.imageHolder != null)
			{
				string levelDir = Path.GetDirectoryName(ADOBase.levelPath) ?? string.Empty;
				string filePath = Path.Combine(levelDir, imgName!);
				mgr.imageHolder.GetOrAddSprite(imgName, filePath, out _);

				if (mgr.imageHolder.customSprites.TryGetValue(imgName!, out var cs))
					sprite = cs != null ? cs.sprite : mgr.notFoundSprite;
				else
					sprite = mgr.defaultSprite;
			}
			else
			{
				sprite = mgr.defaultSprite;
			}

			bool smoothing = ev.TryGet<bool>("imageSmoothing", out var smVal) && smVal;
			int slotId = VirtualDecoRenderer.RegisterSprite(sprite, smoothing);
			if (slotId < 0)
				return false;

			float tileSize = ADOBase.controller != null ? ADOBase.controller.tileSize : 1f;
			Vector2 rawPos = ev.TryGet<Vector2>("position", out var posVal) ? posVal : Vector2.zero;
			Vector2 startPos = rawPos * tileSize;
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
			Vector2 rawPivot = ev.TryGet<Vector2>("pivotOffset", out var pivVal) ? pivVal : Vector2.zero;
			Vector2 pivotOffset = rawPivot * (isCam ? 1f : tileSize);
			// 3.4.0+ cropPivotOffset (cleanly defaults to Vector2.zero on 3.1.0–3.3.1).
			Vector2 cropPivotOffset = ev.TryGet<Vector2>("cropPivotOffset", out var cpVal) ? cpVal / 100f : Vector2.zero;
			float rot = ev.TryGet<float>("rotation", out var rotVal) ? rotVal : 0f;
			Vector2 rawScale = ev.TryGet<Vector2>("scale", out var scaleVal) ? scaleVal : new Vector2(100f, 100f);
			Vector2 scale = rawScale / 100f;
			int depth = ev.TryGet<int>("depth", out var depthVal) ? depthVal : 0;
			Vector2 parallax = ev.TryGet<Vector2>("parallax", out var parVal) ? parVal : Vector2.zero;
			Vector2 parallaxOff = Vector2.zero;
			if (parallax != Vector2.zero && ev.TryGet<Vector2>("parallaxOffset", out var po))
				parallaxOff = po * tileSize;

			bool lockRot = ev.TryGet<bool>("lockRotation", out var lrVal) && lrVal;
			bool lockScale = ev.TryGet<bool>("lockScale", out var lsVal) && lsVal;
			float scaleMult = 1f;
			ev.TryGetAndSet("scaleMultiplier", ref scaleMult);

			Vector2 texScaleMult = Vector2.one;
			if (sprite != null && sprite.texture != null && ev.TryGet<Vector2>("originalSize", out var origSize))
			{
				float tw = sprite.texture.width;
				float th = sprite.texture.height;
				if (tw > 0f && th > 0f && origSize.x > 0f && origSize.y > 0f)
					texScaleMult = new Vector2(origSize.x / tw, origSize.y / th);
			}

			Color color = ev.GetColor("color");
			float opacity = (ev.TryGet<float>("opacity", out var opVal) ? opVal : 100f) / 100f;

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
				TexScaleMultX = texScaleMult.x,
				TexScaleMultY = texScaleMult.y,
				BaseDepth = depth,
				ParentFloorNum = parentFloorNum,
				TextureSlotId = slotId,
				PlacementType = placement,
				BaseVisible = (byte)(ev.visible ? 1 : 0),
				LockRotation = (byte)(lockRot ? 1 : 0),
				LockScale = (byte)(lockScale ? 1 : 0),
				Smoothing = (byte)(smoothing ? 1 : 0)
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
				if (string.IsNullOrEmpty(tag) || !_virtualDecoStore.TryGetTagIndices(tag, out var indices))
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
			VirtualDecoRenderer.Clear();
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
				var f = floors[i];
				if (f != null && f.floorRenderer != null && f.floorRenderer.renderer != null)
					f.floorRenderer.renderer.enabled = true;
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

			// 1. Flush any deferred floor transforms that entered the active gameplay window.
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

			// 2. Rust SpatialGrid frustum culling on large charts.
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

			// Build target visibility cheaply by flipping previously-visible off only if outside window/hits.
			var newVis = new bool[floorCount];
			for (int h = 0; h < clampedHits; h++)
			{
				uint id = _spatialOutBuf[h];
				if (id < (uint)floorCount) newVis[id] = true;
			}
			int keepStart = Math.Max(0, currSeq - FloorKeepBehind);
			int keepEnd = Math.Min(floorCount - 1, currSeq + FloorSyncWindow);
			for (int i = keepStart; i <= keepEnd; i++)
				newVis[i] = true;
			if (_animatedFloors != null)
			{
				for (int i = 0; i < floorCount; i++)
					if (_animatedFloors[i]) newVis[i] = true;
			}

			for (int i = 0; i < floorCount; i++)
			{
				bool want = newVis[i];
				if (want == _floorRendererVisible[i]) continue;
				_floorRendererVisible[i] = want;
				var f = floors[i];
				if (f != null && f.floorRenderer != null && f.floorRenderer.renderer != null)
					f.floorRenderer.renderer.enabled = want;
			}
		}

		private static void CompileFromCurrentScene(scnGame? game)
		{
			_compiledFloorEffects.Clear();
			_compiledDecoEffects.Clear();
			_decoPool.Clear();
			_decoSoA = null;
			_floorSoA = null;
			_virtualFloors = null;
			_animatedFloors = null;
			_floorRendererVisible = null;
			_floorDeferredDirty = null;
			_floorCullingActive = false;
			_hasCompiled = false;
			_floors = null;

			if (!PlaybackSessionManager.IsSessionEngineActive)
				return;
			if (ADOBase.isLevelEditor && Main.Settings.optimizer.optimizeEditorPlayTransition)
				return;

			var lm = ADOBase.lm;
			var floors = lm != null ? lm.listFloors : null;
			if (floors == null || floors.Count == 0)
				return;

			_inInternalCompile = true;
			try
			{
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
					_floorCullingActive = true;
				}

				// Prepare flat DecorationSoA + HydrationPool registration for vanilla decorations.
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
							c = dec.sourceLevelEvent.GetColor("color");
							if (dec.sourceLevelEvent.TryGet<int>("depth", out var dVal))
								depth = dVal;
							visible = dec.sourceLevelEvent.visible;
						}
						decoSoA.States[i] = new DecoState
						{
							PosX = dec.startPos.x,
							PosY = dec.startPos.y,
							PivotX = dec.pivotOffsetVec.x,
							PivotY = dec.pivotOffsetVec.y,
							// RotZ holds `rotAngle` delta (matches scrDecoration.SetRotation).
							RotZ = 0f,
							ScaleX = dec.scaleVec.x,
							ScaleY = dec.scaleVec.y,
							ColorR = c.r,
							ColorG = c.g,
							ColorB = c.b,
							ColorA = c.a,
							Opacity = dec.GetAlpha(),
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
				// Scratch copies for virtual decoration compile-time state tracking.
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

				for (int vi = 0; vi < vDecoCount; vi++)
				{
					ref var m = ref _virtualDecoStore.Metas[vi];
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

				var segs = new List<TimelineSegment>(Math.Min(16384, floorCount * 2 + decoCount + vDecoCount));
				double pitch = scrConductor.instance != null && scrConductor.instance.song != null
					? Math.Max(0.1, scrConductor.instance.song.pitch)
					: 1.0;

				for (int fi = 0; fi < floorCount; fi++)
				{
					var floor = floors[fi];
					if (floor == null) continue;
					var effects = floor.plusEffects;
					if (effects == null || effects.Count == 0) continue;

					double startTime = floor.entryTime;
					for (int ei = 0; ei < effects.Count; ei++)
					{
						var fx = effects[ei];
						if (fx == null || !fx.enabled) continue;

						if (fx is ffxMoveFloorPlus mt)
						{
							int s = mt.start;
							int e = mt.end;
							if (e < s) { int tmp = s; s = e; e = tmp; }
							if (s < 0) s = 0;
							if (e >= floorCount) e = floorCount - 1;
							int step = Math.Max(1, 1 + mt.gapLength);

							bool hasUnsupported = false;
							for (int idx = s; idx <= e; idx += step)
							{
								var tf = floors[idx];
								if (tf != null && tf.freeroamArea != null)
								{
									hasUnsupported = true;
									break;
								}
							}
							if (hasUnsupported) continue;

							float dur = (float)(Math.Max(0.0, mt.duration) / pitch);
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
									// ffxMoveFloorPlus.Decode() already divides opacity by 100f.
									float endVal = mt.targetOpacity;
									segs.Add(new TimelineSegment(eid, TimelineChannel.Opacity, startTime, endTime, dur, curOpacity[idx], endVal, easeId));
									curOpacity[idx] = endVal;
								}
							}

							_compiledFloorEffects.Add(mt);
						}
						else if (fx is ffxMoveDecorationsPlus md && decManager != null && CanCompileDecoEffect(md))
						{
							float dur = (float)(Math.Max(0.0, md.duration) / pitch);
							double endTime = startTime + dur;
							int easeId = (int)md.ease;
							bool isRelative = md.movementType == DecPlacementType.LastPosition;

							Vector2 targetScale = !float.IsNaN(md.targetScale)
								? new Vector2(md.targetScale, md.targetScale)
								: md.targetScaleV2;

							bool anyTarget = false;

							// A. Compile against vanilla decorations.
							if (decoSoA != null && decoIndexMap != null)
							{
								var targets = decManager.GetTaggedDecorations(md.targetTags);
								if (targets != null)
								{
									foreach (var dec in targets)
									{
										if (dec == null || !decoIndexMap.TryGetValue(dec, out int dIdx))
											continue;
										anyTarget = true;

										uint eid = PlaybackEntitySpace.DecoId(dIdx);
										ref var ds = ref decoSoA.States[dIdx];
										float posBaseX = isRelative ? ds.PosX : dec.startPos.x;
										float posBaseY = isRelative ? ds.PosY : dec.startPos.y;

										// ffxMoveDecorationsPlus.Decode() already multiplies targetPos/targetPivot by tileSize
										// and already divides targetScaleV2/targetOpacity by 100f; targetRot is rotAngle directly.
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

							// B. Compile against GameObject-free virtual decorations.
							if (vDecoCount > 0 && md.targetTags != null && md.targetTags.Count > 0)
							{
								HashSet<int>? seen = md.targetTags.Count > 1 ? new HashSet<int>() : null;
								for (int tgi = 0; tgi < md.targetTags.Count; tgi++)
								{
									string tag = md.targetTags[tgi];
									if (string.IsNullOrEmpty(tag) || !_virtualDecoStore.TryGetTagIndices(tag, out var vIndices))
										continue;
									for (int li = 0; li < vIndices.Count; li++)
									{
										int vIdx = vIndices[li];
										if (seen != null && !seen.Add(vIdx))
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

				_floors = floors;
				_floorSoA = floorSoA;
				_virtualFloors = virtualFloors;
				_decoSoA = decoSoA;
				_animatedFloors = animatedFloors;
				_floorDeferredDirty = deferredDirty;

				if (segs.Count > 0)
				{
					var eng = PlaybackSessionManager.InstallTimeline(PlaybackSessionManager.ToArray(segs), managedEaseEval: ManagedEase);
					_hasCompiled = true;
					Main.Logger?.Log($"[PlaybackEngine] Compiled floors={floorCount} (pages={virtualFloors.PageCount}, culling={_floorCullingActive}), floorFx={_compiledFloorEffects.Count}, decoFx={_compiledDecoEffects.Count}, vanillaDecos={decoCount}, virtualDecos={vDecoCount}, segs={segs.Count}, backend={(eng.UsingNative ? "rust" : "managed")}");
				}
				else if (vDecoCount > 0 || _floorCullingActive)
				{
					Main.Logger?.Log($"[PlaybackEngine] Active without timeline segs: floors={floorCount} (culling={_floorCullingActive}), virtualDecos={vDecoCount}");
				}
			}
			finally
			{
				_inInternalCompile = false;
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

					// If this virtual decoration was hydrated on demand, keep the live scrDecoration synced.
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

					// Defer Transform writes for far off-screen non-visible floors when culling is active.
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
				// Reset only the list cursor while preserving DirtyFlags on deferred floors.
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
		public static class SessionBeginPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				PlaybackSessionManager.BeginSession(IsDesiredEnabled);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects))]
		[HarmonyPriority(Priority.High)]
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations))]
		public static class VirtualClearDecorationsPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				ClearVirtualState();
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.FinishUpdateDecorations))]
		public static class VirtualFinishDecorationsPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (_virtualDecoStore.Count > 0)
					VirtualDecoRenderer.MarkStructuralDirty();
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch]
		public static class VirtualGetTaggedDecorationsPatch
		{
			// The generic overload makes AccessTools.Method ambiguous; pick the non-generic one.
			[HarmonyTargetMethod]
			public static MethodBase ResolveTarget()
			{
				foreach (var method in typeof(scrDecorationManager).GetMethods(BindingFlags.Public | BindingFlags.Instance))
				{
					if (method.Name != "GetTaggedDecorations" || method.IsGenericMethod) continue;
					var parameters = method.GetParameters();
					if (parameters.Length == 1 && parameters[0].ParameterType == typeof(IEnumerable<string>))
						return method;
				}
				return null!;
			}

			[HarmonyPrefix]
			public static void Prefix(scrDecorationManager __instance, IEnumerable<string> tags)
			{
				if (_inInternalCompile || _isHydrating || _virtualDecoStore.Count == 0)
					return;
				HydrateTagList(__instance, tags);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scrDecorationManager), "LateUpdate")]
		public static class VirtualRenderLateUpdatePatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (_virtualDecoStore.Count == 0 || !PlaybackSessionManager.IsSessionEngineActive || ADOBase.isEditingLevel)
					return;
				VirtualDecoRenderer.RenderFrame(_virtualDecoStore);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.Play))]
		public static class CompileOnPlayPatch
		{
			[HarmonyPostfix]
			public static void Postfix(scnGame __instance)
			{
				if (!PlaybackSessionManager.Guard.IsSessionActive)
					PlaybackSessionManager.BeginSession(IsDesiredEnabled);
				if (PlaybackSessionManager.IsSessionEngineActive)
					CompileFromCurrentScene(__instance);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(ffxMoveFloorPlus), nameof(ffxMoveFloorPlus.StartEffect))]
		public static class SkipCompiledMoveFloorPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(ffxMoveFloorPlus __instance)
			{
				if (!_hasCompiled || !PlaybackSessionManager.IsSessionEngineActive)
					return true;
				return !_compiledFloorEffects.Contains(__instance);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.StartEffect))]
		public static class SkipCompiledMoveDecoPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(ffxMoveDecorationsPlus __instance)
			{
				if (!PlaybackSessionManager.IsSessionEngineActive)
					return true;
				if (_hasCompiled && _compiledDecoEffects.Contains(__instance))
					return false;

				// Uncompiled effect firing at runtime: auto-hydrate targeted virtual decorations.
				if (_virtualDecoStore.Count > 0 && __instance != null && __instance.targetTags != null)
				{
					var mgr = __instance.decManager ?? scrDecorationManager.instance;
					if (mgr != null)
						HydrateTagList(mgr, __instance.targetTags);
				}
				return true;
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
		[HarmonyPatch(typeof(scrController), "Update")]
		public static class TickPlaybackPatch
		{
			[HarmonyPostfix]
			public static void Postfix(scrController __instance)
			{
				if (!PlaybackSessionManager.IsSessionEngineActive || __instance == null)
					return;

				if (_hasCompiled && !__instance.paused)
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

				if (_floorCullingActive || _floorDeferredDirty != null)
					UpdateFloorCullingAndDeferredSync(__instance.currentSeqID);
			}
		}

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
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

		[IriPatch(Path = "optimizer/customPlayback", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,enableCustomPlaybackEngine")]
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
				_floorDeferredDirty = null;
				_floorCullingActive = false;
				_hasCompiled = false;
				_preScanArmed = false;
				_floors = null;
				PlaybackSessionManager.EndSession();
			}
		}
	}
}
