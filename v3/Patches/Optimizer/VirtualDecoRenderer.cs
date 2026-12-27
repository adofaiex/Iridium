using System;
using System.Collections.Generic;
using System.Diagnostics;
using Iridium.Playback;
using UnityEngine;
using UnityEngine.Rendering;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// GameObject-free batched renderer for `VirtualDecoStore` backed by Rust
	/// `iridium_core_quad_batch_build` (with pure C# fallback in `QuadBatchKernel`).
	///
	/// Features:
	/// - Texture slot deduplication by `(textureInstanceId, spriteRect, smoothing)`.
	/// - One-time alpha-trimmed tight UV rect scan for readable textures (cuts transparent GPU fillrate).
	/// - Pooled `MeshRenderer` buckets keyed by `(layer, sortingOrder, textureSlotId)` with 16-bit-safe
	///   chunk splitting (`MaxQuadsPerChunk = 16000`).
	/// - Zero per-frame heap allocation via reusable scratch arrays.
	/// </summary>
	public static class VirtualDecoRenderer
	{
		public const int ImageSlotHidden = -2;
		private const int MaxQuadsPerChunk = 16000;
		private const int CellGrid = 16;
		private const int MaxSubQuads = 8;
		private const int MaxPackedQuads = 16000;
		private const int AtlasPageSize = 4096;
		private const int MaxAtlasDim = 1024;
		private const int AtlasPadding = 2;
		private const int MaxAtlasPages = 4;

		public struct SubQuad
		{
			public float HalfW;
			public float HalfH;
			public float TrimOffX;
			public float TrimOffY;
			public float UvMinX;
			public float UvMinY;
			public float UvMaxX;
			public float UvMaxY;
		}

		public struct RawLayout
		{
			public float HalfW, HalfH, TrimOffX, TrimOffY;
			public float UvMinX, UvMinY, UvMaxX, UvMaxY;
			public SubQuad[]? SubQuads;
			public bool IsOpaque;
			public bool HasOpaqueCore;
			public float CoreHalfW, CoreHalfH, CoreOffX, CoreOffY;
		}

		private sealed class TextureSlot
		{
			public Texture2D Texture = null!;
			public Sprite? Sprite;
			public Material Material = null!;
			public float HalfW;
			public float HalfH;
			public float TrimOffX;
			public float TrimOffY;
			public float UvMinX;
			public float UvMinY;
			public float UvMaxX;
			public float UvMaxY;
			// Optional transparent-texel culling: for alpha-sparse images only emit quads
			// for occupied cells instead of rasterizing the whole transparent rectangle.
			public SubQuad[]? SubQuads;
			public bool IsOpaque;
			public bool HasOpaqueCore;
			public float CoreHalfW;
			public float CoreHalfH;
			public float CoreOffX;
			public float CoreOffY;
			public int AtlasPageId = -1;
			// Untrimmed sprite bounds (relative to the pivot), used to lay out tiled cells.
			public float FullHalfW;
			public float FullHalfH;
			public float FullOffX;
			public float FullOffY;
			// Point-filtered private copy for an unsmoothed sprite that did not fit an atlas page.
			public RenderTexture? OwnedTexture;
		}

		private sealed class AtlasShelf
		{
			public int Y;
			public int Height;
			public int UsedX;
		}

		private sealed class AtlasPage
		{
			public RenderTexture RT = null!;
			public Material Material = null!;
			public readonly List<AtlasShelf> Shelves = new();
			public int UsedY;
			// 3.3.1 point-samples unsmoothed decorations with the USE_POINT_SAMPLING material
			// keyword (the source texture stays bilinear), which Sprites/Default ignores, so
			// unsmoothed sprites live on their own point-filtered pages.
			public bool Point;
		}

		private struct SlotKey : IEquatable<SlotKey>
		{
			public int TexId;
			public int RectX, RectY, RectW, RectH;
			public byte Smoothing;

			public bool Equals(SlotKey o) =>
				TexId == o.TexId
				&& RectX == o.RectX && RectY == o.RectY && RectW == o.RectW && RectH == o.RectH
				&& Smoothing == o.Smoothing;

			public override bool Equals(object? obj) => obj is SlotKey o && Equals(o);

			public override int GetHashCode()
			{
				unchecked
				{
					int h = TexId;
					h = h * 397 ^ RectX;
					h = h * 397 ^ RectY;
					h = h * 397 ^ RectW;
					h = h * 397 ^ RectH;
					h = h * 397 ^ Smoothing;
					return h;
				}
			}
		}

		private sealed class RenderBucket
		{
			public GameObject? GO;
			public Mesh? Mesh;
			public MeshRenderer? Renderer;
			public int LastQuadCount;
			public int LastMatKey = int.MinValue;
			public int LastLayer = -1;
			public int LastOrder = int.MinValue;
			// Run identity of the last build. A run whose members are unchanged reuses its mesh;
			// a camera-independent run (world/tile placement, zero parallax, no camera locks)
			// reuses it even when the camera moved.
			public bool Valid;
			public bool CamIndependent;
			public int LastPacked;
			public int LastFirstMember = -1;
			public int LastLastMember = -1;
			// View rect a camera-independent run was culled against; reusable while the camera
			// view stays inside it (infinite when nothing in the run was outside it).
			public float BuiltMinX, BuiltMinY, BuiltMaxX, BuiltMaxY;
		}

		private struct LayoutInfo
		{
			public float HalfW, HalfH, TrimOffX, TrimOffY;
			public float UvMinX, UvMinY, UvMaxX, UvMaxY;
			public SubQuad[]? SubQuads;
			public bool IsOpaque;
			public bool HasOpaqueCore;
			public float CoreHalfW, CoreHalfH, CoreOffX, CoreOffY;
		}

		private static readonly Dictionary<int, LayoutInfo> _layoutCache = new();
		private static readonly List<TextureSlot> _slots = new();
		private static readonly Dictionary<SlotKey, int> _slotMap = new();
		private static readonly List<AtlasPage> _atlasPages = new();
		private static int _atlasedSlotCount;
		private static int _opaqueCoreSlotCount;
		private static Material? _blitMat;
		private static readonly List<RenderBucket> _batchPool = new();
		private static int _activeBatchCount;
		private static readonly List<int> _layerMembersBg = new();
		private static readonly List<int> _layerMembersDefault = new();
		private static readonly List<int> _vanillaOrdersBg = new();
		private static readonly List<int> _vanillaOrdersDefault = new();

		private static Shader? _spriteShader;
		private static bool _structuralDirty = true;
		private static bool _anyItemDirty = true;
		// Incremental frame: every change since the last build came through MarkItemDirty, so runs
		// with no dirty member can keep their meshes (static runs even when the camera moved).
		private static bool _incrementalFrame;
		private static bool _frameCamChanged;
		private static bool _untrackedDirty = true;
		private static int _trackedVersionBumps;
		private static byte[] _itemDirty = Array.Empty<byte>();
		private static readonly List<int> _dirtyItems = new();
		private static int _profReusedBatches;

		// Reusable per-frame scratch buffers (zero GC after warm-up).
		private static VirtualQuadInput[] _inBuf = Array.Empty<VirtualQuadInput>();
		private static float[] _vertsBuf = Array.Empty<float>();
		private static float[] _uvsBuf = Array.Empty<float>();
		private static uint[] _colsBuf = Array.Empty<uint>();
		private static Vector3[] _meshVerts = Array.Empty<Vector3>();
		private static Vector2[] _meshUvs = Array.Empty<Vector2>();
		private static Color32[] _meshCols = Array.Empty<Color32>();
		private static int[] _sharedTris = Array.Empty<int>();
		private static readonly Bounds _worldBounds = new(Vector3.zero, new Vector3(1e6f, 1e6f, 1e4f));

		public static int SlotCount => _slots.Count;
		public static int BucketCount => _activeBatchCount;
		public static int AtlasPageCount => _atlasPages.Count;
		public static int AtlasedSlotCount => _atlasedSlotCount;
		public static int LastDrawnQuads { get; private set; }
		public static bool LastUsedNative { get; private set; }

		public static void MarkStructuralDirty()
		{
			_structuralDirty = true;
			_anyItemDirty = true;
		}

		/// <summary>Marks that at least one virtual decoration changed for next RenderFrame.
		/// Called right after the store's ApplyChannel, which bumps the store version once.</summary>
		public static void MarkItemDirty(int virtualDecoIdx)
		{
			_anyItemDirty = true;
			_trackedVersionBumps++;
			if (virtualDecoIdx < 0)
			{
				_untrackedDirty = true;
				return;
			}
			if (virtualDecoIdx >= _itemDirty.Length)
			{
				int n = Math.Max(virtualDecoIdx + 1, Math.Max(64, _itemDirty.Length * 2));
				Array.Resize(ref _itemDirty, n);
			}
			if (_itemDirty[virtualDecoIdx] == 0)
			{
				_itemDirty[virtualDecoIdx] = 1;
				_dirtyItems.Add(virtualDecoIdx);
			}
		}

		private static bool IsItemDirty(int idx) => (uint)idx < (uint)_itemDirty.Length && _itemDirty[idx] != 0;

		private static void ClearItemDirty()
		{
			for (int i = 0; i < _dirtyItems.Count; i++)
			{
				int idx = _dirtyItems[i];
				if ((uint)idx < (uint)_itemDirty.Length) _itemDirty[idx] = 0;
			}
			_dirtyItems.Clear();
			_trackedVersionBumps = 0;
			_untrackedDirty = false;
		}

		private static Shader GetSpriteShader()
		{
			if (_spriteShader == null)
				_spriteShader = Shader.Find("Sprites/Default");
			return _spriteShader!;
		}

		public static int RegisterSprite(Sprite? sprite, bool smoothing)
		{
			if (sprite == null || sprite.texture == null)
				return -1;

			var tex = sprite.texture;
			var tr = sprite.textureRect;
			var key = new SlotKey
			{
				TexId = tex.GetInstanceID(),
				RectX = Mathf.RoundToInt(tr.x),
				RectY = Mathf.RoundToInt(tr.y),
				RectW = Mathf.RoundToInt(tr.width),
				RectH = Mathf.RoundToInt(tr.height),
				Smoothing = (byte)(smoothing ? 1 : 0)
			};

			if (_slotMap.TryGetValue(key, out int existing))
				return existing;

			if (!ADOBase.controller || !ADOBase.controller.disableV15Features)
				tex.wrapMode = TextureWrapMode.Clamp;

			float texW = Math.Max(1f, tex.width);
			float texH = Math.Max(1f, tex.height);
			float uvMinX = tr.xMin / texW;
			float uvMinY = tr.yMin / texH;
			float uvMaxX = tr.xMax / texW;
			float uvMaxY = tr.yMax / texH;

			var bounds = sprite.bounds;
			float fullHalfW = bounds.extents.x, fullHalfH = bounds.extents.y;
			float fullOffX = bounds.center.x, fullOffY = bounds.center.y;
			float halfW = bounds.extents.x;
			float halfH = bounds.extents.y;
			float trimOffX = bounds.center.x;
			float trimOffY = bounds.center.y;

			SubQuad[]? subQuads = null;
			bool isOpaque = false;
			bool hasOpaqueCore = false;
			float coreHalfW = 0f, coreHalfH = 0f, coreOffX = 0f, coreOffY = 0f;
			bool fullRect = key.RectX == 0 && key.RectY == 0 && key.RectW == tex.width && key.RectH == tex.height;
			int texId = tex.GetInstanceID();
			if (fullRect && _layoutCache.TryGetValue(texId, out var cachedLayout))
			{
				halfW = cachedLayout.HalfW;
				halfH = cachedLayout.HalfH;
				trimOffX = cachedLayout.TrimOffX;
				trimOffY = cachedLayout.TrimOffY;
				uvMinX = cachedLayout.UvMinX;
				uvMinY = cachedLayout.UvMinY;
				uvMaxX = cachedLayout.UvMaxX;
				uvMaxY = cachedLayout.UvMaxY;
				subQuads = cachedLayout.SubQuads;
				isOpaque = cachedLayout.IsOpaque;
				hasOpaqueCore = cachedLayout.HasOpaqueCore;
				coreHalfW = cachedLayout.CoreHalfW;
				coreHalfH = cachedLayout.CoreHalfH;
				coreOffX = cachedLayout.CoreOffX;
				coreOffY = cachedLayout.CoreOffY;
			}
			else
			{
				// One-time alpha trim + cell mask on readable textures to eliminate transparent GPU fillrate.
				TryAlphaTrim(tex, key.RectX, key.RectY, key.RectW, key.RectH, texW, texH,
					ref halfW, ref halfH, ref trimOffX, ref trimOffY,
					ref uvMinX, ref uvMinY, ref uvMaxX, ref uvMaxY, out subQuads, out isOpaque,
					out hasOpaqueCore, out coreHalfW, out coreHalfH, out coreOffX, out coreOffY);
				if (fullRect && (tex.isReadable || subQuads != null))
				{
					_layoutCache[texId] = new LayoutInfo
					{
						HalfW = halfW, HalfH = halfH, TrimOffX = trimOffX, TrimOffY = trimOffY,
						UvMinX = uvMinX, UvMinY = uvMinY, UvMaxX = uvMaxX, UvMaxY = uvMaxY,
						SubQuads = subQuads,
						IsOpaque = isOpaque,
						HasOpaqueCore = hasOpaqueCore,
						CoreHalfW = coreHalfW, CoreHalfH = coreHalfH, CoreOffX = coreOffX, CoreOffY = coreOffY
					};
				}
			}

			var mat = new Material(GetSpriteShader())
			{
				mainTexture = tex,
				hideFlags = HideFlags.HideAndDontSave
			};

			// Sub-quads can come from the shared layout cache; atlas packing rewrites their UVs,
			// so give this slot its own copy (the same texture may get a smoothed and an unsmoothed slot).
			if (subQuads != null) subQuads = (SubQuad[])subQuads.Clone();

			bool point = !smoothing;
			int atlasPageId = -1;
			RenderTexture? ownedTexture = null;
			if (key.RectW > 0 && key.RectH > 0 && key.RectW <= MaxAtlasDim && key.RectH <= MaxAtlasDim)
			{
				if (TryPackIntoAtlas(tex, key.RectX, key.RectY, key.RectW, key.RectH, texW, texH, isOpaque, point,
					ref uvMinX, ref uvMinY, ref uvMaxX, ref uvMaxY, subQuads, out int packedPageId))
				{
					atlasPageId = packedPageId;
					_atlasedSlotCount++;
				}
			}
			if (point && atlasPageId < 0)
			{
				// Too large for a page (or pages full): sample a point-filtered copy instead of the
				// shared bilinear texture, matching vanilla's point sampling.
				ownedTexture = TryMakePointCopy(tex, key.RectX, key.RectY, key.RectW, key.RectH, texW, texH,
					ref uvMinX, ref uvMinY, ref uvMaxX, ref uvMaxY, subQuads);
				if (ownedTexture != null)
					mat.mainTexture = ownedTexture;
			}

			if (hasOpaqueCore) _opaqueCoreSlotCount++;

			int id = _slots.Count;
			_slots.Add(new TextureSlot
			{
				Texture = tex,
				Sprite = sprite,
				Material = mat,
				HalfW = halfW,
				HalfH = halfH,
				TrimOffX = trimOffX,
				TrimOffY = trimOffY,
				UvMinX = uvMinX,
				UvMinY = uvMinY,
				UvMaxX = uvMaxX,
				UvMaxY = uvMaxY,
				SubQuads = subQuads,
				IsOpaque = isOpaque,
				HasOpaqueCore = hasOpaqueCore,
				CoreHalfW = coreHalfW,
				CoreHalfH = coreHalfH,
				CoreOffX = coreOffX,
				CoreOffY = coreOffY,
				AtlasPageId = atlasPageId,
				FullHalfW = fullHalfW,
				FullHalfH = fullHalfH,
				FullOffX = fullOffX,
				FullOffY = fullOffY,
				OwnedTexture = ownedTexture
			});
			_slotMap[key] = id;
			return id;
		}

		private static bool EnsureBlitMaterial()
		{
			if (_blitMat != null) return true;
			var sh = Shader.Find("Hidden/BlitCopy");
			if (sh == null) return false;
			_blitMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
			return true;
		}

		private static AtlasPage? AllocateAtlasRect(int w, int h, bool point, out int rx, out int ry, out int pageIdx)
		{
			int pw = w + AtlasPadding * 2;
			int ph = h + AtlasPadding * 2;

			// Best-fit existing shelf across all pages (avoids tall sprites wasting entire 4096px rows).
			AtlasPage? bestPage = null;
			AtlasShelf? bestShelf = null;
			int bestPageIdx = -1;
			int bestWaste = int.MaxValue;
			for (int i = 0; i < _atlasPages.Count; i++)
			{
				var p = _atlasPages[i];
				if (p.Point != point) continue;
				for (int si = 0; si < p.Shelves.Count; si++)
				{
					var sh = p.Shelves[si];
					if (ph <= sh.Height && sh.UsedX + pw <= AtlasPageSize)
					{
						int waste = sh.Height - ph;
						if (waste < bestWaste)
						{
							bestWaste = waste;
							bestPage = p;
							bestShelf = sh;
							bestPageIdx = i;
						}
					}
				}
			}
			if (bestPage != null && bestShelf != null)
			{
				rx = bestShelf.UsedX + AtlasPadding;
				ry = bestShelf.Y + AtlasPadding;
				bestShelf.UsedX += pw;
				pageIdx = bestPageIdx;
				return bestPage;
			}

			// Otherwise open a new shelf on an existing page.
			for (int i = 0; i < _atlasPages.Count; i++)
			{
				var p = _atlasPages[i];
				if (p.Point != point) continue;
				if (p.UsedY + ph <= AtlasPageSize)
				{
					var ns = new AtlasShelf { Y = p.UsedY, Height = ph, UsedX = pw };
					p.Shelves.Add(ns);
					p.UsedY += ph;
					rx = AtlasPadding;
					ry = ns.Y + AtlasPadding;
					pageIdx = i;
					return p;
				}
			}

			if (_atlasPages.Count >= MaxAtlasPages)
			{
				rx = ry = 0;
				pageIdx = -1;
				return null;
			}

			var rt = new RenderTexture(AtlasPageSize, AtlasPageSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
			{
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = point ? FilterMode.Point : FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp,
				useMipMap = false,
				autoGenerateMips = false
			};
			rt.Create();
			var prev = RenderTexture.active;
			RenderTexture.active = rt;
			GL.Clear(false, true, new Color(0f, 0f, 0f, 0f));
			RenderTexture.active = prev;

			var mat = new Material(GetSpriteShader())
			{
				mainTexture = rt,
				hideFlags = HideFlags.HideAndDontSave
			};
			var np = new AtlasPage { RT = rt, Material = mat, Point = point };
			var firstShelf = new AtlasShelf { Y = 0, Height = ph, UsedX = pw };
			np.Shelves.Add(firstShelf);
			np.UsedY = ph;
			pageIdx = _atlasPages.Count;
			_atlasPages.Add(np);

			rx = AtlasPadding;
			ry = AtlasPadding;
			return np;
		}

		private static bool TryPackIntoAtlas(
			Texture2D tex, int rectX, int rectY, int rectW, int rectH,
			float texW, float texH, bool isOpaque, bool point,
			ref float uvMinX, ref float uvMinY, ref float uvMaxX, ref float uvMaxY,
			SubQuad[]? subQuads, out int pageIdx)
		{
			pageIdx = -1;
			if (!EnsureBlitMaterial()) return false;
			if (rectX < 0 || rectY < 0 || rectX + rectW > tex.width || rectY + rectH > tex.height)
				return false;

			var page = AllocateAtlasRect(rectW, rectH, point, out int rx, out int ry, out int pIdx);
			if (page == null) return false;

			float srcU0 = rectX / texW;
			float srcV0 = rectY / texH;
			float srcU1 = (rectX + rectW) / texW;
			float srcV1 = (rectY + rectH) / texH;
			float srcUW = Math.Max(1e-6f, srcU1 - srcU0);
			float srcVH = Math.Max(1e-6f, srcV1 - srcV0);

			try
			{
				var prev = RenderTexture.active;
				RenderTexture.active = page.RT;
				GL.PushMatrix();
				GL.LoadPixelMatrix(0, AtlasPageSize, 0, AtlasPageSize);
				_blitMat!.mainTexture = tex;
				_blitMat.SetPass(0);
				GL.Begin(GL.QUADS);
				GL.TexCoord2(srcU0, srcV0); GL.Vertex3(rx, ry, 0f);
				GL.TexCoord2(srcU0, srcV1); GL.Vertex3(rx, ry + rectH, 0f);
				GL.TexCoord2(srcU1, srcV1); GL.Vertex3(rx + rectW, ry + rectH, 0f);
				GL.TexCoord2(srcU1, srcV0); GL.Vertex3(rx + rectW, ry, 0f);
				GL.End();
				GL.PopMatrix();
				RenderTexture.active = prev;
			}
			catch
			{
				return false;
			}

			float invPage = 1f / AtlasPageSize;
			// The half-texel inset only guards bilinear edge bleed; point pages sample exact texels.
			float inset = (!point && rectW >= 2 && rectH >= 2) ? 0.5f * invPage : 0f;
			float dstU0 = rx * invPage + inset;
			float dstV0 = ry * invPage + inset;
			float dstUW = Math.Max(0f, rectW * invPage - inset * 2f);
			float dstVH = Math.Max(0f, rectH * invPage - inset * 2f);

			uvMinX = dstU0 + ((uvMinX - srcU0) / srcUW) * dstUW;
			uvMinY = dstV0 + ((uvMinY - srcV0) / srcVH) * dstVH;
			uvMaxX = dstU0 + ((uvMaxX - srcU0) / srcUW) * dstUW;
			uvMaxY = dstV0 + ((uvMaxY - srcV0) / srcVH) * dstVH;

			if (subQuads != null)
			{
				for (int i = 0; i < subQuads.Length; i++)
				{
					subQuads[i].UvMinX = dstU0 + ((subQuads[i].UvMinX - srcU0) / srcUW) * dstUW;
					subQuads[i].UvMinY = dstV0 + ((subQuads[i].UvMinY - srcV0) / srcVH) * dstVH;
					subQuads[i].UvMaxX = dstU0 + ((subQuads[i].UvMaxX - srcU0) / srcUW) * dstUW;
					subQuads[i].UvMaxY = dstV0 + ((subQuads[i].UvMaxY - srcV0) / srcVH) * dstVH;
				}
			}

			pageIdx = pIdx;
			return true;
		}

		private const int MaxPointCopyDim = 4096;

		/// <summary>Copies a sprite rect 1:1 into its own point-filtered RenderTexture and remaps the
		/// slot UVs onto it. Returns null (bilinear fallback) when it cannot be copied.</summary>
		private static RenderTexture? TryMakePointCopy(
			Texture2D tex, int rectX, int rectY, int rectW, int rectH, float texW, float texH,
			ref float uvMinX, ref float uvMinY, ref float uvMaxX, ref float uvMaxY, SubQuad[]? subQuads)
		{
			if (rectW <= 0 || rectH <= 0 || rectW > MaxPointCopyDim || rectH > MaxPointCopyDim) return null;
			if (rectX < 0 || rectY < 0 || rectX + rectW > tex.width || rectY + rectH > tex.height) return null;
			if (!EnsureBlitMaterial()) return null;

			var rt = new RenderTexture(rectW, rectH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
			{
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = FilterMode.Point,
				wrapMode = TextureWrapMode.Clamp,
				useMipMap = false,
				autoGenerateMips = false
			};
			// The device can refuse the allocation: keep the bilinear fallback instead of an empty texture.
			if (!rt.Create())
			{
				UnityEngine.Object.Destroy(rt);
				return null;
			}

			float srcU0 = rectX / texW;
			float srcV0 = rectY / texH;
			float srcU1 = (rectX + rectW) / texW;
			float srcV1 = (rectY + rectH) / texH;

			bool ok = false;
			var prev = RenderTexture.active;
			bool pushed = false;
			try
			{
				RenderTexture.active = rt;
				GL.Clear(false, true, new Color(0f, 0f, 0f, 0f));
				GL.PushMatrix();
				pushed = true;
				GL.LoadPixelMatrix(0, rectW, 0, rectH);
				_blitMat!.mainTexture = tex;
				_blitMat.SetPass(0);
				GL.Begin(GL.QUADS);
				GL.TexCoord2(srcU0, srcV0); GL.Vertex3(0f, 0f, 0f);
				GL.TexCoord2(srcU0, srcV1); GL.Vertex3(0f, rectH, 0f);
				GL.TexCoord2(srcU1, srcV1); GL.Vertex3(rectW, rectH, 0f);
				GL.TexCoord2(srcU1, srcV0); GL.Vertex3(rectW, 0f, 0f);
				GL.End();
				ok = true;
			}
			catch
			{
			}
			finally
			{
				// Always hand the previous render target and a balanced matrix stack back to Unity.
				if (pushed) GL.PopMatrix();
				RenderTexture.active = prev;
			}

			if (!ok)
			{
				rt.Release();
				UnityEngine.Object.Destroy(rt);
				return null;
			}

			float srcUW = Math.Max(1e-6f, srcU1 - srcU0);
			float srcVH = Math.Max(1e-6f, srcV1 - srcV0);
			uvMinX = (uvMinX - srcU0) / srcUW;
			uvMinY = (uvMinY - srcV0) / srcVH;
			uvMaxX = (uvMaxX - srcU0) / srcUW;
			uvMaxY = (uvMaxY - srcV0) / srcVH;
			if (subQuads != null)
			{
				for (int i = 0; i < subQuads.Length; i++)
				{
					subQuads[i].UvMinX = (subQuads[i].UvMinX - srcU0) / srcUW;
					subQuads[i].UvMinY = (subQuads[i].UvMinY - srcV0) / srcVH;
					subQuads[i].UvMaxX = (subQuads[i].UvMaxX - srcU0) / srcUW;
					subQuads[i].UvMaxY = (subQuads[i].UvMaxY - srcV0) / srcVH;
				}
			}
			return rt;
		}

		private static void TryAlphaTrim(
			Texture2D tex,
			int rx, int ry, int rw, int rh,
			float texW, float texH,
			ref float halfW, ref float halfH,
			ref float trimOffX, ref float trimOffY,
			ref float uvMinX, ref float uvMinY,
			ref float uvMaxX, ref float uvMaxY,
			out SubQuad[]? subQuads,
			out bool isOpaque,
			out bool hasOpaqueCore,
			out float coreHalfW, out float coreHalfH, out float coreOffX, out float coreOffY)
		{
			subQuads = null;
			isOpaque = false;
			hasOpaqueCore = false;
			coreHalfW = coreHalfH = coreOffX = coreOffY = 0f;
			if (!tex.isReadable || rw <= 0 || rh <= 0 || rw > 2048 || rh > 2048)
				return;
			if (rx < 0 || ry < 0 || rx + rw > tex.width || ry + rh > tex.height)
				return;

			try
			{
				Color[] pixels = tex.GetPixels(rx, ry, rw, rh);
				int minX = rw, minY = rh, maxX = -1, maxY = -1;
				bool allOpaque = true;
				bool wantCells = rw >= 64 && rh >= 64;
				bool[]? cells = wantCells ? new bool[CellGrid * CellGrid] : null;
				bool[]? solid = wantCells ? new bool[CellGrid * CellGrid] : null;
				if (solid != null)
					for (int i = 0; i < solid.Length; i++) solid[i] = true;
				for (int y = 0; y < rh; y++)
				{
					int row = y * rw;
					int cy = y * CellGrid / rh;
					for (int x = 0; x < rw; x++)
					{
						float pa = pixels[row + x].a;
						int cIdx = solid != null ? cy * CellGrid + (x * CellGrid / rw) : 0;
						if (pa < 0.996f)
						{
							allOpaque = false;
							if (solid != null) solid[cIdx] = false;
						}
						if (pa > 0.002f)
						{
							if (x < minX) minX = x;
							if (x > maxX) maxX = x;
							if (y < minY) minY = y;
							if (y > maxY) maxY = y;
							if (cells != null)
								cells[cIdx] = true;
						}
					}
				}
				isOpaque = allOpaque;
				if (maxX < minX || maxY < minY)
				{
					// Fully transparent sprite.
					halfW = 0f;
					halfH = 0f;
					return;
				}

				float origHalfW = halfW;
				float origHalfH = halfH;
				float origTrimX = trimOffX;
				float origTrimY = trimOffY;

				if (cells != null)
					subQuads = BuildSparseSubQuads(cells, rw, rh, rx, ry, texW, texH,
						origHalfW, origHalfH, origTrimX, origTrimY);
				if (!allOpaque && solid != null)
					hasOpaqueCore = FindLargestOpaqueCore(solid, rw, rh, origHalfW, origHalfH, origTrimX, origTrimY,
						out coreHalfW, out coreHalfH, out coreOffX, out coreOffY);

				// Skip trivial trims that save < 5% area.
				int fullArea = rw * rh;
				int trimW = maxX - minX + 1;
				int trimH = maxY - minY + 1;
				if (trimW * trimH >= (int)(fullArea * 0.95f))
					return;

				float origW = origHalfW * 2f;
				float origH = origHalfH * 2f;
				float u0 = (float)minX / rw;
				float v0 = (float)minY / rh;
				float u1 = (float)(maxX + 1) / rw;
				float v1 = (float)(maxY + 1) / rh;

				float newCenterX = origTrimX - origHalfW + ((u0 + u1) * 0.5f) * origW;
				float newCenterY = origTrimY - origHalfH + ((v0 + v1) * 0.5f) * origH;

				trimOffX = newCenterX;
				trimOffY = newCenterY;
				halfW = (u1 - u0) * 0.5f * origW;
				halfH = (v1 - v0) * 0.5f * origH;
				uvMinX = (rx + minX) / texW;
				uvMinY = (ry + minY) / texH;
				uvMaxX = (rx + maxX + 1) / texW;
				uvMaxY = (ry + maxY + 1) / texH;
			}
			catch
			{
				// Compressed or unreadable mip format: keep full sprite UV rect.
			}
		}

		/// <summary>Finds the largest strictly solid-opaque inner rectangle on the 16x16 cell grid.</summary>
		private static bool FindLargestOpaqueCore(
			bool[] solid, int rw, int rh,
			float origHalfW, float origHalfH, float origTrimX, float origTrimY,
			out float coreHalfW, out float coreHalfH, out float coreOffX, out float coreOffY)
		{
			coreHalfW = coreHalfH = coreOffX = coreOffY = 0f;
			int bestArea = 0, bx = 0, by = 0, bw = 0, bh = 0;
			int[] heights = new int[CellGrid];
			for (int y = 0; y < CellGrid; y++)
			{
				int yOff = y * CellGrid;
				for (int x = 0; x < CellGrid; x++)
					heights[x] = solid[yOff + x] ? heights[x] + 1 : 0;
				for (int x0 = 0; x0 < CellGrid; x0++)
				{
					int minH = int.MaxValue;
					for (int x1 = x0; x1 < CellGrid; x1++)
					{
						int h = heights[x1];
						if (h < minH) minH = h;
						if (minH == 0) break;
						int area = minH * (x1 - x0 + 1);
						if (area > bestArea)
						{
							bestArea = area;
							bx = x0; by = y - minH + 1; bw = x1 - x0 + 1; bh = minH;
						}
					}
				}
			}
			// Require at least 16 cells (6.25% of sprite area) so small opaque specks aren't emitted.
			if (bestArea < 16) return false;

			// Shrink strictly inward to integer pixel bounds so no feathered pixel is ever included.
			int px0 = (bx * rw + CellGrid - 1) / CellGrid;
			int px1 = ((bx + bw) * rw) / CellGrid;
			int py0 = (by * rh + CellGrid - 1) / CellGrid;
			int py1 = ((by + bh) * rh) / CellGrid;
			if (px1 <= px0 || py1 <= py0) return false;

			float fx0 = (float)px0 / rw;
			float fx1 = (float)px1 / rw;
			float fy0 = (float)py0 / rh;
			float fy1 = (float)py1 / rh;
			float origW = origHalfW * 2f;
			float origH = origHalfH * 2f;
			coreHalfW = (fx1 - fx0) * 0.5f * origW;
			coreHalfH = (fy1 - fy0) * 0.5f * origH;
			coreOffX = (origTrimX - origHalfW) + (fx0 + fx1) * 0.5f * origW;
			coreOffY = (origTrimY - origHalfH) + (fy0 + fy1) * 0.5f * origH;
			return true;
		}

		private static SubQuad[]? BuildSparseSubQuads(
			bool[] occupied, int rw, int rh, int rx, int ry,
			float texW, float texH,
			float origHalfW, float origHalfH,
			float origTrimX, float origTrimY)
		{
			if (origHalfW <= 0f || origHalfH <= 0f) return null;
			int totalCells = CellGrid * CellGrid;
			int occ = 0;
			for (int i = 0; i < totalCells; i++) if (occupied[i]) occ++;
			if (occ == 0) return null;
			// Full/nearly-full images are cheaper as one trimmed quad.
			if (occ * 100 >= totalCells * 55) return null;

			bool[] free = new bool[totalCells];
			Array.Copy(occupied, free, totalCells);
			var rects = new List<RectInt>(MaxSubQuads);
			int coveredCells = 0;
			int[] heights = new int[CellGrid];
			for (int r = 0; r < MaxSubQuads; r++)
			{
				int bestArea = 0, bx = 0, by = 0, bw = 0, bh = 0;
				Array.Clear(heights, 0, CellGrid);
				for (int y = 0; y < CellGrid; y++)
				{
					int yOff = y * CellGrid;
					for (int x = 0; x < CellGrid; x++)
						heights[x] = free[yOff + x] ? heights[x] + 1 : 0;
					for (int x0 = 0; x0 < CellGrid; x0++)
					{
						int minH = int.MaxValue;
						for (int x1 = x0; x1 < CellGrid; x1++)
						{
							int h = heights[x1];
							if (h < minH) minH = h;
							if (minH == 0) break;
							int area = minH * (x1 - x0 + 1);
							if (area > bestArea)
							{
								bestArea = area;
								bx = x0; by = y - minH + 1; bw = x1 - x0 + 1; bh = minH;
							}
						}
					}
				}
				if (bestArea < totalCells / 256) break;
				if (bx < 0 || by < 0 || bx + bw > CellGrid || by + bh > CellGrid) break;
				rects.Add(new RectInt(bx, by, bw, bh));
				coveredCells += bestArea;
				for (int y = by; y < by + bh; y++)
				{
					int yOff = y * CellGrid;
					for (int x = bx; x < bx + bw; x++) free[yOff + x] = false;
				}
			}

			if (rects.Count == 0 || rects.Count > MaxSubQuads) return null;
			if (coveredCells * 100 >= totalCells * 55) return null;
			// Sparse alpha with only a few static cells: emit only those cells.
			var result = new SubQuad[rects.Count];
			float origW = origHalfW * 2f;
			float origH = origHalfH * 2f;
			float worldLeft = origTrimX - origHalfW;
			float worldBottom = origTrimY - origHalfH;
			for (int i = 0; i < rects.Count; i++)
			{
				var rc = rects[i];
				int px0 = Math.Max(0, (rc.x * rw + CellGrid - 1) / CellGrid);
				int px1 = Math.Min(rw, ((rc.x + rc.width) * rw + CellGrid - 1) / CellGrid);
				int py0 = Math.Max(0, (rc.y * rh + CellGrid - 1) / CellGrid);
				int py1 = Math.Min(rh, ((rc.y + rc.height) * rh + CellGrid - 1) / CellGrid);
				if (px1 <= px0 || py1 <= py0) return null;
				float fx0 = (float)px0 / rw;
				float fx1 = (float)px1 / rw;
				float fy0 = (float)py0 / rh;
				float fy1 = (float)py1 / rh;
				result[i] = new SubQuad
				{
					HalfW = (fx1 - fx0) * 0.5f * origW,
					HalfH = (fy1 - fy0) * 0.5f * origH,
					TrimOffX = worldLeft + (fx0 + fx1) * 0.5f * origW,
					TrimOffY = worldBottom + (fy0 + fy1) * 0.5f * origH,
					UvMinX = (rx + px0) / texW,
					UvMinY = (ry + py0) / texH,
					UvMaxX = (rx + px1) / texW,
					UvMaxY = (ry + py1) / texH
				};
			}
			return result;
		}

		/// <summary>
		/// Precompute trimmed bounds + sparse-alpha cell quads while the texture is still readable
		/// (before compression drops the CPU copy). Used by TextureOptimizationPatch.
		/// </summary>
		public static void PrecomputeLayout(Texture2D? tex)
		{
			if (tex == null || !tex.isReadable) return;
			int id = tex.GetInstanceID();
			if (_layoutCache.ContainsKey(id)) return;
			try
			{
				int w = tex.width, h = tex.height;
				if (w <= 0 || h <= 0 || w > 2048 || h > 2048) return;
				float halfW = w / 200f;
				float halfH = h / 200f;
				float trimOffX = 0f, trimOffY = 0f;
				float uvMinX = 0f, uvMinY = 0f, uvMaxX = 1f, uvMaxY = 1f;
				TryAlphaTrim(tex, 0, 0, w, h, w, h,
					ref halfW, ref halfH, ref trimOffX, ref trimOffY,
					ref uvMinX, ref uvMinY, ref uvMaxX, ref uvMaxY, out var subQuads, out bool isOpaque,
					out bool hasCore, out float coreHW, out float coreHH, out float coreOX, out float coreOY);
				_layoutCache[id] = new LayoutInfo
				{
					HalfW = halfW, HalfH = halfH, TrimOffX = trimOffX, TrimOffY = trimOffY,
					UvMinX = uvMinX, UvMinY = uvMinY, UvMaxX = uvMaxX, UvMaxY = uvMaxY,
					SubQuads = subQuads,
					IsOpaque = isOpaque,
					HasOpaqueCore = hasCore,
					CoreHalfW = coreHW, CoreHalfH = coreHH, CoreOffX = coreOX, CoreOffY = coreOY
				};
			}
			catch { }
		}

		/// <summary>
		/// Pure-CPU scan of raw RGBA32/RGB24 bytes. Safe to run on the background prefetch
		/// workers so the main thread only copies the result into the layout cache.
		/// </summary>
		public static RawLayout AnalyzeRawPixels(byte[]? rawPixels, bool hasAlpha, int w, int h)
		{
			var full = new RawLayout
			{
				HalfW = w / 200f, HalfH = h / 200f,
				UvMaxX = 1f, UvMaxY = 1f,
				IsOpaque = !hasAlpha
			};
			if (rawPixels == null || w <= 0 || h <= 0 || w > 2048 || h > 2048) return full;
			if (!hasAlpha) return full;
			try
			{
				int stride = 4;
				if (rawPixels.Length < (long)w * h * stride) return full;
				bool wantCells = w >= 64 && h >= 64;
				var cells = wantCells ? new bool[CellGrid * CellGrid] : null;
				var solid = wantCells ? new bool[CellGrid * CellGrid] : null;
				if (solid != null)
					for (int i = 0; i < solid.Length; i++) solid[i] = true;
				int minX = w, minY = h, maxX = -1, maxY = -1;
				bool allOpaque = true;
				for (int y = 0; y < h; y++)
				{
					int row = y * w * stride;
					int cy = y * CellGrid / h;
					for (int x = 0; x < w; x++)
					{
						byte a = rawPixels[row + x * 4 + 3];
						int cIdx = solid != null ? cy * CellGrid + (x * CellGrid / w) : 0;
						if (a < 254)
						{
							allOpaque = false;
							if (solid != null) solid[cIdx] = false;
						}
						if (a > 0)
						{
							if (x < minX) minX = x;
							if (x > maxX) maxX = x;
							if (y < minY) minY = y;
							if (y > maxY) maxY = y;
							if (cells != null) cells[cIdx] = true;
						}
					}
				}
				if (maxX < minX || maxY < minY)
					return new RawLayout { HalfW = 0f, HalfH = 0f, IsOpaque = false };
				float origHalfW = w / 200f;
				float origHalfH = h / 200f;
				SubQuad[]? subQuads = cells != null
					? BuildSparseSubQuads(cells, w, h, 0, 0, w, h, origHalfW, origHalfH, 0f, 0f)
					: null;
				bool hasCore = false;
				float coreHW = 0f, coreHH = 0f, coreOX = 0f, coreOY = 0f;
				if (!allOpaque && solid != null)
					hasCore = FindLargestOpaqueCore(solid, w, h, origHalfW, origHalfH, 0f, 0f,
						out coreHW, out coreHH, out coreOX, out coreOY);
				float halfW = origHalfW, halfH = origHalfH;
				float trimOffX = 0f, trimOffY = 0f;
				float uvMinX = 0f, uvMinY = 0f, uvMaxX = 1f, uvMaxY = 1f;
				int trimW = maxX - minX + 1, trimH = maxY - minY + 1;
				if (trimW * (long)trimH < (long)w * h * 0.95)
				{
					float u0 = (float)minX / w, v0 = (float)minY / h;
					float u1 = (float)(maxX + 1) / w, v1 = (float)(maxY + 1) / h;
					trimOffX = -origHalfW + (u0 + u1) * origHalfW;
					trimOffY = -origHalfH + (v0 + v1) * origHalfH;
					halfW = (u1 - u0) * origHalfW;
					halfH = (v1 - v0) * origHalfH;
					uvMinX = u0; uvMinY = v0; uvMaxX = u1; uvMaxY = v1;
				}
				return new RawLayout
				{
					HalfW = halfW, HalfH = halfH, TrimOffX = trimOffX, TrimOffY = trimOffY,
					UvMinX = uvMinX, UvMinY = uvMinY, UvMaxX = uvMaxX, UvMaxY = uvMaxY,
					SubQuads = subQuads,
					IsOpaque = allOpaque,
					HasOpaqueCore = hasCore,
					CoreHalfW = coreHW, CoreHalfH = coreHH, CoreOffX = coreOX, CoreOffY = coreOY
				};
			}
			catch { return full; }
		}

		public static void StoreLayout(Texture2D? tex, in RawLayout layout)
		{
			if (tex == null) return;
			int id = tex.GetInstanceID();
			if (_layoutCache.ContainsKey(id)) return;
			_layoutCache[id] = new LayoutInfo
			{
				HalfW = layout.HalfW, HalfH = layout.HalfH,
				TrimOffX = layout.TrimOffX, TrimOffY = layout.TrimOffY,
				UvMinX = layout.UvMinX, UvMinY = layout.UvMinY,
				UvMaxX = layout.UvMaxX, UvMaxY = layout.UvMaxY,
				SubQuads = layout.SubQuads,
				IsOpaque = layout.IsOpaque,
				HasOpaqueCore = layout.HasOpaqueCore,
				CoreHalfW = layout.CoreHalfW, CoreHalfH = layout.CoreHalfH,
				CoreOffX = layout.CoreOffX, CoreOffY = layout.CoreOffY
			};
		}

		/// <summary>Same as PrecomputeLayout but from the raw RGBA32/RGB24 bytes before texture compression.</summary>
		public static void PrecomputeLayoutFromRaw(Texture2D? tex, byte[]? rawPixels, bool hasAlpha, int w, int h)
		{
			if (tex == null) return;
			StoreLayout(tex, AnalyzeRawPixels(rawPixels, hasAlpha, w, h));
		}

		private static void EnsureScratch(int maxQuads)
		{
			if (_inBuf.Length < maxQuads)
				_inBuf = new VirtualQuadInput[maxQuads];
			if (_vertsBuf.Length < maxQuads * 12)
				_vertsBuf = new float[maxQuads * 12];
			if (_uvsBuf.Length < maxQuads * 8)
				_uvsBuf = new float[maxQuads * 8];
			if (_colsBuf.Length < maxQuads * 4)
				_colsBuf = new uint[maxQuads * 4];
			if (_meshVerts.Length < maxQuads * 4)
				_meshVerts = new Vector3[maxQuads * 4];
			if (_meshUvs.Length < maxQuads * 4)
				_meshUvs = new Vector2[maxQuads * 4];
			if (_meshCols.Length < maxQuads * 4)
				_meshCols = new Color32[maxQuads * 4];
			if (_sharedTris.Length < maxQuads * 6)
			{
				int oldQuads = _sharedTris.Length / 6;
				Array.Resize(ref _sharedTris, maxQuads * 6);
				for (int q = oldQuads; q < maxQuads; q++)
				{
					int vb = q * 4;
					int tb = q * 6;
					_sharedTris[tb] = vb;
					_sharedTris[tb + 1] = vb + 1;
					_sharedTris[tb + 2] = vb + 2;
					_sharedTris[tb + 3] = vb;
					_sharedTris[tb + 4] = vb + 2;
					_sharedTris[tb + 5] = vb + 3;
				}
			}
		}

		private static RenderBucket AcquireBatch(int batchIdx)
		{
			while (_batchPool.Count <= batchIdx)
			{
				var go = new GameObject("Iridium VirtualDecoBatch")
				{
					hideFlags = HideFlags.HideAndDontSave
				};
				var mf = go.AddComponent<MeshFilter>();
				var mr = go.AddComponent<MeshRenderer>();
				var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
				mesh.MarkDynamic();
				mesh.bounds = _worldBounds;
				mf.sharedMesh = mesh;
				mr.shadowCastingMode = ShadowCastingMode.Off;
				mr.receiveShadows = false;
				mr.enabled = false;
				_batchPool.Add(new RenderBucket
				{
					GO = go,
					Mesh = mesh,
					Renderer = mr
				});
			}
			return _batchPool[batchIdx];
		}

		public static Sprite? GetSpriteForSlot(int slotId)
		{
			return (uint)slotId < (uint)_slots.Count ? _slots[slotId].Sprite : null;
		}

		public static int ResolveSlot(ref DecoState state, ref VirtualDecoMeta meta)
		{
			if (state.TextureSlot == -1) return meta.TextureSlotId;
			return state.TextureSlot;
		}

		private static void RebuildSortedMembers(VirtualDecoStore store)
		{
			_layerMembersBg.Clear();
			_layerMembersDefault.Clear();
			_vanillaOrdersBg.Clear();
			_vanillaOrdersDefault.Clear();

			var states = store.States;
			var metas = store.Metas;
			int count = store.Count;
			for (int i = 0; i < count; i++)
			{
				if (states[i].Hydrated != 0) continue;
				int slotId = states[i].TextureSlot == -1 ? metas[i].TextureSlotId : states[i].TextureSlot;
				if ((uint)slotId >= (uint)_slots.Count) continue;
				if (states[i].Depth >= 0)
					_layerMembersBg.Add(i);
				else
					_layerMembersDefault.Add(i);
			}

			// Sort back-to-front by sortingOrder (-depth) ascending, tie-break by index for stability.
			Comparison<int> cmp = (a, b) =>
			{
				int oa = -states[a].Depth;
				int ob = -states[b].Depth;
				int c = oa.CompareTo(ob);
				return c != 0 ? c : a.CompareTo(b);
			};
			_layerMembersBg.Sort(cmp);
			_layerMembersDefault.Sort(cmp);

			// Collect vanilla/hydrated decoration sortingOrders so batched runs never cross them.
			var decMgr = scrDecorationManager.instance;
			var allDecos = decMgr != null ? decMgr.allDecorations : null;
			if (allDecos != null)
			{
				for (int i = 0; i < allDecos.Count; i++)
				{
					if (allDecos[i] is scrVisualDecoration vis && vis != null && vis.meshRenderer != null)
					{
						int ord = vis.meshRenderer.sortingOrder;
						string sLayer = vis.meshRenderer.sortingLayerName;
						if (sLayer == "Bg") _vanillaOrdersBg.Add(ord);
						else _vanillaOrdersDefault.Add(ord);
					}
				}
				_vanillaOrdersBg.Sort();
				_vanillaOrdersDefault.Sort();
			}

			_structuralDirty = false;
			_anyItemDirty = true;
		}

		private static int FlushBatch(
			int batchIdx, int layer, int sortingOrder, int matKey, Material mat,
			int packed, bool isStatic, int firstMember, int lastMember, bool runDirty,
			in QuadCameraParams camParams,
			ref bool usedNativeAny, ref int totalDrawn)
		{
			if (packed <= 0) return batchIdx;

			// Every run owns exactly one pooled batch (even when nothing survives culling), so a
			// run keeps its batch index across camera-only frames and a static mesh can be reused.
			var batch = AcquireBatch(batchIdx);
			var mesh = batch.Mesh!;
			var mr = batch.Renderer!;

			if (_incrementalFrame && !runDirty && batch.Valid
				&& (batch.CamIndependent
					? (camParams.ViewMinX >= batch.BuiltMinX && camParams.ViewMinY >= batch.BuiltMinY
						&& camParams.ViewMaxX <= batch.BuiltMaxX && camParams.ViewMaxY <= batch.BuiltMaxY)
					: !_frameCamChanged)
				&& batch.CamIndependent == isStatic
				&& batch.LastPacked == packed && batch.LastMatKey == matKey
				&& batch.LastLayer == layer && batch.LastOrder == sortingOrder
				&& batch.LastFirstMember == firstMember && batch.LastLastMember == lastMember)
			{
				_profReusedBatches++;
				totalDrawn += batch.LastQuadCount;
				return batchIdx + 1;
			}

			QuadCameraParams buildCam = camParams;
			float builtMinX = float.NegativeInfinity, builtMinY = float.NegativeInfinity;
			float builtMaxX = float.PositiveInfinity, builtMaxY = float.PositiveInfinity;
			if (isStatic)
			{
				// Nothing in a static run moves with the camera. Cull it against a padded view so a
				// level-wide run does not upload every off-screen quad, and reuse the mesh until the
				// camera view leaves that padded rect.
				if (TryComputeRunBounds(packed, out float bMinX, out float bMinY, out float bMaxX, out float bMaxY))
				{
					float padX = (camParams.ViewMaxX - camParams.ViewMinX) * StaticViewPad;
					float padY = (camParams.ViewMaxY - camParams.ViewMinY) * StaticViewPad;
					buildCam.ViewMinX = camParams.ViewMinX - padX;
					buildCam.ViewMinY = camParams.ViewMinY - padY;
					buildCam.ViewMaxX = camParams.ViewMaxX + padX;
					buildCam.ViewMaxY = camParams.ViewMaxY + padY;
					if (bMinX >= buildCam.ViewMinX && bMinY >= buildCam.ViewMinY
						&& bMaxX <= buildCam.ViewMaxX && bMaxY <= buildCam.ViewMaxY)
					{
						// Whole run inside: nothing culled, valid for any camera.
					}
					else
					{
						builtMinX = buildCam.ViewMinX;
						builtMinY = buildCam.ViewMinY;
						builtMaxX = buildCam.ViewMaxX;
						builtMaxY = buildCam.ViewMaxY;
					}
				}
				else
				{
					isStatic = false;
				}
			}

			int written = 0;
			long t0 = Stopwatch.GetTimestamp();
			written = QuadBatchKernel.Build(_inBuf, packed, in buildCam, _vertsBuf, _uvsBuf, _colsBuf, packed, out bool usedNative);
			long t1 = Stopwatch.GetTimestamp();
			_profKernelMs += (t1 - t0) * 1000.0 / Stopwatch.Frequency;
			if (usedNative) usedNativeAny = true;

			batch.Valid = true;
			batch.CamIndependent = isStatic;
			batch.BuiltMinX = builtMinX;
			batch.BuiltMinY = builtMinY;
			batch.BuiltMaxX = builtMaxX;
			batch.BuiltMaxY = builtMaxY;
			batch.LastPacked = packed;
			batch.LastFirstMember = firstMember;
			batch.LastLastMember = lastMember;
			if (written <= 0)
			{
				if (mr.enabled) mr.enabled = false;
				batch.LastQuadCount = 0;
				batch.LastMatKey = matKey;
				if (batch.LastLayer != layer)
				{
					batch.GO!.layer = layer;
					mr.sortingLayerName = layer == 9 ? "Bg" : "Default";
					batch.LastLayer = layer;
				}
				if (batch.LastOrder != sortingOrder)
				{
					mr.sortingOrder = sortingOrder;
					batch.LastOrder = sortingOrder;
				}
				mr.sharedMaterial = mat;
				return batchIdx + 1;
			}

			long t2 = Stopwatch.GetTimestamp();
			int vertCount = written * 4;
			for (int v = 0; v < vertCount; v++)
			{
				int vo = v * 3;
				_meshVerts[v] = new Vector3(_vertsBuf[vo], _vertsBuf[vo + 1], _vertsBuf[vo + 2]);
				int uo = v * 2;
				_meshUvs[v] = new Vector2(_uvsBuf[uo], _uvsBuf[uo + 1]);
				uint c = _colsBuf[v];
				_meshCols[v] = new Color32((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));
			}

			if (written != batch.LastQuadCount)
			{
				mesh.Clear(false);
				mesh.SetVertices(_meshVerts, 0, vertCount);
				mesh.SetUVs(0, _meshUvs, 0, vertCount);
				mesh.SetColors(_meshCols, 0, vertCount);
				mesh.SetTriangles(_sharedTris, 0, written * 6, 0, false);
				mesh.bounds = _worldBounds;
			}
			else
			{
				mesh.SetVertices(_meshVerts, 0, vertCount);
				mesh.SetUVs(0, _meshUvs, 0, vertCount);
				mesh.SetColors(_meshCols, 0, vertCount);
			}
			_profUploadMs += (Stopwatch.GetTimestamp() - t2) * 1000.0 / Stopwatch.Frequency;

			if (batch.LastLayer != layer)
			{
				batch.GO!.layer = layer;
				mr.sortingLayerName = layer == 9 ? "Bg" : "Default";
				batch.LastLayer = layer;
			}
			if (batch.LastOrder != sortingOrder)
			{
				mr.sortingOrder = sortingOrder;
				batch.LastOrder = sortingOrder;
			}
			if (batch.LastMatKey != matKey)
			{
				mr.sharedMaterial = mat;
				batch.LastMatKey = matKey;
			}

			if (!mr.enabled) mr.enabled = true;
			batch.LastQuadCount = written;
			totalDrawn += written;
			return batchIdx + 1;
		}

		// Padding (fraction of the view size, per side) a static run is culled with.
		private const float StaticViewPad = 0.25f;

		/// <summary>Conservative world AABB of the packed run, for camera-independent items only
		/// (world position = pos + parallax offset; corners bounded by the rotation-free radius).</summary>
		private static bool TryComputeRunBounds(int packed, out float minX, out float minY, out float maxX, out float maxY)
		{
			minX = minY = float.MaxValue;
			maxX = maxY = float.MinValue;
			for (int i = 0; i < packed; i++)
			{
				ref var q = ref _inBuf[i];
				float wx = q.PosX + q.ParallaxOffX;
				float wy = q.PosY + q.ParallaxOffY;
				float rx = (Math.Abs(q.PivotX + q.TrimOffX) + Math.Abs(q.HalfW)) * Math.Abs(q.ScaleX);
				float ry = (Math.Abs(q.PivotY + q.TrimOffY) + Math.Abs(q.HalfH)) * Math.Abs(q.ScaleY);
				float r = (float)Math.Sqrt(rx * rx + ry * ry);
				if (float.IsNaN(wx) || float.IsNaN(wy) || float.IsNaN(r) || float.IsInfinity(r)
					|| float.IsInfinity(wx) || float.IsInfinity(wy))
					return false;
				if (wx - r < minX) minX = wx - r;
				if (wy - r < minY) minY = wy - r;
				if (wx + r > maxX) maxX = wx + r;
				if (wy + r > maxY) maxY = wy + r;
			}
			return packed > 0;
		}

		private static int RenderLayer(
			int layer, List<int> members, List<int> vanillaOrders,
			VirtualDecoStore store, in QuadCameraParams camParams,
			float lockScaleFactor, int batchIdx,
			ref bool usedNativeAny, ref int totalPacked, ref int totalDrawn)
		{
			int mCount = members.Count;
			if (mCount == 0) return batchIdx;

			var states = store.States;
			var metas = store.Metas;
			int vCount = vanillaOrders.Count;
			int vPtr = 0;

			EnsureScratch(MaxPackedQuads);
			int packed = 0;
			int curMatKey = int.MinValue;
			Material? curMat = null;
			int curOrder = 0;
			bool curStatic = false;
			int curFirst = -1, curLast = -1;
			bool curDirty = false;
			// A dirty member that is skipped (hidden) before any run is open dirties the next run.
			bool pendingDirty = false;

			for (int mi = 0; mi < mCount; mi++)
			{
				int idx = members[mi];
				ref var s = ref states[idx];
				bool itemDirty = IsItemDirty(idx);
				if (s.Hydrated != 0 || s.Visible == 0)
				{
					if (itemDirty) { if (packed > 0) curDirty = true; else pendingDirty = true; }
					continue;
				}

				float alpha = s.ColorA * s.Opacity;
				if (alpha <= 0.0005f)
				{
					if (itemDirty) { if (packed > 0) curDirty = true; else pendingDirty = true; }
					continue;
				}

				ref var m = ref metas[idx];
				int slotId = s.TextureSlot == -1 ? m.TextureSlotId : s.TextureSlot;
				if ((uint)slotId >= (uint)_slots.Count)
				{
					if (itemDirty) { if (packed > 0) curDirty = true; else pendingDirty = true; }
					continue;
				}

				var slot = _slots[slotId];
				var subQuads = slot.SubQuads;
				int tileX = m.TileX > 1 ? m.TileX : 1;
				int tileY = m.TileY > 1 ? m.TileY : 1;
				bool tiled = tileX > 1 || tileY > 1;
				// Many cells x alpha sub-quads could overflow one batch (up to 64 x 256): draw each
				// cell as its trimmed main quad instead of truncating the decoration.
				if (tiled && subQuads != null && subQuads.Length * tileX * tileY > MaxTiledQuads)
					subQuads = null;
				int needed = (subQuads != null ? subQuads.Length : 1) * tileX * tileY;
				int order = -s.Depth;
				int matKey = slot.AtlasPageId >= 0 ? slot.AtlasPageId : -(slotId + 1);
				Material mat = slot.AtlasPageId >= 0 ? _atlasPages[slot.AtlasPageId].Material : slot.Material;
				bool isStatic = m.PlacementType != VirtualPlacement.Camera
					&& m.PlacementType != VirtualPlacement.CameraAspect
					&& m.ParallaxX == 0f && m.ParallaxY == 0f
					&& m.LockRotation == 0 && m.LockScale == 0;

				// Check if a vanilla decoration's sortingOrder sits between the previous quad and this one.
				bool crossedVanilla = false;
				if (packed > 0 && vPtr < vCount && order > curOrder)
				{
					while (vPtr < vCount && vanillaOrders[vPtr] < curOrder) vPtr++;
					if (vPtr < vCount && vanillaOrders[vPtr] <= order)
					{
						crossedVanilla = true;
						while (vPtr < vCount && vanillaOrders[vPtr] <= order) vPtr++;
					}
				}

				if (packed > 0 && (matKey != curMatKey || isStatic != curStatic || crossedVanilla || packed + needed > MaxPackedQuads))
				{
					totalPacked += packed;
					batchIdx = FlushBatch(batchIdx, layer, curOrder, curMatKey, curMat!, packed, curStatic, curFirst, curLast, curDirty, in camParams, ref usedNativeAny, ref totalDrawn);
					packed = 0;
				}

				if (packed == 0)
				{
					curMatKey = matKey;
					curMat = mat;
					curOrder = order;
					curStatic = isStatic;
					curFirst = mi;
					curDirty = pendingDirty;
					pendingDirty = false;
				}
				curLast = mi;
				if (itemDirty) curDirty = true;

				float trueSX = m.ScaleMultiplier * m.TexScaleMultX;
				float trueSY = m.ScaleMultiplier * m.TexScaleMultY;
				if (Math.Abs(trueSX) < 1e-6f) trueSX = 1f;
				if (Math.Abs(trueSY) < 1e-6f) trueSY = 1f;

				float fr = s.ColorR * 255f + 0.5f;
				float fg = s.ColorG * 255f + 0.5f;
				float fb = s.ColorB * 255f + 0.5f;
				float fa = alpha * 255f + 0.5f;
				byte r = fr <= 0f ? (byte)0 : (fr >= 255f ? (byte)255 : (byte)fr);
				byte g = fg <= 0f ? (byte)0 : (fg >= 255f ? (byte)255 : (byte)fg);
				byte b = fb <= 0f ? (byte)0 : (fb >= 255f ? (byte)255 : (byte)fb);
				byte a = fa <= 0f ? (byte)0 : (fa >= 255f ? (byte)255 : (byte)fa);
				uint rgba = (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

				uint flags = QuadBuildFlags.Visible;
				if (slot.IsOpaque && a == 255) flags |= QuadBuildFlags.FullyOpaque;
				if (m.PlacementType == VirtualPlacement.Camera || m.PlacementType == VirtualPlacement.CameraAspect)
				{
					flags |= QuadBuildFlags.ClampScreen;
					if (m.PlacementType == VirtualPlacement.CameraAspect)
						flags |= QuadBuildFlags.CameraAspect;
				}
				if (m.LockRotation != 0) flags |= QuadBuildFlags.LockRotation;
				if (m.LockScale != 0) flags |= QuadBuildFlags.LockScale;

				float parOffScale = (m.LockScale != 0 ? lockScaleFactor : 1f) * m.ScaleMultiplier;
				float ratioX = m.DecorRatioX > 0.0001f ? m.DecorRatioX : 1f;
				float ratioY = m.DecorRatioY > 0.0001f ? m.DecorRatioY : 1f;
				float posX = s.PosX;
				float posY = s.PosY;
				float pivotX = (s.PivotX + m.CropPivotOffX) / trueSX;
				float pivotY = (s.PivotY + m.CropPivotOffY) / trueSY;
				if ((flags & QuadBuildFlags.ClampScreen) != 0)
				{
					posX += s.PivotX - pivotX;
					posY += s.PivotY - pivotY;
				}
				float startPosX = m.StartPosX;
				float startPosY = m.StartPosY;
				float rotDeg = m.StartRot + s.RotZ;
				float scaleX = s.ScaleX * trueSX;
				float scaleY = s.ScaleY * trueSY;
				float parallaxX = m.ParallaxX;
				float parallaxY = m.ParallaxY;
				float parallaxOffX = m.ParallaxOffsetX * parOffScale;
				float parallaxOffY = m.ParallaxOffsetY * parOffScale;

				// Emit a non-rendered opaque core occluder immediately BEFORE the feathered sprite
				// so it culls earlier quads behind it without ever culling its own visible quad.
				if (!tiled && !slot.IsOpaque && slot.HasOpaqueCore && a == 255 && packed + needed + 1 <= MaxPackedQuads)
				{
					_inBuf[packed++] = new VirtualQuadInput
					{
						PosX = posX,
						PosY = posY,
						PivotX = pivotX,
						PivotY = pivotY,
						StartPosX = startPosX,
						StartPosY = startPosY,
						RotDeg = rotDeg,
						ScaleX = scaleX,
						ScaleY = scaleY,
						HalfW = slot.CoreHalfW * ratioX,
						HalfH = slot.CoreHalfH * ratioY,
						TrimOffX = slot.CoreOffX * ratioX,
						TrimOffY = slot.CoreOffY * ratioY,
						ParallaxX = parallaxX,
						ParallaxY = parallaxY,
						ParallaxOffX = parallaxOffX,
						ParallaxOffY = parallaxOffY,
						ColorRgba = rgba,
						Flags = flags | QuadBuildFlags.FullyOpaque | QuadBuildFlags.OccluderOnly
					};
				}

				if (tiled)
				{
					var template = new VirtualQuadInput
					{
						PosX = posX,
						PosY = posY,
						PivotX = pivotX,
						PivotY = pivotY,
						StartPosX = startPosX,
						StartPosY = startPosY,
						RotDeg = rotDeg,
						ScaleX = scaleX,
						ScaleY = scaleY,
						ParallaxX = parallaxX,
						ParallaxY = parallaxY,
						ParallaxOffX = parallaxOffX,
						ParallaxOffY = parallaxOffY,
						ZOrder = 0f,
						ColorRgba = rgba,
						// Cells are not the full texture: never let them act as opaque occluders.
						Flags = flags & ~QuadBuildFlags.FullyOpaque
					};
					packed = EmitTiledQuads(slot, subQuads, in template, tileX, tileY, ratioX, ratioY, packed);
					continue;
				}

				if (subQuads == null)
				{
					_inBuf[packed++] = new VirtualQuadInput
					{
						PosX = posX,
						PosY = posY,
						PivotX = pivotX,
						PivotY = pivotY,
						StartPosX = startPosX,
						StartPosY = startPosY,
						RotDeg = rotDeg,
						ScaleX = scaleX,
						ScaleY = scaleY,
						HalfW = slot.HalfW * ratioX,
						HalfH = slot.HalfH * ratioY,
						TrimOffX = slot.TrimOffX * ratioX,
						TrimOffY = slot.TrimOffY * ratioY,
						ParallaxX = parallaxX,
						ParallaxY = parallaxY,
						ParallaxOffX = parallaxOffX,
						ParallaxOffY = parallaxOffY,
						UvMinX = slot.UvMinX,
						UvMinY = slot.UvMinY,
						UvMaxX = slot.UvMaxX,
						UvMaxY = slot.UvMaxY,
						ZOrder = 0f,
						ColorRgba = rgba,
						Flags = flags
					};
				}
				else
				{
					for (int qi = 0; qi < subQuads.Length && packed < MaxPackedQuads; qi++)
					{
						ref var sq = ref subQuads[qi];
						_inBuf[packed++] = new VirtualQuadInput
						{
							PosX = posX,
							PosY = posY,
							PivotX = pivotX,
							PivotY = pivotY,
							StartPosX = startPosX,
							StartPosY = startPosY,
							RotDeg = rotDeg,
							ScaleX = scaleX,
							ScaleY = scaleY,
							HalfW = sq.HalfW * ratioX,
							HalfH = sq.HalfH * ratioY,
							TrimOffX = sq.TrimOffX * ratioX,
							TrimOffY = sq.TrimOffY * ratioY,
							ParallaxX = parallaxX,
							ParallaxY = parallaxY,
							ParallaxOffX = parallaxOffX,
							ParallaxOffY = parallaxOffY,
							UvMinX = sq.UvMinX,
							UvMinY = sq.UvMinY,
							UvMaxX = sq.UvMaxX,
							UvMaxY = sq.UvMaxY,
							ZOrder = 0f,
							ColorRgba = rgba,
							Flags = flags
						};
					}
				}
			}

			if (packed > 0)
			{
				totalPacked += packed;
				batchIdx = FlushBatch(batchIdx, layer, curOrder, curMatKey, curMat!, packed, curStatic, curFirst, curLast, curDirty, in camParams, ref usedNativeAny, ref totalDrawn);
			}
			return batchIdx;
		}

		/// <summary>Vanilla integer tiling (shader UV * tile inside the untiled quad): emit one scaled copy
		/// of the slot layout (main quad or alpha-trim sub-quads) per cell, so atlas pages need no repeat wrap.</summary>
		private const int MaxTiledQuads = 4096;

		private static int EmitTiledQuads(TextureSlot slot, SubQuad[]? subQuads, in VirtualQuadInput template, int tileX, int tileY,
			float ratioX, float ratioY, int packed)
		{
			float invTx = 1f / tileX, invTy = 1f / tileY;
			float cellW = slot.FullHalfW * 2f * invTx;
			float cellH = slot.FullHalfH * 2f * invTy;
			for (int ty = 0; ty < tileY; ty++)
			{
				float cellCy = slot.FullOffY - slot.FullHalfH + (ty + 0.5f) * cellH;
				for (int tx = 0; tx < tileX; tx++)
				{
					float cellCx = slot.FullOffX - slot.FullHalfW + (tx + 0.5f) * cellW;
					if (subQuads == null)
					{
						if (packed >= MaxPackedQuads) return packed;
						var q = template;
						q.HalfW = slot.HalfW * invTx * ratioX;
						q.HalfH = slot.HalfH * invTy * ratioY;
						q.TrimOffX = (cellCx + (slot.TrimOffX - slot.FullOffX) * invTx) * ratioX;
						q.TrimOffY = (cellCy + (slot.TrimOffY - slot.FullOffY) * invTy) * ratioY;
						q.UvMinX = slot.UvMinX; q.UvMinY = slot.UvMinY;
						q.UvMaxX = slot.UvMaxX; q.UvMaxY = slot.UvMaxY;
						_inBuf[packed++] = q;
					}
					else
					{
						for (int qi = 0; qi < subQuads.Length && packed < MaxPackedQuads; qi++)
						{
							ref var sq = ref subQuads[qi];
							var q = template;
							q.HalfW = sq.HalfW * invTx * ratioX;
							q.HalfH = sq.HalfH * invTy * ratioY;
							q.TrimOffX = (cellCx + (sq.TrimOffX - slot.FullOffX) * invTx) * ratioX;
							q.TrimOffY = (cellCy + (sq.TrimOffY - slot.FullOffY) * invTy) * ratioY;
							q.UvMinX = sq.UvMinX; q.UvMinY = sq.UvMinY;
							q.UvMaxX = sq.UvMaxX; q.UvMaxY = sq.UvMaxY;
							_inBuf[packed++] = q;
						}
					}
				}
			}
			return packed;
		}

		private static double _profAccumMs, _profMaxMs;
		private static double _profPackMs, _profKernelMs, _profUploadMs;
		private static int _profFrames, _profPackedQuads, _profDrawnQuads;
		private static int _diagFrames;
		private static int _depthCheckCountdown;
		private static bool _hasLastFrameParams;
		private static int _lastStoreVersion;
		private static Vector3 _lastCamPos;
		private static float _lastCamRot, _lastOrtho, _lastAspect, _lastCamZoom;
		private static int _lastScreenW, _lastScreenH;

		public static void RenderFrame(VirtualDecoStore? store)
		{
			_diagFrames++;
			bool diagLog = _diagFrames <= 5 || _diagFrames == 30 || _diagFrames == 120 || _diagFrames == 600;
			if (store == null || store.Count == 0 || _slots.Count == 0)
			{
				LastDrawnQuads = 0;
				if (diagLog) Main.Logger?.Log($"[VirtualDeco] RenderFrame early: store={(store != null ? store.Count : -1)} slots={_slots.Count}");
				return;
			}

			var scrCam = scrCamera.instance;
			var cam = scrCam != null ? scrCam.camobj : null;
			if (cam == null)
			{
				LastDrawnQuads = 0;
				if (diagLog) Main.Logger?.Log($"[VirtualDeco] RenderFrame no camera (scrCam={(scrCam != null)})");
				return;
			}

			var camTr = cam.transform;
			Vector3 camPos = camTr.position;
			float camRotDeg = camTr.eulerAngles.z;
			float camRad = camRotDeg * (float)(Math.PI / 180.0);
			float camCos = (float)Math.Cos(camRad);
			float camSin = (float)Math.Sin(camRad);
			float ortho = cam.orthographicSize;
			float aspect = cam.aspect > 1e-4f ? cam.aspect : (float)Screen.width / Math.Max(1, Screen.height);
			float halfW = ortho * aspect;
			float halfH = ortho;
			float diag = (float)Math.Sqrt(halfW * halfW + halfH * halfH) + 0.5f;

			float camZoom = 100f;
			if (ADOBase.customLevel != null && ADOBase.customLevel.levelData != null)
				camZoom = Math.Max(1e-4f, ADOBase.customLevel.levelData.camZoom);
			float lockScaleFactor = ortho * 0.2f / (camZoom * 0.01f);

			var camParams = new QuadCameraParams
			{
				CamX = camPos.x,
				CamY = camPos.y,
				CamRotDeg = camRotDeg,
				CamScaleMult = lockScaleFactor,
				ViewMinX = camPos.x - diag,
				ViewMinY = camPos.y - diag,
				ViewMaxX = camPos.x + diag,
				ViewMaxY = camPos.y + diag,
				OrthoSize = ortho,
				Aspect = aspect,
				CamCos = camCos,
				CamSin = camSin
			};

			bool camChanged = !_hasLastFrameParams
				|| _lastCamPos != camPos || _lastCamRot != camRotDeg
				|| _lastOrtho != ortho || _lastAspect != aspect || _lastCamZoom != camZoom
				|| _lastScreenW != Screen.width || _lastScreenH != Screen.height;

			// Clear unnecessary DepthTextureMode.Depth on the main camera when no active
			// component reads _CameraDepthTexture (eliminates an entire duplicate scene pass!).
			if (cam.depthTextureMode != DepthTextureMode.None && --_depthCheckCountdown <= 0)
			{
				_depthCheckCountdown = 30;
				bool needsDepth = false;
				var dCmps = cam.GetComponents<MonoBehaviour>();
				if (dCmps != null)
				{
					for (int di = 0; di < dCmps.Length; di++)
					{
						var mb = dCmps[di];
						if (mb == null || !mb.enabled) continue;
						string tn = mb.GetType().Name;
						if (tn.IndexOf("Depth", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.IndexOf("MotionBlur", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.IndexOf("Fog", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.IndexOf("SSAO", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.IndexOf("AmbientOcclusion", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.IndexOf("EdgeDetection", StringComparison.OrdinalIgnoreCase) >= 0
							|| tn.StartsWith("CameraFilterPack_3D_", StringComparison.Ordinal))
						{
							needsDepth = true;
							break;
						}
					}
				}
				if (!needsDepth)
				{
					cam.depthTextureMode = DepthTextureMode.None;
					Main.Logger?.Log("[VirtualDeco] cleared unused Camera.depthTextureMode -> None");
				}
			}

			// Fully idle frame (static camera + unchanged store): keep existing meshes.
			if (!_structuralDirty && !camChanged && !_anyItemDirty && store.Version == _lastStoreVersion)
			{
				return;
			}

			// Incremental when every store change since the last build is a tracked per-item change:
			// clean runs keep their meshes, and static runs keep them even though the camera moved.
			_incrementalFrame = _hasLastFrameParams && !_structuralDirty && !_untrackedDirty
				&& store.Version == unchecked(_lastStoreVersion + _trackedVersionBumps);
			_frameCamChanged = camChanged;

			if (_structuralDirty)
				RebuildSortedMembers(store);

			_anyItemDirty = false;

			long profStart = Stopwatch.GetTimestamp();
			int totalDrawn = 0;
			int totalPacked = 0;
			bool usedNativeAny = false;

			int batchIdx = 0;
			batchIdx = RenderLayer(9, _layerMembersBg, _vanillaOrdersBg, store, in camParams, lockScaleFactor, batchIdx, ref usedNativeAny, ref totalPacked, ref totalDrawn);
			batchIdx = RenderLayer(7, _layerMembersDefault, _vanillaOrdersDefault, store, in camParams, lockScaleFactor, batchIdx, ref usedNativeAny, ref totalPacked, ref totalDrawn);

			// Hide any unused pooled batches from prior frames.
			for (int bi = batchIdx; bi < _activeBatchCount; bi++)
			{
				if (bi < _batchPool.Count)
				{
					var b = _batchPool[bi];
					if (b.Renderer != null && b.Renderer.enabled)
						b.Renderer.enabled = false;
					b.LastQuadCount = 0;
					b.Valid = false;
				}
			}
			_activeBatchCount = batchIdx;
			ClearItemDirty();

			LastDrawnQuads = totalDrawn;
			LastUsedNative = usedNativeAny;
			_hasLastFrameParams = true;
			_lastStoreVersion = store.Version;
			_lastCamPos = camPos;
			_lastCamRot = camRotDeg;
			_lastOrtho = ortho;
			_lastAspect = aspect;
			_lastCamZoom = camZoom;
			_lastScreenW = Screen.width;
			_lastScreenH = Screen.height;

			double profMs = (Stopwatch.GetTimestamp() - profStart) * 1000.0 / Stopwatch.Frequency;
			_profAccumMs += profMs;
			if (profMs > _profMaxMs) _profMaxMs = profMs;
			_profPackedQuads += totalPacked;
			_profDrawnQuads += totalDrawn;
			_profFrames++;
			if (_profFrames >= 300)
			{
				int cfpEnabled = 0;
				var cmps = cam.GetComponents<MonoBehaviour>();
				if (cmps != null)
				{
					for (int ci = 0; ci < cmps.Length; ci++)
					{
						var mb = cmps[ci];
						if (mb != null && mb.enabled && mb.GetType().Name.StartsWith("CameraFilterPack", StringComparison.Ordinal))
							cfpEnabled++;
					}
				}
				double invF = 1.0 / _profFrames;
				double avgTotal = _profAccumMs * invF;
				double avgK = _profKernelMs * invF;
				double avgU = _profUploadMs * invF;
				double avgP = Math.Max(0.0, avgTotal - avgK - avgU);
				Main.Logger?.Log($"[VirtualDeco] perf frames={_profFrames} avgMs={avgTotal:F2} (pack={avgP:F2} kern={avgK:F2} upl={avgU:F2}) maxMs={_profMaxMs:F2} packedQ={_profPackedQuads / _profFrames} drawnQ={_profDrawnQuads / _profFrames} batches={_activeBatchCount} reusedBatches={_profReusedBatches / _profFrames} atlasPages={_atlasPages.Count} atlased={_atlasedSlotCount}/{_slots.Count} occCore={_opaqueCoreSlotCount} cfp={cfpEnabled} depthMode={cam.depthTextureMode}");
				_profAccumMs = _profMaxMs = _profPackMs = _profKernelMs = _profUploadMs = 0;
				_profPackedQuads = _profDrawnQuads = 0;
				_profReusedBatches = 0;
				_profFrames = 0;
			}

			if (diagLog)
			{
				Main.Logger?.Log($"[VirtualDeco] frame={_diagFrames} store={store.Count} drawn={totalDrawn} packed={totalPacked} batches={_activeBatchCount} atlasPages={_atlasPages.Count} atlased={_atlasedSlotCount}/{_slots.Count} native={usedNativeAny} cam=({camPos.x:F1},{camPos.y:F1},{camPos.z:F1}) rot={camRotDeg:F1} ortho={ortho:F2} aspect={aspect:F2}");
			}
		}

		/// <summary>Editor mouse hit-test against unhydrated virtual decorations (same quad math as rendering).</summary>
		public static bool TryPick(VirtualDecoStore? store, Vector2 world, out int bestIdx)
		{
			bestIdx = -1;
			if (store == null || store.Count == 0) return false;
			var scrCam = scrCamera.instance;
			var cam = scrCam != null ? scrCam.camobj : null;
			if (cam == null) return false;

			var camTr = cam.transform;
			Vector3 camPos = camTr.position;
			float camRotDeg = camTr.eulerAngles.z;
			float camRad = camRotDeg * (float)(Math.PI / 180.0);
			float camCos = (float)Math.Cos(camRad);
			float camSin = (float)Math.Sin(camRad);
			float ortho = cam.orthographicSize;
			float aspect = cam.aspect > 1e-4f ? cam.aspect : (float)Screen.width / Math.Max(1, Screen.height);
			float invAspect = 1f / Math.Max(1e-5f, aspect);
			float screenW = 2f * ortho * aspect;
			float screenH = 2f * ortho;

			float camZoom = 100f;
			if (ADOBase.customLevel != null && ADOBase.customLevel.levelData != null)
				camZoom = Math.Max(1e-4f, ADOBase.customLevel.levelData.camZoom);
			float lockScaleFactor = ortho * 0.2f / (camZoom * 0.01f);

			var states = store.States;
			var metas = store.Metas;
			int count = store.Count;
			float bestScore = float.NegativeInfinity;

			for (int i = 0; i < count; i++)
			{
				ref var s = ref states[i];
				if (s.Hydrated != 0 || s.Visible == 0) continue;
				float alpha = s.ColorA * s.Opacity;
				if (alpha <= 0.0005f) continue;
				ref var m = ref metas[i];
				int pickSlotId = s.TextureSlot == -1 ? m.TextureSlotId : s.TextureSlot;
				if ((uint)pickSlotId >= (uint)_slots.Count) continue;
				var slot = _slots[pickSlotId];

				float trueSX = m.ScaleMultiplier * m.TexScaleMultX;
				float trueSY = m.ScaleMultiplier * m.TexScaleMultY;
				if (Math.Abs(trueSX) < 1e-6f) trueSX = 1f;
				if (Math.Abs(trueSY) < 1e-6f) trueSY = 1f;

				uint flags = QuadBuildFlags.Visible;
				if (m.PlacementType == VirtualPlacement.Camera || m.PlacementType == VirtualPlacement.CameraAspect)
				{
					flags |= QuadBuildFlags.ClampScreen;
					if (m.PlacementType == VirtualPlacement.CameraAspect)
						flags |= QuadBuildFlags.CameraAspect;
				}
				if (m.LockRotation != 0) flags |= QuadBuildFlags.LockRotation;
				if (m.LockScale != 0) flags |= QuadBuildFlags.LockScale;

				float parOffScale = (m.LockScale != 0 ? lockScaleFactor : 1f) * m.ScaleMultiplier;
				float ratioX = m.DecorRatioX > 0.0001f ? m.DecorRatioX : 1f;
				float ratioY = m.DecorRatioY > 0.0001f ? m.DecorRatioY : 1f;
				float posX = s.PosX;
				float posY = s.PosY;
				float pivotX = (s.PivotX + m.CropPivotOffX) / trueSX;
				float pivotY = (s.PivotY + m.CropPivotOffY) / trueSY;
				float parX = m.ParallaxX;
				float parY = m.ParallaxY;
				float parOffX = m.ParallaxOffsetX * parOffScale;
				float parOffY = m.ParallaxOffsetY * parOffScale;
				float rotDeg = m.StartRot + s.RotZ;
				float scaleX = s.ScaleX * trueSX;
				float scaleY = s.ScaleY * trueSY;

				float wx, wy;
				if ((flags & QuadBuildFlags.ClampScreen) != 0)
				{
					float sxp = s.PosX + s.PivotX;
					float syp = s.PosY + s.PivotY;
					if ((flags & QuadBuildFlags.CameraAspect) != 0)
						sxp *= invAspect;
					float lx = (sxp / 20.0f) * screenW;
					float ly = (syp / 20.0f) * screenH;
					float rx = lx * camCos - ly * camSin;
					float ry = lx * camSin + ly * camCos;
					wx = camPos.x + rx + parOffX;
					wy = camPos.y + ry + parOffY;
				}
				else
				{
					wx = (camPos.x - posX) * parX + posX + parOffX;
					wy = (camPos.y - posY) * parY + posY + parOffY;
				}

				float csm = (flags & QuadBuildFlags.LockScale) != 0 ? lockScaleFactor : 1f;
				float sx = scaleX * csm;
				float sy = scaleY * csm;
				float deg = rotDeg + ((flags & QuadBuildFlags.LockRotation) != 0 ? camRotDeg : 0f);
				float rad = deg * (float)(Math.PI / 180.0);
				float sinR = (float)Math.Sin(rad);
				float cosR = (float)Math.Cos(rad);

				float cx0 = (pivotX + slot.TrimOffX * ratioX - slot.HalfW * ratioX) * sx;
				float cx1 = (pivotX + slot.TrimOffX * ratioX + slot.HalfW * ratioX) * sx;
				float cy0 = (pivotY + slot.TrimOffY * ratioY - slot.HalfH * ratioY) * sy;
				float cy1 = (pivotY + slot.TrimOffY * ratioY + slot.HalfH * ratioY) * sy;

				float dx = world.x - wx;
				float dy = world.y - wy;
				float lx2 = dx * cosR + dy * sinR;
				float ly2 = -dx * sinR + dy * cosR;
				float minX = Math.Min(cx0, cx1), maxX = Math.Max(cx0, cx1);
				float minY = Math.Min(cy0, cy1), maxY = Math.Max(cy0, cy1);
				if (lx2 < minX || lx2 > maxX || ly2 < minY || ly2 > maxY) continue;

				// Same ordering as RenderFrame buckets: negative depth = Default (front),
				// non-negative = Bg (back); higher sortingOrder draws on top.
				int depth = s.Depth;
				float score = depth < 0 ? 2000000f - depth : -depth;
				if (score > bestScore)
				{
					bestScore = score;
					bestIdx = i;
				}
			}
			return bestIdx >= 0;
		}

		public static void Clear()
		{
			for (int i = 0; i < _batchPool.Count; i++)
			{
				var b = _batchPool[i];
				if (b.Mesh != null) UnityEngine.Object.Destroy(b.Mesh);
				if (b.GO != null) UnityEngine.Object.Destroy(b.GO);
			}
			_batchPool.Clear();
			_activeBatchCount = 0;
			ClearItemDirty();
			_untrackedDirty = true;
			_layerMembersBg.Clear();
			_layerMembersDefault.Clear();
			_vanillaOrdersBg.Clear();
			_vanillaOrdersDefault.Clear();

			for (int i = 0; i < _atlasPages.Count; i++)
			{
				var p = _atlasPages[i];
				if (p.Material != null) UnityEngine.Object.Destroy(p.Material);
				if (p.RT != null)
				{
					p.RT.Release();
					UnityEngine.Object.Destroy(p.RT);
				}
			}
			_atlasPages.Clear();
			_atlasedSlotCount = 0;
			_opaqueCoreSlotCount = 0;
			if (_blitMat != null)
			{
				UnityEngine.Object.Destroy(_blitMat);
				_blitMat = null;
			}

			for (int i = 0; i < _slots.Count; i++)
			{
				if (_slots[i].Material != null)
					UnityEngine.Object.Destroy(_slots[i].Material);
				var owned = _slots[i].OwnedTexture;
				if (owned != null)
				{
					owned.Release();
					UnityEngine.Object.Destroy(owned);
				}
			}
			_slots.Clear();
			_slotMap.Clear();
			QuadBatchKernel.ReleasePinnedBuffers();
			_structuralDirty = true;
			_anyItemDirty = true;
			_hasLastFrameParams = false;
			LastDrawnQuads = 0;
		}
	}
}
