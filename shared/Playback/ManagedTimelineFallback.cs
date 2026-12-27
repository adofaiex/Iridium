using System;
using System.Collections.Generic;

namespace Iridium.Playback
{
	/// <summary>
	/// Pure C# fallback mirror of Rust `compute::timeline::TimelineEngine`.
	/// Used when `iridium_core` lacks the optional `timeline_*` exports or fails to load.
	/// </summary>
	public sealed class ManagedTimelineFallback
	{
		private struct SlotRange
		{
			public uint EntityId;
			public byte Channel;
			public int Start;
			public int Len;
		}

		private readonly TimelineSegment[] _segments;
		private readonly SlotRange[] _slots;
		private readonly int[] _segToSlot;
		private readonly int[] _startOrder;
		private readonly List<int> _active = new();
		private readonly float[] _lastVal;
		private readonly bool[] _hasLastVal;
		private readonly int[] _latestSeg;
		private readonly List<int> _dirtySlots = new();
		private readonly Func<int, float, float, float> _easeEval;

		private int _startCursor;
		private double _lastTime = double.NegativeInfinity;
		private bool _hasLastTime;

		public ManagedTimelineFallback(TimelineSegment[] rawSegments, Func<int, float, float, float>? easeEval = null)
		{
			_easeEval = easeEval ?? DefaultEaseEval;
			int count = rawSegments != null ? rawSegments.Length : 0;
			if (count == 0)
			{
				_segments = Array.Empty<TimelineSegment>();
				_slots = Array.Empty<SlotRange>();
				_segToSlot = Array.Empty<int>();
				_startOrder = Array.Empty<int>();
				_lastVal = Array.Empty<float>();
				_hasLastVal = Array.Empty<bool>();
				_latestSeg = Array.Empty<int>();
				return;
			}

			var order = new int[count];
			for (int i = 0; i < count; i++) order[i] = i;
			Array.Sort(order, (ia, ib) =>
			{
				ref var a = ref rawSegments![ia];
				ref var b = ref rawSegments![ib];
				int c = a.EntityId.CompareTo(b.EntityId);
				if (c != 0) return c;
				c = a.Channel.CompareTo(b.Channel);
				if (c != 0) return c;
				c = a.StartTime.CompareTo(b.StartTime);
				if (c != 0) return c;
				return ia.CompareTo(ib);
			});

			_segments = new TimelineSegment[count];
			_segToSlot = new int[count];
			var slotList = new List<SlotRange>();

			uint curEntity = rawSegments![order[0]].EntityId;
			byte curChannel = rawSegments[order[0]].Channel;
			int slotStart = 0;
			int slotIdx = 0;

			for (int i = 0; i < count; i++)
			{
				var seg = rawSegments[order[i]];
				if (seg.EntityId != curEntity || seg.Channel != curChannel)
				{
					slotList.Add(new SlotRange
					{
						EntityId = curEntity,
						Channel = curChannel,
						Start = slotStart,
						Len = i - slotStart
					});
					curEntity = seg.EntityId;
					curChannel = seg.Channel;
					slotStart = i;
					slotIdx++;
				}
				_segments[i] = seg;
				_segToSlot[i] = slotIdx;
			}
			slotList.Add(new SlotRange
			{
				EntityId = curEntity,
				Channel = curChannel,
				Start = slotStart,
				Len = count - slotStart
			});

			_slots = slotList.ToArray();
			_lastVal = new float[_slots.Length];
			_hasLastVal = new bool[_slots.Length];
			_latestSeg = new int[_slots.Length];
			for (int i = 0; i < _latestSeg.Length; i++) _latestSeg[i] = -1;

			_startOrder = new int[count];
			for (int i = 0; i < count; i++) _startOrder[i] = i;
			Array.Sort(_startOrder, (a, b) =>
			{
				int c = _segments[a].StartTime.CompareTo(_segments[b].StartTime);
				return c != 0 ? c : a.CompareTo(b);
			});
		}

		public void Reset()
		{
			_startCursor = 0;
			_active.Clear();
			Array.Clear(_hasLastVal, 0, _hasLastVal.Length);
			_lastTime = double.NegativeInfinity;
			_hasLastTime = false;
		}

