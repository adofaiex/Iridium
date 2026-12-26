using System;
using System.Runtime.InteropServices;
using Iridium.Native;

namespace Iridium.Playback
{
	public static class QuadBuildFlags
	{
		public const uint Visible = 1u << 0;
		public const uint Hydrated = 1u << 1;
		public const uint ClampScreen = 1u << 2;
		public const uint CameraAspect = 1u << 3;
		public const uint LockRotation = 1u << 4;
		public const uint LockScale = 1u << 5;
	}

	/// <summary>
	/// Blittable per-decoration quad input mirrored byte-for-byte with Rust `quad_batch::QuadBuildInput`.
	/// Total size: 96 bytes (24 x 4-byte scalars, zero padding holes on all targets).
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct VirtualQuadInput
	{
		public float PosX;
		public float PosY;
		public float PivotX;
		public float PivotY;
		public float StartPosX;
		public float StartPosY;
		public float RotDeg;
		public float ScaleX;
		public float ScaleY;
		public float HalfW;
		public float HalfH;
		public float TrimOffX;
		public float TrimOffY;
		public float ParallaxX;
		public float ParallaxY;
		public float ParallaxOffX;
		public float ParallaxOffY;
		public float UvMinX;
		public float UvMinY;
		public float UvMaxX;
		public float UvMaxY;
		public float ZOrder;
		public uint ColorRgba;
		public uint Flags;
	}

	/// <summary>
	/// Blittable camera parameters mirrored byte-for-byte with Rust `quad_batch::QuadCameraParams`.
	/// Total size: 48 bytes (12 x float).
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct QuadCameraParams
	{
		public float CamX;
		public float CamY;
		public float CamRotDeg;
		public float CamScaleMult;
		public float ViewMinX;
		public float ViewMinY;
		public float ViewMaxX;
		public float ViewMaxY;
		public float OrthoSize;
		public float Aspect;
		public float CamCos;
		public float CamSin;
	}

	/// <summary>
	/// Shared wrapper over Rust `iridium_core_quad_batch_build` with a bit-for-bit
	/// matching pure C# fallback.
	/// </summary>
	public static class QuadBatchKernel
	{
		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate int BuildFn(
			IntPtr items,
			uint count,
			ref QuadCameraParams cam,
			IntPtr outVertsXyz,
			IntPtr outUvsXy,
			IntPtr outColorsRgba,
			uint maxQuads,
			out uint outWritten);

		private static bool _probed;
		private static BuildFn? _nativeBuild;
		private static bool _nativeFailed;

		private const float DegToRad = (float)(Math.PI / 180.0);

		public static bool NativeAvailable
		{
			get
			{
				EnsureProbed();
				return _nativeBuild != null && !_nativeFailed;
			}
		}

		private static void EnsureProbed()
		{
			if (_probed) return;
			_probed = true;
			try
			{
				if (!IridiumNative.Available) return;
				_nativeBuild = IridiumNative.GetExport<BuildFn>("iridium_core_quad_batch_build");
			}
			catch
			{
				_nativeBuild = null;
			}
		}

		public static int Build(
			VirtualQuadInput[] items,
			int count,
			in QuadCameraParams cam,
			float[] outVertsXyz,
			float[] outUvsXy,
			uint[] outColorsRgba,
			int maxQuads,
			out bool usedNative)
		{
			usedNative = false;
			if (count <= 0 || maxQuads <= 0 || items == null)
				return 0;

			EnsureProbed();
			if (_nativeBuild != null && !_nativeFailed)
			{
				var camCopy = cam;
				GCHandle hItems = GCHandle.Alloc(items, GCHandleType.Pinned);
				GCHandle hVerts = GCHandle.Alloc(outVertsXyz, GCHandleType.Pinned);
				GCHandle hUvs = GCHandle.Alloc(outUvsXy, GCHandleType.Pinned);
				GCHandle hCols = GCHandle.Alloc(outColorsRgba, GCHandleType.Pinned);
				try
				{
					int rc = _nativeBuild(
						hItems.AddrOfPinnedObject(),
						(uint)count,
						ref camCopy,
						hVerts.AddrOfPinnedObject(),
						hUvs.AddrOfPinnedObject(),
						hCols.AddrOfPinnedObject(),
						(uint)maxQuads,
						out uint written);
					if (rc == 0)
					{
						usedNative = true;
						return (int)written;
					}
					_nativeFailed = true;
				}
				catch
				{
					_nativeFailed = true;
				}
				finally
				{
					hItems.Free();
					hVerts.Free();
					hUvs.Free();
					hCols.Free();
				}
			}

			return BuildManaged(items, count, in cam, outVertsXyz, outUvsXy, outColorsRgba, maxQuads);
		}

