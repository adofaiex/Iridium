using System;
using System.Runtime.InteropServices;

namespace Iridium.Playback
{
	/// <summary>
	/// Channel identifiers shared across Rust `timeline_kernel`, v2, and v3.
	/// </summary>
	public static class TimelineChannel
	{
		public const byte PosX = 0;
		public const byte PosY = 1;
		public const byte RotZ = 2;
		public const byte ScaleX = 3;
		public const byte ScaleY = 4;
		public const byte Opacity = 5;
		public const byte PivotX = 6;
		public const byte PivotY = 7;
		public const byte ColorR = 8;
		public const byte ColorG = 9;
		public const byte ColorB = 10;
		public const byte ColorA = 11;
		public const byte Depth = 12;
		public const byte Visible = 13;
		public const byte CamPosX = 14;
		public const byte CamPosY = 15;
		public const byte CamRotZ = 16;
		public const byte CamZoom = 17;
		/// <summary>Virtual decoration texture slot override (decorationImage swaps).</summary>
		public const byte ImageSlot = 18;
	}

	/// <summary>
	/// Blittable segment layout mirrored byte-for-byte with Rust `timeline::TimelineSegment`.
	/// Total size: 40 bytes (no padding holes on x86/x64/arm64).
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct TimelineSegment
	{
		public double StartTime;
		public double EndTime;
		public float OrigDuration;
		public float StartVal;
		public float EndVal;
		public uint EntityId;
		public int EaseId;
		public byte Channel;
		public byte Pad0;
		public byte Pad1;
		public byte Pad2;

		public TimelineSegment(
			uint entityId,
			byte channel,
			double startTime,
			double endTime,
			float origDuration,
			float startVal,
			float endVal,
			int easeId)
		{
			StartTime = startTime;
			EndTime = endTime;
			OrigDuration = origDuration;
			StartVal = startVal;
			EndVal = endVal;
			EntityId = entityId;
			EaseId = easeId;
			Channel = channel;
			Pad0 = 0;
			Pad1 = 0;
			Pad2 = 0;
		}
	}

	/// <summary>
	/// Optional native function bundle bound from `iridium_core`.
	/// When null or missing a symbol, `PlaybackTimelineEngine` runs `ManagedTimelineFallback`.
	/// </summary>
	public sealed class NativeTimelineBindings
	{
		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int CreateFn(IntPtr segments, uint count, out ulong outHandle);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int DestroyFn(ulong handle);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int ResetFn(ulong handle);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int EvalFn(
			ulong handle,
			double time,
			IntPtr outEntityIds,
			IntPtr outChannels,
			IntPtr outValues,
			uint maxOut,
			out uint outCount);

		public CreateFn? Create;
		public DestroyFn? Destroy;
		public ResetFn? Reset;
		public EvalFn? Tick;
		public EvalFn? Scrub;

		public bool IsComplete =>
			Create != null && Destroy != null && Reset != null && Tick != null && Scrub != null;
	}

	/// <summary>
	/// Latches the custom playback engine setting per level/editor session so it can never be
	/// toggled mid-chart or mid-editor-playMode (eliminates torn object states and huge sync rebuilds).
	/// </summary>
	public sealed class PlaybackSessionGuard
	{
		public bool IsSessionActive { get; private set; }
		public bool ActiveEngineEnabled { get; private set; }
		public bool PendingChange { get; private set; }

		/// <summary>Call once when loading a chart in scnGame or opening a chart in scnEditor.</summary>
		public bool BeginSession(bool desiredEnabled)
		{
			IsSessionActive = true;
			ActiveEngineEnabled = desiredEnabled;
			PendingChange = false;
			return ActiveEngineEnabled;
		}

		/// <summary>Call when unloading the chart / returning to level select or menu.</summary>
		public void EndSession()
		{
			IsSessionActive = false;
			ActiveEngineEnabled = false;
			PendingChange = false;
		}

		/// <summary>
		/// Marks that the user toggled the setting while a chart session is active.
		/// Returns true if the toggle can apply immediately (no active session).
		/// </summary>
		public bool NotifyToggle(bool desiredEnabled)
		{
			if (!IsSessionActive)
			{
				ActiveEngineEnabled = desiredEnabled;
				PendingChange = false;
				return true;
			}
			PendingChange = desiredEnabled != ActiveEngineEnabled;
			return false;
		}
	}
}
