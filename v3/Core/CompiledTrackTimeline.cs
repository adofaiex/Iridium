using System;
using System.Collections.Generic;
using ADOFAI;
using DG.Tweening;
using Iridium.Native;
using UnityEngine;

namespace Iridium.Core
{
	/// <summary>
	/// Flat CSR time-indexed per-tile keyframe timeline for track animations
	/// (MoveTrack + AnimateTrack appear/disappear), inspired by ADOKTL's TimelineManager.
	/// Eliminates per-event DOTween/virtual-host allocations and enables O(active) Update
	/// plus O(N_mutated * log K) exact ScrubToTime.
	/// </summary>
	public sealed class CompiledTrackTimeline
	{
		public const int ChannelCount = 6;
		public const byte ChPosX = 0;
		public const byte ChPosY = 1;
		public const byte ChRotZ = 2;
		public const byte ChScaleX = 3;
		public const byte ChScaleY = 4;
		public const byte ChOpacity = 5;

		private const int BatchThreshold = 8;

		public struct TrackSegment
		{
			public double StartTime;
			public double EndTime;
			public float OrigDuration;
			public float StartVal;
			public float EndVal;
			public int FloorIndex;
			public byte Channel;
			public Ease Ease;
		}

		public struct RawMoveTrackInput
		{
			public double StartTime;
			public int SeqID;
			public int Order;
			public LevelEvent Event;
			public float DurationSong;
			public bool MaxVfxOnly;
		}

		public struct RawAppearInput
		{
			public double StartTime;
			public int SeqID;
			public float DurationSong;
			public TrackAnimationType AnimType;
		}

		public struct RawDisappearInput
		{
			public double StartTime;
			public int SeqID;
			public float DurationSong;
			public TrackAnimationType2 AnimType;
		}

		private struct DiscreteSortAction
		{
			public double Time;
			public int FloorIndex;
			public bool MoveToBack;
		}

		private struct UnifiedEvent
		{
			public double StartTime;
			public int SeqID;
			public int Order;
			public int SourceIndex;
			public byte Kind; // 0 = MoveTrack, 1 = Appear, 2 = Disappear
		}

		private sealed class UnifiedEventComparer : IComparer<UnifiedEvent>
		{
			public static readonly UnifiedEventComparer Instance = new();

			public int Compare(UnifiedEvent a, UnifiedEvent b)
			{
				int cmp = a.StartTime.CompareTo(b.StartTime);
				if (cmp != 0) return cmp;
				cmp = a.SeqID.CompareTo(b.SeqID);
				if (cmp != 0) return cmp;
				cmp = a.Kind.CompareTo(b.Kind);
				if (cmp != 0) return cmp;
				return a.Order.CompareTo(b.Order);
			}
		}

		private sealed class TimeIndexComparer : IComparer<int>
		{
			private readonly TrackSegment[] _segs;

			public TimeIndexComparer(TrackSegment[] segs) => _segs = segs;

			public int Compare(int a, int b)
			{
				int cmp = _segs[a].StartTime.CompareTo(_segs[b].StartTime);
				if (cmp != 0) return cmp;
				cmp = _segs[a].FloorIndex.CompareTo(_segs[b].FloorIndex);
				if (cmp != 0) return cmp;
				cmp = _segs[a].Channel.CompareTo(_segs[b].Channel);
				if (cmp != 0) return cmp;
				return a.CompareTo(b);
			}
		}

		private sealed class DiscreteSortComparer : IComparer<DiscreteSortAction>
		{
			public static readonly DiscreteSortComparer Instance = new();

			public int Compare(DiscreteSortAction a, DiscreteSortAction b)
			{
				int cmp = a.Time.CompareTo(b.Time);
				if (cmp != 0) return cmp;
				return a.FloorIndex.CompareTo(b.FloorIndex);
			}
		}

		private List<scrFloor>? _floors;
		private Transform?[] _cachedTransforms = Array.Empty<Transform?>();
		private int _floorCount;

		private float[] _initialVal = Array.Empty<float>();
		private int[] _chanStart = Array.Empty<int>();
		private TrackSegment[] _chanFlat = Array.Empty<TrackSegment>();
		private int[] _chanToTimeIndex = Array.Empty<int>();
		private TrackSegment[] _timeSorted = Array.Empty<TrackSegment>();
		private int[] _animatedFloors = Array.Empty<int>();
		private DiscreteSortAction[] _discreteSorts = Array.Empty<DiscreteSortAction>();

