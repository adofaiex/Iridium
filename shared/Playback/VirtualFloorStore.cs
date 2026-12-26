using System;
using System.Collections.Generic;

namespace Iridium.Playback
{
	/// <summary>
	/// Paged Structure-of-Arrays (SoA) floor store for ultra-large charts (millions of tiles).
	/// Floors are grouped into fixed 256-item pages with zero per-floor Unity GameObjects.
	/// Dirty pages are tracked for incremental GPU `ComputeBuffer` uploads in the instanced renderer.
	/// </summary>
	public sealed class VirtualFloorStore
	{
		public const int PageShift = 8;
		public const int PageSize = 1 << PageShift; // 256 floors per page
		public const int PageMask = PageSize - 1;

		public sealed class FloorPage
		{
			public readonly int PageIndex;
			public readonly FloorState[] States = new FloorState[PageSize];
			public bool Dirty;

			public FloorPage(int pageIndex)
			{
				PageIndex = pageIndex;
			}
		}

		private FloorPage?[] _pages;
		private readonly List<int> _dirtyPages = new();
		private readonly HashSet<int> _dirtyPageSet = new();
		private int _count;

		public int Count => _count;
		public int PageCount => _pages.Length;
		public int DirtyPageCount => _dirtyPages.Count;
		public IReadOnlyList<int> DirtyPages => _dirtyPages;

		public VirtualFloorStore(int initialCapacity = 0)
		{
			int pageCount = initialCapacity <= 0 ? 0 : (initialCapacity + PageSize - 1) >> PageShift;
			_pages = pageCount == 0 ? Array.Empty<FloorPage?>() : new FloorPage?[pageCount];
			_count = Math.Max(0, initialCapacity);
		}

		public void EnsureCapacity(int floorCount)
		{
			if (floorCount <= _count) return;
			_count = floorCount;
			int neededPages = (floorCount + PageSize - 1) >> PageShift;
			if (neededPages > _pages.Length)
			{
				int newLen = Math.Max(neededPages, _pages.Length == 0 ? 4 : _pages.Length * 2);
				Array.Resize(ref _pages, newLen);
			}
		}

		public FloorPage? GetPage(int pageIndex)
		{
			return (uint)pageIndex < (uint)_pages.Length ? _pages[pageIndex] : null;
		}

		public FloorPage GetOrCreatePage(int pageIndex)
		{
			if (pageIndex >= _pages.Length)
				EnsureCapacity((pageIndex + 1) << PageShift);
			var page = _pages[pageIndex];
			if (page == null)
			{
				page = new FloorPage(pageIndex);
				_pages[pageIndex] = page;
			}
			return page;
		}

		public void SetState(int floorIndex, in FloorState state)
		{
			if (floorIndex < 0) return;
			if (floorIndex >= _count) EnsureCapacity(floorIndex + 1);
			int pageIdx = floorIndex >> PageShift;
			int slotIdx = floorIndex & PageMask;
			var page = GetOrCreatePage(pageIdx);
			page.States[slotIdx] = state;
			MarkPageDirty(pageIdx, page);
		}

		public bool TryGetState(int floorIndex, out FloorState state)
		{
			if ((uint)floorIndex >= (uint)_count)
			{
				state = default;
				return false;
			}
			int pageIdx = floorIndex >> PageShift;
			var page = GetPage(pageIdx);
			if (page == null)
			{
				state = default;
				return false;
			}
			state = page.States[floorIndex & PageMask];
			return true;
		}

		public void ApplyChannel(int floorIndex, byte channel, float value)
		{
			if ((uint)floorIndex >= (uint)_count) return;
			int pageIdx = floorIndex >> PageShift;
			int slotIdx = floorIndex & PageMask;
			var page = GetOrCreatePage(pageIdx);
			ref var s = ref page.States[slotIdx];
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
			MarkPageDirty(pageIdx, page);
		}

		private void MarkPageDirty(int pageIdx, FloorPage page)
		{
			if (!page.Dirty)
			{
				page.Dirty = true;
				if (_dirtyPageSet.Add(pageIdx))
					_dirtyPages.Add(pageIdx);
			}
		}

		public void ClearDirtyPages()
		{
			for (int i = 0; i < _dirtyPages.Count; i++)
			{
				int pIdx = _dirtyPages[i];
				var page = GetPage(pIdx);
				if (page != null) page.Dirty = false;
			}
			_dirtyPages.Clear();
			_dirtyPageSet.Clear();
		}

		public void Clear()
		{
			_pages = Array.Empty<FloorPage?>();
			_dirtyPages.Clear();
			_dirtyPageSet.Clear();
			_count = 0;
		}
	}
}
