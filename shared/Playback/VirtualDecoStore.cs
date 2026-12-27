using System;
using System.Collections.Generic;

namespace Iridium.Playback
{
	public static class VirtualPlacement
	{
		public const byte Tile = 0;
		public const byte Global = 1;
		public const byte Camera = 2;
		public const byte CameraAspect = 3;
	}

	/// <summary>
	/// Immutable setup metadata for a GameObject-free virtual decoration.
	/// Enables O(N) flat ResetToInitial() and exact on-demand hydration into a real `scrDecoration`.
	/// </summary>
	public struct VirtualDecoMeta
	{
		public float StartPosX;
		public float StartPosY;
		public float StartRot;
		public float BaseScaleX;
		public float BaseScaleY;
		public float BasePivotX;
		public float BasePivotY;
		public float CropPivotOffX;
		public float CropPivotOffY;
		public float BaseColorR;
		public float BaseColorG;
		public float BaseColorB;
		public float BaseColorA;
		public float BaseOpacity;
		public float ParallaxX;
		public float ParallaxY;
		public float ParallaxOffsetX;
		public float ParallaxOffsetY;
		public float ScaleMultiplier;
		public float TexScaleMultX;
		public float TexScaleMultY;
		/// <summary>Compensation for TextureOptimizationPatch resizing a texture by divideBy.</summary>
		public float DecorRatioX;
		public float DecorRatioY;
		public int BaseDepth;
		public int ParentFloorNum;
		public int TextureSlotId;
		public byte PlacementType;
		public byte BaseVisible;
		public byte LockRotation;
		public byte LockScale;
		public byte Smoothing;
		// Integer tile repeat (AddDecoration "tile"); 0 or 1 = untiled.
		public byte TileX;
		public byte TileY;
	}

	/// <summary>
	/// Flat SoA container for GameObject-free virtual decorations.
	/// Holds live `DecoState` + immutable `VirtualDecoMeta` + tag/event lookup tables.
	/// </summary>
	public sealed class VirtualDecoStore
	{
		private DecoState[] _states;
		private VirtualDecoMeta[] _metas;
		private object?[] _sourceEvents;
		private int _count;
		private int _hydratedCount;

		private readonly Dictionary<string, List<int>> _tagToIndices = new(StringComparer.Ordinal);
		private readonly Dictionary<object, int> _eventToIndex = new();

		public DecoState[] States => _states;
		public VirtualDecoMeta[] Metas => _metas;
		public object?[] SourceEvents => _sourceEvents;
		public int Count => _count;
		public int HydratedCount => _hydratedCount;
		/// <summary>Bumped whenever any render-visible state changes; lets the renderer skip idle frames.</summary>
		public int Version { get; private set; }

		public VirtualDecoStore(int initialCapacity = 0)
		{
			int cap = Math.Max(0, initialCapacity);
			_states = cap == 0 ? Array.Empty<DecoState>() : new DecoState[cap];
			_metas = cap == 0 ? Array.Empty<VirtualDecoMeta>() : new VirtualDecoMeta[cap];
			_sourceEvents = cap == 0 ? Array.Empty<object?>() : new object?[cap];
		}

		private void EnsureCapacity(int needed)
		{
			if (needed <= _states.Length) return;
			int newCap = Math.Max(needed, _states.Length == 0 ? 64 : _states.Length * 2);
			Array.Resize(ref _states, newCap);
			Array.Resize(ref _metas, newCap);
			Array.Resize(ref _sourceEvents, newCap);
		}

		public int Add(in VirtualDecoMeta meta, object? sourceEvent, string[]? tags)
		{
			int idx = _count;
			EnsureCapacity(idx + 1);

			_metas[idx] = meta;
			_sourceEvents[idx] = sourceEvent;
			_states[idx] = new DecoState
			{
				PosX = meta.StartPosX,
				PosY = meta.StartPosY,
				PivotX = meta.BasePivotX,
				PivotY = meta.BasePivotY,
				// RotZ stores the animation delta (`rotAngle`), matching scrDecoration.SetRotation().
				RotZ = 0f,
				ScaleX = meta.BaseScaleX,
				ScaleY = meta.BaseScaleY,
				ColorR = meta.BaseColorR,
				ColorG = meta.BaseColorG,
				ColorB = meta.BaseColorB,
				ColorA = meta.BaseColorA,
				Opacity = meta.BaseOpacity,
				Depth = meta.BaseDepth,
				Visible = meta.BaseVisible,
				Hydrated = 0,
				Pinned = 0,
				DirtyFlags = 0,
				TextureSlot = -1
			};

			if (sourceEvent != null && !_eventToIndex.ContainsKey(sourceEvent))
				_eventToIndex[sourceEvent] = idx;

			if (tags != null && tags.Length > 0)
			{
				for (int i = 0; i < tags.Length; i++)
				{
					string tag = tags[i];
					if (string.IsNullOrEmpty(tag)) continue;
					AddTagMapping(tag, idx);
				}
			}
			else
			{
				AddTagMapping("NO TAG", idx);
			}

			_count = idx + 1;
			Version++;
			return idx;
		}