		private int[] _slotActivePos = Array.Empty<int>();
		private readonly List<int> _activeSegIndices = new();
		private int _cursor;
		private int _sortCursor;
		private double _lastUpdateTime = double.NegativeInfinity;

		// Native SIMD batch evaluation scratch buffers
		private int[] _batchEase = new int[64];
		private float[] _batchTime = new float[64];
		private float[] _batchDur = new float[64];
		private float[] _batchAmp = new float[64];
		private float[] _batchPer = new float[64];
		private float[] _batchOut = new float[64];

		public CompiledTrackTimeline()
		{
			for (int i = 0; i < _batchAmp.Length; i++)
				_batchAmp[i] = 1.70158f;
		}

		public bool HasData => _animatedFloors.Length > 0 || _discreteSorts.Length > 0;
		public int SegmentCount => _timeSorted.Length;
		public int AnimatedFloorCount => _animatedFloors.Length;
		public int GetAnimatedFloorIndex(int index) => _animatedFloors[index];

		public void Clear()
		{
			_floors = null;
			_cachedTransforms = Array.Empty<Transform?>();
			_floorCount = 0;
			_initialVal = Array.Empty<float>();
			_chanStart = Array.Empty<int>();
			_chanFlat = Array.Empty<TrackSegment>();
			_chanToTimeIndex = Array.Empty<int>();
			_timeSorted = Array.Empty<TrackSegment>();
			_animatedFloors = Array.Empty<int>();
			_discreteSorts = Array.Empty<DiscreteSortAction>();
			_slotActivePos = Array.Empty<int>();
			_activeSegIndices.Clear();
			_cursor = 0;
			_sortCursor = 0;
			_lastUpdateTime = double.NegativeInfinity;
		}

		public void ResetRuntimeState()
		{
			for (int i = 0; i < _activeSegIndices.Count; i++)
			{
				int segIdx = _activeSegIndices[i];
				ref var seg = ref _timeSorted[segIdx];
				int slot = seg.FloorIndex * ChannelCount + seg.Channel;
				if ((uint)slot < (uint)_slotActivePos.Length)
					_slotActivePos[slot] = -1;
			}
			_activeSegIndices.Clear();
			_cursor = 0;
			_sortCursor = 0;
			_lastUpdateTime = double.NegativeInfinity;
		}

		private static float SeededRandom(int seed)
		{
			float x = Mathf.Sin(seed * 12.9898f + 78.233f) * 43758.5453f;
			return x - Mathf.Floor(x);
		}

		private void EnsureBatchCapacity(int n)
		{
			if (_batchEase.Length >= n) return;
			int cap = _batchEase.Length;
			while (cap < n) cap *= 2;
			_batchEase = new int[cap];
			_batchTime = new float[cap];
			_batchDur = new float[cap];
			_batchAmp = new float[cap];
			_batchPer = new float[cap];
			_batchOut = new float[cap];
			for (int i = 0; i < cap; i++)
				_batchAmp[i] = 1.70158f;
		}

