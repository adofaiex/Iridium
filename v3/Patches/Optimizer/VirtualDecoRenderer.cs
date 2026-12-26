using System;
using System.Collections.Generic;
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
		private const int MaxQuadsPerChunk = 16000;

		private sealed class TextureSlot
		{
			public Texture2D Texture = null!;
			public Material Material = null!;
			public float HalfW;
			public float HalfH;
			public float TrimOffX;
			public float TrimOffY;
			public float UvMinX;
			public float UvMinY;
			public float UvMaxX;
			public float UvMaxY;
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

		private struct BucketKey : IEquatable<BucketKey>
		{
			public int Layer;
			public int SortingOrder;
			public int SlotId;

			public bool Equals(BucketKey o) =>
				Layer == o.Layer && SortingOrder == o.SortingOrder && SlotId == o.SlotId;

			public override bool Equals(object? obj) => obj is BucketKey o && Equals(o);

			public override int GetHashCode()
			{
				unchecked
				{
					int h = Layer;
					h = h * 397 ^ SortingOrder;
					h = h * 397 ^ SlotId;
					return h;
				}
			}
		}

		private sealed class RenderBucket
		{
			public BucketKey Key;
			public readonly List<int> Members = new();
			public GameObject? GO;
			public Mesh? Mesh;
			public MeshRenderer? Renderer;
			public int LastQuadCount;
		}

		private static readonly List<TextureSlot> _slots = new();
		private static readonly Dictionary<SlotKey, int> _slotMap = new();
		private static readonly List<RenderBucket> _buckets = new();
		private static readonly Dictionary<BucketKey, int> _bucketMap = new();
		private static readonly List<RenderBucket> _freePool = new();

		private static Shader? _spriteShader;
		private static bool _structuralDirty = true;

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
		public static int BucketCount => _buckets.Count;
		public static int LastDrawnQuads { get; private set; }
		public static bool LastUsedNative { get; private set; }

		public static void MarkStructuralDirty() => _structuralDirty = true;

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
			float halfW = bounds.extents.x;
			float halfH = bounds.extents.y;
			float trimOffX = bounds.center.x;
			float trimOffY = bounds.center.y;

			// One-time alpha trim on readable textures to eliminate transparent GPU fillrate.
			TryAlphaTrim(tex, key.RectX, key.RectY, key.RectW, key.RectH, texW, texH,
				ref halfW, ref halfH, ref trimOffX, ref trimOffY,
				ref uvMinX, ref uvMinY, ref uvMaxX, ref uvMaxY);

			var mat = new Material(GetSpriteShader())
			{
				mainTexture = tex,
				hideFlags = HideFlags.HideAndDontSave
			};

			int id = _slots.Count;
			_slots.Add(new TextureSlot
			{
				Texture = tex,
				Material = mat,
				HalfW = halfW,
				HalfH = halfH,
				TrimOffX = trimOffX,
				TrimOffY = trimOffY,
				UvMinX = uvMinX,
				UvMinY = uvMinY,
				UvMaxX = uvMaxX,
				UvMaxY = uvMaxY
			});
			_slotMap[key] = id;
			return id;
		}

		private static void TryAlphaTrim(
			Texture2D tex,
			int rx, int ry, int rw, int rh,
			float texW, float texH,
			ref float halfW, ref float halfH,
			ref float trimOffX, ref float trimOffY,
			ref float uvMinX, ref float uvMinY,
			ref float uvMaxX, ref float uvMaxY)
		{
			if (!tex.isReadable || rw <= 0 || rh <= 0 || rw > 2048 || rh > 2048)
				return;
			if (rx < 0 || ry < 0 || rx + rw > tex.width || ry + rh > tex.height)
				return;

			try
			{
				Color[] pixels = tex.GetPixels(rx, ry, rw, rh);
				int minX = rw, minY = rh, maxX = -1, maxY = -1;
				for (int y = 0; y < rh; y++)
				{
					int row = y * rw;
					for (int x = 0; x < rw; x++)
					{
						if (pixels[row + x].a > 0.002f)
						{
							if (x < minX) minX = x;
							if (x > maxX) maxX = x;
							if (y < minY) minY = y;
							if (y > maxY) maxY = y;
						}
					}
				}
				if (maxX < minX || maxY < minY)
				{
					// Fully transparent sprite.
					halfW = 0f;
					halfH = 0f;
					return;
				}
				// Skip trivial trims that save < 5% area.
				int fullArea = rw * rh;
				int trimW = maxX - minX + 1;
				int trimH = maxY - minY + 1;
				if (trimW * trimH >= (int)(fullArea * 0.95f))
					return;

				float origW = halfW * 2f;
				float origH = halfH * 2f;
				float u0 = (float)minX / rw;
				float v0 = (float)minY / rh;
				float u1 = (float)(maxX + 1) / rw;
				float v1 = (float)(maxY + 1) / rh;

				float newCenterX = trimOffX - halfW + ((u0 + u1) * 0.5f) * origW;
				float newCenterY = trimOffY - halfH + ((v0 + v1) * 0.5f) * origH;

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

		private static RenderBucket AcquireBucket(BucketKey key, TextureSlot slot)
		{
			RenderBucket bucket;
			if (_freePool.Count > 0)
			{
				int last = _freePool.Count - 1;
				bucket = _freePool[last];
				_freePool.RemoveAt(last);
				bucket.Members.Clear();
			}
			else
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
				bucket = new RenderBucket
				{
					GO = go,
					Mesh = mesh,
					Renderer = mr
				};
			}

			bucket.Key = key;
			bucket.LastQuadCount = 0;
			if (bucket.GO != null)
			{
				bucket.GO.layer = key.Layer;
				bucket.GO.SetActive(true);
			}
			if (bucket.Renderer != null)
			{
				bucket.Renderer.sharedMaterial = slot.Material;
				bucket.Renderer.sortingLayerName = key.Layer == 9 ? "Bg" : "Default";
				bucket.Renderer.sortingOrder = key.SortingOrder;
				bucket.Renderer.enabled = false;
			}
			return bucket;
		}

		private static void RebuildBuckets(VirtualDecoStore store)
		{
			for (int i = 0; i < _buckets.Count; i++)
			{
				var b = _buckets[i];
				b.Members.Clear();
				if (b.Renderer != null) b.Renderer.enabled = false;
				if (b.GO != null) b.GO.SetActive(false);
				_freePool.Add(b);
			}
			_buckets.Clear();
			_bucketMap.Clear();

			var states = store.States;
			var metas = store.Metas;
			int count = store.Count;

			for (int i = 0; i < count; i++)
			{
				if (states[i].Hydrated != 0) continue;
				int slotId = metas[i].TextureSlotId;
				if ((uint)slotId >= (uint)_slots.Count) continue;
				int depth = states[i].Depth;
				int layer = depth >= 0 ? 9 : 7;
				int order = -depth;
				var key = new BucketKey { Layer = layer, SortingOrder = order, SlotId = slotId };

				if (!_bucketMap.TryGetValue(key, out int bIdx) || _buckets[bIdx].Members.Count >= MaxQuadsPerChunk)
				{
					bIdx = _buckets.Count;
					_buckets.Add(AcquireBucket(key, _slots[slotId]));
					_bucketMap[key] = bIdx;
				}
				_buckets[bIdx].Members.Add(i);
			}

			_structuralDirty = false;
		}

		public static void RenderFrame(VirtualDecoStore? store)
		{
			LastDrawnQuads = 0;
			if (store == null || store.Count == 0 || _slots.Count == 0)
				return;

			var scrCam = scrCamera.instance;
			var cam = scrCam != null ? scrCam.camobj : null;
			if (cam == null)
				return;

			if (_structuralDirty)
				RebuildBuckets(store);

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

			var states = store.States;
			var metas = store.Metas;
			int totalDrawn = 0;
			bool usedNativeAny = false;

			for (int bi = 0; bi < _buckets.Count; bi++)
			{
				var bucket = _buckets[bi];
				int mCount = bucket.Members.Count;
				if (mCount == 0 || bucket.Mesh == null || bucket.Renderer == null)
				{
					if (bucket.Renderer != null) bucket.Renderer.enabled = false;
					continue;
				}

				int capped = Math.Min(mCount, MaxQuadsPerChunk);
				EnsureScratch(capped);
				var slot = _slots[bucket.Key.SlotId];

				int packed = 0;
				for (int mi = 0; mi < mCount && packed < MaxQuadsPerChunk; mi++)
				{
					int idx = bucket.Members[mi];
					ref var s = ref states[idx];
					if (s.Hydrated != 0 || s.Visible == 0)
						continue;

					float alpha = s.ColorA * s.Opacity;
					if (alpha <= 0.0005f)
						continue;

					ref var m = ref metas[idx];
					float trueSX = m.ScaleMultiplier * m.TexScaleMultX;
					float trueSY = m.ScaleMultiplier * m.TexScaleMultY;
					if (Math.Abs(trueSX) < 1e-6f) trueSX = 1f;
					if (Math.Abs(trueSY) < 1e-6f) trueSY = 1f;

					byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(s.ColorR * 255f), 0, 255);
					byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(s.ColorG * 255f), 0, 255);
					byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(s.ColorB * 255f), 0, 255);
					byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
					uint rgba = (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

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

					_inBuf[packed++] = new VirtualQuadInput
					{
						PosX = s.PosX,
						PosY = s.PosY,
						PivotX = (s.PivotX + m.CropPivotOffX) / trueSX,
						PivotY = (s.PivotY + m.CropPivotOffY) / trueSY,
						StartPosX = m.StartPosX,
						StartPosY = m.StartPosY,
						RotDeg = m.StartRot + s.RotZ,
						ScaleX = s.ScaleX * trueSX,
						ScaleY = s.ScaleY * trueSY,
						HalfW = slot.HalfW,
						HalfH = slot.HalfH,
						TrimOffX = slot.TrimOffX,
						TrimOffY = slot.TrimOffY,
						ParallaxX = m.ParallaxX,
						ParallaxY = m.ParallaxY,
						ParallaxOffX = m.ParallaxOffsetX * parOffScale,
						ParallaxOffY = m.ParallaxOffsetY * parOffScale,
						UvMinX = slot.UvMinX,
						UvMinY = slot.UvMinY,
						UvMaxX = slot.UvMaxX,
						UvMaxY = slot.UvMaxY,
						ZOrder = 0f,
						ColorRgba = rgba,
						Flags = flags
					};
				}

				int written = QuadBatchKernel.Build(_inBuf, packed, in camParams, _vertsBuf, _uvsBuf, _colsBuf, packed, out bool usedNative);
				if (usedNative) usedNativeAny = true;

				if (written <= 0)
				{
					bucket.Renderer.enabled = false;
					bucket.LastQuadCount = 0;
					continue;
				}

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

				var mesh = bucket.Mesh;
				mesh.Clear(false);
				mesh.SetVertices(_meshVerts, 0, vertCount);
				mesh.SetUVs(0, _meshUvs, 0, vertCount);
				mesh.SetColors(_meshCols, 0, vertCount);
				mesh.SetTriangles(_sharedTris, 0, written * 6, 0, false);
				mesh.bounds = _worldBounds;

				bucket.Renderer.enabled = true;
				bucket.LastQuadCount = written;
				totalDrawn += written;
			}

			LastDrawnQuads = totalDrawn;
			LastUsedNative = usedNativeAny;
		}

		public static void Clear()
		{
			for (int i = 0; i < _buckets.Count; i++)
			{
				var b = _buckets[i];
				if (b.Mesh != null) UnityEngine.Object.Destroy(b.Mesh);
				if (b.GO != null) UnityEngine.Object.Destroy(b.GO);
			}
			_buckets.Clear();
			_bucketMap.Clear();

			for (int i = 0; i < _freePool.Count; i++)
			{
				var b = _freePool[i];
				if (b.Mesh != null) UnityEngine.Object.Destroy(b.Mesh);
				if (b.GO != null) UnityEngine.Object.Destroy(b.GO);
			}
			_freePool.Clear();

			for (int i = 0; i < _slots.Count; i++)
			{
				if (_slots[i].Material != null)
					UnityEngine.Object.Destroy(_slots[i].Material);
			}
			_slots.Clear();
			_slotMap.Clear();
			_structuralDirty = true;
			LastDrawnQuads = 0;
		}
	}
}
