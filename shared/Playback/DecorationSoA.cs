using System;
using System.Runtime.InteropServices;

namespace Iridium.Playback
{
	/// <summary>
	/// Entity ID partitioning shared by Rust `timeline_kernel` and C# hosts.
	/// - Floors occupy `[0, DecoEntityBase)`
	/// - Vanilla decorations occupy `[DecoEntityBase, VirtualDecoEntityBase)`
	/// - GameObject-free virtual decorations occupy `[VirtualDecoEntityBase, CameraEntityBase)`
	/// - Camera/global tracks occupy `[CameraEntityBase, ...)`
	/// </summary>
	public static class PlaybackEntitySpace
	{
		public const uint DecoEntityBase = 0x10000000u;
		public const uint VirtualDecoEntityBase = 0x18000000u;
		public const uint CameraEntityBase = 0x20000000u;

		public static bool IsFloor(uint entityId) => entityId < DecoEntityBase;
		public static bool IsDecoration(uint entityId) => entityId >= DecoEntityBase && entityId < CameraEntityBase;
		public static bool IsVanillaDecoration(uint entityId) => entityId >= DecoEntityBase && entityId < VirtualDecoEntityBase;
		public static bool IsVirtualDecoration(uint entityId) => entityId >= VirtualDecoEntityBase && entityId < CameraEntityBase;
		public static bool IsCamera(uint entityId) => entityId >= CameraEntityBase;
		public static uint FloorId(int floorIndex) => (uint)floorIndex;
		public static uint DecoId(int decoIndex) => DecoEntityBase + (uint)decoIndex;
		public static uint VirtualDecoId(int virtualDecoIndex) => VirtualDecoEntityBase + (uint)virtualDecoIndex;
		public static uint CameraId(int camIndex = 0) => CameraEntityBase + (uint)camIndex;
		public static int ToDecoIndex(uint entityId) => (int)(entityId - DecoEntityBase);
		public static int ToVirtualDecoIndex(uint entityId) => (int)(entityId - VirtualDecoEntityBase);
	}

	/// <summary>
	/// Compact decoration state snapshot (64 bytes, cache-line friendly).
	/// 30,000 decorations occupy ~1.83 MB in flat memory with zero Unity native objects.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct DecoState
	{
		public float PosX;
		public float PosY;
		public float PivotX;
		public float PivotY;
		public float RotZ;
		public float ScaleX;
		public float ScaleY;
		public float ColorR;
		public float ColorG;
		public float ColorB;
		public float ColorA;
		public float Opacity;
		public int Depth;
		public byte Visible;
		public byte Hydrated;
		public byte Pinned;
		public byte DirtyFlags;
		// -1 = use meta.TextureSlotId; -2 = hidden/null sprite; >=0 = runtime swapped slot.
		public int TextureSlot;

		public const byte DirtyPos = 1 << 0;
		public const byte DirtyPivot = 1 << 1;
		public const byte DirtyRot = 1 << 2;
		public const byte DirtyScale = 1 << 3;
		public const byte DirtyColor = 1 << 4;
		public const byte DirtyOpacity = 1 << 5;
		public const byte DirtyDepth = 1 << 6;
		public const byte DirtyVisible = 1 << 7;
	}

	/// <summary>
	/// Flat array store for decoration playback state, avoiding per-decoration heap objects.
	/// Tracks a compact list of dirty indices touched during the current tick so the host
	/// flushes each changed decoration at most once per frame (instead of once per channel).
	/// </summary>
	public sealed class DecorationSoA
	{
		public DecoState[] States;
		private readonly int[] _dirtyIndices;
		private readonly bool[] _inDirtyList;
		private int _dirtyCount;

		public int Count => States.Length;
		public int DirtyCount => _dirtyCount;
		public int[] DirtyIndices => _dirtyIndices;

		public DecorationSoA(int count)
		{
			if (count < 0) count = 0;
			States = count == 0 ? Array.Empty<DecoState>() : new DecoState[count];
			_dirtyIndices = count == 0 ? Array.Empty<int>() : new int[count];
			_inDirtyList = count == 0 ? Array.Empty<bool>() : new bool[count];
		}

		public void ApplyChannel(int decoIdx, byte channel, float value)
		{
			if ((uint)decoIdx >= (uint)States.Length) return;
			ref var s = ref States[decoIdx];
			byte flag = 0;

			switch (channel)
			{
				case TimelineChannel.PosX: s.PosX = value; flag = DecoState.DirtyPos; break;
				case TimelineChannel.PosY: s.PosY = value; flag = DecoState.DirtyPos; break;
				case TimelineChannel.PivotX: s.PivotX = value; flag = DecoState.DirtyPivot; break;
				case TimelineChannel.PivotY: s.PivotY = value; flag = DecoState.DirtyPivot; break;
				case TimelineChannel.RotZ: s.RotZ = value; flag = DecoState.DirtyRot; break;
				case TimelineChannel.ScaleX: s.ScaleX = value; flag = DecoState.DirtyScale; break;
				case TimelineChannel.ScaleY: s.ScaleY = value; flag = DecoState.DirtyScale; break;
				case TimelineChannel.ColorR: s.ColorR = value; flag = DecoState.DirtyColor; break;
				case TimelineChannel.ColorG: s.ColorG = value; flag = DecoState.DirtyColor; break;
				case TimelineChannel.ColorB: s.ColorB = value; flag = DecoState.DirtyColor; break;
				case TimelineChannel.ColorA: s.ColorA = value; flag = DecoState.DirtyColor; break;
				case TimelineChannel.Opacity: s.Opacity = value; flag = DecoState.DirtyOpacity; break;
				case TimelineChannel.Depth: s.Depth = (int)Math.Round(value); flag = DecoState.DirtyDepth; break;
				case TimelineChannel.Visible: s.Visible = value >= 0.5f ? (byte)1 : (byte)0; flag = DecoState.DirtyVisible; break;
				default: return;
			}

			s.DirtyFlags |= flag;
			if (!_inDirtyList[decoIdx])
			{
				_inDirtyList[decoIdx] = true;
				_dirtyIndices[_dirtyCount++] = decoIdx;
			}
		}

		public void ClearDirtyList()
		{
			for (int i = 0; i < _dirtyCount; i++)
			{
				int idx = _dirtyIndices[i];
				States[idx].DirtyFlags = 0;
				_inDirtyList[idx] = false;
			}
			_dirtyCount = 0;
		}
	}
}
