using System;
using ADOFAI;
using HarmonyLib;
using Iridium.Config;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// Smoother editor camera dragging/zooming on decoration-heavy charts:
	/// while the editor camera is moving, image decorations completely outside the viewport
	/// (and unaffected by parallax) skip their per-frame position/shader update. They are
	/// refreshed immediately on the first frame they become visible again.
	/// </summary>
	public static class EditorCameraDragOptimizationPatch
	{
		private static int _activeFrame = -1;
		private static bool _hasLastCamera;
		private static Vector3 _lastCameraPos;
		private static float _lastOrthoSize;

		private static bool IsActive =>
			Main.Settings != null && Main.Settings.optimizer != null && Main.Settings.optimizer.optimizeEditorCameraDrag;

		private static Camera GetEditorCamera()
		{
			var controller = ADOBase.controller;
			Camera cam = controller != null && controller.camy != null ? controller.camy.camobj : null;
			if (cam == null) cam = Camera.main;
			return cam;
		}

		private static bool ShouldSkip(scrDecoration decoration)
		{
			if (!IsActive) return false;
			if (_activeFrame != Time.frameCount) return false;
			var editor = ADOBase.editor;
			if (editor == null || editor.playMode) return false;
			return IsDecorationOffscreen(decoration);
		}

		private static bool IsDecorationOffscreen(scrDecoration decoration)
		{
			try
			{
				if (!(decoration is scrVisualDecoration visual)) return false;
				var sr = visual.spriteRenderer;
				if (sr == null || sr.sprite == null) return false;

				var parallax = decoration.parallax;
				if (parallax != null)
				{
					// Parallax/clamped decorations follow the camera or screen space, so their
					// world bounds depend on the camera move we are currently skipping.
					if (parallax.clampToScreen) return false;
					if (Mathf.Abs(parallax.multiplier_x) > 0.0001f || Mathf.Abs(parallax.multiplier_y) > 0.0001f) return false;
				}

				var cam = GetEditorCamera();
				if (cam == null) return false;
				float ortho = cam.orthographicSize;
				if (ortho <= 0f) return false;

				Bounds b;
				if (visual.meshRenderer != null && visual.meshRenderer.gameObject.activeInHierarchy)
					b = visual.meshRenderer.bounds;
				else
					b = sr.bounds;

				if (b.size.x <= 0f && b.size.y <= 0f) return false;

				Vector3 cp = cam.transform.position;
				float halfH = ortho;
				float halfW = halfH * cam.aspect;
				float margin = Mathf.Max(2f, ortho * 0.75f);
				return b.max.x < cp.x - halfW - margin
					|| b.min.x > cp.x + halfW + margin
					|| b.max.y < cp.y - halfH - margin
					|| b.min.y > cp.y + halfH + margin;
			}
			catch
			{
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorCameraDrag")]
		[HarmonyPatch(typeof(scrDecorationManager), "LateUpdate")]
		public static class CameraMotionDetectPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (!IsActive) return;
				try
				{
					var cam = GetEditorCamera();
					if (cam == null) return;
					Vector3 pos = cam.transform.position;
					float size = cam.orthographicSize;
					bool moved = !_hasLastCamera || pos != _lastCameraPos || !Mathf.Approximately(size, _lastOrthoSize);
					_hasLastCamera = true;
					_lastCameraPos = pos;
					_lastOrthoSize = size;
					if (moved)
					{
						var editor = ADOBase.editor;
						if (editor != null && !editor.playMode)
							_activeFrame = Time.frameCount;
					}
				}
				catch { }
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorCameraDrag")]
		[HarmonyPatch(typeof(scnEditor), "DragCamera")]
		public static class CameraDragMarkPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (IsActive) _activeFrame = Time.frameCount;
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorCameraDrag")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.UpdatePosition))]
		public static class UpdatePositionSkipPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecoration __instance)
			{
				return !ShouldSkip(__instance);
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorCameraDrag")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.UpdateHitboxState))]
		public static class UpdateHitboxStateSkipPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecoration __instance)
			{
				return !ShouldSkip(__instance);
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorCameraDrag")]
		[HarmonyPatch(typeof(scrVisualDecoration), nameof(scrVisualDecoration.UpdateShader))]
		public static class UpdateShaderSkipPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrVisualDecoration __instance)
			{
				return !ShouldSkip(__instance);
			}
		}
	}
}
