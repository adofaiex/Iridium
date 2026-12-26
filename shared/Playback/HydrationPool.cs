using System;
using System.Collections.Generic;

namespace Iridium.Playback
{
	/// <summary>
	/// Generic lazy-hydration / escape-hatch pool for virtualized entities (decorations or floors).
	/// Unaccessed entities remain pure flat structs in `DecorationSoA` / Rust `timeline_kernel`.
	/// When external code or the editor requests a live object reference, `Hydrate` borrows
	/// a pooled instance and marks it resident (and optionally pinned) until released.
	/// </summary>
	public sealed class HydrationPool<T> where T : class
	{
		private readonly Stack<T> _free = new();
		private readonly Dictionary<uint, T> _active = new();
		private readonly HashSet<uint> _pinned = new();
		private readonly Func<uint, T>? _factory;
		private readonly Action<uint, T>? _onHydrate;
		private readonly Action<uint, T>? _onDehydrate;

		public int FreeCount => _free.Count;
		public int HydratedCount => _active.Count;
		public int PinnedCount => _pinned.Count;

		public HydrationPool(
			Func<uint, T>? factory = null,
			Action<uint, T>? onHydrate = null,
			Action<uint, T>? onDehydrate = null)
		{
			_factory = factory;
			_onHydrate = onHydrate;
			_onDehydrate = onDehydrate;
		}

		public bool TryGet(uint entityId, out T? instance) => _active.TryGetValue(entityId, out instance);

		public void RegisterExisting(uint entityId, T instance, bool pin = false)
		{
			if (instance == null) return;
			_active[entityId] = instance;
			if (pin) _pinned.Add(entityId);
		}

		public T? Hydrate(uint entityId, bool pin = false)
		{
			if (_active.TryGetValue(entityId, out var existing))
			{
				if (pin) _pinned.Add(entityId);
				return existing;
			}

			T? obj = _free.Count > 0 ? _free.Pop() : (_factory != null ? _factory(entityId) : null);
			if (obj == null) return null;

			_active[entityId] = obj;
			if (pin) _pinned.Add(entityId);
			_onHydrate?.Invoke(entityId, obj);
			return obj;
		}

		public bool Dehydrate(uint entityId, bool forceUnpin = false)
		{
			if (!forceUnpin && _pinned.Contains(entityId))
				return false;
			if (!_active.TryGetValue(entityId, out var obj))
				return false;

			_active.Remove(entityId);
			_pinned.Remove(entityId);
			_onDehydrate?.Invoke(entityId, obj);
			_free.Push(obj);
			return true;
		}

		public void SetPinned(uint entityId, bool pinned)
		{
			if (pinned) _pinned.Add(entityId);
			else _pinned.Remove(entityId);
		}

		public void Clear()
		{
			_active.Clear();
			_pinned.Clear();
			_free.Clear();
		}
	}
}
