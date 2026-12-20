using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using Iridium.Config;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// Speeds up clicking tiles to select them and open the InspectorPanel:
	/// - persistent floorID -> events index shared by ShowTabsForFloor / GetFloorEvents /
	///   ShowEventIndicators / ShowPanelOfEvent (invalidated on edits);
	/// - tracks spawned event indicators instead of a scene-wide FindGameObjectsWithTag;
	/// - defers the O(N^2) per-property ToggleOthersEnabled loop in PropertiesPanel.SetProperties
	///   into a single pass after all property values are applied.
	/// </summary>
	public static class EditorSelectionOptimizationPatch
	{
		private static readonly Dictionary<int, List<LevelEvent>> _byFloor = new();
		private static readonly List<GameObject> _trackedIndicators = new();
		private static readonly LevelEventType[] _allEventTypes = (LevelEventType[])Enum.GetValues(typeof(LevelEventType));
		private static bool _dirty = true;
		private static bool _initialTagScanDone;
		private static scnEditor _indexEditor;
		private static int _indexCount = -1;

		private static int _setPropertiesDepth;
		private static PropertyControl _pendingToggleControl;

		private static bool IsActive =>
			Main.Settings != null && Main.Settings.optimizer != null && Main.Settings.optimizer.optimizeEditorSelection;

		public static void MarkDirty()
		{
			_dirty = true;
		}

		public static void OnSettingChanged()
		{
			_dirty = true;
			_initialTagScanDone = false;
			_setPropertiesDepth = 0;
			_pendingToggleControl = null;
		}

		private static void EnsureIndex(scnEditor editor)
		{
			var events = editor != null ? editor.events : null;
			int count = events != null ? events.Count : -1;
			if (!_dirty && ReferenceEquals(_indexEditor, editor) && _indexCount == count)
				return;

			_dirty = false;
			_indexEditor = editor;
			_indexCount = count;
			_byFloor.Clear();
			if (events == null) return;

			for (int i = 0; i < events.Count; i++)
			{
				var e = events[i];
				if (e == null) continue;
				if (!_byFloor.TryGetValue(e.floor, out var list))
					_byFloor[e.floor] = list = new List<LevelEvent>();
				list.Add(e); // keep original event array order (ShowTabsForFloor depends on it)
			}
		}

		private static void DestroyTrackedIndicators(scnEditor editor)
		{
			if (!_initialTagScanDone)
			{
				_initialTagScanDone = true;
				try
				{
					var leftovers = GameObject.FindGameObjectsWithTag("EventIndicator");
					for (int i = 0; i < leftovers.Length; i++)
						UnityEngine.Object.Destroy(leftovers[i]);
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[EditorSelection] tag scan failed: {e.Message}");
				}
			}

			for (int i = 0; i < _trackedIndicators.Count; i++)
			{
				var go = _trackedIndicators[i];
				if (go != null) UnityEngine.Object.Destroy(go);
			}
			_trackedIndicators.Clear();

			if (editor != null && editor.EventCircle != null)
				editor.EventCircle.gameObject.SetActive(false);
		}

		// ShowTabsForFloor replica helpers -------------------------------------------------

		private static readonly Action<InspectorPanel, string, bool> _modifyMessageText =
			FastDelegate.Open<Action<InspectorPanel, string, bool>>(
				AccessTools.Method(typeof(InspectorPanel), "ModifyMessageText",
					new[] { typeof(string), typeof(bool) }));
		private static readonly Action<InspectorPanel, string, float, bool> _modifyMessageTextY =
			FastDelegate.Open<Action<InspectorPanel, string, float, bool>>(
				AccessTools.Method(typeof(InspectorPanel), "ModifyMessageText",
					new[] { typeof(string), typeof(float), typeof(bool) }));

		private static FieldInfo _cacheSelectedField;

		private static LevelEventType GetCacheSelected()
		{
			_cacheSelectedField ??= AccessTools.Field(typeof(InspectorPanel), "cacheSelectedEventType");
			return (LevelEventType)_cacheSelectedField.GetValue(null);
		}

		#region Tile selection / InspectorPanel

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.GetFloorEvents))]
		public static class GetFloorEventsIndexPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance, int floorID, LevelEventType eventType, ref List<LevelEvent> __result)
			{
				if (!IsActive) return true;
				if (eventType.IsSetting()) return true;

				try
				{
					EnsureIndex(__instance);
					var result = new List<LevelEvent>();
					if (_byFloor.TryGetValue(floorID, out var bucket))
					{
						for (int i = 0; i < bucket.Count; i++)
							if (bucket[i].eventType == eventType)
								result.Add(bucket[i]);
					}
					__result = result;
					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[EditorSelection] GetFloorEvents failed: {e.Message}");
					return true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(InspectorPanel), nameof(InspectorPanel.ShowTabsForFloor))]
		public static class ShowTabsForFloorPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(InspectorPanel __instance, int floorID)
			{
				if (!IsActive) return true;

				try
				{
					EnsureIndex(ADOBase.editor);
					if (!_byFloor.TryGetValue(floorID, out var floorEvents))
						floorEvents = null;

					var list = new List<LevelEventType>();
					if (floorEvents != null)
						for (int i = 0; i < floorEvents.Count; i++)
							list.Add(floorEvents[i].eventType);

					__instance.titleCanvas.SetActive(list.Count > 0);
					_modifyMessageText(__instance, "", false);
					if (list.Count == 0)
					{
						__instance.ShowPanel(LevelEventType.None);
						_modifyMessageTextY(__instance, RDString.Get("editor.dialog.noEventsOnTile"), 0f, true);
						ADOBase.editor.DeselectAllDecorations();
					}
					else
					{
						LevelEventType levelEventType = LevelEventType.None;
						bool found = false;
						LevelEventType cached = GetCacheSelected();
						foreach (var t in list)
						{
							if (t == cached)
							{
								levelEventType = t;
								found = true;
								break;
							}
						}
						if (!found)
						{
							foreach (LevelEventType v in _allEventTypes)
							{
								foreach (var t in list)
								{
									if (t == v)
									{
										levelEventType = t;
										break;
									}
								}
								if (levelEventType != LevelEventType.None)
									break;
							}
						}
						__instance.selectedEventType = LevelEventType.None;
						if (levelEventType != LevelEventType.AddDecoration && levelEventType != LevelEventType.AddText)
						{
							ADOBase.editor.DeselectAllDecorations();
						}
						__instance.ShowPanel(levelEventType);
						__instance.ShowInspector(show: true);
					}

					var names = new List<string>();
					foreach (var t in list)
					{
						string name = t.ToString();
						if (!names.Contains(name))
							names.Add(name);
					}
					int count = names.Count;
					float height = __instance.tabs.rect.height;
					float spacing = 68f;
					if ((float)count * 68f >= height)
					{
						float adjust = (height - 68f * (float)count) / (float)(count * count);
						spacing = height / (float)count + adjust;
					}
					int shown = -1;
					foreach (Transform tab in __instance.tabs)
					{
						bool visible = names.Contains(tab.name);
						tab.gameObject.SetActive(visible);
						if (visible)
						{
							shown++;
							names.Remove(tab.name);
						}
						float y = (0f - spacing) * (float)shown;
						tab.GetComponent<RectTransform>().SetAnchorPosY(y);
					}
					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[EditorSelection] ShowTabsForFloor failed: {e.Message}");
					return true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(InspectorPanel), nameof(InspectorPanel.ShowPanelOfEvent))]
		public static class ShowPanelOfEventPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(InspectorPanel __instance, LevelEvent evnt)
			{
				if (!IsActive) return true;
				try
				{
					var floors = ADOBase.editor.selectedFloors;
					if (floors == null || floors.Count == 0 || evnt == null)
						return true;

					int seqID = floors[0].seqID;
					EnsureIndex(ADOBase.editor);
					int num = 0;
					if (_byFloor.TryGetValue(seqID, out var floorEvents))
					{
						for (int i = 0; i < floorEvents.Count; i++)
						{
							var e = floorEvents[i];
							if (e.eventType == evnt.eventType)
							{
								if (ReferenceEquals(e, evnt))
									break;
								num++;
							}
						}
					}
					__instance.ShowPanel(evnt.eventType, num);
					return false;
				}
				catch (Exception)
				{
					return true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.ShowEventIndicators))]
		public static class ShowEventIndicatorsIndexPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance, scrFloor floor)
			{
				if (!IsActive) return true;
				if (floor == null) return true;

				try
				{
					DestroyTrackedIndicators(__instance);
					EnsureIndex(__instance);

					bool flag = false;
					int num = 0;
					if (_byFloor.TryGetValue(floor.seqID, out var bucket))
					{
						for (int i = 0; i < bucket.Count; i++)
						{
							var item = bucket[i];
							if (item == null || !item.ContainsKey("angleOffset")) continue;

							var go = UnityEngine.Object.Instantiate(ADOBase.gc.prefab_eventIndicator, floor.transform);
							go.GetComponent<EventIndicator>().Init(item, floor, num);
							_trackedIndicators.Add(go);
							flag = true;
							num++;
						}
					}

					if (flag && __instance.EventCircle != null)
					{
						var circle = __instance.EventCircle;
						circle.gameObject.SetActive(true);
						circle.fillClockwise = !floor.isCCW;
						circle.transform.rotation = Quaternion.Euler(0f, 0f, (0f - (float)floor.entryangle) * 57.29578f);
						double angleMoved = scrMisc.GetAngleMoved((float)floor.entryangle, (float)floor.exitangle, !floor.isCCW);
						if (Mathf.Abs((float)angleMoved) <= Math.Pow(10f, -6f))
							circle.fillAmount = 1f;
						else
							circle.fillAmount = (float)angleMoved / (float)(Math.PI * 2.0);
					}

					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[EditorSelection] ShowEventIndicators failed: {e.Message}");
					return true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), "DestroyEventIndicators")]
		public static class DestroyEventIndicatorsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance)
			{
				if (!IsActive) return true;
				try
				{
					DestroyTrackedIndicators(__instance);
					return false;
				}
				catch (Exception e)
				{
					Main.Logger?.Log($"[EditorSelection] DestroyEventIndicators failed: {e.Message}");
					return true;
				}
			}
		}

		#endregion

		#region PropertiesPanel.SetProperties single-pass enabled update

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(PropertiesPanel), nameof(PropertiesPanel.SetProperties))]
		public static class SetPropertiesDeferTogglePatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (!IsActive) return;
				_setPropertiesDepth++;
				if (_setPropertiesDepth == 1)
					_pendingToggleControl = null;
			}

			[HarmonyPostfix]
			public static void Postfix()
			{
				if (!IsActive || _setPropertiesDepth <= 0) return;
				_setPropertiesDepth--;
				if (_setPropertiesDepth == 0)
					RunPendingToggle();
			}

			[HarmonyFinalizer]
			public static Exception Finalizer(Exception __exception)
			{
				if (__exception != null && _setPropertiesDepth > 0)
				{
					_setPropertiesDepth--;
					if (_setPropertiesDepth == 0)
						_pendingToggleControl = null;
				}
				return __exception;
			}
		}

		/// <summary>While SetProperties is filling all controls, skip each per-property ToggleOthersEnabled
		/// (which updates every property in the panel -> O(N^2)); the postfix runs it once at the end.</summary>
		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(PropertyControl), nameof(PropertyControl.ToggleOthersEnabled))]
		public static class ToggleOthersEnabledSuppressPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(PropertyControl __instance)
			{
				if (!IsActive) return true;
				if (_setPropertiesDepth > 0)
				{
					if (_pendingToggleControl == null)
						_pendingToggleControl = __instance;
					return false;
				}
				return true;
			}
		}

		private static void RunPendingToggle()
		{
			var control = _pendingToggleControl;
			_pendingToggleControl = null;
			if (control == null) return;
			try
			{
				control.ToggleOthersEnabled();
			}
			catch (Exception e)
			{
				Main.Logger?.Log($"[EditorSelection] ToggleOthersEnabled failed: {e.Message}");
			}
		}

		#endregion

		#region Index invalidation

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.ApplyEventsToFloors))]
		public static class EditorApplyDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnGame), "ApplyEventsToFloors", new[] { typeof(List<scrFloor>) })]
		public static class GameApplyDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(LevelData), nameof(LevelData.Decode))]
		public static class LevelDecodeDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), "OffsetFloorIDsInEvents")]
		public static class OffsetFloorIdsDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.AddEventAtSelected))]
		public static class AddEventDirtyPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.RemoveEvent))]
		public static class RemoveEventDirtyPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.PasteEvents))]
		public static class PasteEventsDirtyPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(scnEditor), "UndoOrRedo")]
		public static class UndoRedoDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		[IriPatch(Path = "optimizer/editorPerf", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorSelection")]
		[HarmonyPatch(typeof(PropertyControl), nameof(PropertyControl.ApplyTileChanges))]
		public static class PropertyControlEditDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => MarkDirty();
		}

		#endregion
	}
}