		public void Build(
			List<scrFloor> floors,
			List<RawMoveTrackInput> moves,
			List<RawAppearInput> appears,
			List<RawDisappearInput> disappears,
			HashSet<int>? excludedFloors,
			float tileSize,
			bool allowMaxVfx,
			HashSet<int>? excludedAppearFloors = null)
		{
			Clear();
			int floorCount = floors.Count;
			if (floorCount == 0) return;

			_floors = floors;
			_floorCount = floorCount;
			_cachedTransforms = new Transform?[floorCount];
			_initialVal = new float[floorCount * ChannelCount];
			bool[] floorMutated = new bool[floorCount];

			for (int i = 0; i < floorCount; i++)
			{
				var fl = floors[i];
				int b = i * ChannelCount;
				if (fl == null)
				{
					_initialVal[b + ChScaleX] = 1f;
					_initialVal[b + ChScaleY] = 1f;
					_initialVal[b + ChOpacity] = 1f;
					continue;
				}
				_cachedTransforms[i] = fl.transform;
				_initialVal[b + ChPosX] = fl.startPos.x;
				_initialVal[b + ChPosY] = fl.startPos.y;
				_initialVal[b + ChRotZ] = fl.startRot.z + fl.rotationOffset;
				_initialVal[b + ChScaleX] = fl.startScale.x;
				_initialVal[b + ChScaleY] = fl.startScale.y;
				_initialVal[b + ChOpacity] = fl.opacityVal;
			}

			// Step 1: Pre-apply non-Extend Appear FloorSetup into _initialVal
			for (int i = 0; i < appears.Count; i++)
			{
				var app = appears[i];
				int idx = app.SeqID;
				if (idx < 0 || idx >= floorCount) continue;
				if (excludedAppearFloors != null && excludedAppearFloors.Contains(idx)) continue;
				var fl = floors[idx];
				if (fl == null) continue;
				var anim = app.AnimType;
				if (anim == TrackAnimationType.None || anim == TrackAnimationType.Extend) continue;

				int b = idx * ChannelCount;
				switch (anim)
				{
					case TrackAnimationType.Grow:
						_initialVal[b + ChScaleX] = 0f;
						_initialVal[b + ChScaleY] = 0f;
						break;
					case TrackAnimationType.Grow_Spin:
						_initialVal[b + ChScaleX] = 0f;
						_initialVal[b + ChScaleY] = 0f;
						_initialVal[b + ChRotZ] = fl.startRot.z - 180f;
						break;
					case TrackAnimationType.Assemble:
					case TrackAnimationType.Assemble_Far:
					{
						float range = anim == TrackAnimationType.Assemble_Far ? 8f : 4f;
						int seed = idx * 7919;
						float dx = SeededRandom(seed) * range * 2f - range;
						float dy = SeededRandom(seed + 1) * range * 2f - range;
						float dr = SeededRandom(seed + 2) * 150f - 75f;
						_initialVal[b + ChPosX] = fl.startPos.x + dx;
						_initialVal[b + ChPosY] = fl.startPos.y + dy;
						_initialVal[b + ChRotZ] = fl.startRot.z + dr;
						break;
					}
					case TrackAnimationType.Fade:
						_initialVal[b + ChOpacity] = 0f;
						break;
					case TrackAnimationType.Drop:
						_initialVal[b + ChPosY] = fl.startPos.y + 8f;
						_initialVal[b + ChScaleX] = 0f;
						_initialVal[b + ChScaleY] = 0f;
						break;
					case TrackAnimationType.Rise:
						_initialVal[b + ChPosY] = fl.startPos.y - 8f;
						_initialVal[b + ChScaleX] = 0f;
						_initialVal[b + ChScaleY] = 0f;
						break;
				}
				floorMutated[idx] = true;
			}

			// Step 2: Merge all inputs into a single time-sorted stream
			int totalUnified = moves.Count + appears.Count + disappears.Count;
			var unified = new UnifiedEvent[totalUnified];
			int uCount = 0;

			for (int i = 0; i < moves.Count; i++)
			{
				var m = moves[i];
				if (m.MaxVfxOnly && !allowMaxVfx) continue;
				unified[uCount++] = new UnifiedEvent
				{
					StartTime = m.StartTime,
					SeqID = m.SeqID,
					Order = m.Order,
					SourceIndex = i,
					Kind = 0
				};
			}
			for (int i = 0; i < appears.Count; i++)
			{
				var a = appears[i];
				if (a.AnimType == TrackAnimationType.None || a.AnimType == TrackAnimationType.Extend) continue;
				unified[uCount++] = new UnifiedEvent
				{
					StartTime = a.StartTime,
					SeqID = a.SeqID,
					Order = i,
					SourceIndex = i,
					Kind = 1
				};
			}
			for (int i = 0; i < disappears.Count; i++)
			{
				var d = disappears[i];
				if (d.AnimType == TrackAnimationType2.None) continue;
				unified[uCount++] = new UnifiedEvent
				{
					StartTime = d.StartTime,
					SeqID = d.SeqID,
					Order = i,
					SourceIndex = i,
					Kind = 2
				};
			}

			if (uCount > 1)
				Array.Sort(unified, 0, uCount, UnifiedEventComparer.Instance);

			int totalSlots = floorCount * ChannelCount;
			var chanLists = new List<TrackSegment>?[totalSlots];
			var sortList = new List<DiscreteSortAction>();

			float CurrentEndVal(int fIdx, byte ch)
			{
				int slot = fIdx * ChannelCount + ch;
				var list = chanLists[slot];
				return (list != null && list.Count > 0) ? list[list.Count - 1].EndVal : _initialVal[slot];
			}

			void PushSegment(int fIdx, byte ch, double startTime, float durSong, float endVal, Ease ease)
			{
				int slot = fIdx * ChannelCount + ch;
				var list = chanLists[slot];
				float startVal;
				if (list != null && list.Count > 0)
				{
					int lastIdx = list.Count - 1;
					var last = list[lastIdx];
					startVal = last.EndVal;
					if (last.EndTime > startTime)
					{
						// Exact Kill(complete: true) overlap semantics while preserving OrigDuration
						last.EndTime = startTime;
						list[lastIdx] = last;
					}
				}
				else
				{
					startVal = _initialVal[slot];
				}

				if (Mathf.Approximately(startVal, endVal))
					return;

				if (list == null)
				{
					list = new List<TrackSegment>(2);
					chanLists[slot] = list;
				}
				float clampedDur = durSong > 0f ? durSong : 0f;
				list.Add(new TrackSegment
				{
					StartTime = startTime,
					EndTime = startTime + (double)clampedDur,
					OrigDuration = clampedDur,
					StartVal = startVal,
					EndVal = endVal,
					FloorIndex = fIdx,
					Channel = ch,
					Ease = ease
				});
				floorMutated[fIdx] = true;
			}

			// Step 3: Process sorted events into per-channel segments
			for (int u = 0; u < uCount; u++)
			{
				ref var ue = ref unified[u];
				if (ue.Kind == 0)
				{
					var inp = moves[ue.SourceIndex];
					var ev = inp.Event;
					if (ev == null) continue;

					int start = scnGame.IDFromTile(ev.GetTile("startTile"), inp.SeqID, floors);
					int end = scnGame.IDFromTile(ev.GetTile("endTile"), inp.SeqID, floors);
					if (end < start) { int tmp = start; start = end; end = tmp; }

					int gap = 0;
					ev.TryGetAndSet("gapLength", ref gap);
					int step = Math.Max(1, 1 + gap);

					bool posUsed = !ev.disabled["positionOffset"];
					Vector2 targetPos = posUsed ? tileSize * (Vector2)ev["positionOffset"] : Vector2.zero;
					bool rotUsed = !ev.disabled["rotationOffset"];
					float targetRot = rotUsed ? ev.GetFloat("rotationOffset") : 0f;
					bool scaleUsed = !ev.disabled["scale"];
					Vector2 targetScale = scaleUsed ? (Vector2)ev["scale"] / 100f : Vector2.one;
					bool opUsed = !ev.disabled["opacity"];
					float targetOp = opUsed ? ev.GetFloat("opacity") / 100f : 1f;
					Ease ease = (Ease)ev["ease"];
					float dur = inp.DurationSong;
					double st = inp.StartTime;

					int lo = Math.Max(0, start);
					int hi = Math.Min(floorCount - 1, end);
					for (int i = lo; i <= hi; i += step)
					{
						// NOTE: Do not filter by excludedFloors here. Moves are added to this timeline
						// only after they pass CanCompileMoveTrack, and floors excluded by later events
						// (conditional/vanilla fallbacks) must not retroactively drop earlier compiled
						// moves for those floors.
						var fl = floors[i];
						if (fl == null) continue;

						if (posUsed)
						{
							float ex = fl.startPos.x + targetPos.x;
							if (!float.IsNaN(ex)) PushSegment(i, ChPosX, st, dur, ex, ease);
							float ey = fl.startPos.y + targetPos.y;
							if (!float.IsNaN(ey)) PushSegment(i, ChPosY, st, dur, ey, ease);
						}
						if (rotUsed)
						{
							float er = fl.startRot.z + targetRot;
							if (!float.IsNaN(er)) PushSegment(i, ChRotZ, st, dur, er, ease);
						}
						if (scaleUsed)
						{
							if (!float.IsNaN(targetScale.x)) PushSegment(i, ChScaleX, st, dur, targetScale.x, ease);
							if (!float.IsNaN(targetScale.y)) PushSegment(i, ChScaleY, st, dur, targetScale.y, ease);
						}
						if (opUsed && !float.IsNaN(targetOp))
						{
							PushSegment(i, ChOpacity, st, dur, targetOp, ease);
						}
					}
				}
				else if (ue.Kind == 1)
				{
					var app = appears[ue.SourceIndex];
					int idx = app.SeqID;
					if (idx < 0 || idx >= floorCount) continue;
					if (excludedAppearFloors != null && excludedAppearFloors.Contains(idx)) continue;
					var fl = floors[idx];
					if (fl == null) continue;

					var anim = app.AnimType;
					double st = app.StartTime;
					float dur = app.DurationSong;
					Ease moveEase = (anim == TrackAnimationType.Drop || anim == TrackAnimationType.Rise)
						? Ease.Linear : Ease.OutSine;

					PushSegment(idx, ChPosX, st, dur, fl.startPos.x, moveEase);
					PushSegment(idx, ChPosY, st, dur, fl.startPos.y, moveEase);

					switch (anim)
					{
						case TrackAnimationType.Grow:
							PushSegment(idx, ChScaleX, st, dur, 1f, Ease.OutQuad);
							PushSegment(idx, ChScaleY, st, dur, 1f, Ease.OutQuad);
							break;
						case TrackAnimationType.Grow_Spin:
							PushSegment(idx, ChScaleX, st, dur, 1f, Ease.OutQuad);
							PushSegment(idx, ChScaleY, st, dur, 1f, Ease.OutQuad);
							PushSegment(idx, ChRotZ, st, dur, fl.startRot.z, Ease.OutSine);
							break;
						case TrackAnimationType.Assemble:
						case TrackAnimationType.Assemble_Far:
							PushSegment(idx, ChRotZ, st, dur, fl.startRot.z, Ease.OutSine);
							break;
						case TrackAnimationType.Fade:
							PushSegment(idx, ChOpacity, st, dur, 1f, Ease.Linear);
							break;
						case TrackAnimationType.Drop:
						case TrackAnimationType.Rise:
						{
							float scaleDur = dur / 8f;
							PushSegment(idx, ChScaleX, st, scaleDur, 1f, Ease.OutQuad);
							PushSegment(idx, ChScaleY, st, scaleDur, 1f, Ease.OutQuad);
							break;
						}
					}
				}
				else
				{
					var dis = disappears[ue.SourceIndex];
					int idx = dis.SeqID;
					if (idx < 0 || idx >= floorCount) continue;
					if (excludedAppearFloors != null && excludedAppearFloors.Contains(idx)) continue;
					var fl = floors[idx];
					if (fl == null || fl.nextfloor == null) continue;

					var anim = dis.AnimType;
					double st = dis.StartTime;
					float dur = dis.DurationSong;

					switch (anim)
					{
						case TrackAnimationType2.Fade:
							PushSegment(idx, ChOpacity, st, dur, 0f, Ease.Linear);
							break;
						case TrackAnimationType2.Shrink:
							PushSegment(idx, ChScaleX, st, dur, 0f, Ease.OutQuad);
							PushSegment(idx, ChScaleY, st, dur, 0f, Ease.OutQuad);
							break;
						case TrackAnimationType2.Shrink_Spin:
							PushSegment(idx, ChScaleX, st, dur, 0f, Ease.OutQuad);
							PushSegment(idx, ChScaleY, st, dur, 0f, Ease.OutQuad);
							PushSegment(idx, ChRotZ, st, dur, fl.startRot.z - 180f, Ease.OutSine);
							break;
						case TrackAnimationType2.Retract:
							sortList.Add(new DiscreteSortAction { Time = st, FloorIndex = idx, MoveToBack = false });
							PushSegment(idx, ChScaleX, st, dur, 0f, Ease.OutSine);
							PushSegment(idx, ChScaleY, st, dur, 0f, Ease.OutSine);
							PushSegment(idx, ChPosX, st, dur, fl.nextfloor.startPos.x, Ease.OutSine);
							PushSegment(idx, ChPosY, st, dur, fl.nextfloor.startPos.y, Ease.OutSine);
							floorMutated[idx] = true;
							break;
						case TrackAnimationType2.Scatter:
						case TrackAnimationType2.Scatter_Far:
						{
							sortList.Add(new DiscreteSortAction { Time = st, FloorIndex = idx, MoveToBack = true });
							float range = anim == TrackAnimationType2.Scatter_Far ? 8f : 4f;
							int seed = idx * 3571 + 1000;
							float dx = SeededRandom(seed) * range * 2f - range;
							float dy = SeededRandom(seed + 1) * range * 2f - range;
							float ang = SeededRandom(seed + 2) * 150f - 75f;
							PushSegment(idx, ChPosX, st, dur, CurrentEndVal(idx, ChPosX) + dx, Ease.OutSine);
							PushSegment(idx, ChPosY, st, dur, CurrentEndVal(idx, ChPosY) + dy, Ease.OutSine);
							PushSegment(idx, ChRotZ, st, dur, fl.startRot.z + ang, Ease.OutSine);
							floorMutated[idx] = true;
							break;
						}
					}
				}
			}

			// Step 4: Flatten into CSR + time-sorted array with O(1) cross-mapping
			_chanStart = new int[totalSlots + 1];
			int totalSegs = 0;
			for (int s = 0; s < totalSlots; s++)
			{
				_chanStart[s] = totalSegs;
				var list = chanLists[s];
				if (list != null) totalSegs += list.Count;
			}
			_chanStart[totalSlots] = totalSegs;

			_chanFlat = new TrackSegment[totalSegs];
			int[] orderToTime = new int[totalSegs];
			int write = 0;
			for (int s = 0; s < totalSlots; s++)
			{
				var list = chanLists[s];
				if (list == null) continue;
				for (int j = 0; j < list.Count; j++)
				{
					_chanFlat[write] = list[j];
					orderToTime[write] = write;
					write++;
				}
			}

			if (totalSegs > 1)
				Array.Sort(orderToTime, new TimeIndexComparer(_chanFlat));

			_timeSorted = new TrackSegment[totalSegs];
			_chanToTimeIndex = new int[totalSegs];
			for (int tIdx = 0; tIdx < totalSegs; tIdx++)
			{
				int csrIdx = orderToTime[tIdx];
				_timeSorted[tIdx] = _chanFlat[csrIdx];
				_chanToTimeIndex[csrIdx] = tIdx;
			}

			var animFloorList = new List<int>();
			for (int i = 0; i < floorCount; i++)
			{
				if (floorMutated[i]) animFloorList.Add(i);
			}
			_animatedFloors = animFloorList.ToArray();

			if (sortList.Count > 1)
				sortList.Sort(DiscreteSortComparer.Instance);
			_discreteSorts = sortList.ToArray();

			_slotActivePos = new int[totalSlots];
			for (int s = 0; s < totalSlots; s++)
				_slotActivePos[s] = -1;

			_activeSegIndices.Clear();
			_cursor = 0;
			_sortCursor = 0;
			_lastUpdateTime = double.NegativeInfinity;
		}

