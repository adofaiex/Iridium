using System;
using System.Runtime.InteropServices;

namespace Iridium.Playback
{
	/// <summary>
	/// Unified v2/v3 playback timeline engine.
	/// Prefers the Rust `iridium_core` handle when `NativeTimelineBindings` are complete;
	/// otherwise transparently runs `ManagedTimelineFallback` with identical semantics.
	/// </summary>
	public sealed class PlaybackTimelineEngine : IDisposable
	{
		private readonly NativeTimelineBindings? _native;
		private ulong _nativeHandle;
		private readonly ManagedTimelineFallback? _fallback;
		private bool _disposed;
		private GCHandle _pinIds;
		private GCHandle _pinChs;
		private GCHandle _pinVals;

		public bool UsingNative => _nativeHandle != 0;

		public uint[] OutEntityIds { get; }
		public byte[] OutChannels { get; }
		public float[] OutValues { get; }

		public PlaybackTimelineEngine(
			TimelineSegment[] segments,
			int maxDeltaCapacity = 4096,
			NativeTimelineBindings? nativeBindings = null,
			Func<int, float, float, float>? managedEaseEval = null)
		{
			if (maxDeltaCapacity < 16) maxDeltaCapacity = 16;
			OutEntityIds = new uint[maxDeltaCapacity];
			OutChannels = new byte[maxDeltaCapacity];
			OutValues = new float[maxDeltaCapacity];

			if (nativeBindings != null && nativeBindings.IsComplete)
			{
				_native = nativeBindings;
				if (TryCreateNative(segments, out _nativeHandle))
				{
					// Pin the reusable delta buffers once; CallNative previously allocated
					// three GCHandles on every Tick (every frame).
					_pinIds = GCHandle.Alloc(OutEntityIds, GCHandleType.Pinned);
					_pinChs = GCHandle.Alloc(OutChannels, GCHandleType.Pinned);
					_pinVals = GCHandle.Alloc(OutValues, GCHandleType.Pinned);
					return;
				}
				_nativeHandle = 0;
			}

			_fallback = new ManagedTimelineFallback(segments, managedEaseEval);
		}

		private bool TryCreateNative(TimelineSegment[] segments, out ulong handle)
		{
			handle = 0;
			if (_native == null || _native.Create == null) return false;
			if (segments == null || segments.Length == 0)
				return _native.Create(IntPtr.Zero, 0, out handle) == 0 && handle != 0;

			var pin = GCHandle.Alloc(segments, GCHandleType.Pinned);
			try
			{
				int rc = _native.Create(pin.AddrOfPinnedObject(), (uint)segments.Length, out handle);
				return rc == 0 && handle != 0;
			}
			catch
			{
				handle = 0;
				return false;
			}
			finally
			{
				if (pin.IsAllocated) pin.Free();
			}
		}

		public void Reset()
		{
			if (_disposed) return;
			if (_nativeHandle != 0 && _native?.Reset != null)
				_native.Reset(_nativeHandle);
			else
				_fallback?.Reset();
		}

		public int Tick(double time)
		{
			if (_disposed) return 0;
			if (_nativeHandle != 0 && _native?.Tick != null)
				return CallNative(_native.Tick, time);
			return _fallback != null ? _fallback.Tick(time, OutEntityIds, OutChannels, OutValues) : 0;
		}

		public int Scrub(double time)
		{
			if (_disposed) return 0;
			if (_nativeHandle != 0 && _native?.Scrub != null)
				return CallNative(_native.Scrub, time);
			return _fallback != null ? _fallback.Scrub(time, OutEntityIds, OutChannels, OutValues) : 0;
		}

		private int CallNative(NativeTimelineBindings.EvalFn fn, double time)
		{
			try
			{
				int rc = fn(
					_nativeHandle,
					time,
					_pinIds.AddrOfPinnedObject(),
					_pinChs.AddrOfPinnedObject(),
					_pinVals.AddrOfPinnedObject(),
					(uint)OutEntityIds.Length,
					out uint count);
				return rc == 0 ? (int)count : 0;
			}
			catch
			{
				return 0;
			}
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			if (_nativeHandle != 0 && _native?.Destroy != null)
			{
				try { _native.Destroy(_nativeHandle); } catch { }
				_nativeHandle = 0;
			}
			if (_pinIds.IsAllocated) _pinIds.Free();
			if (_pinChs.IsAllocated) _pinChs.Free();
			if (_pinVals.IsAllocated) _pinVals.Free();
		}
	}
}