		private void AddTagMapping(string tag, int idx)
		{
			if (!_tagToIndices.TryGetValue(tag, out var list))
			{
				list = new List<int>(4);
				_tagToIndices[tag] = list;
			}
			list.Add(idx);
		}

		/// <summary>
		/// Updates a single channel on a virtual decoration state.
		/// Returns true if the depth changed (caller should mark renderer structural-dirty).
		/// </summary>
		public bool ApplyChannel(int idx, byte channel, float value)
		{
			if ((uint)idx >= (uint)_count) return false;
			ref var s = ref _states[idx];
			Version++;
			switch (channel)
			{
				case TimelineChannel.PosX: s.PosX = value; return false;
				case TimelineChannel.PosY: s.PosY = value; return false;
				case TimelineChannel.PivotX: s.PivotX = value; return false;
				case TimelineChannel.PivotY: s.PivotY = value; return false;
				case TimelineChannel.RotZ: s.RotZ = value; return false;
				case TimelineChannel.ScaleX: s.ScaleX = value; return false;
				case TimelineChannel.ScaleY: s.ScaleY = value; return false;
				case TimelineChannel.ColorR: s.ColorR = value; return false;
				case TimelineChannel.ColorG: s.ColorG = value; return false;
				case TimelineChannel.ColorB: s.ColorB = value; return false;
				case TimelineChannel.ColorA: s.ColorA = value; return false;
				case TimelineChannel.Opacity: s.Opacity = value; return false;
				case TimelineChannel.Depth:
				{
					int newDepth = (int)Math.Round(value);
					if (newDepth != s.Depth)
					{
						s.Depth = newDepth;
						return true;
					}
					return false;
				}
				case TimelineChannel.Visible:
					s.Visible = value >= 0.5f ? (byte)1 : (byte)0;
					return false;
				case TimelineChannel.ImageSlot:
				{
					int newSlot = (int)Math.Round(value);
					if (newSlot != s.TextureSlot)
					{
						s.TextureSlot = newSlot;
						return true; // renderer structure changed (slot bucket)
					}
					return false;
				}
				default:
					return false;
			}
		}

		public void ResetToInitial(bool preserveHydrated = true)
		{
			for (int i = 0; i < _count; i++)
			{
				ref var m = ref _metas[i];
				byte hydrated = preserveHydrated ? _states[i].Hydrated : (byte)0;
				byte pinned = preserveHydrated ? _states[i].Pinned : (byte)0;
				_states[i] = new DecoState
				{
					PosX = m.StartPosX,
					PosY = m.StartPosY,
					PivotX = m.BasePivotX,
					PivotY = m.BasePivotY,
					RotZ = 0f,
					ScaleX = m.BaseScaleX,
					ScaleY = m.BaseScaleY,
					ColorR = m.BaseColorR,
					ColorG = m.BaseColorG,
					ColorB = m.BaseColorB,
					ColorA = m.BaseColorA,
					Opacity = m.BaseOpacity,
					Depth = m.BaseDepth,
					Visible = m.BaseVisible,
					Hydrated = hydrated,
					Pinned = pinned,
					DirtyFlags = 0,
					TextureSlot = -1
				};
			}
			if (!preserveHydrated)
				_hydratedCount = 0;
			Version++;
		}

		public bool TryGetIndexByEvent(object? sourceEvent, out int index)
		{
			if (sourceEvent != null && _eventToIndex.TryGetValue(sourceEvent, out index))
				return true;
			index = -1;
			return false;
		}

		public bool TryGetTagIndices(string tag, out List<int> indices)
		{
			if (!string.IsNullOrEmpty(tag) && _tagToIndices.TryGetValue(tag, out var list) && list != null)
			{
				indices = list;
				return true;
			}
			indices = null!;
			return false;
		}

		public void MarkHydrated(int idx)
		{
			if ((uint)idx >= (uint)_count) return;
			if (_states[idx].Hydrated == 0)
			{
				_states[idx].Hydrated = 1;
				_hydratedCount++;
				Version++;
			}
		}

		public void Clear()
		{
			_count = 0;
			_hydratedCount = 0;
			_tagToIndices.Clear();
			_eventToIndex.Clear();
			_states = Array.Empty<DecoState>();
			_metas = Array.Empty<VirtualDecoMeta>();
			_sourceEvents = Array.Empty<object?>();
			Version++;
		}
	}
}
