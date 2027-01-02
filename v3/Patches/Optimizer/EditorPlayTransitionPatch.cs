using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Iridium.Config;
using Iridium.Core;
using UnityEngine;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// Speeds up entering (scnEditor.Play) and exiting (scnEditor.SwitchToEditMode) editor play mode:
	/// - Eliminates the exit-time texture-cache wipe (ReloadAssets(false, false) followed by ResetDecorations()).
	/// - Skips duplicate full ResetDecorations() and FileInfo disk stats during transition.
	/// - Virtualizes eligible MoveDecorations and MoveTrack events onto two reusable host components,
	///   eliminating ~96% of AddComponent / DestroyImmediate calls on heavy VFX charts.
	/// - Reuses floor geometry and non-virtual ffx components across repeated editor plays.
	/// - Replaces LINQ sorting in PrepVfx and O(N*K) List.Remove in ScrubToTime.
	/// - Defers Resources.UnloadUnusedAssets() and spreads editorCollider re-enabling across frames.
	/// </summary>
	public static class EditorPlayTransitionPatch
	{
		#region Types

		internal const byte KindMoveDeco = 0;
		internal const byte KindMoveTrack = 1;
		private const byte KindFloorAppear = 2;
		private const byte KindFloorDisappear = 3;

		internal struct VirtualVfxEntry
		{
			public double StartTime;
			public int SeqID;
			public int Order;
			public LevelEvent? Event;
			public float Crotchet;
			public float DegreeOffset;
			public float Duration;
			public int AnimType;
			public byte Kind;
			// Set by CustomPlaybackEnginePatch when it compiled this MoveTrack/MoveDecorations
			// entry into its own timeline; the editor virtual host must not execute it again.
			public bool OwnedByCustomEngine;
		}

		private struct VirtualAppearSetup
		{
			public double StartTime;
			public int SeqID;
			public TrackAnimationType AnimType;
		}

		private sealed class VirtualVfxComparer : IComparer<VirtualVfxEntry>
		{
			public static readonly VirtualVfxComparer Instance = new();

			public int Compare(VirtualVfxEntry a, VirtualVfxEntry b)
			{
				int cmp = a.StartTime.CompareTo(b.StartTime);
				if (cmp != 0) return cmp;
				cmp = a.SeqID.CompareTo(b.SeqID);
				if (cmp != 0) return cmp;
				return a.Order.CompareTo(b.Order);
			}
		}

		private struct FloorVisualSnapshot
		{
			public float GlowMult;
			public Texture2D? CustomTexture;
			public float CustomTextureScale;
			public TrackStyle InitialTrackStyle;
			public int StyleNum;
		}

		private struct RepeatInfo
		{
			public int Reps;
			public float Interval;
			public bool ExecOnCurr;
			public int Gap;
		}

		#endregion

		#region Shared State

		private static bool _inFastEnterPlay;
		private static bool _inFastExitPlay;
		// True only when ResetSceneFastPatch actually took the fast exit path.
		// Helper patches (ReloadAssets / decoration reset / draws) must fall back to vanilla
		// when ResetSceneFastPatch returned true so the full editor reset still happens.
		private static bool _fastExitResetUsed;
		private static bool _inFastDecoReset;
		private static bool _interceptApplyEventForVirtual;
		private static bool _applyEventsVanillaEntered;

		private static bool _floorsCleanForPlay;
		private static bool _vfxCacheValid;
		private static bool _vfxEverBuilt;
		private static bool _appearEffectsBuilt;
		private static bool _assetsDirty = true;
		private static bool _positionTrackDirty = true;
		private static bool _emptyDecosDirty = true;

		private static LevelData? _cachedLevelData;
		private static scrFloor? _cachedFirstFloor;
		private static int _cachedFloorCount = -1;
		private static int _cachedEventCount = -1;
		private static float _cachedPitch = -1f;
		private static float _cachedBpm = -1f;
		private static float _lastPart1Pitch = -1f;
		private static bool _hasEditorOnlyPositionTrack;

		private static readonly HashSet<scrDecoration> _touchedDecorations = new();
		private static readonly HashSet<scrFloor> _touchedFloors = new();
		private static readonly Dictionary<scrFloor, FloorVisualSnapshot> _recoloredFloors = new();
		private static readonly HashSet<scrFloor> _litFloors = new();
		private static readonly Dictionary<scrFloor, int> _origSortingOrder = new();
		private static readonly int FlashColorPropId = Shader.PropertyToID("_FlashColor");
		private static readonly int FlashPropId = Shader.PropertyToID("_Flash");
		private static readonly int AlphaPropId = Shader.PropertyToID("_Alpha");
		private static readonly AccessTools.FieldRef<scrFloor, float>? _floorOpacityLastFrameRef =
			SafeFieldRef<scrFloor, float>("opacityLastFrame");

		private static readonly List<ffxPlusBase> _cachedRealEffects = new();
		private static readonly List<ffxPlusBase> _cachedRunOnHitEffects = new();
		private static readonly ConditionalWeakTable<scrFloor, ffxChangeTrack> _changeTrackCache = new();

		// Virtual VFX timeline
		internal static VirtualVfxEntry[] _virtualTimeline = Array.Empty<VirtualVfxEntry>();
		internal static int _virtualCount;
		private static int _virtualCursor;
		private static GameObject? _virtualHostGO;
		private static ffxMoveDecorationsPlus? _virtualMoveDeco;
		private static ffxMoveFloorPlus? _virtualMoveFloor;
		private static ffxFloorAppearPlus? _virtualFloorAppear;
		private static ffxFloorDisappearPlus? _virtualFloorDisappear;
		private static readonly List<VirtualAppearSetup> _virtualAppearSetups = new();
		private static bool _virtualHasHitboxDecos;
		private static Dictionary<string, List<scrDecoration>>? _virtualHitboxDict;
		private static Dictionary<int, string[]>? _virtualCondMap;
		private static HashSet<int>? _virtualInputEventFloors;
		private static List<scrFloor>? _virtualFloors;
		private static float _virtualBpm;
		private static float _virtualPitch;

		// Compiled time-indexed track animation timeline (ADOKTL-style)
		private static readonly CompiledTrackTimeline _trackTimeline = new();
		private static readonly List<CompiledTrackTimeline.RawMoveTrackInput> _pendingTrackMoves = new();
		private static readonly List<CompiledTrackTimeline.RawAppearInput> _pendingTrackAppears = new();
		private static readonly List<CompiledTrackTimeline.RawDisappearInput> _pendingTrackDisappears = new();
		private static readonly HashSet<int> _excludedTrackFloors = new();
		private static readonly HashSet<int> _excludedAppearFloors = new();
		private static bool _trackTimelineBuilt;

		// Cached lists
		private static readonly List<scrVisualDecoration> _emptyDecorations = new();
		private static readonly List<LevelEvent> _positionTrackEvents = new();

		// On-demand editor colliders
		private static bool _collidersDisabled;
		private static bool _allCollidersKnownDisabled;
		private static bool _allowingOnDemandCollider;
		private static readonly List<BoxCollider2D> _tempEnabledBoxColliders = new();
		private static readonly List<scrObjectDecoration> _tempEnabledObjectDecos = new();

		// Diagnostics
		private static readonly Stopwatch _enterWatch = new();
		private static readonly Stopwatch _exitWatch = new();
		private static readonly Stopwatch _subWatch = new();
		private static long _diagRemakeMs;
		private static long _diagAssetsMs;
		private static long _diagApplyMs;
		private static long _diagPrepVfxMs;
		private static long _diagDecoResetMs;
		private static long _diagCollidersMs;
		private static long _diagResetSceneMs;
		private static int _diagTouchedDecoCount;
		private static int _diagTouchedFloorCount;

		// Cached reflection FieldRefs
		private static readonly AccessTools.FieldRef<scrVfxPlus, int>? _vfxIndexRef =
			SafeFieldRef<scrVfxPlus, int>("currentVfxIndex");
		private static readonly AccessTools.FieldRef<scrVfxPlus, scrConductor>? _vfxCondRef =
			SafeFieldRef<scrVfxPlus, scrConductor>("cond");
		private static readonly AccessTools.FieldRef<scrVfxPlus, scrController>? _vfxCtrlRef =
			SafeFieldRef<scrVfxPlus, scrController>("ctrl");
		private static readonly FieldInfo? _isIndependentUpdateField =
			typeof(Tween).GetField("isIndependentUpdate", BindingFlags.Instance | BindingFlags.NonPublic);
		private static readonly AccessTools.FieldRef<scnEditor, List<GameObject>>? _editorFloorConnectorGOsRef =
			SafeFieldRef<scnEditor, List<GameObject>>("floorConnectorGOs");
		private static readonly AccessTools.FieldRef<scnEditor, GameObject>? _editorFloorConnectorsRef =
			SafeFieldRef<scnEditor, GameObject>("floorConnectors");
		private static readonly AccessTools.FieldRef<scnEditor, Material>? _editorLineMaterialRef =
			SafeFieldRef<scnEditor, Material>("lineMaterial");
		private static readonly AccessTools.FieldRef<scnEditor, Color>? _editorLineGreenRef =
			SafeFieldRef<scnEditor, Color>("lineGreen");
		private static readonly AccessTools.FieldRef<scnEditor, Color>? _editorLineYellowRef =
			SafeFieldRef<scnEditor, Color>("lineYellow");
		private static readonly AccessTools.FieldRef<scnEditor, Color>? _editorLinePurpleRef =
			SafeFieldRef<scnEditor, Color>("linePurple");
		private static readonly AccessTools.FieldRef<scnEditor, Color>? _editorLineBlueRef =
			SafeFieldRef<scnEditor, Color>("lineBlue");
		private static readonly AccessTools.FieldRef<scnEditor, bool>? _editorUnsavedChangesRef =
			SafeFieldRef<scnEditor, bool>("_unsavedChanges") ?? SafeFieldRef<scnEditor, bool>("unsavedChanges");
		private static readonly MethodInfo? _lmUpdatePlayerHitFloorsMethod =
			AccessTools.Method(typeof(scrLevelMaker), "UpdatePlayerHitFloors");
		private static readonly AccessTools.FieldRef<scrLevelMaker, List<GameObject>>? _lmHoldGOsRef =
			SafeFieldRef<scrLevelMaker, List<GameObject>>("holdGOs");
		private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, scrLevelMaker>? _moveFloorLevelMakerRef =
			SafeFieldRef<ffxMoveFloorPlus, scrLevelMaker>("levelMaker");
		private static readonly AccessTools.FieldRef<scnEditor, int>? _editorLastFrameUpdatedRef =
			SafeFieldRef<scnEditor, int>("lastFrameUpdated");

		private static readonly string[] ConditionalEventTags =
		{
			"perfectTag", "earlyPerfectTag", "latePerfectTag",
			"veryEarlyTag", "veryLateTag", "tooEarlyTag",
			"tooLateTag", "lossTag", "onCheckpointTag"
		};

		private static readonly string[] NoTagArray = { "NO TAG" };
		private static readonly char[] SpaceSep = { ' ' };

		private struct RealEffectSortKey
		{
			public double Time;
			public int SeqID;
			public int Index;
			public ffxPlusBase Fx;
		}

		private sealed class RealEffectSortKeyComparer : IComparer<RealEffectSortKey>
		{
			public static readonly RealEffectSortKeyComparer Instance = new();

			public int Compare(RealEffectSortKey a, RealEffectSortKey b)
			{
				int cmp = a.Time.CompareTo(b.Time);
				if (cmp != 0) return cmp;
				cmp = a.SeqID.CompareTo(b.SeqID);
				if (cmp != 0) return cmp;
				return a.Index.CompareTo(b.Index);
			}
		}

		private static RealEffectSortKey[] _realSortBuffer = Array.Empty<RealEffectSortKey>();

		private static void StableSortRealEffects(List<ffxPlusBase> effects)
		{
			int count = effects.Count;
			if (count <= 1) return;
			if (_realSortBuffer.Length < count)
				_realSortBuffer = new RealEffectSortKey[count];
			for (int i = 0; i < count; i++)
			{
				var fx = effects[i];
				_realSortBuffer[i] = new RealEffectSortKey
				{
					Time = fx != null ? (fx.startTime - fx.startEffectOffset) : double.PositiveInfinity,
					SeqID = fx != null && fx.floor != null ? fx.floor.seqID : 0,
					Index = i,
					Fx = fx!
				};
			}
			Array.Sort(_realSortBuffer, 0, count, RealEffectSortKeyComparer.Instance);
			for (int i = 0; i < count; i++)
				effects[i] = _realSortBuffer[i].Fx;
			Array.Clear(_realSortBuffer, 0, count);
		}

		private static AccessTools.FieldRef<T, F>? SafeFieldRef<T, F>(string fieldName) where T : class
		{
			try
			{
				var fi = AccessTools.Field(typeof(T), fieldName);
				return fi != null ? AccessTools.FieldRefAccess<T, F>(fi) : null;
			}
			catch
			{
				return null;
			}
		}

		private static bool IsPauseSensitiveFloorIcon(FloorIcon icon) =>
			icon == FloorIcon.Vfx
			|| icon == FloorIcon.OneVfx
			|| icon == FloorIcon.SameSpeed
			|| icon == FloorIcon.Checkpoint;

		private static bool IsExitResetFloorIcon(FloorIcon icon) =>
			IsPauseSensitiveFloorIcon(icon)
			|| icon == FloorIcon.AnimatedRabbit
			|| icon == FloorIcon.AnimatedSnail
			|| icon == FloorIcon.AnimatedDoubleRabbit
			|| icon == FloorIcon.AnimatedDoubleSnail;

		private static bool IsActive =>
			Main.Settings.optimizer.enableOptimizer && Main.Settings.optimizer.optimizeEditorPlayTransition;

		private static bool FastExitResetActive => _inFastExitPlay && _fastExitResetUsed;

		// Only these paths remove events that vanilla playback needs after unpatching.
		internal static bool HasVirtualPlayback => _virtualCount > 0 || _trackTimeline.HasData;
		internal static int TrackAnimatedFloorCount => _trackTimeline.AnimatedFloorCount;
		internal static int GetTrackAnimatedFloorIndex(int index) => _trackTimeline.GetAnimatedFloorIndex(index);

		internal static void TrackPlaybackFloor(scrFloor floor)
		{
			if (IsActive) _touchedFloors.Add(floor);
		}

		internal static void TrackPlaybackDecoration(scrDecoration decoration)
		{
			if (IsActive) _touchedDecorations.Add(decoration);
		}

		private static bool UseTrackTimeline =>
			IsActive && Main.Settings.optimizer.enableTrackAnimationTimeline;

		internal static void OnTrackTimelineToggled()
		{
			InvalidateVfxAndTrackCache();
		}

		/// <summary>Returns true if the given ffx component is one of our reusable virtual hosts.</summary>
		internal static bool IsVirtualHost(ffxPlusBase? ffx) =>
			ffx != null && (
				ReferenceEquals(ffx, _virtualMoveDeco)
				|| ReferenceEquals(ffx, _virtualMoveFloor)
				|| ReferenceEquals(ffx, _virtualFloorAppear)
				|| ReferenceEquals(ffx, _virtualFloorDisappear));

		#endregion

		#region Cache & Host Management

		private static void InvalidateVfxAndTrackCache()
		{
			_vfxCacheValid = false;
			_appearEffectsBuilt = false;
			_cachedFirstFloor = null;
			_virtualAppearSetups.Clear();
			_trackTimeline.Clear();
			_pendingTrackMoves.Clear();
			_pendingTrackAppears.Clear();
			_pendingTrackDisappears.Clear();
			_excludedTrackFloors.Clear();
			_excludedAppearFloors.Clear();
			_trackTimelineBuilt = false;
		}

		private static void ResetAllCaches()
		{
			_tempEnabledBoxColliders.Clear();
			_tempEnabledObjectDecos.Clear();
			_inFastEnterPlay = false;
			_inFastExitPlay = false;
			_fastExitResetUsed = false;
			_inFastDecoReset = false;
			_interceptApplyEventForVirtual = false;
			_applyEventsVanillaEntered = false;

			_floorsCleanForPlay = false;
			_vfxEverBuilt = false;
			_assetsDirty = true;
			_positionTrackDirty = true;
			_emptyDecosDirty = true;
			_hasEditorOnlyPositionTrack = false;

			_cachedLevelData = null;
			_cachedFloorCount = -1;
			_cachedEventCount = -1;
			_cachedPitch = -1f;
			_cachedBpm = -1f;
			_lastPart1Pitch = -1f;

			_touchedDecorations.Clear();
			_touchedFloors.Clear();
			_recoloredFloors.Clear();
			_litFloors.Clear();
			_origSortingOrder.Clear();
			_cachedRealEffects.Clear();
			_cachedRunOnHitEffects.Clear();
			if (_realSortBuffer.Length > 0)
				Array.Clear(_realSortBuffer, 0, _realSortBuffer.Length);
			_emptyDecorations.Clear();
			_positionTrackEvents.Clear();

			_virtualCount = 0;
			_virtualCursor = 0;
			_virtualHasHitboxDecos = false;
			_virtualHitboxDict = null;
			_virtualCondMap = null;
			_virtualInputEventFloors = null;
			_virtualFloors = null;

			InvalidateVfxAndTrackCache();

			_collidersDisabled = false;
			_allCollidersKnownDisabled = IsActive && (scrDecorationManager.instance == null
				|| scrDecorationManager.instance.allDecorations == null
				|| scrDecorationManager.instance.allDecorations.Count == 0);
		}

		private static void DisableDecorationCollider(scrDecoration dec)
		{
			if (dec is scrObjectDecoration)
			{
				_allowingOnDemandCollider = true;
				try
				{
					dec.SetCollider(false);
				}
				finally
				{
					_allowingOnDemandCollider = false;
				}
			}
			else if (dec.editorCollider != null && dec.editorCollider.enabled)
			{
				dec.editorCollider.enabled = false;
			}
		}

		private static void RestoreAllEditorColliders()
		{
			var dm = scrDecorationManager.instance;
			if (dm == null || dm.allDecorations == null)
				return;
			var all = dm.allDecorations;
			_allowingOnDemandCollider = true;
			try
			{
				for (int i = 0; i < all.Count; i++)
				{
					var dec = all[i];
					if (dec == null) continue;
					if (dec is scrObjectDecoration)
					{
						dec.SetCollider(true);
					}
					else if (dec.editorCollider != null)
					{
						if (!dec.editorCollider.gameObject.activeSelf)
							dec.editorCollider.gameObject.SetActive(true);
						dec.editorCollider.enabled = true;
					}
				}
			}
			finally
			{
				_allowingOnDemandCollider = false;
			}
		}

		internal static void OnSettingDisabled()
		{
			if (ADOBase.isLevelEditor && scnEditor.instance != null && !scnEditor.instance.playMode && _collidersDisabled)
			{
				RestoreAllEditorColliders();
			}
			ResetAllCaches();
		}

		private static void EnsureVirtualHosts()
		{
			if (_virtualHostGO == null)
			{
				_virtualHostGO = new GameObject("Iridium_VirtualVfxHost")
				{
					hideFlags = HideFlags.HideAndDontSave
				};
				_virtualHostGO.SetActive(false);
				_virtualMoveDeco = null;
				_virtualMoveFloor = null;
				_virtualFloorAppear = null;
				_virtualFloorDisappear = null;
			}
			if (_virtualMoveDeco == null)
			{
				_virtualMoveDeco = _virtualHostGO.AddComponent<ffxMoveDecorationsPlus>();
				_virtualMoveDeco.conditionalInfo = new bool[8];
			}
			if (_virtualMoveFloor == null)
			{
				_virtualMoveFloor = _virtualHostGO.AddComponent<ffxMoveFloorPlus>();
				_virtualMoveFloor.conditionalInfo = new bool[8];
			}
			if (_virtualFloorAppear == null)
			{
				_virtualFloorAppear = _virtualHostGO.AddComponent<ffxFloorAppearPlus>();
				_virtualFloorAppear.conditionalInfo = new bool[8];
			}
			if (_virtualFloorDisappear == null)
			{
				_virtualFloorDisappear = _virtualHostGO.AddComponent<ffxFloorDisappearPlus>();
				_virtualFloorDisappear.conditionalInfo = new bool[8];
			}

			var cam = scrCamera.instance;
			var ctrl = scrController.instance;
			var cond = scrConductor.instance;
			var vfx = scrVfxPlus.instance;
			var decMgr = scnGame.suitableDecManager;

			_virtualMoveDeco.cam = cam;
			_virtualMoveDeco.ctrl = ctrl;
			_virtualMoveDeco.cond = cond;
			_virtualMoveDeco.vfx = vfx;
			_virtualMoveDeco.decManager = decMgr;
			_virtualMoveDeco.hifiEffect = !ADOBase.levelIsMikoSkip;

			_virtualMoveFloor.cam = cam;
			_virtualMoveFloor.ctrl = ctrl;
			_virtualMoveFloor.cond = cond;
			_virtualMoveFloor.vfx = vfx;
			if (_moveFloorLevelMakerRef != null)
				_moveFloorLevelMakerRef(_virtualMoveFloor) = ADOBase.lm;

			_virtualFloorAppear.cam = cam;
			_virtualFloorAppear.ctrl = ctrl;
			_virtualFloorAppear.cond = cond;
			_virtualFloorAppear.vfx = vfx;

			_virtualFloorDisappear.cam = cam;
			_virtualFloorDisappear.ctrl = ctrl;
			_virtualFloorDisappear.cond = cond;
			_virtualFloorDisappear.vfx = vfx;
		}

		private static void AppendVirtualEntry(VirtualVfxEntry entry)
		{
			// Ownership is assigned at PrepVfx, before the first scrub.
			entry.OwnedByCustomEngine = false;
			if (_virtualCount >= _virtualTimeline.Length)
			{
				int newCap = _virtualTimeline.Length == 0 ? 1024 : _virtualTimeline.Length * 2;
				Array.Resize(ref _virtualTimeline, newCap);
			}
			_virtualTimeline[_virtualCount++] = entry;
		}

		private static void SortVirtualTimeline()
		{
			if (_virtualCount > 1)
			{
				Array.Sort(_virtualTimeline, 0, _virtualCount, VirtualVfxComparer.Instance);
			}
			_virtualCursor = 0;
		}

		private static bool IsEventEligibleForVirtual(
			LevelEvent evnt,
			int floorID,
			Dictionary<int, string[]>? condMap,
			HashSet<int>? inputEventFloors,
			bool hasHitboxDecos,
			Dictionary<string, List<scrDecoration>>? hitboxDict)
		{
			var et = evnt.eventType;
			if (et != LevelEventType.MoveDecorations && et != LevelEventType.MoveTrack)
				return false;
			if (condMap != null && condMap.ContainsKey(floorID))
			{
				// Only events whose tag actually matches one of this floor's conditional
				// tags are conditional; untagged/other events can still be virtualized.
				bool condTagMatched = false;
				if (evnt.TryGet<string>("eventTag", out var evTag) && !string.IsNullOrEmpty(evTag))
				{
					string[] condTags = condMap[floorID];
					for (int c = 0; c < condTags.Length; c++)
					{
						if (!condTags[c].IsNoneConditionalTag() && evTag == condTags[c])
						{
							condTagMatched = true;
							break;
						}
					}
				}
				if (condTagMatched)
					return false;
			}
			if (inputEventFloors != null && inputEventFloors.Contains(floorID))
				return false;
			if (hasHitboxDecos && hitboxDict != null && evnt.TryGet<string>("eventTag", out var tagStr) && !string.IsNullOrEmpty(tagStr))
			{
				var tags = tagStr.Split(SpaceSep, StringSplitOptions.RemoveEmptyEntries);
				for (int i = 0; i < tags.Length; i++)
				{
					if (hitboxDict.ContainsKey(tags[i]))
						return false;
				}
			}
			return true;
		}

		internal static ffxPlusBase? PrepareVirtualHost(ref VirtualVfxEntry entry, List<scrFloor> floors, bool ignoreOwnership = false)
		{
			if (!ignoreOwnership && entry.OwnedByCustomEngine && CustomPlaybackEnginePatch.HasCompiledTimeline)
				return null;
			EnsureVirtualHosts();
			if (entry.Kind == KindFloorAppear)
			{
				var host = _virtualFloorAppear!;
				var fl = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
				host.floorID = entry.SeqID;
				host.floors = floors;
				host.floor = fl;
				host.prevFloor = fl != null && entry.SeqID > 0 ? floors[entry.SeqID - 1] : null;
				host.animType = (TrackAnimationType)entry.AnimType;
				host.startTime = entry.StartTime;
				host.startEffectOffset = 0.0;
				host.duration = entry.Duration;
				host.ease = Ease.Linear;
				host.triggered = false;
				host.hifiEffect = false;
				host.disableIfMinFx = false;
				host.disableIfMaxFx = false;
				if (fl != null) _touchedFloors.Add(fl);
				return host;
			}
			if (entry.Kind == KindFloorDisappear)
			{
				var host = _virtualFloorDisappear!;
				var fl = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
				host.floorID = entry.SeqID;
				host.floors = floors;
				host.floor = fl;
				host.animType = (TrackAnimationType2)entry.AnimType;
				host.startTime = entry.StartTime;
				host.startEffectOffset = 0.0;
				host.duration = entry.Duration;
				host.ease = Ease.Linear;
				host.triggered = false;
				host.hifiEffect = false;
				host.disableIfMinFx = false;
				host.disableIfMaxFx = false;
				if (fl != null) _touchedFloors.Add(fl);
				return host;
			}
			if (entry.Kind == KindMoveTrack)
			{
				var host = _virtualMoveFloor!;
				host.floorID = entry.SeqID;
				host.floors = floors;
				host.floor = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
				host.crotchet = entry.Crotchet;
				host.startTime = entry.StartTime;
				host.startEffectOffset = 0.0;
				host.degreeOffset = entry.DegreeOffset;
				host.duration = 0f;
				host.ease = Ease.Linear;
				host.triggered = false;
				host.targetScale = float.NaN;
				host.gapLength = 0;
				host.hifiEffect = false;
				host.disableIfMinFx = false;
				host.disableIfMaxFx = false;
				host.sourceLevelEvent = entry.Event!;
				host.Decode(entry.Event!);
				return host;
			}
			else
			{
				var host = _virtualMoveDeco!;
				host.floorID = entry.SeqID;
				host.floors = floors;
				host.floor = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
				host.crotchet = entry.Crotchet;
				host.startTime = entry.StartTime;
				host.startEffectOffset = 0.0;
				host.degreeOffset = entry.DegreeOffset;
				host.duration = 0f;
				host.ease = Ease.Linear;
				host.triggered = false;
				host.targetScale = float.NaN;
				host.targetTags.Clear();
				host.forceDontTweenMovement = false;
				host.maskingTargetUsed = false;
				host.targetmaskingTarget = null;
				host.hifiEffect = !ADOBase.levelIsMikoSkip;
				host.disableIfMinFx = false;
				host.disableIfMaxFx = false;
				host.decManager = scnGame.suitableDecManager;
				host.sourceLevelEvent = entry.Event!;
				host.Decode(entry.Event!);
				return host;
			}
		}

		private static bool IsAllowed(ffxPlusBase fx, VisualQuality vq, VisualEffects ve)
		{
			if (fx.hifiEffect && vq != VisualQuality.High) return false;
			if (fx.disableIfMinFx && ve == VisualEffects.Minimum) return false;
			if (fx.disableIfMaxFx && ve == VisualEffects.Full) return false;
			return true;
		}

		private static void MarkDecorationsByTags(scrDecorationManager? decMgr, IEnumerable<string>? tags)
		{
			if (decMgr == null || tags == null) return;
			var dict = decMgr.taggedDecorations;
			if (dict == null) return;
			foreach (var tag in tags)
			{
				if (tag != null && dict.TryGetValue(tag, out var list))
				{
					for (int i = 0; i < list.Count; i++)
					{
						var d = list[i];
						if (d != null) _touchedDecorations.Add(d);
					}
				}
			}
		}

		private static void MarkDecorationsByTagString(scrDecorationManager? decMgr, string? tagStr)
		{
			if (decMgr == null || string.IsNullOrEmpty(tagStr)) return;
			var tags = tagStr!.Split(SpaceSep, StringSplitOptions.RemoveEmptyEntries);
			if (tags.Length == 0)
				MarkDecorationsByTags(decMgr, NoTagArray);
			else
				MarkDecorationsByTags(decMgr, tags);
		}

		private static ffxChangeTrack? GetCachedChangeTrack(scrFloor floor)
		{
			if (_changeTrackCache.TryGetValue(floor, out var ct))
				return ct;
			ct = floor.GetComponent<ffxChangeTrack>();
			if (ct != null)
				_changeTrackCache.Add(floor, ct);
			return ct;
		}

		private static void ResetFloorRuntimeMaterialState(scrFloor floor)
		{
			try
			{
				var fr = floor.floorRenderer;
				var mat = fr != null ? fr.material : null;
				if (mat == null) return;
				// Runtime hit tweens (scrPlanet's _FlashColor for multitap tiles, editor _Flash)
				// survive in the material when DOTween tweens are killed mid-play. Vanilla gets a
				// fresh floor material from MakeLevel; restore these properties explicitly.
				if (mat.HasProperty(FlashColorPropId)) mat.SetFloat(FlashColorPropId, 0f);
				if (mat.HasProperty(FlashPropId)) mat.SetFloat(FlashPropId, 0f);
			}
			catch { }
		}

		private static void ResetRealEffectsTriggered()
		{
			for (int i = 0; i < _cachedRealEffects.Count; i++)
			{
				var fx = _cachedRealEffects[i];
				if (fx != null) fx.triggered = false;
			}
			for (int i = 0; i < _cachedRunOnHitEffects.Count; i++)
			{
				var fx = _cachedRunOnHitEffects[i];
				if (fx != null) fx.triggered = false;
			}
		}

		private static void DestroyCachedRealEffects(List<scrFloor> floors)
		{
			// In newer builds ffxChangeTrack is no longer derived from ffxPlusBase.
			static void DestroyTransientEffect(UnityEngine.Object fx)
			{
				if (fx != null && fx is not ffxChangeTrack && fx is not ffxCheckpoint)
					UnityEngine.Object.DestroyImmediate(fx);
			}
			for (int i = 0; i < _cachedRealEffects.Count; i++)
				DestroyTransientEffect(_cachedRealEffects[i]);
			for (int i = 0; i < _cachedRunOnHitEffects.Count; i++)
				DestroyTransientEffect(_cachedRunOnHitEffects[i]);
			_cachedRealEffects.Clear();
			_cachedRunOnHitEffects.Clear();
			for (int i = 0; i < floors.Count; i++)
			{
				var fl = floors[i];
				if (fl != null)
				{
					fl.plusEffects.Clear();
					fl.onCheckpointEffects.Clear();
					fl.hasConditionalChange = false;
				}
			}
			_appearEffectsBuilt = false;
			_virtualAppearSetups.Clear();
			_trackTimeline.Clear();
			_pendingTrackMoves.Clear();
			_pendingTrackAppears.Clear();
			_pendingTrackDisappears.Clear();
			_excludedTrackFloors.Clear();
			_excludedAppearFloors.Clear();
			_trackTimelineBuilt = false;
		}

		private static bool CanCompileMoveTrack(LevelEvent ev, int floorID, List<scrFloor> floors)
		{
			try
			{
				int start = scnGame.IDFromTile(ev.GetTile("startTile"), floorID, floors);
				int end = scnGame.IDFromTile(ev.GetTile("endTile"), floorID, floors);
				if (end < start) { int tmp = start; start = end; end = tmp; }
				int gap = 0;
				ev.TryGetAndSet("gapLength", ref gap);
				int step = Math.Max(1, 1 + gap);
				int lo = Math.Max(0, start);
				int hi = Math.Min(floors.Count - 1, end);
				for (int i = lo; i <= hi; i += step)
				{
					var fl = floors[i];
					if (fl != null && fl.freeroamArea != null)
						return false;
				}
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static void ExcludeMoveTrackFloors(LevelEvent ev, int floorID, List<scrFloor> floors)
		{
			try
			{
				int start = scnGame.IDFromTile(ev.GetTile("startTile"), floorID, floors);
				int end = scnGame.IDFromTile(ev.GetTile("endTile"), floorID, floors);
				if (end < start) { int tmp = start; start = end; end = tmp; }
				int gap = 0;
				ev.TryGetAndSet("gapLength", ref gap);
				int step = Math.Max(1, 1 + gap);
				int lo = Math.Max(0, start);
				int hi = Math.Min(floors.Count - 1, end);
				for (int i = lo; i <= hi; i += step)
					_excludedTrackFloors.Add(i);
			}
			catch { }
		}

		private static bool IsCacheValid(LevelData levelData, List<scrFloor> floors, List<LevelEvent> events, float bpm, float pitch)
		{
			return _vfxCacheValid
				&& _appearEffectsBuilt
				&& ReferenceEquals(_cachedLevelData, levelData)
				&& floors.Count > 0
				&& ReferenceEquals(floors[0], _cachedFirstFloor)
				&& (_cachedRealEffects.Count == 0 || _cachedRealEffects[0] != null)
				&& _cachedFloorCount == floors.Count
				&& _cachedEventCount == events.Count
				&& Mathf.Approximately(_cachedPitch, pitch)
				&& Mathf.Approximately(_cachedBpm, bpm);
		}

		private static void BuildFastVfxPart2(List<scrFloor> floors, LevelData levelData, scrLevelMaker lm, List<LevelEvent> events, float bpm, float pitch)
		{
			_virtualCount = 0;
			_virtualCursor = 0;
			_virtualAppearSetups.Clear();
			_trackTimeline.Clear();
			_pendingTrackMoves.Clear();
			_pendingTrackAppears.Clear();
			_pendingTrackDisappears.Clear();
			_excludedTrackFloors.Clear();
			_excludedAppearFloors.Clear();
			_trackTimelineBuilt = false;

			// Single pass: build RepeatEvents map, SetConditionalEvents map, and SetInputEvent floor set
			Dictionary<int, Dictionary<string, RepeatInfo>>? repeatMap = null;
			Dictionary<int, string[]>? condMap = null;
			HashSet<int>? inputEventFloors = null;

			int eventCount = events.Count;
			for (int i = 0; i < eventCount; i++)
			{
				var ev = events[i];
				if (!ev.active) continue;
				var et = ev.eventType;
				if (et == LevelEventType.RepeatEvents)
				{
					repeatMap ??= new Dictionary<int, Dictionary<string, RepeatInfo>>();
					bool isBeat = (RepeatType)ev["repeatType"] == RepeatType.Beat;
					int reps = (int)ev[isBeat ? "repetitions" : "floorCount"];
					float interval = isBeat ? ev.GetFloat("interval") : -1f;
					string[] tags = (ev.GetString("tag") ?? "").Split(SpaceSep);
					bool execOnCurr = ev.GetBool("executeOnCurrentFloor");
					int gap = ev.GetInt("gapLength");
					if (!repeatMap.TryGetValue(ev.floor, out var tagDict))
					{
						tagDict = new Dictionary<string, RepeatInfo>();
						repeatMap[ev.floor] = tagDict;
					}
					var info = new RepeatInfo { Reps = reps, Interval = interval, ExecOnCurr = execOnCurr, Gap = gap };
					for (int t = 0; t < tags.Length; t++)
						tagDict[tags[t]] = info;
				}
				else if (et == LevelEventType.SetConditionalEvents)
				{
					condMap ??= new Dictionary<int, string[]>();
					if (!condMap.ContainsKey(ev.floor))
					{
						var arr = new string[9]
						{
							ev.GetString("perfectTag"),
							ev.GetString("earlyPerfectTag").NullIfEmptyConditionalTag() ?? ev.GetString("hitTag"),
							ev.GetString("latePerfectTag").NullIfEmptyConditionalTag() ?? ev.GetString("hitTag"),
							ev.GetString("veryEarlyTag").NullIfEmptyConditionalTag() ?? ev.GetString("barelyTag"),
							ev.GetString("veryLateTag").NullIfEmptyConditionalTag() ?? ev.GetString("barelyTag"),
							ev.GetString("tooEarlyTag").NullIfEmptyConditionalTag() ?? ev.GetString("missTag"),
							ev.GetString("tooLateTag").NullIfEmptyConditionalTag() ?? ev.GetString("missTag"),
							ev.GetString("lossTag"),
							ev.GetString("onCheckpointTag")
						};
						condMap[ev.floor] = arr;
						floors[ev.floor].hasConditionalChange = true;
					}
				}
				else if (et == LevelEventType.SetInputEvent)
				{
					inputEventFloors ??= new HashSet<int>();
					inputEventFloors.Add(ev.floor);
				}
			}

			var decMgr = scrDecorationManager.instance;
			var hitboxDict = decMgr != null ? decMgr.hitboxEventTagDecorations : null;
			bool hasHitboxDecos = hitboxDict != null && hitboxDict.Count > 0;
			int floorCount = floors.Count;
			const float degToRadOverPi = (Mathf.PI / 180f) / Mathf.PI;

			for (int i = 0; i < eventCount; i++)
			{
				var ev = events[i];
				if (!ev.active) continue;

				int reps = 0;
				float interval = 0f;
				bool execOnCurr = false;
				int gap = 1;
				int floor2 = ev.floor;

				if (repeatMap != null && repeatMap.TryGetValue(floor2, out var tagDict) && ev.TryGet<string>("eventTag", out var eventTagStr) && !string.IsNullOrEmpty(eventTagStr))
				{
					string[] tags = eventTagStr.Split(SpaceSep);
					for (int t = 0; t < tags.Length; t++)
					{
						if (tagDict.TryGetValue(tags[t], out var ri))
						{
							reps = ri.Reps;
							interval = ri.Interval;
							execOnCurr = ri.ExecOnCurr;
							gap = ri.Gap;
							break;
						}
					}
				}

				scrFloor baseFloor = floors[floor2];
				bool isSolo = EditorConstants.soloTypes.Contains(ev.eventType) || ev.eventType == LevelEventType.RepeatEvents;
				bool hasCond = condMap != null && condMap.ContainsKey(floor2);

				for (int r = 0; r <= reps; r++)
				{
					bool isBeatRepeat = interval > 0f;
					int effSeqID = baseFloor.seqID + (isBeatRepeat ? 0 : r * gap);
					if (effSeqID >= floorCount) break;

					scrFloor effFloor = floors[effSeqID];
					float repeatOffset = (float)(isBeatRepeat
						? (double)(interval * r * 180f)
						: ((execOnCurr ? 0.0 : (effFloor.entryBeat - baseFloor.entryBeat)) * 180.0));

					int targetFloorID = execOnCurr ? effSeqID : baseFloor.seqID;
					scrFloor targetFloor = floors[targetFloorID];

					if (IsEventEligibleForVirtual(ev, targetFloorID, condMap, inputEventFloors, hasHitboxDecos, hitboxDict))
					{
						ev.TryGet<float>("angleOffset", out var angleOffset);
						float degOff = angleOffset + repeatOffset;
						float speed = targetFloor.speed;
						double startTime = targetFloor.entryTime + (double)(degOff * degToRadOverPi * (60f / (bpm * speed)));
						float crotchet = 60f / (bpm * pitch * speed);
						if (ev.eventType == LevelEventType.MoveTrack)
						{
							if (UseTrackTimeline && CanCompileMoveTrack(ev, targetFloorID, floors))
							{
								bool maxVfxOnly = false;
								ev.TryGetAndSet("maxVfxOnly", ref maxVfxOnly);
								float durSong = ev.GetFloat("duration") * (60f / (bpm * speed));
								_pendingTrackMoves.Add(new CompiledTrackTimeline.RawMoveTrackInput
								{
									StartTime = startTime,
									SeqID = targetFloorID,
									Order = _pendingTrackMoves.Count,
									Event = ev,
									DurationSong = durSong,
									MaxVfxOnly = maxVfxOnly
								});
								if (isSolo) break;
								continue;
							}
							if (UseTrackTimeline)
								ExcludeMoveTrackFloors(ev, targetFloorID, floors);
						}
						AppendVirtualEntry(new VirtualVfxEntry
						{
							StartTime = startTime,
							SeqID = targetFloorID,
							Order = _virtualCount,
							Event = ev,
							Crotchet = crotchet,
							DegreeOffset = degOff,
							Kind = ev.eventType == LevelEventType.MoveTrack ? KindMoveTrack : KindMoveDeco
						});
						if (isSolo) break;
						continue;
					}

					ffxPlusBase? ffx = scnGame.ApplyEvent(ev, bpm, pitch, floors, repeatOffset, execOnCurr ? (int?)effSeqID : null);
					if (ffx is ffxMoveFloorPlus mf)
					{
						int s = mf.start, e = mf.end;
						if (e < s) { int tmp = s; s = e; e = tmp; }
						int stp = Math.Max(1, 1 + mf.gapLength);
						for (int fi = Math.Max(0, s); fi <= Math.Min(floorCount - 1, e); fi += stp)
							_excludedTrackFloors.Add(fi);
					}
					if (isSolo) break;
					if (!hasCond) continue;
					if (ffx == null) break;

					string[] condTags = condMap![floor2];
					string? evTag = ev.GetString("eventTag");
					bool[] condInfo = new bool[9];
					bool anyMatched = false;
					for (int c = 0; c < condTags.Length; c++)
					{
						string ct = condTags[c];
						bool match = !ct.IsNoneConditionalTag() && evTag == ct;
						condInfo[c] = match;
						if (match) anyMatched = true;
					}
					if (anyMatched)
					{
						ffx.conditionalInfo = condInfo;
						break;
					}
				}
			}

			// Initial camera event (matches scnGame.cs lines 1086-1095)
			var camPlus = floors[0].gameObject.AddComponent<ffxCameraPlus>();
			floors[0].plusEffects.Insert(0, camPlus);
			camPlus.startTime = 0.0;
			camPlus.duration = 0f;
			camPlus.targetPos = levelData.camPosition * ADOBase.controller.tileSize;
			camPlus.targetRot = levelData.camRotation;
			camPlus.targetZoom = levelData.camZoom / 100f;
			camPlus.ease = Ease.Linear;
			camPlus.movementType = levelData.camRelativeTo;
			camPlus.dontDisable = levelData.camEnabledOnLowVFX;

			_lmUpdatePlayerHitFloorsMethod?.Invoke(lm, null);
			SortVirtualTimeline();

			_vfxCacheValid = true;
			_vfxEverBuilt = true;
			_cachedLevelData = levelData;
			_cachedFirstFloor = floors.Count > 0 ? floors[0] : null;
			_cachedFloorCount = floors.Count;
			_cachedEventCount = events.Count;
			_cachedPitch = pitch;
			_cachedBpm = bpm;
		}

		private static void KillFloorTweenKey(scrFloor fl, TweenType key)
		{
			if (fl.moveTweens != null && fl.moveTweens.TryGetValue(key, out var tw))
			{
				if (tw != null && tw.IsActive())
					tw.Kill(false);
				fl.moveTweens.Remove(key);
			}
			if (Main.Settings.optimizer.enableCustomEasingEngine)
			{
				if (key == TweenType.Position)
				{
					CustomEasingEngine.KillByKey(fl, TweenType.PositionX, complete: false);
					CustomEasingEngine.KillByKey(fl, TweenType.PositionY, complete: false);
				}
				else if (key == TweenType.Scale)
				{
					CustomEasingEngine.KillByKey(fl, TweenType.ScaleX, complete: false);
					CustomEasingEngine.KillByKey(fl, TweenType.ScaleY, complete: false);
				}
				else
				{
					CustomEasingEngine.KillByKey(fl, key, complete: false);
				}
			}
		}

		private static void ApplyCompletedFloorAppear(scrFloor fl, TrackAnimationType anim)
		{
			KillFloorTweenKey(fl, TweenType.Position);
			fl.transform.position = fl.startPos;

			if (anim == TrackAnimationType.Grow || anim == TrackAnimationType.Grow_Spin
				|| anim == TrackAnimationType.Drop || anim == TrackAnimationType.Rise)
			{
				KillFloorTweenKey(fl, TweenType.Scale);
				fl.transform.localScale = Vector3.one;
			}
			if (anim == TrackAnimationType.Assemble || anim == TrackAnimationType.Assemble_Far
				|| anim == TrackAnimationType.Grow_Spin)
			{
				KillFloorTweenKey(fl, TweenType.Rotation);
				fl.tweenRot = fl.startRot;
				fl.transform.eulerAngles = fl.startRot;
			}
			if (anim == TrackAnimationType.Fade)
			{
				KillFloorTweenKey(fl, TweenType.Opacity);
				fl.SetOpacity(1f);
			}
			_touchedFloors.Add(fl);
		}

		private static void ApplyCompletedFloorDisappear(scrFloor fl, TrackAnimationType2 anim)
		{
			if (fl.nextfloor == null) return;
			switch (anim)
			{
				case TrackAnimationType2.Retract:
					KillFloorTweenKey(fl, TweenType.Position);
					KillFloorTweenKey(fl, TweenType.Scale);
					if (fl.floorRenderer != null && !_origSortingOrder.ContainsKey(fl))
						_origSortingOrder[fl] = fl.floorRenderer.sortingOrder;
					fl.MoveBackBy(3);
					fl.transform.localScale = Vector3.zero;
					fl.transform.position = fl.nextfloor.transform.position;
					break;
				case TrackAnimationType2.Scatter:
				case TrackAnimationType2.Scatter_Far:
					KillFloorTweenKey(fl, TweenType.Position);
					KillFloorTweenKey(fl, TweenType.Rotation);
					if (fl.floorRenderer != null && !_origSortingOrder.ContainsKey(fl))
						_origSortingOrder[fl] = fl.floorRenderer.sortingOrder;
					fl.MoveToBack();
					float r = anim == TrackAnimationType2.Scatter ? 4f : 8f;
					fl.transform.position += new Vector3(UnityEngine.Random.Range(-r, r), UnityEngine.Random.Range(-r, r));
					fl.tweenRot.z = UnityEngine.Random.Range(-75f, 75f);
					fl.transform.eulerAngles = fl.tweenRot;
					break;
				case TrackAnimationType2.Shrink:
					KillFloorTweenKey(fl, TweenType.Scale);
					fl.transform.localScale = Vector3.zero;
					break;
				case TrackAnimationType2.Shrink_Spin:
					KillFloorTweenKey(fl, TweenType.Scale);
					KillFloorTweenKey(fl, TweenType.Rotation);
					fl.transform.localScale = Vector3.zero;
					fl.tweenRot.z = -180f;
					fl.transform.eulerAngles = fl.tweenRot;
					break;
				case TrackAnimationType2.Fade:
					KillFloorTweenKey(fl, TweenType.Opacity);
					fl.SetOpacity(0f);
					break;
			}
			_touchedFloors.Add(fl);
		}

		private static void RebuildEmptyDecorations(scrDecorationManager dm)
		{
			_emptyDecorations.Clear();
			var all = dm.allDecorations;
			var defaultSprite = dm.defaultSprite;
			if (all != null)
			{
				for (int i = 0; i < all.Count; i++)
				{
					var dec = all[i];
					if (dec is not scrVisualDecoration vis) continue;
					var ev = vis.sourceLevelEvent;
					if (ev == null || ev.eventType != LevelEventType.AddDecoration) continue;
					string? img = ev["decorationImage"] as string;
					if (string.IsNullOrEmpty(img) || (vis.spriteRenderer != null && vis.spriteRenderer.sprite == defaultSprite))
					{
						_emptyDecorations.Add(vis);
					}
				}
			}
			_emptyDecosDirty = false;
		}

		private static void RebuildPositionTrackCache(List<LevelEvent>? events)
		{
			_positionTrackEvents.Clear();
			_hasEditorOnlyPositionTrack = false;
			if (events != null)
			{
				for (int i = 0; i < events.Count; i++)
				{
					var ev = events[i];
					if (ev == null || ev.eventType != LevelEventType.PositionTrack) continue;
					if (ev.active && ev.TryGet<bool>("editorOnly", out var eo) && eo)
						_hasEditorOnlyPositionTrack = true;
					if (ev.floor > 0)
						_positionTrackEvents.Add(ev);
				}
			}
			_positionTrackDirty = false;
		}

		#endregion

		#region Lifecycle & Cache Invalidation Patches

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.Play))]
		public static class EditorPlayPatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (!IsActive) return;
				_enterWatch.Restart();
				_diagRemakeMs = _diagAssetsMs = _diagApplyMs = _diagPrepVfxMs = _diagDecoResetMs = _diagCollidersMs = 0;
				_inFastEnterPlay = true;
				_fastExitResetUsed = false;
				_touchedDecorations.Clear();
				_touchedFloors.Clear();
				_recoloredFloors.Clear();
				_litFloors.Clear();
				_origSortingOrder.Clear();
				EnsureVirtualHosts();

				var ed = scnEditor.instance;
				if (ed != null && _positionTrackDirty)
					RebuildPositionTrackCache(ed.events);

				// Charts with editorOnly PositionTrack events need vanilla RemakePath + Part 1
				// so editor-only offsets are removed during play and restored on exit.
				if (_hasEditorOnlyPositionTrack)
				{
					_floorsCleanForPlay = false;
				}
				else if (!_floorsCleanForPlay && !Main.Settings.optimizer.skipEventIfPaused)
				{
					if (ed != null && ed.floors != null && ed.floors.Count > 1
						&& (_editorUnsavedChangesRef == null || !_editorUnsavedChangesRef(ed))
						&& ed.floors[0] != null && GetCachedChangeTrack(ed.floors[0]) != null)
					{
						_floorsCleanForPlay = true;
						_assetsDirty = false;
						_lastPart1Pitch = scrConductor.instance != null && scrConductor.instance.song != null
							? scrConductor.instance.song.pitch : 1f;
					}
				}
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				if (_inFastEnterPlay)
				{
					_inFastEnterPlay = false;
					_interceptApplyEventForVirtual = false;
					Main.Logger?.Log(
						$"[PlayTransition] Enter Play: {_enterWatch.ElapsedMilliseconds} ms "
						+ $"(remake={_diagRemakeMs}ms, assets={_diagAssetsMs}ms, apply={_diagApplyMs}ms, "
						+ $"prepVfx={_diagPrepVfxMs}ms, decoReset={_diagDecoResetMs}ms, colliders={_diagCollidersMs}ms | "
						+ $"realFx={_cachedRealEffects.Count}, virtualFx={_virtualCount}, "
						+ $"trackSegs={_trackTimeline.SegmentCount}, trackFloors={_trackTimeline.AnimatedFloorCount}, "
						+ $"floorsClean={_floorsCleanForPlay}, vfxCached={_vfxCacheValid})");
				}
				return __exception;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.SwitchToEditMode))]
		public static class EditorSwitchToEditModePatch
		{
			[HarmonyPrefix]
			public static void Prefix(bool clsToEditor)
			{
				if (!IsActive) return;
				if (clsToEditor)
				{
					ResetAllCaches();
					return;
				}
				_exitWatch.Restart();
				_diagResetSceneMs = _diagDecoResetMs = _diagCollidersMs = 0;
				_diagTouchedDecoCount = 0;
				_diagTouchedFloorCount = 0;
				_inFastExitPlay = true;
				_fastExitResetUsed = false;
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				if (_inFastExitPlay)
				{
					_inFastExitPlay = false;
					_fastExitResetUsed = false;
					Main.Logger?.Log(
						$"[PlayTransition] Exit Play: {_exitWatch.ElapsedMilliseconds} ms "
						+ $"(resetScene={_diagResetSceneMs}ms, decoReset={_diagDecoResetMs}ms, colliders={_diagCollidersMs}ms | "
						+ $"touchedDeco={_diagTouchedDecoCount}, touchedFloor={_diagTouchedFloorCount})");
				}
				return __exception;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(Resources), nameof(Resources.UnloadUnusedAssets))]
		public static class SkipUnloadUnusedAssetsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(ref AsyncOperation? __result)
			{
				if (FastExitResetActive && IsActive)
				{
					__result = null;
					return false;
				}
				return true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.SaveState))]
		public static class SaveStateDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix(bool dataHasChanged)
			{
				if (!dataHasChanged) return;
				InvalidateVfxAndTrackCache();
				_floorsCleanForPlay = false;
				_assetsDirty = true;
				_positionTrackDirty = true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.OpenLevel), new[] { typeof(string) })]
		public static class OpenLevelResetPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => ResetAllCaches();
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.NewLevel))]
		public static class NewLevelResetPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => ResetAllCaches();
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.UndoOrRedo))]
		public static class UndoOrRedoResetPatch
		{
			[HarmonyPrefix]
			public static void Prefix() => ResetAllCaches();
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame))]
		public static class ScnGameResetPatch
		{
			[HarmonyPatch(nameof(scnGame.LoadLevel))]
			[HarmonyPatch(nameof(scnGame.LoadAndPlayLevel))]
			[HarmonyPatch("OnDestroy")]
			[HarmonyPrefix]
			public static void Prefix() => ResetAllCaches();
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.ApplyEventsToFloors))]
		public static class EditorApplyEventsDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (!_inFastEnterPlay && !_inFastExitPlay)
				{
					InvalidateVfxAndTrackCache();
					_positionTrackDirty = true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.RemakePath), new[] { typeof(bool), typeof(bool) })]
		public static class ScnGameRemakePathDirtyPatch
		{
			[HarmonyPrefix]
			public static void Prefix(bool remakeLevel)
			{
				if (remakeLevel && !_inFastEnterPlay && !_inFastExitPlay)
				{
					InvalidateVfxAndTrackCache();
					_floorsCleanForPlay = false;
					_positionTrackDirty = true;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration))]
		public static class CreateDecorationDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix(scrDecorationManager __instance, int index)
			{
				_emptyDecosDirty = true;
				if (IsActive && ADOBase.isLevelEditor && __instance.allDecorations != null && __instance.allDecorations.Count > 0)
				{
					int idx = index >= 0 && index < __instance.allDecorations.Count
						? index
						: __instance.allDecorations.Count - 1;
					var dec = __instance.allDecorations[idx];
					if (dec != null)
					{
						DisableDecorationCollider(dec);
						_collidersDisabled = true;
					}
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations))]
		public static class ClearDecorationsDirtyPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				_emptyDecosDirty = true;
				_emptyDecorations.Clear();
				_tempEnabledBoxColliders.Clear();
				_tempEnabledObjectDecos.Clear();
				_collidersDisabled = IsActive;
				_allCollidersKnownDisabled = IsActive;
			}
		}

		#endregion

		#region Enter Play Mode Fast Paths

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), nameof(scnEditor.RemakePath), new[] { typeof(bool), typeof(bool) })]
		public static class EditorRemakePathFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance, bool applyEventsToFloors, bool remakeLevel)
			{
				if (!IsActive) return true;
				if (!_inFastEnterPlay)
				{
					if (!_inFastExitPlay && remakeLevel)
					{
						InvalidateVfxAndTrackCache();
						_positionTrackDirty = true;
					}
					return true;
				}

				if (!applyEventsToFloors && _floorsCleanForPlay && !__instance.levelData.isOldLevel)
				{
					long t0 = _enterWatch.ElapsedMilliseconds;
					ADOBase.conductor.SetupConductorWithLevelData(__instance.levelData);
					scrConductor.instance.countdownTicks = __instance.levelData.countdownTicks;
					_diagRemakeMs += _enterWatch.ElapsedMilliseconds - t0;
					return false;
				}
				return true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ReloadAssets))]
		public static class ReloadAssetsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnGame __instance, bool force, bool reloadDecorations)
			{
				if (!IsActive || !ADOBase.isLevelEditor || force) return true;

				// On Exit Play: vanilla ResetScene calls ReloadAssets(false, false) which wipes ALL textures
				// right before ResetDecorations() reloads them synchronously from disk. Skip completely,
				// but only when ResetSceneFastPatch actually took the fast exit path.
				if (FastExitResetActive)
					return false;

				if (!_inFastEnterPlay)
					return true;

				long t0 = _enterWatch.ElapsedMilliseconds;
				bool songReady = string.IsNullOrEmpty(__instance.levelData.songFilename)
					|| (scrConductor.instance != null && scrConductor.instance.song != null && scrConductor.instance.song.clip != null);

				if (!_assetsDirty && songReady)
				{
					if (scrCamera.instance != null && scrCamera.instance.Bgcamstatic != null)
						scrCamera.instance.Bgcamstatic.backgroundColor = __instance.levelData.backgroundColor;
					__instance.SetStartingBG();
					_diagAssetsMs += _enterWatch.ElapsedMilliseconds - t0;
					return false;
				}

				// Dirty assets path: refresh without MarkAllUnused()/Unload() and without duplicate ResetDecorations()
				__instance.ReloadSong(false);
				__instance.UpdateBackgroundSprites();
				__instance.UpdateFloorSprites();
				__instance.SetBackground();
				__instance.ReloadCustomSounds(false);
				_assetsDirty = false;
				_diagAssetsMs += _enterWatch.ElapsedMilliseconds - t0;
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ApplyEventsToFloors),
			new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) })]
		public static class ApplyEventsFastPatch
		{
			[HarmonyPriority(Priority.Last)]
			[HarmonyPrefix]
			public static bool Prefix(List<scrFloor> floors, LevelData levelData, scrLevelMaker lm, List<LevelEvent> events)
			{
				_applyEventsVanillaEntered = false;
				_interceptApplyEventForVirtual = false;

				if (!IsActive || !ADOBase.isLevelEditor)
				{
					_applyEventsVanillaEntered = true;
					return true;
				}

				bool isPaused = scrController.instance != null && scrController.instance.paused;
				if (!_inFastEnterPlay || isPaused)
				{
					_applyEventsVanillaEntered = true;
					return true;
				}

				float bpm = levelData.bpm;
				float pitch = scrConductor.instance.song.pitch;
				if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying)
					pitch *= GCS.currentSpeedTrial;

				// Fast path 1: VFX cache hit (2nd+ Play)
				if (IsCacheValid(levelData, floors, events, bpm, pitch))
				{
					long t0 = _enterWatch.ElapsedMilliseconds;
					ResetRealEffectsTriggered();
					_virtualCursor = 0;
					_diagApplyMs += _enterWatch.ElapsedMilliseconds - t0;
					return false;
				}

				// Fast path 2: Cold VFX build when Part 1 floor properties are already clean
				if (_floorsCleanForPlay && !levelData.isOldLevel && floors.Count > 0)
				{
					_subWatch.Restart();
					if (!Mathf.Approximately(pitch, _lastPart1Pitch))
					{
						double invPitch = pitch != 0f ? 1.0 / pitch : 1.0;
						for (int i = 1; i < floors.Count; i++)
							floors[i].entryTimePitchAdj = floors[i].entryTime * invPitch;
						_lastPart1Pitch = pitch;
					}
					if (_vfxEverBuilt)
						DestroyCachedRealEffects(floors);

					BuildFastVfxPart2(floors, levelData, lm, events, bpm, pitch);
					_diagApplyMs += _subWatch.ElapsedMilliseconds;
					return false;
				}

				// Fallback: Part 1 not yet clean (first load or after edit). Let vanilla Part 1 run,
				// but intercept ApplyEvent to virtualize MoveDecorations/MoveTrack.
				_subWatch.Restart();
				_applyEventsVanillaEntered = true;
				_interceptApplyEventForVirtual = true;
				_virtualCount = 0;
				_virtualCursor = 0;
				_virtualAppearSetups.Clear();
				_trackTimeline.Clear();
				_pendingTrackMoves.Clear();
				_pendingTrackAppears.Clear();
				_pendingTrackDisappears.Clear();
				_excludedTrackFloors.Clear();
			_excludedAppearFloors.Clear();
				_trackTimelineBuilt = false;
				_virtualFloors = floors;
				_virtualBpm = bpm;
				_virtualPitch = pitch;
				_virtualHasHitboxDecos = scrDecorationManager.instance != null
					&& scrDecorationManager.instance.hitboxEventTagDecorations != null
					&& scrDecorationManager.instance.hitboxEventTagDecorations.Count > 0;
				_virtualHitboxDict = scrDecorationManager.instance?.hitboxEventTagDecorations;

				// Build lightweight conditional & input-event floor sets for ApplyEvent filter
				_virtualCondMap = null;
				_virtualInputEventFloors = null;
				for (int i = 0; i < events.Count; i++)
				{
					var ev = events[i];
					if (!ev.active) continue;
					if (ev.eventType == LevelEventType.SetConditionalEvents)
					{
						_virtualCondMap ??= new Dictionary<int, string[]>();
						if (!_virtualCondMap.ContainsKey(ev.floor))
							_virtualCondMap[ev.floor] = Array.Empty<string>();
					}
					else if (ev.eventType == LevelEventType.SetInputEvent)
					{
						_virtualInputEventFloors ??= new HashSet<int>();
						_virtualInputEventFloors.Add(ev.floor);
					}
				}
				return true;
			}

			[HarmonyPostfix]
			public static void Postfix(List<scrFloor> floors, LevelData levelData, List<LevelEvent> events)
			{
				if (!_applyEventsVanillaEntered) return;
				_applyEventsVanillaEntered = false;

				float pitch = scrConductor.instance != null && scrConductor.instance.song != null
					? scrConductor.instance.song.pitch : 1f;
				if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying)
					pitch *= GCS.currentSpeedTrial;

				_floorsCleanForPlay = true;
				_lastPart1Pitch = pitch;

				if (_interceptApplyEventForVirtual)
				{
					_interceptApplyEventForVirtual = false;
					SortVirtualTimeline();
					_vfxCacheValid = true;
					_vfxEverBuilt = true;
					_appearEffectsBuilt = false;
					_virtualAppearSetups.Clear();
					_cachedLevelData = levelData;
					_cachedFirstFloor = floors.Count > 0 ? floors[0] : null;
					_cachedFloorCount = floors.Count;
					_cachedEventCount = events.Count;
					_cachedPitch = pitch;
					_cachedBpm = levelData.bpm;
					_diagApplyMs += _subWatch.ElapsedMilliseconds;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ApplyEvent))]
		public static class ApplyEventVirtualInterceptPatch
		{
			private const float DegToRadOverPi = (Mathf.PI / 180f) / Mathf.PI;

			[HarmonyPrefix]
			public static bool Prefix(LevelEvent evnt, float bpm, float pitch, List<scrFloor> floors, float offset, int? customFloorID, ref ffxPlusBase? __result)
			{
				if (!_interceptApplyEventForVirtual) return true;
				int floorID = customFloorID ?? evnt.floor;
				if (floorID < 0 || floorID >= floors.Count) return true;

				if (!IsEventEligibleForVirtual(evnt, floorID, _virtualCondMap, _virtualInputEventFloors, _virtualHasHitboxDecos, _virtualHitboxDict))
				{
					if (evnt.eventType == LevelEventType.MoveTrack)
						ExcludeMoveTrackFloors(evnt, floorID, floors);
					return true;
				}

				var fl = floors[floorID];
				evnt.TryGet<float>("angleOffset", out var angleOffset);
				float degOff = angleOffset + offset;
				float speed = fl.speed;
				double startTime = fl.entryTime + (double)(degOff * DegToRadOverPi * (60f / (bpm * speed)));
				float crotchet = 60f / (bpm * pitch * speed);
				if (evnt.eventType == LevelEventType.MoveTrack)
				{
					if (UseTrackTimeline && CanCompileMoveTrack(evnt, floorID, floors))
					{
						bool maxVfxOnly = false;
						evnt.TryGetAndSet("maxVfxOnly", ref maxVfxOnly);
						float durSong = evnt.GetFloat("duration") * (60f / (bpm * speed));
						_pendingTrackMoves.Add(new CompiledTrackTimeline.RawMoveTrackInput
						{
							StartTime = startTime,
							SeqID = floorID,
							Order = _pendingTrackMoves.Count,
							Event = evnt,
							DurationSong = durSong,
							MaxVfxOnly = maxVfxOnly
						});
						__result = null;
						return false;
					}
					if (UseTrackTimeline)
						ExcludeMoveTrackFloors(evnt, floorID, floors);
				}
				AppendVirtualEntry(new VirtualVfxEntry
				{
					StartTime = startTime,
					SeqID = floorID,
					Order = _virtualCount,
					Event = evnt,
					Crotchet = crotchet,
					DegreeOffset = degOff,
					Kind = evnt.eventType == LevelEventType.MoveTrack ? KindMoveTrack : KindMoveDeco
				});
				__result = null;
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.PrepVfx),
			new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) })]
		public static class PrepVfxFastPatch
		{
			private static readonly MethodInfo? _getFloorCondMethod =
				AccessTools.Method(typeof(scnGame), "GetFloorConditionalEvents", new[] { typeof(scrFloor) });

			[HarmonyPrefix]
			public static bool Prefix(List<scrFloor> floors, int seqID, List<LevelEvent>? events, bool remakeFloors)
			{
				if (!IsActive || !ADOBase.isLevelEditor || !_inFastEnterPlay)
					return true;

				long t0 = _enterWatch.ElapsedMilliseconds;
				var vfx = scrVfxPlus.instance;
				vfx.Reset();
				_virtualCursor = 0;

				bool needAppear = !_appearEffectsBuilt;
				bool collectReal = needAppear || _cachedRealEffects.Count == 0;
				bool addedVirtualAppear = false;
				if (collectReal)
				{
					_cachedRealEffects.Clear();
					_cachedRunOnHitEffects.Clear();
				}
				if (needAppear)
				{
					_virtualAppearSetups.Clear();
				}

				// Note: CustomBackground events are already handled by PrepVfx on cold build when events != null.
				// Only run vanilla CustomBackground loop on cold build if events contains any.
				List<LevelEvent>[]? bgByFloor = null;
				bool hasCustomBg = false;
				if (needAppear && remakeFloors && events != null)
				{
					for (int i = 0; i < events.Count; i++)
					{
						var ev = events[i];
						if (ev.eventType == LevelEventType.CustomBackground && ev.TryGet<string>("bgImage", out var bg) && !string.IsNullOrEmpty(bg))
						{
							hasCustomBg = true;
							break;
						}
					}
					if (hasCustomBg)
					{
						bgByFloor = new List<LevelEvent>[floors.Count];
						for (int i = 0; i < bgByFloor.Length; i++)
							bgByFloor[i] = new List<LevelEvent>();
						for (int i = 0; i < events.Count; i++)
						{
							var ev = events[i];
							if (ev.floor >= 0 && ev.floor < bgByFloor.Length)
								bgByFloor[ev.floor].Add(ev);
						}
					}
				}

				var cond = scrConductor.instance;
				float bpm = cond.bpm;
				float pitch = cond.song != null && cond.song.pitch != 0f ? cond.song.pitch : 1f;
				var effects = vfx.effects;
				int floorCount = floors.Count;

				for (int i = 0; i < floorCount; i++)
				{
					var floor = floors[i];
					if (floor == null) continue;

					if (_floorsCleanForPlay)
					{
						floor.UpdateCommentGlow(false);
						if (IsPauseSensitiveFloorIcon(floor.floorIcon))
							floor.UpdateIconSprite();
						if (!needAppear && floor.opacityVal != 1f)
							floor.SetOpacity(floor.opacityVal);
					}

					if (needAppear)
					{
						var ct = GetCachedChangeTrack(floor);
						if (ct != null)
						{
							if (_floorsCleanForPlay)
							{
								// Skip redundant ColorFloor/SetTrackStyle (floors already have initial colors/styles).
								if (ct.texture != null && floor.customTexture != ct.texture)
									floor.customTexture = ct.texture;
								if (remakeFloors)
								{
									if (ct.animationType != TrackAnimationType.None)
									{
										if (ct.animationType == TrackAnimationType.Extend)
										{
											var app = floor.gameObject.AddComponent<ffxFloorAppearPlus>();
											if (floor.seqID != 0 && floor.seqID - 1 < floorCount)
												app.prevFloor = floors[floor.seqID - 1];
											app.tilesAhead = ct.tilesAhead;
											app.animType = ct.animationType;
											app.SetStartTime(bpm);
											floor.plusEffects.Add(app);
											_excludedAppearFloors.Add(floor.seqID);
										}
										else
										{
											bool dropRise = ct.animationType == TrackAnimationType.Drop || ct.animationType == TrackAnimationType.Rise;
											float beatSec = 60f / (bpm * floor.speed);
											float ahead = dropRise ? ct.tilesAhead * 2f : ct.tilesAhead;
											double st = Mathf.Max((float)floor.entryTime - ahead * beatSec, 0f);
											float durSong = dropRise ? (beatSec * ct.tilesAhead) : Mathf.Min(beatSec * 0.5f, 0.5f * pitch);
											if (UseTrackTimeline)
											{
												_pendingTrackAppears.Add(new CompiledTrackTimeline.RawAppearInput
												{
													StartTime = st,
													SeqID = floor.seqID,
													DurationSong = durSong,
													AnimType = ct.animationType
												});
											}
											else
											{
												AppendVirtualEntry(new VirtualVfxEntry
												{
													StartTime = st,
													SeqID = floor.seqID,
													Order = _virtualCount,
													Duration = dropRise ? (beatSec / pitch * ct.tilesAhead) : Mathf.Min(beatSec / pitch * 0.5f, 0.5f),
													AnimType = (int)ct.animationType,
													Kind = KindFloorAppear
												});
												_virtualAppearSetups.Add(new VirtualAppearSetup
												{
													StartTime = st,
													SeqID = floor.seqID,
													AnimType = ct.animationType
												});
												addedVirtualAppear = true;
											}
										}
									}
									if (ct.animationType2 != TrackAnimationType2.None && floor.seqID != floorCount - 1 && floor.nextfloor != null)
									{
										float beatSec = 60f / (bpm * floor.speed);
										double st = (float)floor.nextfloor.entryTime + ct.tilesBehind * beatSec;
										float durSong = Mathf.Min(beatSec * 0.5f, 0.5f * pitch);
										if (UseTrackTimeline)
										{
											_pendingTrackDisappears.Add(new CompiledTrackTimeline.RawDisappearInput
											{
												StartTime = st,
												SeqID = floor.seqID,
												DurationSong = durSong,
												AnimType = ct.animationType2
											});
										}
										else
										{
											AppendVirtualEntry(new VirtualVfxEntry
											{
												StartTime = st,
												SeqID = floor.seqID,
												Order = _virtualCount,
												Duration = Mathf.Min(beatSec / pitch * 0.5f, 0.5f),
												AnimType = (int)ct.animationType2,
												Kind = KindFloorDisappear
											});
											addedVirtualAppear = true;
										}
									}
								}
							}
							else
							{
								ct.PrepFloor(remakeFloors);
							}
						}
						floor.startPos = floor.transform.position;
						if (floor.opacityVal != 1f)
							floor.SetOpacity(floor.opacityVal);
					}

					if (hasCustomBg && bgByFloor != null)
					{
						AddCustomBgEffectsForFloor(floor, bgByFloor[i], bpm);
					}

					if (floor.hasConditionalChange && _getFloorCondMethod != null)
					{
						var condSets = _getFloorCondMethod.Invoke(null, new object[] { floor }) as IReadOnlyList<HashSet<ffxPlusBase>>;
						if (condSets != null)
						{
							for (int c = 0; c < condSets.Count; c++)
								condSets[c].Clear();

							var pe = floor.plusEffects;
							for (int j = 0; j < pe.Count; j++)
							{
								var fx = pe[j];
								if (fx == null) continue;
								bool isCond = false;
								if (fx.conditionalInfo != null)
								{
									for (int c = 0; c < fx.conditionalInfo.Length && c < condSets.Count; c++)
									{
										if (fx.conditionalInfo[c])
										{
											condSets[c].Add(fx);
											isCond = true;
										}
									}
								}
								if (isCond)
								{
									fx.triggered = true;
									if (collectReal) _cachedRealEffects.Add(fx);
								}
								else if (fx.runManually)
								{
									fx.triggered = true;
									if (collectReal) _cachedRealEffects.Add(fx);
								}
								else if (!fx.runOnHit)
								{
									fx.triggered = false;
									effects.Add(fx);
									if (collectReal) _cachedRealEffects.Add(fx);
								}
								else if (collectReal)
								{
									fx.triggered = false;
									_cachedRunOnHitEffects.Add(fx);
								}

								if (fx is ffxSetInputEventPlus)
									fx.PrepVfx();
							}
						}
					}
					else
					{
						var pe = floor.plusEffects;
						for (int j = 0; j < pe.Count; j++)
						{
							var fx = pe[j];
							if (fx == null) continue;
							if (fx.runManually)
							{
								fx.triggered = true;
								if (collectReal) _cachedRealEffects.Add(fx);
							}
							else if (!fx.runOnHit)
							{
								fx.triggered = false;
								effects.Add(fx);
								if (collectReal) _cachedRealEffects.Add(fx);
							}
							else if (collectReal)
							{
								fx.triggered = false;
								_cachedRunOnHitEffects.Add(fx);
							}

							if (fx is ffxSetInputEventPlus)
								fx.PrepVfx();
						}
					}
				}

				if (addedVirtualAppear)
					SortVirtualTimeline();

				if (!_trackTimelineBuilt && UseTrackTimeline && (_pendingTrackMoves.Count > 0 || _pendingTrackAppears.Count > 0 || _pendingTrackDisappears.Count > 0))
				{
					bool useCustomFull = !ADOBase.isOfficialLevel && !Persistence.forceVisualSettings;
					VisualEffects veBuild = useCustomFull ? VisualEffects.Full : ADOBase.controller.visualEffects;
					bool allowMaxVfx = veBuild != VisualEffects.Minimum;
					_trackTimeline.Build(
						floors,
						_pendingTrackMoves,
						_pendingTrackAppears,
						_pendingTrackDisappears,
						_excludedTrackFloors,
						ADOBase.controller.tileSize,
						allowMaxVfx,
						_excludedAppearFloors);
					_trackTimelineBuilt = true;
				}
				else if (!_trackTimelineBuilt)
				{
					_trackTimelineBuilt = true;
				}

				if (seqID > 0)
				{
					int clamped = seqID < floorCount ? seqID : floorCount - 1;
					scrFloor? cpFloor = null;
					for (int i = clamped; i >= 0; i--)
					{
						if (floors[i] != null && floors[i].onCheckpointEffects.Count > 0)
						{
							cpFloor = floors[i];
							break;
						}
					}
					if (cpFloor != null)
					{
						foreach (var cpFx in cpFloor.onCheckpointEffects)
						{
							if (cpFx == null) continue;
							cpFx.triggered = false;
							effects.Add(cpFx);
						}
					}
				}

				StableSortRealEffects(effects);

				if (seqID == 0)
					vfx.ScrubToTime(0f);

				_appearEffectsBuilt = true;
				_diagPrepVfxMs += _enterWatch.ElapsedMilliseconds - t0;
				return false;
			}

			private static void AddCustomBgEffectsForFloor(scrFloor floor, List<LevelEvent> list, float bpm)
			{
				if (list.Count == 0) return;
				Dictionary<string, Tuple<int, float>>? repeatDict = null;
				string[]? condTags = null;
				bool hasCond = false;

				for (int i = 0; i < list.Count; i++)
				{
					var ev = list[i];
					if (ev.eventType == LevelEventType.RepeatEvents)
					{
						repeatDict ??= new Dictionary<string, Tuple<int, float>>();
						int reps = ev.GetInt("repetitions");
						float interval = ev.GetFloat("interval");
						string[] tags = (ev.GetString("tag") ?? "").Split(SpaceSep);
						var tup = new Tuple<int, float>(reps, interval);
						for (int t = 0; t < tags.Length; t++)
							repeatDict[tags[t]] = tup;
					}
					else if (ev.eventType == LevelEventType.SetConditionalEvents)
					{
						condTags ??= new string[9];
						for (int c = 0; c < condTags.Length; c++)
							condTags[c] = ev.GetString(ConditionalEventTags[c]);
						hasCond = true;
					}
				}

				for (int i = 0; i < list.Count; i++)
				{
					var ev = list[i];
					if (!ev.TryGet<string>("bgImage", out var bgPath) || string.IsNullOrEmpty(bgPath))
						continue;

					int reps = 0;
					float interval = 0f;
					if (repeatDict != null)
					{
						string[] tags = (ev.GetString("eventTag") ?? "").Split(SpaceSep);
						for (int t = 0; t < tags.Length; t++)
						{
							if (repeatDict.TryGetValue(tags[t], out var tup))
							{
								reps = tup.Item1;
								interval = tup.Item2;
								break;
							}
						}
					}

					for (int r = 0; r <= reps; r++)
					{
						var bg = floor.gameObject.AddComponent<ffxCustomBackgroundPlus>();
						bg.SetStartTime(bpm, ev.GetFloat("angleOffset") + interval * r * 180f);
						bg.color = ev.GetColor("color");
						bg.filePath = bgPath;
						bg.imageColor = ev.GetColor("imageColor");
						Vector2 parallax = ev.Get<Vector2>("parallax");
						bg.parallax = ev.info.propertiesInfo["parallax"].CheckIfEnabled(ev, null) ? (parallax / 100f) : Vector2.one;
						BgDisplayMode mode = (BgDisplayMode)ev["bgDisplayMode"];
						bg.tiled = mode == BgDisplayMode.Tiled;
						bg.fitScreen = mode != BgDisplayMode.Unscaled;
						bg.scalingRatio = (float)ev.GetInt("scalingRatio") / 100f;
						bg.looping = ev.GetBool("loopBG");
						bg.lockRot = ev.GetBool("lockRot");
						bg.imageSmoothing = ev.GetBool("imageSmoothing");
						floor.plusEffects.Add(bg);
						if (hasCond && condTags != null)
						{
							bool[] info = new bool[9];
							string evTag = ev.GetString("eventTag");
							for (int c = 0; c < condTags.Length; c++)
								info[c] = !condTags[c].IsNoneConditionalTag() && evTag == condTags[c];
							bg.conditionalInfo = info;
							break;
						}
					}
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "DrawHolds")]
		public static class EditorDrawHoldsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(bool unfillHolds)
			{
				if (!IsActive) return true;
				if (_inFastEnterPlay && _floorsCleanForPlay)
					return false;

				if (FastExitResetActive && unfillHolds && _vfxCacheValid)
				{
					var lm = scrLevelMaker.instance;
					var holdGOs = lm != null && _lmHoldGOsRef != null ? _lmHoldGOsRef(lm) : null;
					if (holdGOs == null || holdGOs.Count == 0)
						return false;

					for (int i = 0; i < holdGOs.Count; i++)
					{
						var go = holdGOs[i];
						if (go == null) continue;
						var hr = go.GetComponent<scrHoldRenderer>();
						if (hr != null) hr.Unfill();
					}
					return false;
				}
				return true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "DrawMultiPlanet")]
		public static class EditorDrawMultiPlanetFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix()
			{
				if (!IsActive) return true;
				if (_inFastEnterPlay && _floorsCleanForPlay)
					return false;
				// On exit, always let vanilla rebuild the editor's dummy planets/lines:
				// gameplay may have consumed them, and skipping left the editor without them.
				return true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "DrawFloorNums")]
		public static class EditorDrawFloorNumsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance)
			{
				if (!IsActive) return true;
				if (_inFastExitPlay && !__instance.showFloorNums)
					return false;
				return true;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "DrawFloorOffsetLines")]
		public static class EditorDrawFloorOffsetLinesFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance)
			{
				if (!IsActive || !_inFastExitPlay) return true;
				if (_positionTrackDirty)
					RebuildPositionTrackCache(__instance.events);

				var floorConnectorGOs = _editorFloorConnectorGOsRef?.Invoke(__instance);
				if (floorConnectorGOs != null)
				{
					for (int i = 0; i < floorConnectorGOs.Count; i++)
					{
						if (floorConnectorGOs[i] != null)
							UnityEngine.Object.Destroy(floorConnectorGOs[i]);
					}
					floorConnectorGOs.Clear();
				}

				if (_positionTrackEvents.Count == 0)
					return false;

				var floorConnectors = _editorFloorConnectorsRef?.Invoke(__instance);
				var lineMaterial = _editorLineMaterialRef?.Invoke(__instance);
				if (floorConnectors == null || lineMaterial == null || floorConnectorGOs == null)
					return true;

				Color lineGreen = _editorLineGreenRef != null ? _editorLineGreenRef(__instance) : Color.green;
				Color lineYellow = _editorLineYellowRef != null ? _editorLineYellowRef(__instance) : Color.yellow;
				Color linePurple = _editorLinePurpleRef != null ? _editorLinePurpleRef(__instance) : Color.magenta;
				Color lineBlue = _editorLineBlueRef != null ? _editorLineBlueRef(__instance) : Color.blue;

				var floors = __instance.floors;
				int lastFloor = -2;
				Vector3 accum = Vector3.zero;
				float tileSize = ADOBase.controller.tileSize;
				float baseX = ADOBase.controller.baseFloorDimensions.x;

				for (int i = 0; i < _positionTrackEvents.Count; i++)
				{
					var ev = _positionTrackEvents[i];
					int num = ev.floor;
					if (num <= 0 || num >= floors.Count) continue;
					if ((floors[num].prevfloor != null && floors[num].prevfloor.holdLength > -1) || ev.Get("justThisTile", false))
						continue;
					if (num != lastFloor)
						accum = Vector3.zero;

					Vector2 off = ev.Get<Vector2>("positionOffset") * tileSize;
					Vector3 delta = new Vector3(off.x, off.y, 0f);
					scrFloor prev = floors[num - 1];
					Vector3 pos = prev.transform.position;
					float f = (float)prev.exitangle + Mathf.PI / 2f;
					Vector2 edge = new Vector2(-baseX * Mathf.Cos(f), baseX * Mathf.Sin(f));
					Vector3 p0 = pos + new Vector3(accum.x + edge.x, accum.y + edge.y, 0f);
					Vector3 p1 = new Vector3(p0.x + delta.x, p0.y + delta.y, floors[num].transform.position.z);
					if (Vector3.Distance(p0, p1) < 0.05f) continue;

					var go = new GameObject("Floor connector");
					var lr = go.AddComponent<LineRenderer>();
					lr.positionCount = 2;
					lr.material = lineMaterial;
					lr.textureMode = LineTextureMode.Tile;
					if (ev.GetBool("editorOnly"))
					{
						lr.startColor = lineGreen;
						lr.endColor = lineYellow;
					}
					else
					{
						lr.startColor = linePurple;
						lr.endColor = lineBlue;
					}
					lr.SetPosition(0, p0);
					lr.SetPosition(1, p1);
					lr.startWidth = 0.1f;
					lr.endWidth = 0.1f;
					go.transform.parent = floorConnectors.transform;
					floorConnectorGOs.Add(go);

					Vector2 raw = (Vector2)ev["positionOffset"] * tileSize;
					accum += new Vector3(raw.x, raw.y, 0f);
					lastFloor = num;
				}
				return false;
			}
		}

		#endregion

		#region Virtual VFX Execution (Update & ScrubToTime)

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrVfxPlus), "Update")]
		public static class VfxPlusUpdateVirtualPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrVfxPlus __instance)
			{
				if (!IsActive || !ADOBase.isLevelEditor || (_virtualCount == 0 && !_trackTimeline.HasData))
					return true;
				if (_vfxIndexRef == null || _vfxCondRef == null || _vfxCtrlRef == null)
					return true;

				var ctrl = _vfxCtrlRef(__instance);
				var cond = _vfxCondRef(__instance);
				if (ctrl == null || cond == null || ctrl.paused || !cond.hasSongStarted)
					return false;

				bool useCustomFull = !ADOBase.isOfficialLevel && !Persistence.forceVisualSettings;
				VisualQuality vq = useCustomFull ? (VisualQuality)20 : ADOBase.controller.visualQuality;
				VisualEffects ve = useCustomFull ? VisualEffects.Full : ADOBase.controller.visualEffects;
				bool practiceFailed = GCS.practiceMode && ADOBase.controller.currentState >= States.Fail;

				var effects = __instance.effects;
				int realIdx = _vfxIndexRef(__instance);
				int realCount = effects.Count;
				double songPos = cond.songposition_minusi;
				var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
				if (!practiceFailed && _trackTimeline.HasData)
					_trackTimeline.Update(songPos, _touchedFloors, _origSortingOrder);
				int iter = 0;

				while (realIdx < realCount || _virtualCursor < _virtualCount)
				{
					bool hasReal = realIdx < realCount;
					bool hasVirt = _virtualCursor < _virtualCount;

					ffxPlusBase? nextReal = hasReal ? effects[realIdx] : null;
					if (hasReal && nextReal == null)
						break;

					double realTime = hasReal ? (nextReal!.startTime - nextReal.startEffectOffset) : double.PositiveInfinity;
					double virtTime = hasVirt ? _virtualTimeline[_virtualCursor].StartTime : double.PositiveInfinity;

					bool pickReal;
					if (hasReal && hasVirt)
					{
						if (realTime < virtTime) pickReal = true;
						else if (virtTime < realTime) pickReal = false;
						else
						{
							int realSeq = nextReal!.floor != null ? nextReal.floor.seqID : 0;
							pickReal = realSeq <= _virtualTimeline[_virtualCursor].SeqID;
						}
					}
					else
					{
						pickReal = hasReal;
					}

					if (pickReal)
					{
						if (!nextReal!.triggered)
						{
							if (songPos < realTime) break;
							if (!practiceFailed && IsAllowed(nextReal, vq, ve))
								nextReal.StartEffect();
							nextReal.triggered = true;
						}
						realIdx++;
					}
					else
					{
						if (songPos < virtTime) break;
						if (!practiceFailed && floors != null)
						{
							ref var entry = ref _virtualTimeline[_virtualCursor];
							var host = PrepareVirtualHost(ref entry, floors);
							if (host != null && ((entry.Kind != KindFloorAppear && entry.Kind != KindFloorDisappear) || host.floor != null) && IsAllowed(host, vq, ve))
								host.StartEffect();
							if (host != null)
								CustomEasingEngine.DetachOwner(host);
						}
						_virtualCursor++;
					}

					if (++iter > 1000000) break;
				}

				_vfxIndexRef(__instance) = realIdx;

				// Video playback (matches scrVfxPlus.cs lines 234-258)
				var videoBG = __instance.videoBG;
				if (videoBG != null && videoBG.gameObject.activeSelf && !videoBG.isPlaying && !__instance.hasPlayed && videoBG.isPrepared)
				{
					double vidStart = cond.separateCountdownTime ? cond.crotchetAtStart * ADOBase.conductor.adjustedCountdownTicks : 0.0;
					if (songPos >= vidStart - __instance.vidOffset)
					{
						if (Persistence.visualEffects == VisualEffects.Full)
							videoBG.Play();
						else
							videoBG.Stop();
						__instance.hasPlayed = true;
						videoBG.playbackSpeed = cond.song.pitch;
						videoBG.time = songPos - vidStart + __instance.vidOffset;
						if (ADOBase.customLevel != null)
							ADOBase.customLevel.ShowTutorialBackground(false);
					}
				}

				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrVfxPlus), nameof(scrVfxPlus.ScrubToTime))]
		public static class VfxPlusScrubFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrVfxPlus __instance, float t)
			{
				if (!IsActive || !ADOBase.isLevelEditor)
					return true;
				var effects = __instance.effects;
				if (_virtualCount == 0 && !_trackTimeline.HasData && effects.Count <= 256)
					return true;

				if (_trackTimeline.HasData)
					_trackTimeline.ScrubToTime((double)t, _touchedFloors, _origSortingOrder);

				Stopwatch? scrubSw = t > 0f ? Stopwatch.StartNew() : null;
				int scrubbedReal = 0;
				int scrubbedVirt = 0;

				VisualQuality vq = (!ADOBase.isOfficialLevel && !Persistence.forceVisualSettings)
					? VisualQuality.High : ADOBase.controller.visualQuality;
				VisualEffects ve = (ADOBase.customLevel != null && !Persistence.forceVisualSettings)
					? VisualEffects.Full : ADOBase.controller.visualEffects;

				bool useCustomEasing = Main.Settings.optimizer.enableCustomEasingEngine;
				var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
				int realIdx = 0;
				int realCount = effects.Count;

				while (realIdx < realCount || _virtualCursor < _virtualCount)
				{
					bool hasReal = realIdx < realCount;
					bool hasVirt = _virtualCursor < _virtualCount;
					ffxPlusBase? nextReal = hasReal ? effects[realIdx] : null;
					double realTime = hasReal && nextReal != null ? (nextReal.startTime - nextReal.startEffectOffset) : double.PositiveInfinity;
					double virtTime = hasVirt ? _virtualTimeline[_virtualCursor].StartTime : double.PositiveInfinity;

					bool pickReal;
					if (hasReal && hasVirt)
					{
						if (realTime < virtTime) pickReal = true;
						else if (virtTime < realTime) pickReal = false;
						else
						{
							int realSeq = nextReal != null && nextReal.floor != null ? nextReal.floor.seqID : 0;
							pickReal = realSeq <= _virtualTimeline[_virtualCursor].SeqID;
						}
					}
					else
					{
						pickReal = hasReal;
					}

					if (pickReal)
					{
						if (nextReal == null)
						{
							realIdx++;
							continue;
						}
						if (!nextReal.triggered && realTime > (double)t)
							break;
						if (!nextReal.triggered && IsAllowed(nextReal, vq, ve))
						{
							nextReal.ScrubToTime(t);
							scrubbedReal++;
						}
						realIdx++;
					}
					else
					{
						if (virtTime > (double)t)
							break;
						if (floors != null)
						{
							ref var entry = ref _virtualTimeline[_virtualCursor];
							double entryEnd = entry.StartTime + (double)entry.Duration;
							bool isComplete = (double)t >= entryEnd || Mathf.Approximately(t, (float)entryEnd);

							if (entry.Kind == KindFloorAppear)
							{
								var fl = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
								if (fl != null)
								{
									if (isComplete)
									{
										ApplyCompletedFloorAppear(fl, (TrackAnimationType)entry.AnimType);
									}
									else
									{
										var host = PrepareVirtualHost(ref entry, floors);
										if (host != null && IsAllowed(host, vq, ve))
											host.ScrubToTime(t);
										if (host != null)
											CustomEasingEngine.DetachOwner(host);
									}
									scrubbedVirt++;
								}
							}
							else if (entry.Kind == KindFloorDisappear)
							{
								var fl = entry.SeqID >= 0 && entry.SeqID < floors.Count ? floors[entry.SeqID] : null;
								if (fl != null)
								{
									if (isComplete)
									{
										ApplyCompletedFloorDisappear(fl, (TrackAnimationType2)entry.AnimType);
									}
									else
									{
										var host = PrepareVirtualHost(ref entry, floors);
										if (host != null && IsAllowed(host, vq, ve))
											host.ScrubToTime(t);
										if (host != null)
											CustomEasingEngine.DetachOwner(host);
									}
									scrubbedVirt++;
								}
							}
							else
							{
								var host = PrepareVirtualHost(ref entry, floors);
								if (host != null && IsAllowed(host, vq, ve))
								{
									double hostEnd = host.startTime + (double)host.duration;
									bool hostComplete = (double)t >= hostEnd || Mathf.Approximately(t, (float)hostEnd);
									if (useCustomEasing && hostComplete)
									{
										host.duration = 0f;
										host.StartEffect();
										host.triggered = true;
									}
									else
									{
										host.ScrubToTime(t);
									}
									scrubbedVirt++;
								}
								if (host != null)
									CustomEasingEngine.DetachOwner(host);
							}
						}
						_virtualCursor++;
					}
				}

				// Future real effects with side effects even when startTime > t:
				// - ffxFloorAppearPlus.ScrubToTime always calls FloorSetup()
				// - ffxPlaySound.ScrubToTime clamps startEffectOffset / marks triggered if within 0.1s
				for (int i = realIdx; i < realCount; i++)
				{
					var fx = effects[i];
					if (fx == null || fx.triggered || !IsAllowed(fx, vq, ve)) continue;
					if (fx is ffxFloorAppearPlus appFx)
					{
						appFx.FloorSetup();
						if (appFx.floor != null)
							_touchedFloors.Add(appFx.floor);
					}
					else if (fx is ffxPlaySound psFx)
					{
						psFx.ScrubToTime(t);
					}
				}

				// Run FloorSetup() for future virtual FloorAppear entries (startTime > t);
				// entries with startTime <= t already ran FloorSetup() via host.ScrubToTime(t) above.
				if (_virtualAppearSetups.Count > 0 && floors != null)
				{
					EnsureVirtualHosts();
					var appHost = _virtualFloorAppear!;
					for (int i = 0; i < _virtualAppearSetups.Count; i++)
					{
						var setup = _virtualAppearSetups[i];
						if (setup.StartTime <= (double)t) continue;
						if (setup.SeqID < 0 || setup.SeqID >= floors.Count) continue;
						var fl = floors[setup.SeqID];
						if (fl == null) continue;
						appHost.floor = fl;
						appHost.prevFloor = setup.SeqID > 0 ? floors[setup.SeqID - 1] : null;
						appHost.animType = setup.AnimType;
						appHost.FloorSetup();
						_touchedFloors.Add(fl);
					}
				}

				// O(N) in-place compaction instead of vanilla O(N*K) List.Remove loop
				int write = 0;
				for (int i = 0; i < effects.Count; i++)
				{
					var fx = effects[i];
					if (fx != null && !fx.triggered)
						effects[write++] = fx;
				}
				if (write < effects.Count)
					effects.RemoveRange(write, effects.Count - write);

				if (_vfxIndexRef != null)
					_vfxIndexRef(__instance) = 0;

				if (scrubSw != null)
				{
					scrubSw.Stop();
					Main.Logger?.Log($"[PlayTransition] Scrub(t={t:F2}s): {scrubSw.ElapsedMilliseconds} ms (real={scrubbedReal}, virt={scrubbedVirt})");
				}

				return false;
			}
		}

		#endregion

		#region Exit Play Mode Fast Path (ResetScene)

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ResetScene))]
		public static class ResetSceneFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnGame __instance, bool isResetCustomLevel)
			{
				// Charts with editor-only PositionTrack events shift floors while playing and must be
				// restored from the full RemakePath/ApplyEvents pipeline. The skipEventIfPaused option
				// intentionally keeps the editor preview in its raw initial state, which the fast path
				// cannot reproduce because entering play applies Part 1 events.
				if (!IsActive || !ADOBase.isLevelEditor || !_inFastExitPlay || !isResetCustomLevel || !_vfxCacheValid
					|| _hasEditorOnlyPositionTrack || Main.Settings.optimizer.skipEventIfPaused)
				{
					_fastExitResetUsed = false;
					if (isResetCustomLevel)
					{
						InvalidateVfxAndTrackCache();
						_floorsCleanForPlay = false;
					}
					return true;
				}

				_fastExitResetUsed = true;
				try
				{
					return FastResetCore(__instance);
				}
				catch (Exception ex)
				{
					Main.Logger?.Warning($"[PlayTransition] Fast ResetScene fallback: {ex.Message}");
					_fastExitResetUsed = false;
					InvalidateVfxAndTrackCache();
					_floorsCleanForPlay = false;
					return true;
				}
			}

			private static bool FastResetCore(scnGame __instance)
			{
				long t0 = _exitWatch.ElapsedMilliseconds;
				__instance.isLoading = true;
				scrUIController.instance.txtCountdown.GetComponent<scrCountdown>().CancelGo();
				ADOBase.controller.conditionalFloor = null;
				ADOBase.controller.ResetInputEventFfx();

				// ReloadAssets(false, false) intentionally skipped to preserve cached textures

				scrCamera cam = scrCamera.instance;
				cam.transform.localPosition = cam.transform.position;
				cam.transform.rotation = Quaternion.identity;
				__instance.camParent.transform.position = Vector3.zero;
				__instance.camParent.transform.rotation = Quaternion.identity;
				__instance.camParent.transform.localScale = Vector3.one;
				cam.followMode = true;
				cam.zoomSize = 1f;
				cam.shake = Vector3.zero;
				cam.SetCustomFrameRate(false);
				ADOBase.controller.EnableHallOfMirrors(false);
				cam.Bgcamstatic.backgroundColor = __instance.levelData.backgroundColor;
				cam.GetComponent<VideoBloom>().enabled = false;
				cam.GetComponent<ScreenScroll>().enabled = false;
				var screenTile = cam.GetComponent<ScreenTile>();
				screenTile.enabled = false;
				screenTile.tileX = 1f;
				screenTile.tileY = 1f;
				__instance.DisableFilters();
				__instance.SetStartingBG();
				if (__instance.videoBG != null && __instance.videoBG.isPlaying)
					__instance.videoBG.Stop();
				scrLivesCounter.instance?.Reset();
				if (ADOBase.isLevelEditor && !scrController.instance.paused)
					ADOBase.controller.TogglePauseGame();

				GameObject[] missIndicators = GameObject.FindGameObjectsWithTag("MissIndicator");
				for (int i = 0; i < missIndicators.Length; i++)
					UnityEngine.Object.Destroy(missIndicators[i]);

				foreach (scrPlayer player in ADOBase.playerManager)
					player.missesOnCurrFloor.Clear();

				var typingLetters = ADOBase.controller.typingLetters;
				for (int i = 0; i < typingLetters.Count; i++)
				{
					if (typingLetters[i] != null)
						UnityEngine.Object.Destroy(typingLetters[i].gameObject);
				}
				typingLetters.Clear();

				var tweens = new List<Tween>();
				DOTween.PlayingTweens(tweens);
				for (int i = 0; i < tweens.Count; i++)
				{
					var tw = tweens[i];
					if (tw != null && (_isIndependentUpdateField == null || !(bool)_isIndependentUpdateField.GetValue(tw)))
						tw.Kill();
				}

				if (Main.Settings.optimizer.enableCustomEasingEngine)
					CustomEasingEngine.KillAll(complete: false);

				cam.transform.rotation = Quaternion.identity;
				cam.zoomSize = 1f;
				cam.shake = Vector3.zero;
				__instance.camParent.transform.position = Vector3.zero;
				__instance.camParent.transform.rotation = Quaternion.identity;
				__instance.camParent.transform.localScale = Vector3.one;

				cam.flashPlusRendererBg.material.color = Color.clear;
				cam.flashPlusRendererFg.material.color = Color.clear;
				cam.flashEndscreen.material.color = Color.clear;
				scrVfxPlus.instance.Reset();

				// Skip RemakePath(true, true) — keep floor meshes & cached real ffx components alive!
				ADOBase.conductor.SetupConductorWithLevelData(__instance.levelData);
				scrConductor.instance.countdownTicks = __instance.levelData.countdownTicks;

				// Restore ONLY touched/recolored/lit floors
				foreach (var floor in _touchedFloors)
				{
					if (floor == null) continue;
					floor.moveTweens?.Clear();
					floor.dontChangeMySprite = false;
					floor.extendAnim = -1f;
					floor.ResetToLevelStart();
					if (floor.opacityVal < 0.1f)
						floor.opacity = 0.1f;
					floor.SetIconColor(Color.white);
					var fr = floor.floorRenderer;
					var mat = fr != null ? fr.material : null;
					if (mat != null && mat.HasProperty(AlphaPropId))
						mat.SetFloat(AlphaPropId, floor.opacity);
					if (floor.outlineSprite != null)
						floor.outlineSprite.color = new Color(1f, 1f, 1f, floor.outline ? floor.opacity : 0f);
					if (_floorOpacityLastFrameRef != null)
						_floorOpacityLastFrameRef(floor) = -1f;
				}
				foreach (var kv in _origSortingOrder)
				{
					if (kv.Key != null)
						kv.Key.SetSortingOrder(kv.Value);
				}
				_origSortingOrder.Clear();
				foreach (var kv in _recoloredFloors)
				{
					var floor = kv.Key;
					if (floor == null) continue;
					var snap = kv.Value;
					floor.customTexture = snap.CustomTexture;
					floor.customTextureScale = snap.CustomTextureScale;
					floor.glowMultiplier = snap.GlowMult;
					floor.styleNum = snap.StyleNum;
					floor.UpdateAngle(false);
					var ct = GetCachedChangeTrack(floor);
					if (ct != null) ct.PrepFloor(remakeFloors: false);
					floor.SetTrackStyle(snap.InitialTrackStyle);
				}
				foreach (var floor in _litFloors)
				{
					if (floor == null) continue;
					floor.hasLit = floor.seqID == 0;
					if (floor.floorRenderer is FloorMeshRenderer fmr && fmr.renderer != null)
					{
						// Vanilla rebuilds floors via MakeLevel (FloorMeshRenderer sets the "Floor" layer).
						// The fast path keeps the same renderers, so undo LightUp's "FloorTop" layer change.
						// Using "Default" here put hit floors on a different sorting layer and broke the
						// id-based draw order on the next play.
						if (fmr.renderer.sortingLayerName != "Floor")
							fmr.renderer.sortingLayerName = "Floor";
					}
					if (floor.topGlow != null)
						floor.topGlow.gameObject.SetActive(false);
					if (floor.bottomGlow != null)
						floor.bottomGlow.gameObject.SetActive(false);
					if (!_recoloredFloors.ContainsKey(floor))
						GetCachedChangeTrack(floor)?.PrepFloor(remakeFloors: false);
				}
				_diagTouchedFloorCount = _touchedFloors.Count;
				_touchedFloors.Clear();
				_recoloredFloors.Clear();
				_litFloors.Clear();

				var allFloors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
				if (allFloors != null)
				{
					int totalFloors = allFloors.Count;
					for (int i = 0; i < totalFloors; i++)
					{
						var floor = allFloors[i];
						if (floor == null) continue;
						int expectedOrder = (100 + (totalFloors - i)) * 5;
						if (floor.floorRenderer != null && floor.floorRenderer.sortingOrder != expectedOrder)
							floor.SetSortingOrder(expectedOrder);
						if (IsExitResetFloorIcon(floor.floorIcon))
							floor.UpdateIconSprite();
						ResetFloorRuntimeMaterialState(floor);
					}
				}

				__instance.ResetPlanetsPosition();
				foreach (scrPlayer player in ADOBase.playerManager)
				{
					var avail = player?.planetarySystem?.availablePlanets;
					if (avail == null) continue;
					for (int i = 0; i < avail.Count; i++)
					{
						if (avail[i] != null)
							avail[i].planetScale = 1f;
					}
				}

				ResetRealEffectsTriggered();
				_virtualCursor = 0;
				_trackTimeline.ResetRuntimeState();

				__instance.decManager.ResetDecorations();

				if (ADOBase.controller.txtLevelNameOriginalPosition.HasValue)
				{
					ADOBase.controller.txtLevelName.rectTransform.anchoredPosition = ADOBase.controller.txtLevelNameOriginalPosition.Value;
					ADOBase.controller.txtLevelName.text = ADOBase.controller.originalLevelName;
				}
				ColourScheme cs = scrVfx.instance.currentColourScheme;
				cs.colourText = __instance.levelData.miscSettings.GetColor("defaultTextColor");
				cs.colourTextShadow = __instance.levelData.miscSettings.GetColor("defaultTextShadowColor");
				ffxSetDefaultText.UpdateHudTexts();
				ADOBase.conductor.song.Stop();

				_floorsCleanForPlay = true;
				_diagResetSceneMs += _exitWatch.ElapsedMilliseconds - t0;
				return false;
			}
		}

		#endregion

		#region Dirty-Only Decoration Reset & Sprite Lookup Bypass

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations))]
		public static class EditorDecorationResetFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecorationManager __instance)
			{
				if (!IsActive || !ADOBase.isLevelEditor || (!_inFastEnterPlay && !FastExitResetActive))
					return true;

				var all = __instance.allDecorations;
				if (all == null) return true;

				var tagged = __instance.taggedDecorations;
				bool indicesReady = all.Count == 0 || (tagged != null && tagged.Count > 0);
				if (_touchedDecorations.Count == 0 && indicesReady)
				{
					if (_inFastExitPlay)
					{
						bool hasObjDeco = false;
						for (int i = 0; i < all.Count; i++)
						{
							var dec = all[i];
							if (dec is scrParticleDecoration pDec && pDec.sourceLevelEvent != null)
							{
								if (pDec.particleSystem != null)
									pDec.particleSystem.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
								pDec.ResetParticle(pDec.sourceLevelEvent, restart: true);
							}
							else if (dec is scrObjectDecoration)
							{
								_touchedDecorations.Add(dec);
								hasObjDeco = true;
							}
						}
						if (!hasObjDeco)
							return false;
					}
					else
					{
						return false;
					}
				}

				if (_inFastExitPlay)
				{
					for (int i = 0; i < all.Count; i++)
					{
						if (all[i] is scrObjectDecoration objDec)
							_touchedDecorations.Add(objDec);
					}
				}

				long t0 = _inFastEnterPlay ? _enterWatch.ElapsedMilliseconds : _exitWatch.ElapsedMilliseconds;
				try
				{
					_inFastDecoReset = true;

					// Clear bucket lists in place (keeps existing tag keys so Setup()'s RemoveAll(Equals) never KeyNotFoundException's!)
					if (tagged != null)
					{
						foreach (var list in tagged.Values)
							list.Clear();
					}
					__instance.hitboxEventTags.Clear();
					var hitboxTagDecos = __instance.hitboxEventTagDecorations;
					if (hitboxTagDecos != null)
					{
						foreach (var list in hitboxTagDecos.Values)
							list.Clear();
					}

					// Full Setup only on decorations actually touched during play
					foreach (var dec in _touchedDecorations)
					{
						if (dec == null || dec.sourceLevelEvent == null) continue;
						dec.eventTweens?.Clear();
						// The buckets are already empty. Setup mustn't remove its new NO TAG entry.
						dec.tags?.Clear();
						dec.Setup(dec.sourceLevelEvent, out _);
						dec.hitOnce = false;
					}

					// Rebuild indices for untouched decorations
					for (int i = 0; i < all.Count; i++)
					{
						var dec = all[i];
						if (dec == null || _touchedDecorations.Contains(dec)) continue;
						dec.hitOnce = false;
						if (_inFastExitPlay && dec is scrParticleDecoration pDec && pDec.sourceLevelEvent != null)
						{
							if (pDec.particleSystem != null)
								pDec.particleSystem.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
							pDec.ResetParticle(pDec.sourceLevelEvent, restart: true);
						}

						if (tagged != null)
						{
							var tags = dec.tags;
							if (tags == null || tags.Count == 0)
							{
								if (!tagged.TryGetValue("NO TAG", out var noTagList))
									tagged["NO TAG"] = noTagList = new List<scrDecoration>();
								noTagList.Add(dec);
							}
							else
							{
								foreach (var tag in tags)
								{
									if (!tagged.TryGetValue(tag, out var list))
										tagged[tag] = list = new List<scrDecoration>();
									list.Add(dec);
								}
							}
						}

						var decHbTags = dec.hitboxEventTags;
						if (decHbTags != null && decHbTags.Count > 0)
						{
							__instance.hitboxEventTags.UnionWith(decHbTags);
							if (hitboxTagDecos != null)
							{
								for (int h = 0; h < decHbTags.Count; h++)
								{
									string hbTag = decHbTags[h];
									if (!hitboxTagDecos.TryGetValue(hbTag, out var list))
										hitboxTagDecos[hbTag] = list = new List<scrDecoration>();
									list.Add(dec);
								}
							}
						}
					}

					_diagTouchedDecoCount = _touchedDecorations.Count;
					_touchedDecorations.Clear();
					return false;
				}
				catch (Exception ex)
				{
					Main.Logger?.Warning($"[PlayTransition] Fast ResetDecorations fallback: {ex.Message}");
					return true;
				}
				finally
				{
					_inFastDecoReset = false;
					long now = _inFastEnterPlay ? _enterWatch.ElapsedMilliseconds : _exitWatch.ElapsedMilliseconds;
					_diagDecoResetMs += now - t0;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite))]
		public static class TextureLookupSkipDiskStatPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(TextureManager __instance, string key, out LoadResult status, ref TextureManager.CustomSprite? __result)
			{
				status = LoadResult.Error;
				if (!_inFastDecoReset || string.IsNullOrEmpty(key)) return true;
				if (__instance.customSprites != null && __instance.customSprites.TryGetValue(key, out var existing) && existing != null)
				{
					existing.inUse = true;
					status = LoadResult.Successful;
					__result = existing;
					return false;
				}
				return true;
			}
		}

		#endregion

		#region Fast ShowEmptyDecorations & Progressive Colliders

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "ClearFloorGlows")]
		public static class ClearFloorGlowsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scnEditor __instance)
			{
				if (!IsActive || (!_inFastEnterPlay && !_inFastExitPlay)) return true;
				var floors = __instance.floors;
				if (floors == null) return false;
				for (int i = 0; i < floors.Count; i++)
				{
					var fl = floors[i];
					if (fl == null) continue;
					if (fl.bottomGlow != null && fl.bottomGlow.gameObject.activeSelf)
						fl.bottomGlow.gameObject.SetActive(false);
					if (fl.topGlow != null && fl.topGlow.gameObject.activeSelf)
						fl.topGlow.gameObject.SetActive(false);
				}
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ShowEmptyDecorations))]
		public static class ShowEmptyDecorationsFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecorationManager __instance, bool show)
			{
				if (!IsActive || !ADOBase.isLevelEditor) return true;
				if (_emptyDecosDirty)
					RebuildEmptyDecorations(__instance);

				var defaultSprite = __instance.defaultSprite;
				for (int i = 0; i < _emptyDecorations.Count; i++)
				{
					var vis = _emptyDecorations[i];
					if (vis == null || vis.spriteRenderer == null) continue;
					var sr = vis.spriteRenderer;
					if (sr.sprite == defaultSprite || sr.sprite == null)
						sr.sprite = show ? defaultSprite : null;
				}
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ToggleClickableBoxColliderForLevelEditor))]
		public static class ToggleCollidersFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecorationManager __instance, bool value)
			{
				if (!IsActive || !ADOBase.isLevelEditor) return true;
				var all = __instance.allDecorations;
				if (all == null) return false;

				if (!value)
				{
					long t0 = _enterWatch.ElapsedMilliseconds;
					if (!_allCollidersKnownDisabled)
					{
						for (int i = 0; i < all.Count; i++)
						{
							var dec = all[i];
							if (dec == null) continue;
							DisableDecorationCollider(dec);
						}
						_allCollidersKnownDisabled = true;
						_collidersDisabled = true;
					}
					_diagCollidersMs += _enterWatch.ElapsedMilliseconds - t0;
					return false;
				}
				else
				{
					long t0 = _exitWatch.ElapsedMilliseconds;
					_collidersDisabled = true;
					_diagCollidersMs += _exitWatch.ElapsedMilliseconds - t0;
					return false;
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.SetCollider))]
		public static class SkipSetColliderDuringExitResetPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecoration __instance, bool enable)
			{
				if (!IsActive || !ADOBase.isLevelEditor || _allowingOnDemandCollider)
					return true;
				DisableDecorationCollider(__instance);
				_collidersDisabled = true;
				return false;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scnEditor), "ObjectsAtMouse")]
		public static class FlushCollidersOnClickPatch
		{
			[HarmonyPrefix]
			public static void Prefix(scnEditor __instance)
			{
				_tempEnabledBoxColliders.Clear();
				_tempEnabledObjectDecos.Clear();
				if (!IsActive || !_collidersDisabled) return;
				if (_editorLastFrameUpdatedRef != null && _editorLastFrameUpdatedRef(__instance) == Time.frameCount)
					return;
				if (__instance.camera == null) return;
				var dm = scrDecorationManager.instance;
				if (dm == null || dm.allDecorations == null) return;

				Vector3 mouseWorld3 = __instance.camera.ScreenToWorldPoint(Input.mousePosition);
				var all = dm.allDecorations;
				for (int i = 0; i < all.Count; i++)
				{
					var dec = all[i];
					if (dec == null || !dec.gameObject.activeInHierarchy) continue;
					if (dec is scrObjectDecoration objDec)
					{
						_allowingOnDemandCollider = true;
						try
						{
							objDec.SetCollider(true);
						}
						finally
						{
							_allowingOnDemandCollider = false;
						}
						_tempEnabledObjectDecos.Add(objDec);
					}
					else if (dec.editorCollider != null)
					{
						var col = dec.editorCollider;
						Vector3 local = col.transform.InverseTransformPoint(mouseWorld3);
						Vector2 sz = col.size;
						Vector2 off = col.offset;
						float hx = Math.Abs(sz.x) * 0.5f + 0.05f;
						float hy = Math.Abs(sz.y) * 0.5f + 0.05f;
						if (Math.Abs(local.x - off.x) <= hx && Math.Abs(local.y - off.y) <= hy)
						{
							if (!col.gameObject.activeSelf) col.gameObject.SetActive(true);
							col.enabled = true;
							_tempEnabledBoxColliders.Add(col);
						}
					}
				}
				if (_tempEnabledBoxColliders.Count > 0 || _tempEnabledObjectDecos.Count > 0)
					Physics2D.SyncTransforms();
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				for (int i = 0; i < _tempEnabledBoxColliders.Count; i++)
				{
					var col = _tempEnabledBoxColliders[i];
					if (col != null) col.enabled = false;
				}
				for (int i = 0; i < _tempEnabledObjectDecos.Count; i++)
				{
					var objDec = _tempEnabledObjectDecos[i];
					if (objDec != null) DisableDecorationCollider(objDec);
				}
				_tempEnabledBoxColliders.Clear();
				_tempEnabledObjectDecos.Clear();
				return __exception;
			}
		}

		#endregion

		#region Touched Decoration & Floor Trackers

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.StartEffect))]
		public static class TrackMoveDecoPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxMoveDecorationsPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				MarkDecorationsByTags(__instance.decManager, __instance.targetTags);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxSetTextPlus), nameof(ffxSetTextPlus.StartEffect))]
		public static class TrackSetTextPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxSetTextPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				MarkDecorationsByTags(__instance.decManager, __instance.targetTags);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxSetObjectPlus), nameof(ffxSetObjectPlus.StartEffect))]
		public static class TrackSetObjectPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxSetObjectPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				MarkDecorationsByTags(__instance.decManager, __instance.targetTags);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch]
		public static class TrackSetParticlePatch
		{
			private static AccessTools.FieldRef<object, scrDecorationManager>? _dmRef;
			private static AccessTools.FieldRef<object, List<string>>? _tagsRef;

			[HarmonyTargetMethod]
			public static MethodBase? TargetMethod()
			{
				var t = AccessTools.TypeByName("ADOFAI.FloorFX.ffxSetParticlePlus");
				if (t == null) return null;
				_dmRef = SafeObjFieldRef<scrDecorationManager>(t, "decManager");
				_tagsRef = SafeObjFieldRef<List<string>>(t, "targetTags");
				return AccessTools.Method(t, "StartEffect", new[] { typeof(scrPlanet) });
			}

			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(object __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (_dmRef == null || _tagsRef == null) return;
				MarkDecorationsByTags(_dmRef(__instance), _tagsRef(__instance));
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch]
		public static class TrackEmitParticlePatch
		{
			private static AccessTools.FieldRef<object, scrDecorationManager>? _dmRef;
			private static AccessTools.FieldRef<object, List<string>>? _tagsRef;

			[HarmonyTargetMethod]
			public static MethodBase? TargetMethod()
			{
				var t = AccessTools.TypeByName("ADOFAI.FloorFX.ffxEmitParticlePlus");
				if (t == null) return null;
				_dmRef = SafeObjFieldRef<scrDecorationManager>(t, "decManager");
				_tagsRef = SafeObjFieldRef<List<string>>(t, "targetTags");
				return AccessTools.Method(t, "StartEffect", new[] { typeof(scrPlanet) });
			}

			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(object __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (_dmRef == null || _tagsRef == null) return;
				MarkDecorationsByTags(_dmRef(__instance), _tagsRef(__instance));
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch]
		public static class TrackSetFilterAdvancedPatch
		{
			private static FieldInfo? _targetTypeField;
			private static FieldInfo? _decoTagField;

			[HarmonyTargetMethod]
			public static MethodBase? TargetMethod()
			{
				var t = AccessTools.TypeByName("ffxSetFilterAdvancedPlus");
				if (t == null) return null;
				_targetTypeField = AccessTools.Field(t, "targetType");
				_decoTagField = AccessTools.Field(t, "decorationTag");
				return AccessTools.Method(t, "StartEffect", new[] { typeof(scrPlanet) });
			}

			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(object __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (_targetTypeField == null || _decoTagField == null) return;
				var tt = _targetTypeField.GetValue(__instance);
				if (tt != null && tt.ToString() == "Decoration")
				{
					string? tagStr = _decoTagField.GetValue(__instance) as string;
					MarkDecorationsByTagString(scrDecorationManager.instance, tagStr);
				}
			}
		}

		private static AccessTools.FieldRef<object, F>? SafeObjFieldRef<F>(Type ownerType, string fieldName)
		{
			try
			{
				var fi = AccessTools.Field(ownerType, fieldName);
				return fi != null ? AccessTools.FieldRefAccess<object, F>(fi) : null;
			}
			catch
			{
				return null;
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.HitFloor))]
		public static class TrackDecoHitFloorPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(scrDecoration __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (__instance != null) _touchedDecorations.Add(__instance);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrDecoration), nameof(scrDecoration.HitboxTriggerAction))]
		public static class TrackDecoHitboxPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(scrDecoration __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (__instance != null) _touchedDecorations.Add(__instance);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxMoveFloorPlus), nameof(ffxMoveFloorPlus.StartEffect))]
		public static class TrackMoveFloorPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxMoveFloorPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
				if (floors == null || floors.Count == 0) return;
				int start = __instance.start;
				int end = __instance.end;
				if (end < start) { int tmp = start; start = end; end = tmp; }
				int step = Math.Max(1, 1 + __instance.gapLength);
				start = Math.Max(0, start);
				end = Math.Min(floors.Count - 1, end);
				for (int i = start; i <= end; i += step)
				{
					var fl = floors[i];
					if (fl != null) _touchedFloors.Add(fl);
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxRecolorFloorPlus), nameof(ffxRecolorFloorPlus.StartEffect))]
		public static class TrackRecolorFloorPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxRecolorFloorPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
				if (floors == null || floors.Count == 0) return;
				int start = __instance.start;
				int end = __instance.end;
				if (end < start) { int tmp = start; start = end; end = tmp; }
				int step = Math.Max(1, 1 + __instance.gapLength);
				start = Math.Max(0, start);
				end = Math.Min(floors.Count - 1, end);
				for (int i = start; i <= end; i += step)
				{
					var fl = floors[i];
					if (fl == null) continue;
					if (!_recoloredFloors.ContainsKey(fl))
					{
						_recoloredFloors[fl] = new FloorVisualSnapshot
						{
							GlowMult = fl.glowMultiplier,
							CustomTexture = fl.customTexture,
							CustomTextureScale = fl.customTextureScale,
							InitialTrackStyle = fl.initialTrackStyle,
							StyleNum = fl.styleNum
						};
					}
					_touchedFloors.Add(fl);
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxFloorAppearPlus), nameof(ffxFloorAppearPlus.StartEffect))]
		public static class TrackFloorAppearPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxFloorAppearPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (__instance.floor != null) _touchedFloors.Add(__instance.floor);
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(ffxFloorDisappearPlus), nameof(ffxFloorDisappearPlus.StartEffect))]
		public static class TrackFloorDisappearPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(ffxFloorDisappearPlus __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				var fl = __instance.floor;
				if (fl != null)
				{
					if (fl.floorRenderer != null && !_origSortingOrder.ContainsKey(fl))
						_origSortingOrder[fl] = fl.floorRenderer.sortingOrder;
					_touchedFloors.Add(fl);
				}
			}
		}

		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrFloor), nameof(scrFloor.LightUp))]
		public static class TrackFloorLightUpPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(scrFloor __instance)
			{
				if (!ADOBase.isLevelEditor || scrController.instance == null || scrController.instance.paused) return;
				if (__instance == null) return;
				_litFloors.Add(__instance);
				_touchedFloors.Add(__instance);
			}
		}

		/// <summary>Records the pre-play sorting order for every floor whose order is changed during play
		/// (disappear animations, MoveToBack/MoveBackBy, freeroam unstable floors, timeline sorts).</summary>
		[IriPatch(Path = "optimizer/editorPlayTransition", Pre = typeof(OptimizerSettings), Condition = "optimizeEditorPlayTransition")]
		[HarmonyPatch(typeof(scrFloor), nameof(scrFloor.SetSortingOrder))]
		public static class TrackSortingOrderPatch
		{
			[HarmonyPriority(Priority.First)]
			[HarmonyPrefix]
			public static void Prefix(scrFloor __instance)
			{
				if (__instance == null) return;
				if (!IsActive || !ADOBase.isLevelEditor || _inFastExitPlay) return;
				if (scrController.instance == null || scrController.instance.paused) return;
				if (__instance.floorRenderer != null && !_origSortingOrder.ContainsKey(__instance))
					_origSortingOrder[__instance] = __instance.floorRenderer.sortingOrder;
			}
		}

		#endregion
	}
}