		public int Scrub(double time, uint[] outEntityIds, byte[] outChannels, float[] outValues)
		{
			int maxOut = Math.Min(outEntityIds.Length, Math.Min(outChannels.Length, outValues.Length));
			int written = 0;

			for (int sIdx = 0; sIdx < _slots.Length; sIdx++)
			{
				var slot = _slots[sIdx];
				if (slot.Len == 0) continue;

				int lo = 0, hi = slot.Len;
				while (lo < hi)
				{
					int mid = (lo + hi) >> 1;
					if (_segments[slot.Start + mid].StartTime <= time)
						lo = mid + 1;
					else
						hi = mid;
				}
				if (lo == 0)
				{
					if (_hasLastVal[sIdx])
					{
						float startVal = _segments[slot.Start].StartVal;
						EmitIfChanged(sIdx, startVal, outEntityIds, outChannels, outValues, ref written, maxOut);
					}
					continue;
				}

				float val = EvalSegment(ref _segments[slot.Start + lo - 1], time);
				EmitIfChanged(sIdx, val, outEntityIds, outChannels, outValues, ref written, maxOut);
			}

			_active.Clear();
			int cursor = 0;
			while (cursor < _startOrder.Length)
			{
				int segIdx = _startOrder[cursor];
				ref var seg = ref _segments[segIdx];
				if (seg.StartTime > time) break;
				if (seg.EndTime > time) _active.Add(segIdx);
				cursor++;
			}
			_startCursor = cursor;
			_lastTime = time;
			_hasLastTime = true;
			return written;
		}

		public int Tick(double time, uint[] outEntityIds, byte[] outChannels, float[] outValues)
		{
			if (!_hasLastTime || time < _lastTime)
				return Scrub(time, outEntityIds, outChannels, outValues);

			int maxOut = Math.Min(outEntityIds.Length, Math.Min(outChannels.Length, outValues.Length));
			int written = 0;

			_dirtySlots.Clear();
			while (_startCursor < _startOrder.Length)
			{
				int segIdx = _startOrder[_startCursor];
				ref var seg = ref _segments[segIdx];
				if (seg.StartTime > time) break;
				_startCursor++;
				if (seg.EndTime <= time)
				{
					int sIdx = _segToSlot[segIdx];
					int cur = _latestSeg[sIdx];
					if (cur == -1)
					{
						_latestSeg[sIdx] = segIdx;
						_dirtySlots.Add(sIdx);
					}
					else if (segIdx >= cur)
					{
						_latestSeg[sIdx] = segIdx;
					}
				}
				else
				{
					_active.Add(segIdx);
				}
			}

			int i = 0;
			while (i < _active.Count)
			{
				int segIdx = _active[i];
				int sIdx = _segToSlot[segIdx];
				int cur = _latestSeg[sIdx];
				if (cur == -1)
				{
					_latestSeg[sIdx] = segIdx;
					_dirtySlots.Add(sIdx);
				}
				else if (segIdx >= cur)
				{
					_latestSeg[sIdx] = segIdx;
				}

				if (time >= _segments[segIdx].EndTime)
				{
					int last = _active.Count - 1;
					_active[i] = _active[last];
					_active.RemoveAt(last);
				}
				else
				{
					i++;
				}
			}

			for (int d = 0; d < _dirtySlots.Count; d++)
			{
				int sIdx = _dirtySlots[d];
				int segIdx = _latestSeg[sIdx];
				_latestSeg[sIdx] = -1;
				float val = EvalSegment(ref _segments[segIdx], time);
				EmitIfChanged(sIdx, val, outEntityIds, outChannels, outValues, ref written, maxOut);
			}

			_lastTime = time;
			_hasLastTime = true;
			return written;
		}

		private float EvalSegment(ref TimelineSegment seg, double time)
		{
			if (seg.EndTime <= seg.StartTime || seg.OrigDuration <= 0f)
				return time >= seg.StartTime ? seg.EndVal : seg.StartVal;
			if (time <= seg.StartTime) return seg.StartVal;
			if (time >= seg.EndTime) return seg.EndVal;
			float elapsed = (float)(time - seg.StartTime);
			float p = _easeEval(seg.EaseId, elapsed, seg.OrigDuration);
			return seg.StartVal + (seg.EndVal - seg.StartVal) * p;
		}

		private void EmitIfChanged(
			int slotIdx,
			float value,
			uint[] outEntityIds,
			byte[] outChannels,
			float[] outValues,
			ref int written,
			int maxOut)
		{
			if (_hasLastVal[slotIdx] && _lastVal[slotIdx].Equals(value))
				return;
			if (written >= maxOut)
				return;
			var slot = _slots[slotIdx];
			outEntityIds[written] = slot.EntityId;
			outChannels[written] = slot.Channel;
			outValues[written] = value;
			written++;
			_lastVal[slotIdx] = value;
			_hasLastVal[slotIdx] = true;
		}

		private static float DefaultEaseEval(int easeId, float time, float duration)
		{
			if (duration <= 0f) return time >= 0f ? 1f : 0f;
			float t = time / duration;
			return t < 0f ? 0f : (t > 1f ? 1f : t);
		}
	}
}
