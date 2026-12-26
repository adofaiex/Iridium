using System;
using System.Runtime.InteropServices;
using Iridium.Native;

namespace Iridium.Playback
{
	/// <summary>
	/// Shared wrapper over Rust `iridium_core_spatial_*` uniform-grid AABB index
	/// with a pure C# fallback. Used for fast editor hit-testing and camera frustum
	/// culling of virtualized decorations/floors without touching Unity Physics2D.
	/// </summary>
	public sealed class SpatialGrid
	{
		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate int RebuildFn(uint count, IntPtr rects);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate int QueryFn(float minX, float minY, float maxX, float maxY, IntPtr outIds, uint cap);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate uint CountFn();

		private static bool _probed;
		private static RebuildFn? _rebuild;
		private static QueryFn? _query;
		private static CountFn? _countFn;

		private float[] _fallbackRects = Array.Empty<float>();
		private int _fallbackCount;
		private bool _useNative;

		public bool UsingNative => _useNative;
		public int Count => _useNative && _countFn != null ? (int)_countFn() : _fallbackCount;

		private static void EnsureProbed()
		{
			if (_probed) return;
			_probed = true;
			try
			{
				if (!IridiumNative.Available) return;
				var r = IridiumNative.GetExport<RebuildFn>("iridium_core_spatial_rebuild");
				var q = IridiumNative.GetExport<QueryFn>("iridium_core_spatial_query");
				var c = IridiumNative.GetExport<CountFn>("iridium_core_spatial_count");
				if (r != null && q != null && c != null)
				{
					_rebuild = r;
					_query = q;
					_countFn = c;
				}
			}
			catch
			{
				_rebuild = null;
				_query = null;
				_countFn = null;
			}
		}

		/// <summary>
		/// Rebuilds the spatial index from packed `[minX, minY, maxX, maxY]` quads (4 floats per item).
		/// </summary>
		public void Rebuild(float[] packedRects, int itemCount)
		{
			if (itemCount < 0) itemCount = 0;
			if (packedRects == null || packedRects.Length < itemCount * 4)
				itemCount = packedRects == null ? 0 : packedRects.Length / 4;

			EnsureProbed();
			if (_rebuild != null && _query != null)
			{
				if (itemCount == 0)
				{
					_rebuild(0, IntPtr.Zero);
					_useNative = true;
					_fallbackCount = 0;
					return;
				}

				var handle = GCHandle.Alloc(packedRects, GCHandleType.Pinned);
				try
				{
					int rc = _rebuild((uint)itemCount, handle.AddrOfPinnedObject());
					if (rc == 0)
					{
						_useNative = true;
						_fallbackCount = 0;
						return;
					}
				}
				finally
				{
					handle.Free();
				}
			}

			// Pure C# fallback.
			_useNative = false;
			_fallbackCount = itemCount;
			int len = itemCount * 4;
			if (_fallbackRects.Length < len)
				_fallbackRects = new float[len];
			if (len > 0)
				Array.Copy(packedRects!, 0, _fallbackRects, 0, len);
		}

		/// <summary>
		/// Writes indices of all AABBs overlapping `[minX..maxX, minY..maxY]` into `outIds`.
		/// Returns the total candidate count (may exceed `outIds.Length`).
		/// </summary>
		public int Query(float minX, float minY, float maxX, float maxY, uint[] outIds)
		{
			int cap = outIds != null ? outIds.Length : 0;
			if (_useNative && _query != null)
			{
				if (cap == 0)
					return _query(minX, minY, maxX, maxY, IntPtr.Zero, 0);

				var handle = GCHandle.Alloc(outIds, GCHandleType.Pinned);
				try
				{
					return _query(minX, minY, maxX, maxY, handle.AddrOfPinnedObject(), (uint)cap);
				}
				finally
				{
					handle.Free();
				}
			}

			int total = 0;
			for (int i = 0; i < _fallbackCount; i++)
			{
				int b = i * 4;
				float rx0 = _fallbackRects[b];
				float ry0 = _fallbackRects[b + 1];
				float rx1 = _fallbackRects[b + 2];
				float ry1 = _fallbackRects[b + 3];
				if (rx0 <= maxX && rx1 >= minX && ry0 <= maxY && ry1 >= minY)
				{
					if (total < cap)
						outIds![total] = (uint)i;
					total++;
				}
			}
			return total;
		}
	}
}