		public static int BuildManaged(
			VirtualQuadInput[] items,
			int count,
			in QuadCameraParams cam,
			float[] outVertsXyz,
			float[] outUvsXy,
			uint[] outColorsRgba,
			int maxQuads)
		{
			int cap = Math.Min(
				maxQuads,
				Math.Min(outVertsXyz.Length / 12, Math.Min(outUvsXy.Length / 8, outColorsRgba.Length / 4)));
			if (cap <= 0 || count <= 0) return 0;
			if (count > items.Length) count = items.Length;

			float safeAspect = cam.Aspect > 1e-6f ? cam.Aspect : 1.0f;
			float invAspect = 1.0f / safeAspect;
			float screenW = 2.0f * cam.OrthoSize * safeAspect;
			float screenH = 2.0f * cam.OrthoSize;
			int written = 0;

			for (int i = 0; i < count; i++)
			{
				ref var item = ref items[i];
				uint flags = item.Flags;
				if ((flags & QuadBuildFlags.Visible) == 0 || (flags & QuadBuildFlags.Hydrated) != 0)
					continue;
				if ((item.ColorRgba >> 24) == 0)
					continue;

				float wx, wy;
				if ((flags & QuadBuildFlags.ClampScreen) != 0)
				{
					float sxp = item.PosX + item.PivotX;
					float syp = item.PosY + item.PivotY;
					if ((flags & QuadBuildFlags.CameraAspect) != 0)
						sxp *= invAspect;
					float nx = sxp / 20.0f;
					float ny = syp / 20.0f;
					float lx = nx * screenW;
					float ly = ny * screenH;
					float rx = lx * cam.CamCos - ly * cam.CamSin;
					float ry = lx * cam.CamSin + ly * cam.CamCos;
					wx = cam.CamX + rx + item.ParallaxOffX;
					wy = cam.CamY + ry + item.ParallaxOffY;
				}
				else
				{
					wx = (cam.CamX - item.PosX) * item.ParallaxX + item.PosX + item.ParallaxOffX;
					wy = (cam.CamY - item.PosY) * item.ParallaxY + item.PosY + item.ParallaxOffY;
				}

				float csm = (flags & QuadBuildFlags.LockScale) != 0 ? cam.CamScaleMult : 1.0f;
				float sx = item.ScaleX * csm;
				float sy = item.ScaleY * csm;

				float deg = item.RotDeg + ((flags & QuadBuildFlags.LockRotation) != 0 ? cam.CamRotDeg : 0.0f);
				float rad = deg * DegToRad;
				float sinR = (float)Math.Sin(rad);
				float cosR = (float)Math.Cos(rad);

				float cx0 = (item.PivotX + item.TrimOffX - item.HalfW) * sx;
				float cx1 = (item.PivotX + item.TrimOffX + item.HalfW) * sx;
				float cy0 = (item.PivotY + item.TrimOffY - item.HalfH) * sy;
				float cy1 = (item.PivotY + item.TrimOffY + item.HalfH) * sy;

				float x0 = wx + (cx0 * cosR - cy0 * sinR);
				float y0 = wy + (cx0 * sinR + cy0 * cosR);
				float x1 = wx + (cx0 * cosR - cy1 * sinR);
				float y1 = wy + (cx0 * sinR + cy1 * cosR);
				float x2 = wx + (cx1 * cosR - cy1 * sinR);
				float y2 = wy + (cx1 * sinR + cy1 * cosR);
				float x3 = wx + (cx1 * cosR - cy0 * sinR);
				float y3 = wy + (cx1 * sinR + cy0 * cosR);

				float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
				float maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
				float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
				float maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));

				if (maxX < cam.ViewMinX || minX > cam.ViewMaxX || maxY < cam.ViewMinY || minY > cam.ViewMaxY)
					continue;

				if (written >= cap)
					break;

				int vb = written * 12;
				float z = item.ZOrder;
				outVertsXyz[vb] = x0;
				outVertsXyz[vb + 1] = y0;
				outVertsXyz[vb + 2] = z;
				outVertsXyz[vb + 3] = x1;
				outVertsXyz[vb + 4] = y1;
				outVertsXyz[vb + 5] = z;
				outVertsXyz[vb + 6] = x2;
				outVertsXyz[vb + 7] = y2;
				outVertsXyz[vb + 8] = z;
				outVertsXyz[vb + 9] = x3;
				outVertsXyz[vb + 10] = y3;
				outVertsXyz[vb + 11] = z;

				int ub = written * 8;
				outUvsXy[ub] = item.UvMinX;
				outUvsXy[ub + 1] = item.UvMinY;
				outUvsXy[ub + 2] = item.UvMinX;
				outUvsXy[ub + 3] = item.UvMaxY;
				outUvsXy[ub + 4] = item.UvMaxX;
				outUvsXy[ub + 5] = item.UvMaxY;
				outUvsXy[ub + 6] = item.UvMaxX;
				outUvsXy[ub + 7] = item.UvMinY;

				int cb = written * 4;
				uint col = item.ColorRgba;
				outColorsRgba[cb] = col;
				outColorsRgba[cb + 1] = col;
				outColorsRgba[cb + 2] = col;
				outColorsRgba[cb + 3] = col;

				written++;
			}

			return written;
		}
	}
}
