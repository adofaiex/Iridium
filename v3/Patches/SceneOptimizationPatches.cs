using Iridium.Config;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ADOFAI.Editor.Actions;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using ADOFAI;

namespace Iridium.Patches
{
	public static class SceneOptimizationPatches
	{
		#region Shared Caches

		private static readonly ConditionalWeakTable<scrFloor, FloorMesh> _floorMeshCache = new();

		// Reused lists, to avoid per-frame GC
		private static readonly List<Collider2D> _reusableColliderList = new(100);
		private static readonly List<GameObject> _reusableGameObjectList = new(100);
		private static readonly List<ffxPlusBase> _reusableEffectList = new(50);

		#endregion

		#region scnGame Optimizations

		/// <summary>只在相机参数变化时缩放覆盖层；始终保留原版 scnGame.Update。</summary>
		[IriPatch(Path = "optimizer/scene", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,optimizeScnGameUpdate")]
		[HarmonyPatch(typeof(scnGame), "Update")]
		public static class ScnGameUpdateOptimizationPatch
		{
			private static float _lastOrthoSize;
			private static float _lastAspect;
			private static Vector2 _cachedScreenSize;
			private static AccessTools.FieldRef<scnGame, int>? _startFrameAccessor;
			private static AccessTools.FieldRef<scnGame, Camera>? _cameraAccessor;
			private static AccessTools.FieldRef<scnGame, GameObject>? _flashAccessor;
			private static bool _initialized;

			private static void Initialize()
			{
				try
				{
					_startFrameAccessor = AccessTools.FieldRefAccess<scnGame, int>("startFrame");
					_cameraAccessor = AccessTools.FieldRefAccess<scnGame, Camera>("camera");
					_flashAccessor = AccessTools.FieldRefAccess<scnGame, GameObject>("flash");
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[SceneOptimization] Failed to create accessors: {e}");
				}
				_initialized = true;
			}

			[HarmonyPrefix]
			public static bool Prefix(scnGame __instance)
			{
				if (!Main.Settings.optimizer.optimizeScnGameUpdate) return true;

				if (!_initialized) Initialize();
				if (_startFrameAccessor == null || _cameraAccessor == null || _flashAccessor == null)
					return true;

				int startFrame = _startFrameAccessor(__instance);

				// 第3帧必须执行
				if ((GCS.customLevelPaths != null || ADOBase.isInternalLevel) &&
					!ADOBase.isLevelEditor &&
					Time.frameCount - startFrame == 3)
					return true;

				Camera cam = _cameraAccessor(__instance);
				if (cam == null) return true;

				float orthoSize = cam.orthographicSize;
				float aspect = cam.aspect;

				// 相机参数没变化，跳过更新
				if (Mathf.Approximately(orthoSize, _lastOrthoSize) &&
					Mathf.Approximately(aspect, _lastAspect))
				{
					return true;
				}

				_lastOrthoSize = orthoSize;
				_lastAspect = aspect;

				float height = 2f * orthoSize;
				float width = height * aspect;
				_cachedScreenSize = new Vector2(width, height);

				var camInstance = scrCamera.instance;
				if (camInstance != null)
				{
					camInstance.flashPlusRendererBg.transform.ScaleXY(_cachedScreenSize.x, _cachedScreenSize.y);
					camInstance.flashPlusRendererFg.transform.ScaleXY(_cachedScreenSize.x, _cachedScreenSize.y);
					if (camInstance.flashEndscreen != null)
						camInstance.flashEndscreen.transform.ScaleXY(_cachedScreenSize.x, _cachedScreenSize.y);
				}

				GameObject flash = _flashAccessor(__instance);
				if (flash != null)
				{
					flash.transform.ScaleXY(_cachedScreenSize.x, _cachedScreenSize.y);
				}

				return true;
			}
		}

		#endregion

		#region scnEditor Optimizations

		/// <summary>重用 List 避免 GC。</summary>
		[IriPatch(Path = "optimizer/scene", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,optimizeEditorMouseDetection")]
		[HarmonyPatch(typeof(scnEditor), "ObjectsAtMouse")]
		public static class ObjectsAtMouseOptimizationPatch
		{
			private static int _lastFrameUpdated = -1;
			private static GameObject[] _cachedResult = Array.Empty<GameObject>();

			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance, ref GameObject[] __result)
			{
				if (!Main.Settings.optimizer.optimizeEditorMouseDetection) return true;

				try
				{
					// 同一帧内重复调用直接返回缓存
					if (Time.frameCount == _lastFrameUpdated)
					{
						__result = _cachedResult;
						return false;
					}

					_reusableColliderList.Clear();
					_reusableGameObjectList.Clear();

					Vector2 mousePos = __instance.camera.ScreenToWorldPoint(Input.mousePosition);
					float magnitude = __instance.camera.orthographicSize * 2f;

					var floors = __instance.floors;
					if (floors == null)
					{
						__result = Array.Empty<GameObject>();
						_cachedResult = __result;
						return false;
					}

					foreach (var floor in floors)
					{
						if (floor == null) continue;

						Vector2 floorPos = floor.transform.position;
						if (Vector2.Distance(floorPos, mousePos) > magnitude) continue;

						if (!_floorMeshCache.TryGetValue(floor, out var floorMesh))
						{
							floorMesh = floor.GetComponent<FloorMesh>();
							if (floorMesh != null)
								_floorMeshCache.Add(floor, floorMesh);
						}

						if (floorMesh != null)
						{
							floorMesh.GenerateCollider();
							if (floorMesh.polygonCollider != null)
							{
								floorMesh.polygonCollider.enabled = true;
								_reusableColliderList.Add(floorMesh.polygonCollider);
							}
						}

						if (floor.TryGetComponent<FloorSpriteRenderer>(out _))
						{
							var parent = floor.GenerateCollider();
							parent.name = "Parent";
							var collider = parent.GetComponent<Collider2D>();
							if (collider != null) _reusableColliderList.Add(collider);
							_reusableGameObjectList.Add(parent);
						}
					}

					var foregroundMask = (LayerMask)AccessTools.Field(typeof(scnEditor), "foregroundMask").GetValue(__instance);
					var floorLayerMask = (LayerMask)AccessTools.Field(typeof(scnEditor), "floorLayerMask").GetValue(__instance);
					var first = Physics2D.RaycastAll(mousePos, Vector2.zero, 0f, foregroundMask);
					var second = Physics2D.RaycastAll(mousePos, Vector2.zero, 0f, floorLayerMask);
					var hits = new RaycastHit2D[first.Length + second.Length];
					first.CopyTo(hits, 0);
					second.CopyTo(hits, first.Length);
					var resultList = new List<GameObject>(hits.Length);

					foreach (var hit in hits)
					{
						var collider = hit.collider;
						if (collider == null) continue;
						var parent = collider.transform.parent;
						resultList.Add(collider.name == "Parent" && parent != null
							? parent.gameObject : collider.gameObject);
					}
					resultList.Sort((x, y) =>
					{
						var xr = x.GetComponentInParent<Renderer>();
						var yr = y.GetComponentInParent<Renderer>();
						var xc = x.GetComponentInParent<Canvas>();
						var yc = y.GetComponentInParent<Canvas>();
						int xs = xr != null ? xr.sortingOrder : xc != null ? xc.sortingOrder : x.layer;
						int ys = yr != null ? yr.sortingOrder : yc != null ? yc.sortingOrder : y.layer;
						return ys.CompareTo(xs);
					});
					// Match original: null (not empty) on no hit so the caller can deselect
					__result = resultList.Count > 0 ? resultList.ToArray() : null!;
					_cachedResult = __result;
					_lastFrameUpdated = Time.frameCount;

					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[SceneOptimization] ObjectsAtMouse failed: {e}");
					return true;
				}
				finally
				{
					foreach (var collider in _reusableColliderList)
						if (collider != null) collider.enabled = false;
					foreach (var parent in _reusableGameObjectList)
						if (parent != null) UnityEngine.Object.DestroyImmediate(parent);
				}
			}
		}

		/// <summary>销毁事件指示器：只调一次 FindGameObjectsWithTag。</summary>
		[IriPatch(Path = "optimizer/scene", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer,optimizeEditorEventIndicators")]
		[HarmonyPatch(typeof(scnEditor), "DestroyEventIndicators")]
		public static class DestroyEventIndicatorsPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance)
			{
				if (!Main.Settings.optimizer.optimizeEditorEventIndicators) return true;

				try
				{
					// 禁用 EventCircle
					if (__instance.EventCircle != null)
						__instance.EventCircle.gameObject.SetActive(false);

					var indicators = GameObject.FindGameObjectsWithTag("EventIndicator");
					foreach (var indicator in indicators)
					{
						if (indicator != null)
							UnityEngine.Object.Destroy(indicator);
					}

					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[SceneOptimization] DestroyEventIndicators failed: {e}");
					return true;
				}
			}
		}

		/// <summary>只调 DrawFloorNums() 刷新编号标签可见性，不重建整个路径。</summary>
		[IriPatch(Path = "optimizer/scene", Pre = typeof(OptimizerSettings), Condition = "enableOptimizer")]
		[HarmonyPatch(typeof(ToggleFloorNumsEditorAction), nameof(ToggleFloorNumsEditorAction.Execute))]
		public static class ToggleFloorNumsActionPatch
		{
			private static Action<scnEditor>? _drawFloorNums;

			[HarmonyPrefix]
			public static bool Prefix(ToggleFloorNumsEditorAction __instance, scnEditor editor)
			{
				if (!Main.Settings.optimizer.enableOptimizer) return true;

				int num = editor.SelectionIsSingle() ? editor.selectedFloors[0].seqID : -1;
				editor.showFloorNums = !editor.showFloorNums;

				// Skip RemakePath(), just refresh floor number labels
				_drawFloorNums ??= FastDelegate.Open<Action<scnEditor>>(
					AccessTools.Method(typeof(scnEditor), "DrawFloorNums"), null);
				_drawFloorNums?.Invoke(editor);

				if (num != -1)
					editor.SelectFloor(editor.floors[num], false);

				return false;
			}
		}

		#endregion

		#region Utility Methods

		public static FloorMesh? GetCachedFloorMesh(scrFloor floor)
		{
			if (floor == null) return null;

			if (!_floorMeshCache.TryGetValue(floor, out var mesh))
			{
				mesh = floor.GetComponent<FloorMesh>();
				if (mesh != null)
					_floorMeshCache.Add(floor, mesh);
			}

			return mesh;
		}

		public static void ClearAllCaches()
		{
			_reusableColliderList.Clear();
			_reusableGameObjectList.Clear();
			_reusableEffectList.Clear();
			// ConditionalWeakTable 不需要手动清理

			Main.Logger?.Log("[SceneOptimization] All caches cleared");
		}

		#endregion
	}
}
