using System;
using System.Collections.Generic;
using Iridium.Native;

namespace Iridium.Playback
{
	/// <summary>
	/// Optional native export binder + shared session-latched manager for the custom playback engine.
	/// Lives in `shared/Playback/` and compiles cleanly into both v2 and v3.
	/// </summary>
	public static class PlaybackSessionManager
	{
		private static NativeTimelineBindings? _cachedBindings;
		private static bool _bindingsProbed;

		public static readonly PlaybackSessionGuard Guard = new();

		public static PlaybackTimelineEngine? ActiveEngine { get; private set; }

		/// <summary>True only when the current chart session latched the custom playback engine ON.</summary>
		public static bool IsSessionEngineActive => Guard.IsSessionActive && Guard.ActiveEngineEnabled;

		public static bool HasPendingToggle => Guard.PendingChange;

		/// <summary>
		/// Resolves optional `iridium_core_timeline_*` exports from `IridiumNative`.
		/// Returns null when running on an older `iridium_core.dll` without timeline symbols;
		/// callers transparently fall back to `ManagedTimelineFallback`.
		/// </summary>
		public static NativeTimelineBindings? TryGetNativeBindings()
		{
			if (_bindingsProbed) return _cachedBindings;
			_bindingsProbed = true;

			try
			{
				if (!IridiumNative.Available)
					return null;

				var bindings = new NativeTimelineBindings
				{
					Create = IridiumNative.GetExport<NativeTimelineBindings.CreateFn>("iridium_core_timeline_create"),
					Destroy = IridiumNative.GetExport<NativeTimelineBindings.DestroyFn>("iridium_core_timeline_destroy"),
					Reset = IridiumNative.GetExport<NativeTimelineBindings.ResetFn>("iridium_core_timeline_reset"),
					Tick = IridiumNative.GetExport<NativeTimelineBindings.EvalFn>("iridium_core_timeline_tick"),
					Scrub = IridiumNative.GetExport<NativeTimelineBindings.EvalFn>("iridium_core_timeline_scrub"),
				};

				if (bindings.IsComplete)
				{
					_cachedBindings = bindings;
					Main.Logger?.Log("[PlaybackEngine] Using native iridium_core timeline kernel");
				}
				else
				{
					Main.Logger?.Log("[PlaybackEngine] Native timeline exports not present; using managed C# fallback");
				}
			}
			catch (Exception ex)
			{
				Main.Logger?.Warning($"[PlaybackEngine] Native timeline bind skipped: {ex.Message}");
				_cachedBindings = null;
			}

			return _cachedBindings;
		}

		/// <summary>
		/// Latches the desired engine state for a newly loaded chart session (`scnGame` or `scnEditor`).
		/// </summary>
		public static bool BeginSession(bool desiredEnabled)
		{
			DisposeActiveEngine();
			bool enabled = Guard.BeginSession(desiredEnabled);
			if (enabled)
				Main.Logger?.Log("[PlaybackEngine] Session started (latched ON)");
			return enabled;
		}

		/// <summary>
		/// Compiles and replaces the active timeline engine for the current session.
		/// </summary>
		public static PlaybackTimelineEngine InstallTimeline(
			TimelineSegment[] segments,
			int maxDeltaCapacity = 4096,
			Func<int, float, float, float>? managedEaseEval = null)
		{
			DisposeActiveEngine();
			// Scrub/Tick emit at most one delta per unique (entity, channel) slot; that count can
			// exceed 65k on heavy charts (e.g. 23k virtual decorations x several channels), so a
			// fixed 65k cap silently truncates and leaves most entities stuck at their initial state.
			int cap = Math.Max(maxDeltaCapacity, Math.Max(1024, segments.Length));
			var engine = new PlaybackTimelineEngine(segments, cap, TryGetNativeBindings(), managedEaseEval);
			ActiveEngine = engine;
			Main.Logger?.Log($"[PlaybackEngine] Installed timeline: {segments.Length} segment(s), backend={(engine.UsingNative ? "rust" : "managed")}");
			return engine;
		}

		public static void Reset()
		{
			ActiveEngine?.Reset();
		}

		public static void EndSession()
		{
			bool wasActive = Guard.IsSessionActive;
			DisposeActiveEngine();
			Guard.EndSession();
			if (wasActive)
				Main.Logger?.Log("[PlaybackEngine] Session ended");
		}

		/// <summary>
		/// Called when the user flips the settings toggle.
		/// If a chart session is currently active, defers taking effect until next chart load.
		/// </summary>
		public static bool NotifyToggle(bool desiredEnabled)
		{
			bool appliedNow = Guard.NotifyToggle(desiredEnabled);
			if (!appliedNow)
				Main.Logger?.Log("[PlaybackEngine] Toggle deferred until next chart load / exit editor");
			return appliedNow;
		}

		private static void DisposeActiveEngine()
		{
			var eng = ActiveEngine;
			ActiveEngine = null;
			if (eng != null)
			{
				try { eng.Dispose(); } catch { }
			}
		}

		/// <summary>
		/// Builds a deduplicated flat segment array from a reusable list.
		/// </summary>
		public static TimelineSegment[] ToArray(List<TimelineSegment> buffer)
		{
			return buffer == null || buffer.Count == 0 ? Array.Empty<TimelineSegment>() : buffer.ToArray();
		}
	}
}
