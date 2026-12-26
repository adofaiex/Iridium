using System;
using System.Runtime.InteropServices;

namespace Iridium.Playback
{
	/// <summary>
	/// Compact floor playback state snapshot (32 bytes, cache-line friendly).
	/// Flushed to Unity `Transform` at most once per dirty floor per frame.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct FloorState
	{
		public float PosX;
		public float PosY;
		public float RotZ;
		public float ScaleX;
		public float ScaleY;
		public float Opacity;
		public byte Hydrated;
		public byte Pinned;
		public byte DirtyFlags;
		public byte Pad0;

		public const byte DirtyPos = 1 << 0;
		public const byte DirtyRot = 1 << 1;
		public const byte DirtyScale = 1 << 2;
		public const byte DirtyOpacity = 1 << 3;
	}

	/// <summary>
	/// Flat array store for floor playback state with deduplicated dirty-index tracking.
	/// Eliminates duplicate native Unity `Transform` writes when multiple channels
	/// (e.g. PosX + PosY or ScaleX + ScaleY) animate on the same floor in one frame.
	/// </summary>
	public sealed class FloorSoA
	{
		public FloorState[] States;
		private readonly int[] _dirtyIndices;
		private readonly bool[] _inDirtyList;
		private int _dirtyCount;

		public int Count => States.Length;
		public int DirtyCount => _dirtyCount;
		public int[] DirtyIndices => _dirtyIndices;

		public FloorSoA(int count)
		{
			if (count < 0) count = 0;
			States = count == 0 ? Array.Empty<FloorState>() : new FloorState[count];
			_dirtyIndices = count == 0 ? Array.Empty<int>() : new int[count];
			_inDirtyList = count == 0 ? Array.Empty<bool>() : new bool[count];
		}

		public void ApplyChannel(int floorIdx, byte channel, float value)
		{
			if ((uint)floorIdx >= (uint)States.Length) return;
			ref var s = ref States[floorIdx];
			byte flag = 0;

			switch (channel)
			{
				case TimelineChannel.PosX: s.PosX = value; flag = FloorState.DirtyPos; break;
				case TimelineChannel.PosY: s.PosY = value; flag = FloorState.DirtyPos; break;
				case TimelineChannel.RotZ: s.RotZ = value; flag = FloorState.DirtyRot; break;
				case TimelineChannel.ScaleX: s.ScaleX = value; flag = FloorState.DirtyScale; break;
				case TimelineChannel.ScaleY: s.ScaleY = value; flag = FloorState.DirtyScale; break;
				case TimelineChannel.Opacity: s.Opacity = value; flag = FloorState.DirtyOpacity; break;
				default: return;
			}

			s.DirtyFlags |= flag;
			if (!_inDirtyList[floorIdx])
			{
				_inDirtyList[floorIdx] = true;
				_dirtyIndices[_dirtyCount++] = floorIdx;
			}
		}

		public void ClearDirtyList(bool resetFlags = true)
		{
			for (int i = 0; i < _dirtyCount; i++)
			{
				int idx = _dirtyIndices[i];
				if (resetFlags)
					States[idx].DirtyFlags = 0;
				_inDirtyList[idx] = false;
			}
			_dirtyCount = 0;
		}
	}
}