		private static float EvaluateSegment(ref TrackSegment seg, double t)
		{
			if (seg.OrigDuration <= 0f || t >= seg.EndTime)
				return seg.EndVal;
			double elapsed = t - seg.StartTime;
			if (elapsed <= 0.0)
				return seg.StartVal;
			float p = CustomEasingEngine.Evaluate(seg.Ease, (float)elapsed, seg.OrigDuration);
			return seg.StartVal + (seg.EndVal - seg.StartVal) * p;
		}

		private float SampleChannel(int slot, double t, out int activeTimeIdx)
		{
			activeTimeIdx = -1;
			int first = _chanStart[slot];
			int end = _chanStart[slot + 1];
			if (first >= end) return _initialVal[slot];

			int lo = first;
			int hi = end - 1;
			int k = -1;
			while (lo <= hi)
			{
				int mid = (lo + hi) >> 1;
				if (_chanFlat[mid].StartTime <= t)
				{
					k = mid;
					lo = mid + 1;
				}
				else
				{
					hi = mid - 1;
				}
			}

			if (k < 0) return _initialVal[slot];
			ref var seg = ref _chanFlat[k];
			if (t >= seg.EndTime || seg.OrigDuration <= 0f)
				return seg.EndVal;

			activeTimeIdx = _chanToTimeIndex[k];
			return EvaluateSegment(ref seg, t);
		}

		private void ExecuteSort(ref DiscreteSortAction action, HashSet<scrFloor> touchedFloors, Dictionary<scrFloor, int>? origSortingOrder)
		{
			if (_floors == null) return;
			var fl = _floors[action.FloorIndex];
			if (fl == null) return;
			if (origSortingOrder != null && fl.floorRenderer != null && !origSortingOrder.ContainsKey(fl))
				origSortingOrder[fl] = fl.floorRenderer.sortingOrder;
			if (action.MoveToBack)
				fl.MoveToBack();
			else
				fl.MoveBackBy(3);
			touchedFloors.Add(fl);
		}

		private void ApplyChannel(int floorIdx, byte ch, float value, HashSet<scrFloor> touchedFloors)
		{
			if (_floors == null) return;
			var fl = _floors[floorIdx];
			if (fl == null) return;

			if (ch == ChOpacity)
			{
				fl.dontChangeMySprite = true;
				fl.opacity = value;
				touchedFloors.Add(fl);
				return;
			}

			var tf = _cachedTransforms[floorIdx];
			if (tf == null) return;

			switch (ch)
			{
				case ChPosX:
				{
					Vector3 p = tf.position;
					tf.position = new Vector3(value, p.y, p.z);
					break;
				}
				case ChPosY:
				{
					Vector3 p = tf.position;
					tf.position = new Vector3(p.x, value, p.z);
					break;
				}
				case ChRotZ:
					fl.tweenRot.z = value;
					tf.eulerAngles = fl.tweenRot;
					break;
				case ChScaleX:
				{
					Vector3 s = tf.localScale;
					tf.localScale = new Vector3(value, s.y, s.z);
					break;
				}
				case ChScaleY:
				{
					Vector3 s = tf.localScale;
					tf.localScale = new Vector3(s.x, value, s.z);
					break;
				}
			}
			touchedFloors.Add(fl);
		}

		private void RemoveActiveAt(int activePos)
		{
			int lastPos = _activeSegIndices.Count - 1;
			int removedSegIdx = _activeSegIndices[activePos];
			ref var removedSeg = ref _timeSorted[removedSegIdx];
			_slotActivePos[removedSeg.FloorIndex * ChannelCount + removedSeg.Channel] = -1;

			if (activePos != lastPos)
			{
				int movedSegIdx = _activeSegIndices[lastPos];
				_activeSegIndices[activePos] = movedSegIdx;
				ref var movedSeg = ref _timeSorted[movedSegIdx];
				_slotActivePos[movedSeg.FloorIndex * ChannelCount + movedSeg.Channel] = activePos;
			}
			_activeSegIndices.RemoveAt(lastPos);
		}

		public void ScrubToTime(double t, HashSet<scrFloor> touchedFloors, Dictionary<scrFloor, int>? origSortingOrder = null)
		{
			if (_floors == null || !HasData) return;
			ResetRuntimeState();

			while (_sortCursor < _discreteSorts.Length && _discreteSorts[_sortCursor].Time <= t)
			{
				ExecuteSort(ref _discreteSorts[_sortCursor], touchedFloors, origSortingOrder);
				_sortCursor++;
			}

			for (int i = 0; i < _animatedFloors.Length; i++)
			{
				int fIdx = _animatedFloors[i];
				var fl = _floors[fIdx];
				if (fl == null) continue;
				int b = fIdx * ChannelCount;

				float px = SampleChannel(b + ChPosX, t, out int actPx);
				float py = SampleChannel(b + ChPosY, t, out int actPy);
				float rz = SampleChannel(b + ChRotZ, t, out int actRz);
				float sx = SampleChannel(b + ChScaleX, t, out int actSx);
				float sy = SampleChannel(b + ChScaleY, t, out int actSy);
				float op = SampleChannel(b + ChOpacity, t, out int actOp);

				if (actPx >= 0) { _slotActivePos[b + ChPosX] = _activeSegIndices.Count; _activeSegIndices.Add(actPx); }
				if (actPy >= 0) { _slotActivePos[b + ChPosY] = _activeSegIndices.Count; _activeSegIndices.Add(actPy); }
				if (actRz >= 0) { _slotActivePos[b + ChRotZ] = _activeSegIndices.Count; _activeSegIndices.Add(actRz); }
				if (actSx >= 0) { _slotActivePos[b + ChScaleX] = _activeSegIndices.Count; _activeSegIndices.Add(actSx); }
				if (actSy >= 0) { _slotActivePos[b + ChScaleY] = _activeSegIndices.Count; _activeSegIndices.Add(actSy); }
				if (actOp >= 0) { _slotActivePos[b + ChOpacity] = _activeSegIndices.Count; _activeSegIndices.Add(actOp); }

				var tf = _cachedTransforms[fIdx];
				if (tf != null)
				{
					Vector3 curP = tf.position;
					if (!Mathf.Approximately(curP.x, px) || !Mathf.Approximately(curP.y, py))
						tf.position = new Vector3(px, py, curP.z);

					if (!Mathf.Approximately(fl.tweenRot.z, rz) || !Mathf.Approximately(tf.eulerAngles.z, rz))
					{
						fl.tweenRot = new Vector3(fl.startRot.x, fl.startRot.y, rz);
						tf.eulerAngles = fl.tweenRot;
					}

					Vector3 curS = tf.localScale;
					if (!Mathf.Approximately(curS.x, sx) || !Mathf.Approximately(curS.y, sy))
						tf.localScale = new Vector3(sx, sy, curS.z);
				}

				if (!Mathf.Approximately(fl.opacity, op))
				{
					fl.dontChangeMySprite = true;
					fl.opacity = op;
				}
				touchedFloors.Add(fl);
			}

			// Binary search _cursor to first segment with StartTime > t
			int lo = 0;
			int hi = _timeSorted.Length;
			while (lo < hi)
			{
				int mid = (lo + hi) >> 1;
				if (_timeSorted[mid].StartTime <= t)
					lo = mid + 1;
				else
					hi = mid;
			}
			_cursor = lo;
			_lastUpdateTime = t;
		}

		public void Update(double songPos, HashSet<scrFloor> touchedFloors, Dictionary<scrFloor, int>? origSortingOrder = null)
		{
			if (_floors == null || !HasData) return;

			if (songPos < _lastUpdateTime - 1e-4)
			{
				ScrubToTime(songPos, touchedFloors, origSortingOrder);
				return;
			}
			_lastUpdateTime = songPos;

			while (_sortCursor < _discreteSorts.Length && _discreteSorts[_sortCursor].Time <= songPos)
			{
				ExecuteSort(ref _discreteSorts[_sortCursor], touchedFloors, origSortingOrder);
				_sortCursor++;
			}

			while (_cursor < _timeSorted.Length && _timeSorted[_cursor].StartTime <= songPos)
			{
				int segIdx = _cursor++;
				ref var seg = ref _timeSorted[segIdx];
				int slot = seg.FloorIndex * ChannelCount + seg.Channel;

				if (seg.EndTime <= songPos || seg.OrigDuration <= 0f)
				{
					int existingPos = _slotActivePos[slot];
					if (existingPos >= 0)
						RemoveActiveAt(existingPos);
					ApplyChannel(seg.FloorIndex, seg.Channel, seg.EndVal, touchedFloors);
				}
				else
				{
					int existingPos = _slotActivePos[slot];
					if (existingPos >= 0)
					{
						_activeSegIndices[existingPos] = segIdx;
					}
					else
					{
						_slotActivePos[slot] = _activeSegIndices.Count;
						_activeSegIndices.Add(segIdx);
					}
				}
			}

			int activeCount = _activeSegIndices.Count;
			if (activeCount == 0) return;

			if (IridiumNative.HasEvaluateBatch && activeCount >= BatchThreshold)
			{
				EnsureBatchCapacity(activeCount);
				for (int i = 0; i < activeCount; i++)
				{
					ref var seg = ref _timeSorted[_activeSegIndices[i]];
					_batchEase[i] = (int)seg.Ease;
					_batchTime[i] = (float)(songPos - seg.StartTime);
					_batchDur[i] = seg.OrigDuration;
				}
				bool ok = IridiumNative.EvaluateBatch(_batchEase, _batchTime, _batchDur, _batchAmp, _batchPer, _batchOut, activeCount);
				if (ok)
				{
					for (int i = activeCount - 1; i >= 0; i--)
					{
						ref var seg = ref _timeSorted[_activeSegIndices[i]];
						if (songPos >= seg.EndTime)
						{
							ApplyChannel(seg.FloorIndex, seg.Channel, seg.EndVal, touchedFloors);
							RemoveActiveAt(i);
						}
						else
						{
							float val = seg.StartVal + (seg.EndVal - seg.StartVal) * _batchOut[i];
							ApplyChannel(seg.FloorIndex, seg.Channel, val, touchedFloors);
						}
					}
					return;
				}
			}

			for (int i = activeCount - 1; i >= 0; i--)
			{
				ref var seg = ref _timeSorted[_activeSegIndices[i]];
				if (songPos >= seg.EndTime)
				{
					ApplyChannel(seg.FloorIndex, seg.Channel, seg.EndVal, touchedFloors);
					RemoveActiveAt(i);
				}
				else
				{
					float val = EvaluateSegment(ref seg, songPos);
					ApplyChannel(seg.FloorIndex, seg.Channel, val, touchedFloors);
				}
			}
		}
	}
}
