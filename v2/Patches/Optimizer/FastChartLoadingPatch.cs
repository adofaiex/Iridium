using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;
using Iridium.UI;
using UnityEngine;
using UnityEngine.UI;

namespace Iridium.Patches.Optimizer
{
	/// <summary>
	/// ADOFAI 2.9.8 mirror of FastChartLoadingPatch (independent toggle: enableFastChartLoading):
	/// 1. Parallel schema-cached LevelEvent.Decode during LevelData.Decode.
	/// 2. O(1) scrDecorationManager.TryAddDecorationToDictionary.
	/// 3. Bounded parallel background RDFile.ReadAllBytes image prefetch.
	/// 4. Zero-syscall TextureManager.AddSprite cache & mid-load Resources.UnloadUnusedAssets suppression.
	/// 5. 40ms/frame (up to 2000/frame) decoration creation coroutine blocking only screen-space raycasters.
	/// </summary>
	public static class FastChartLoadingPatch
	{
		#region Shared State

		private const int ParallelDecodeThreshold = 500;
		private const int FastDecoThreshold = 100;
		private const int MaxPrefetchConcurrency = 8;
		private const int MaxPrefetchInFlight = 24;
		private const float DecoTimeBudgetSeconds = 0.012f;
		private const float ProgressUpdateIntervalSeconds = 0.05f;
		private const int MaxDecosPerFrame = 2000;
		private const float MaxPrefetchWaitSeconds = 2.5f;

		private static bool _inFastChartLoad;
		private static LoadingOptimizationPatches.DecorationLoad? _load;
		private static IEnumerator? _work;
		private static bool _workCompleted;
		private static bool _shouldFastLoadDecorations;
		private static bool _isCoroutineRunning;
		private static bool _cancelled;
		private static int _loadGeneration;
		private static bool _inCreateDecoration;
		private static int _createDecoUpdateHitboxSeen;
		private static int _prefetchedHits;

		private static readonly HashSet<scrVisualDecoration> _addedToTexDict = new();
		private static readonly HashSet<string> _verifiedSpritesThisLoad = new(StringComparer.Ordinal);
		private static readonly List<GraphicRaycaster> _disabledRaycasters = new();

		private static readonly ConcurrentDictionary<string, byte[]> _prefetchedRawByPath =
			new(StringComparer.OrdinalIgnoreCase);
		private static readonly ConcurrentDictionary<string, byte> _pendingPrefetch =
			new(StringComparer.OrdinalIgnoreCase);
		private static readonly ConcurrentDictionary<string, byte> _consumedOrAbandoned =
			new(StringComparer.OrdinalIgnoreCase);
		private static SemaphoreSlim? _prefetchWindow;
		private static readonly object _prefetchPublishLock = new();
		private static CancellationTokenSource? _prefetchCts;

		private struct PreDecodedEvent
		{
			public Dictionary<string, object>? SourceDict;
			public bool UseVanilla;
			public int Floor;
			public LevelEventType EventType;
			public LevelEventInfo? Info;
			public bool Active;
			public bool Visible;
			public bool Locked;
			public Dictionary<string, object>? Data;
			public Dictionary<string, bool>? Disabled;
		}

		private static PreDecodedEvent[]? _preDecoded;
		private static int _preDecodeCount;
		private static int _preDecodeCursor;
		private static bool _preDecodeActive;

		private struct PropEntry
		{
			public string Key;
			public PropertyType Type;
			public bool Pro;
			public object? DefaultValue;
			public Dictionary<string, object>? EnumMap;
		}

		private sealed class FastEventSchema
		{
			public LevelEventType EventType;
			public LevelEventInfo Info = null!;
			public PropEntry[] Props = Array.Empty<PropEntry>();
			public int DictCapacity;
			public bool CanFastDecode;
		}

		private static readonly ConcurrentDictionary<string, FastEventSchema> _schemaByName =
			new(StringComparer.Ordinal);
		private static readonly ConcurrentDictionary<Type, Dictionary<string, object>> _enumMaps = new();
		private static Dictionary<string, object>? _tileRelMap;

		private static readonly AccessTools.FieldRef<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>>? _decosWithSameTexRef =
			SafeFieldRef<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>>("decorationsWithSameTexture");

		private static AccessTools.FieldRef<T, F>? SafeFieldRef<T, F>(string name) where T : class
		{
			try
			{
				var fi = AccessTools.Field(typeof(T), name);
				return fi != null ? AccessTools.FieldRefAccess<T, F>(fi) : null;
			}
			catch
			{
				return null;
			}
		}

		private static bool IsActive =>
			Main.Settings.optimizer.enableOptimizer && Main.Settings.optimizer.enableFastChartLoading;

		internal static bool IsLoading => _inFastChartLoad;

		#endregion

		#region Schema Compilation

		private static Dictionary<string, object> GetOrBuildEnumMap(Type enumType)
		{
			return _enumMaps.GetOrAdd(enumType, static t =>
			{
				string[] names = Enum.GetNames(t);
				Array vals = Enum.GetValues(t);
				var map = new Dictionary<string, object>(names.Length, StringComparer.Ordinal);
				for (int i = 0; i < names.Length; i++)
				{
					object? v = vals.GetValue(i);
					if (v != null && !map.ContainsKey(names[i]))
						map[names[i]] = v;
				}
				return map;
			});
		}

		private static FastEventSchema? BuildSchema(LevelEventType eventType, LevelEventInfo info)
		{
			if (info == null || info.propertiesInfo == null)
				return null;

			bool hasFixups = eventType == LevelEventType.AddText
				|| eventType == LevelEventType.CustomBackground
				|| eventType == LevelEventType.BackgroundSettings
				|| eventType == LevelEventType.ScalePlanets;

			var propList = new List<PropEntry>(info.propertiesInfo.Count);
			bool canFast = !hasFixups;

			foreach (var kv in info.propertiesInfo)
			{
				string key = kv.Key;
				var pi = kv.Value;
				if (key == "floor" || !pi.encode)
					continue;
				if (pi.name == "components")
				{
					canFast = false;
					continue;
				}

				Dictionary<string, object>? enumMap = null;
				switch (pi.type)
				{
					case PropertyType.Bool:
					case PropertyType.Int:
					case PropertyType.Rating:
					case PropertyType.Float:
					case PropertyType.String:
					case PropertyType.LongString:
					case PropertyType.Color:
					case PropertyType.File:
					case PropertyType.Vector2:
					case PropertyType.Tile:
					case PropertyType.FloatPair:
					case PropertyType.List:
						break;
					case PropertyType.Enum:
						if (pi.enumType != null && pi.enumType.IsEnum)
							enumMap = GetOrBuildEnumMap(pi.enumType);
						else
							canFast = false;
						break;
					default:
						canFast = false;
						break;
				}

				propList.Add(new PropEntry
				{
					Key = key,
					Type = pi.type,
					Pro = pi.pro,
					DefaultValue = pi.value_default,
					EnumMap = enumMap
				});
			}

			return new FastEventSchema
			{
				EventType = eventType,
				Info = info,
				Props = propList.ToArray(),
				DictCapacity = Math.Max(4, propList.Count),
				CanFastDecode = canFast
			};
		}

		private static void WarmSchemasOnMainThread()
		{
			_tileRelMap ??= GetOrBuildEnumMap(typeof(TileRelativeTo));
			var dict = GCS.levelEventsInfo;
			if (dict == null) return;
			foreach (var kv in dict)
			{
				string name = kv.Key;
				if (_schemaByName.ContainsKey(name)) continue;
				if (Enum.TryParse<LevelEventType>(name, out var et) && et != LevelEventType.None)
				{
					var schema = BuildSchema(et, kv.Value);
					if (schema != null)
						_schemaByName.TryAdd(name, schema);
				}
			}
		}

		private static bool TryDecodeInto(
			Dictionary<string, object> dict,
			bool proEnabled,
			out int floor,
			out LevelEventType eventType,
			out LevelEventInfo? info,
			out bool active,
			out bool visible,
			out bool locked,
			out Dictionary<string, object>? data,
			out Dictionary<string, bool>? disabled)
		{
			floor = -1;
			eventType = LevelEventType.None;
			info = null;
			active = true;
			visible = true;
			locked = false;
			data = null;
			disabled = null;

			if (!dict.TryGetValue("eventType", out var etObj) || etObj is not string etStr)
				return false;
			if (!_schemaByName.TryGetValue(etStr, out var schema) || !schema.CanFastDecode)
				return false;
			if (schema.EventType == LevelEventType.AddDecoration
				&& (!dict.ContainsKey("decorationImage") || !dict.ContainsKey("parallax") || dict.ContainsKey("failHitbox")))
				return false;
			if (!schema.Info.taroDLCCheck)
				return false;
			if (dict.ContainsKey("components"))
				return false;

			eventType = schema.EventType;
			info = schema.Info;

			if (dict.TryGetValue("floor", out var fObj))
			{
				if (fObj is int fi) floor = fi;
				else return false;
			}
			active = !dict.TryGetValue("active", out var aObj) || !(aObj is bool ab) || ab;
			visible = !dict.TryGetValue("visible", out var vObj) || !(vObj is bool vb) || vb;
			locked = dict.TryGetValue("locked", out var lObj) && lObj is bool lb && lb;

			var d = new Dictionary<string, object>(schema.DictCapacity);
			var dis = new Dictionary<string, bool>(schema.DictCapacity);
			var props = schema.Props;

			for (int i = 0; i < props.Length; i++)
			{
				ref var p = ref props[i];
				if (p.Pro && !proEnabled)
					continue;

				string key = p.Key;
				if (!dict.TryGetValue(key, out var raw))
				{
					dis.Add(key, true);
					d.Add(key, p.DefaultValue!);
					continue;
				}
				dis.Add(key, false);

				switch (p.Type)
				{
					case PropertyType.Enum:
						if (raw is int ei)
							d.Add(key, Enum.ToObject(info.propertiesInfo[key].enumType, ei));
						else if (raw is string es && p.EnumMap != null && p.EnumMap.TryGetValue(es, out var evObj))
							d.Add(key, evObj);
						else
							return false;
						break;
					case PropertyType.Bool:
						if (raw is string bs) d.Add(key, bs == "Enabled");
						else if (raw is bool bb) d.Add(key, bb);
						else return false;
						break;
					case PropertyType.Float:
						if (raw is float rf) d.Add(key, rf);
						else if (raw is int ri) d.Add(key, (float)ri);
						else if (raw is double rd) d.Add(key, (float)rd);
						else if (raw is long rl) d.Add(key, (float)rl);
						else d.Add(key, Convert.ToSingle(raw));
						break;
					case PropertyType.Int:
					case PropertyType.Rating:
						if (raw is int ii) d.Add(key, ii);
						else if (raw is long il) d.Add(key, (int)il);
						else d.Add(key, Convert.ToInt32(raw));
						break;
					case PropertyType.Vector2:
						if (raw is float vf)
							d.Add(key, new Vector2(vf, vf));
						else if (raw is int vi)
							d.Add(key, new Vector2(vi, vi));
						else if (raw is List<object> vl && vl.Count >= 2)
						{
							float x = vl[0] == null ? float.NaN : (vl[0] is float fx ? fx : (vl[0] is int ix ? ix : Convert.ToSingle(vl[0])));
							float y = vl[1] == null ? float.NaN : (vl[1] is float fy ? fy : (vl[1] is int iy ? iy : Convert.ToSingle(vl[1])));
							d.Add(key, new Vector2(x, y));
						}
						else
							return false;
						break;
					case PropertyType.Tile:
						if (raw is List<object> tl && tl.Count >= 2 && tl[1] is string trStr
							&& _tileRelMap != null && _tileRelMap.TryGetValue(trStr, out var trObj))
						{
							int tid = tl[0] is int ti ? ti : Convert.ToInt32(tl[0]);
							d.Add(key, new Tuple<int, TileRelativeTo>(tid, (TileRelativeTo)trObj));
						}
						else
							return false;
						break;
					case PropertyType.FloatPair:
						if (raw is List<object> fl && fl.Count >= 2)
						{
							float f0 = fl[0] == null ? float.NaN : (fl[0] is float ff0 ? ff0 : Convert.ToSingle(fl[0]));
							float f1 = fl[1] == null ? float.NaN : (fl[1] is float ff1 ? ff1 : Convert.ToSingle(fl[1]));
							d.Add(key, new Tuple<float, float>(f0, f1));
						}
						else
							return false;
						break;
					default:
						d.Add(key, raw);
						break;
				}
			}

			data = d;
			disabled = dis;
			return true;
		}

		#endregion

		#region Prefetch & Lifecycle

		private static string NormalizePath(string path) => path.Replace('/', '\\');

		private static bool IsLoadCancelled(int loadGen) => _cancelled || loadGen != _loadGeneration;

		private static void SafeReleasePrefetchSlot(SemaphoreSlim? window)
		{
			try { window?.Release(); } catch { }
		}

		private static void ReleaseUnusedPrefetch(string? normalizedPath)
		{
			if (string.IsNullOrEmpty(normalizedPath))
				return;
			var win = _prefetchWindow;
			_consumedOrAbandoned[normalizedPath!] = 0;
			_pendingPrefetch.TryRemove(normalizedPath!, out _);
			if (_prefetchedRawByPath.TryRemove(normalizedPath!, out _))
				SafeReleasePrefetchSlot(win);
		}

		private static void CancelAndClearPrefetch()
		{
			try { _prefetchCts?.Cancel(); } catch { }
			_prefetchCts?.Dispose();
			_prefetchCts = null;

			lock (_prefetchPublishLock)
			{
				_prefetchWindow = null;
				_prefetchedRawByPath.Clear();
				_pendingPrefetch.Clear();
				_consumedOrAbandoned.Clear();
			}
		}

		private static void CleanupLoadState(int expectedGen = -1, bool resume = false)
		{
			if (_load == null || (expectedGen != -1 && expectedGen != _loadGeneration))
				return;
			var load = _load;
			_load = null;
			_work = null;
			_workCompleted = false;
			_inFastChartLoad = false;
			_isCoroutineRunning = false;
			_inCreateDecoration = false;
			_createDecoUpdateHitboxSeen = 0;
			_verifiedSpritesThisLoad.Clear();
			try
			{
				CancelAndClearPrefetch();
				RestoreScreenSpaceRaycasters();
				VRAMNotificationUI.Complete();
			}
			finally
			{
				load.Finish(resume);
			}
		}

		internal static void Cancel()
		{
			CompleteLoad();
		}

		internal static void OnSettingDisabled()
		{
			_shouldFastLoadDecorations = false;
			CompleteLoad();
			CancelAndClearPrefetch();
			_preDecodeActive = false;
			_preDecoded = null;
		}

		private static void CompleteLoad()
		{
			var load = _load;
			var work = _work;
			if (load == null || work == null) return;
			// Stop waiting for background prefetch; AddSprite can read synchronously.
			CancelAndClearPrefetch();
			try
			{
				while (_load == load && work.MoveNext()) { }
			}
			catch (Exception ex)
			{
				Main.Logger?.Error($"[FastLoad] Failed to finish loading: {ex}");
			}
			finally
			{
				if (_load == load)
				{
					_loadGeneration++;
					CleanupLoadState(resume: _workCompleted);
				}
			}
		}

		private static void CancelForReload()
		{
			_loadGeneration++;
			_cancelled = true;
			CleanupLoadState(resume: false);
		}

		private static void BlockScreenSpaceRaycasters()
		{
			_disabledRaycasters.Clear();
			var canvases = Resources.FindObjectsOfTypeAll<Canvas>();
			for (int i = 0; i < canvases.Length; i++)
			{
				var c = canvases[i];
				if (c == null || c.renderMode == RenderMode.WorldSpace) continue;
				var r = c.GetComponent<GraphicRaycaster>();
				if (r == null || !r.enabled) continue;
				r.enabled = false;
				_disabledRaycasters.Add(r);
			}
		}

		private static void RestoreScreenSpaceRaycasters()
		{
			for (int i = 0; i < _disabledRaycasters.Count; i++)
			{
				var r = _disabledRaycasters[i];
				if (r != null) r.enabled = true;
			}
			_disabledRaycasters.Clear();
		}

		private static void StartPrefetchProducer(List<(string key, string path)> targets, CancellationToken ct)
		{
			if (targets.Count == 0) return;

			_pendingPrefetch.Clear();
			_consumedOrAbandoned.Clear();
			for (int i = 0; i < targets.Count; i++)
				_pendingPrefetch[targets[i].path] = 0;

			var window = new SemaphoreSlim(MaxPrefetchInFlight, MaxPrefetchInFlight);
			_prefetchWindow = window;

			int workerCount = Math.Min(Math.Min(Environment.ProcessorCount, MaxPrefetchConcurrency), targets.Count);
			int nextIdx = -1;

			for (int w = 0; w < workerCount; w++)
			{
				Task.Run(() =>
				{
					while (!ct.IsCancellationRequested)
					{
						bool acquired = false;
						string? normPath = null;
						try
						{
							// Strict FIFO deadlock-free ordering: acquire slot BEFORE claiming index.
							window.Wait(ct);
							acquired = true;

							int i = Interlocked.Increment(ref nextIdx);
							if (i >= targets.Count)
								break;

							normPath = targets[i].path;
							if (ct.IsCancellationRequested || _consumedOrAbandoned.ContainsKey(normPath) || !File.Exists(normPath))
								continue;

							byte[] raw = File.ReadAllBytes(normPath);
							lock (_prefetchPublishLock)
							{
									if (!ct.IsCancellationRequested && ReferenceEquals(_prefetchWindow, window) &&
										raw != null && raw.Length > 0 && !_consumedOrAbandoned.ContainsKey(normPath) &&
										_prefetchedRawByPath.TryAdd(normPath, raw))
								{
									if (!_consumedOrAbandoned.ContainsKey(normPath) || !_prefetchedRawByPath.TryRemove(normPath, out _))
										acquired = false;
								}
							}
						}
						catch (OperationCanceledException)
						{
							break;
						}
						catch { }
						finally
						{
							if (normPath != null)
								lock (_prefetchPublishLock)
									if (ReferenceEquals(_prefetchWindow, window)) _pendingPrefetch.TryRemove(normPath, out _);
							if (acquired)
								SafeReleasePrefetchSlot(window);
						}
					}
				}, ct);
			}
		}

		private static bool IsImageWaitingForPrefetch(scnGame instance, string levelDir, string? img)
		{
			if (_prefetchCts == null || _prefetchCts.IsCancellationRequested || string.IsNullOrEmpty(img))
				return false;
			if (_verifiedSpritesThisLoad.Contains(img!))
				return false;
			if (instance.imgHolder?.customSprites != null && instance.imgHolder.customSprites.ContainsKey(img!))
				return false;
			string normPath = NormalizePath(Path.Combine(levelDir, img!));
			return _pendingPrefetch.ContainsKey(normPath);
		}

		#endregion

		#region Patches

		[HarmonyPatch(typeof(LevelData), nameof(LevelData.Decode))]
		public static class LevelDataParallelDecodePatch
		{
			[HarmonyPriority(Priority.High)]
			[HarmonyPrefix]
			public static void Prefix(Dictionary<string, object> dict)
			{
				_preDecodeActive = false;
				_preDecodeCount = 0;
				_preDecodeCursor = 0;
				_preDecoded = null;

				if (!IsActive || dict == null) return;

				var actions = dict.TryGetValue("actions", out var aObj) ? aObj as List<object> : null;
				var decos = dict.TryGetValue("decorations", out var dObj) ? dObj as List<object> : null;
				int aCount = actions?.Count ?? 0;
				int dCount = decos?.Count ?? 0;
				int total = aCount + dCount;
				if (total < ParallelDecodeThreshold) return;

				WarmSchemasOnMainThread();
				bool proEnabled = Persistence.enableProEvents || (Application.isEditor && !RDC.hideProEvents);

				var results = new PreDecodedEvent[total];
				Parallel.For(0, total, idx =>
				{
					var srcObj = idx < aCount ? actions![idx] : decos![idx - aCount];
					if (srcObj is not Dictionary<string, object> srcDict)
					{
						results[idx].UseVanilla = true;
						return;
					}

					try
					{
						if (TryDecodeInto(srcDict, proEnabled,
							out int floor, out var et, out var info,
							out bool active, out bool visible, out bool locked,
							out var data, out var disabled))
						{
							results[idx] = new PreDecodedEvent
							{
								SourceDict = srcDict,
								UseVanilla = false,
								Floor = floor,
								EventType = et,
								Info = info,
								Active = active,
								Visible = visible,
								Locked = locked,
								Data = data,
								Disabled = disabled
							};
						}
						else
						{
							results[idx].SourceDict = srcDict;
							results[idx].UseVanilla = true;
						}
					}
					catch
					{
						results[idx].SourceDict = srcDict;
						results[idx].UseVanilla = true;
					}
				});

				_preDecoded = results;
				_preDecodeCount = total;
				_preDecodeCursor = 0;
				_preDecodeActive = true;
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				_preDecodeActive = false;
				_preDecodeCount = 0;
				_preDecodeCursor = 0;
				_preDecoded = null;
				return __exception;
			}
		}

		[HarmonyPatch(typeof(LevelEvent), nameof(LevelEvent.Decode))]
		public static class LevelEventFastDecodePatch
		{
			[HarmonyPriority(Priority.High)]
			[HarmonyPrefix]
			public static bool Prefix(LevelEvent __instance, Dictionary<string, object> dict, string? explicitEventType, bool isGlobal, ref LevelEvent.DecodeResult __result)
			{
				if (!_preDecodeActive || isGlobal || explicitEventType != null || dict == null)
					return true;

				var arr = _preDecoded;
				if (arr != null && _preDecodeCursor < _preDecodeCount)
				{
					ref var entry = ref arr[_preDecodeCursor];
					if (ReferenceEquals(entry.SourceDict, dict))
					{
						_preDecodeCursor++;
						if (entry.UseVanilla) return true;

						__instance.floor = entry.Floor;
						__instance.eventType = entry.EventType;
						__instance.info = entry.Info!;
						__instance.active = entry.Active;
						__instance.visible = entry.Visible;
						__instance.locked = entry.Locked;
						__instance.data = entry.Data!;
						__instance.disabled = entry.Disabled!;
						__result = LevelEvent.DecodeResult.Success;
						return false;
					}
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.TryAddDecorationToDictionary))]
		public static class TryAddDecorationFastPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrDecorationManager __instance, scrVisualDecoration decoration)
			{
				if (!IsActive || decoration == null || decoration.sourceLevelEvent == null || _decosWithSameTexRef == null)
					return true;
				string? img = decoration.sourceLevelEvent["decorationImage"] as string;
				var dict = _decosWithSameTexRef(__instance);
				if (string.IsNullOrEmpty(img) || dict == null)
					return false;
				if (!_addedToTexDict.Add(decoration))
					return false;
				if (!dict.TryGetValue(img!, out var list))
					dict[img!] = list = new List<scrVisualDecoration>(8);
				list.Add(decoration);
				return false;
			}
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations))]
		public static class ClearDecorationsFastTrackPatch
		{
			[HarmonyPostfix]
			public static void Postfix() => _addedToTexDict.Clear();
		}

		[HarmonyPatch(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration))]
		public static class CreateDecorationHitboxDedupePatch
		{
			[HarmonyPrefix]
			public static void Prefix()
			{
				if (!_inFastChartLoad) return;
				_inCreateDecoration = true;
				_createDecoUpdateHitboxSeen = 0;
			}

			[HarmonyFinalizer]
			public static Exception? Finalizer(Exception? __exception)
			{
				_inCreateDecoration = false;
				_createDecoUpdateHitboxSeen = 0;
				return __exception;
			}
		}

		[HarmonyPatch(typeof(scrVisualDecoration), nameof(scrVisualDecoration.UpdateHitbox))]
		public static class SkipDuplicateUpdateHitboxPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(scrVisualDecoration __instance)
			{
				if (!_inCreateDecoration || !_inFastChartLoad)
					return true;
				if (_createDecoUpdateHitboxSeen > 0 && __instance.hitbox == HitboxType.None)
					return false;
				_createDecoUpdateHitboxSeen++;
				return true;
			}
		}

		[HarmonyPatch(typeof(TextureManager), nameof(TextureManager.AddSprite))]
		public static class AddSpriteZeroSyscallPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(TextureManager __instance, string key, out LoadResult status, ref TextureManager.CustomSprite? __result)
			{
				status = LoadResult.Error;
				if (!_inFastChartLoad || string.IsNullOrEmpty(key))
					return true;
				if (_verifiedSpritesThisLoad.Contains(key)
					&& __instance.customSprites != null
					&& __instance.customSprites.TryGetValue(key, out var existing)
					&& existing != null)
				{
					existing.inUse = true;
					status = LoadResult.Successful;
					__result = existing;
					return false;
				}
				return true;
			}

			[HarmonyPostfix]
			public static void Postfix(string key, LoadResult status)
			{
				if (_inFastChartLoad && status == LoadResult.Successful && !string.IsNullOrEmpty(key))
					_verifiedSpritesThisLoad.Add(key);
			}
		}

		[HarmonyPatch(typeof(RDFile), nameof(RDFile.ReadAllBytes), new[] { typeof(string), typeof(LoadResult) },
			new[] { ArgumentType.Normal, ArgumentType.Out })]
		public static class RDFilePrefetchReadPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(string path, out LoadResult loadResult, ref byte[]? __result)
			{
				loadResult = LoadResult.Error;
				if (!_inFastChartLoad || string.IsNullOrEmpty(path)) return true;
				string normPath = NormalizePath(path);
				if (_prefetchedRawByPath.TryRemove(normPath, out var raw) && raw != null)
				{
					_consumedOrAbandoned[normPath] = 0;
					SafeReleasePrefetchSlot(_prefetchWindow);
					Interlocked.Increment(ref _prefetchedHits);
					loadResult = LoadResult.Successful;
					__result = raw;
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(Resources), nameof(Resources.UnloadUnusedAssets))]
		public static class SkipMidLoadUnloadUnusedAssetsPatch
		{
			[HarmonyPrefix]
			public static bool Prefix(ref AsyncOperation? __result)
			{
				if (_inFastChartLoad)
				{
					__result = null;
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.ReloadAssets))]
		public static class ReloadAssetsArmPatch
		{
			[HarmonyPostfix]
			public static void Postfix(bool force, bool reloadDecorations)
			{
				if (IsActive && force && !reloadDecorations)
					_shouldFastLoadDecorations = true;
			}
		}

		[HarmonyPatch(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects))]
		public static class FastUpdateDecorationObjectsPatch
		{
			[HarmonyPriority(Priority.High)]
			[HarmonyPrefix]
			public static bool Prefix(scnGame __instance, bool reloadDecorations)
			{
				LoadingOptimizationPatches.DecorationLoad.CancelCurrent();
				if (!IsActive || ADOBase.isOfficialLevel || !reloadDecorations)
					return true;
				if (!_shouldFastLoadDecorations)
					return true;
				if (Main.Settings.optimizer.frameSpreadDecorationLoading)
				{
					// Respect the user's per-frame limit when both loaders are enabled.
					_shouldFastLoadDecorations = false;
					return true;
				}
				_shouldFastLoadDecorations = false;

				var decorations = __instance.decorations;
				if (decorations == null || decorations.Count == 0)
					return true;

				var activeDecos = new List<LevelEvent>(decorations.Count);
				for (int i = 0; i < decorations.Count; i++)
				{
					var dec = decorations[i];
					if (dec != null && dec.active)
						activeDecos.Add(dec);
				}
				if (activeDecos.Count < FastDecoThreshold)
					return true;

				string levelDir = Path.GetDirectoryName(__instance.levelPath) ?? string.Empty;
				var uniqueImages = new List<(string key, string path)>();
				var seen = new HashSet<string>(StringComparer.Ordinal);
				var existingSprites = __instance.imgHolder != null ? __instance.imgHolder.customSprites : null;

				for (int i = 0; i < activeDecos.Count; i++)
				{
					var dec = activeDecos[i];
					if ((dec.eventType == LevelEventType.AddDecoration || dec.eventType == LevelEventType.AddParticle)
						&& dec.data != null && dec.data.TryGetValue("decorationImage", out var imgObj) && imgObj is string img
						&& !string.IsNullOrEmpty(img)
						&& !img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)
						&& seen.Add(img)
						&& (existingSprites == null || !existingSprites.ContainsKey(img)))
					{
						uniqueImages.Add((img, NormalizePath(Path.Combine(levelDir, img))));
					}
				}

				var moveDecImages = new List<(string key, string path)>();
				var events = __instance.events;
				if (events != null)
				{
					for (int i = 0; i < events.Count; i++)
					{
						var ev = events[i];
						if (ev == null || ev.eventType != LevelEventType.MoveDecorations) continue;
						if (ev.data != null && ev.disabled != null
							&& (!ev.disabled.TryGetValue("decorationImage", out var isDis) || !isDis)
							&& ev.data.TryGetValue("decorationImage", out var imgObj) && imgObj is string img
							&& !string.IsNullOrEmpty(img)
							&& seen.Add(img)
							&& (existingSprites == null || !existingSprites.ContainsKey(img)))
						{
							var pair = (img, NormalizePath(Path.Combine(levelDir, img)));
							uniqueImages.Add(pair);
							moveDecImages.Add(pair);
						}
					}
				}

				int loadGen = ++_loadGeneration;
				_load = new LoadingOptimizationPatches.DecorationLoad(__instance, CancelForReload);
				_workCompleted = false;
				_inFastChartLoad = true;
				_isCoroutineRunning = true;
				_cancelled = false;
				_prefetchedHits = 0;
				_verifiedSpritesThisLoad.Clear();
				_prefetchedRawByPath.Clear();
				_pendingPrefetch.Clear();
				_consumedOrAbandoned.Clear();

				try
				{
					_prefetchCts = new CancellationTokenSource();
					StartPrefetchProducer(uniqueImages, _prefetchCts.Token);
					BlockScreenSpaceRaycasters();
					_work = FastLoadCoroutine(__instance, levelDir, activeDecos, moveDecImages, uniqueImages.Count, loadGen);
					__instance.StartCoroutine(RunLoad(_work, loadGen));
					return false;
				}
				catch (Exception ex)
				{
					CleanupLoadState(loadGen, resume: false);
					Main.Logger?.Error($"[FastLoad] Failed to start: {ex}");
					return true;
				}
			}

			private static IEnumerator RunLoad(IEnumerator work, int loadGen)
			{
				try
				{
					while (!IsLoadCancelled(loadGen) && work.MoveNext())
						yield return work.Current;
				}
				finally
				{
					CleanupLoadState(loadGen, resume: !IsLoadCancelled(loadGen) && _workCompleted);
				}
			}

			private static IEnumerator FastLoadCoroutine(
				scnGame instance,
				string levelDir,
				List<LevelEvent> activeDecos,
				List<(string key, string path)> moveDecImages,
				int uniqueImageCount,
				int loadGen)
			{
				var sw = Stopwatch.StartNew();
				int total = activeDecos.Count;
				float lastProgressTime = 0f;

				if (instance == null || instance.decManager == null)
					yield break;

				instance.decManager.ClearDecorations();
				VRAMNotificationUI.ShowPersistent(Localization.Get("LoadingDecorationsProgress", 0, total));
				Main.Logger?.Log($"[FastLoad] Starting fast load: {total} decorations, {uniqueImageCount} unique uncached images");

				int idx = 0;
				int waitingIdx = -1;
				float waitStartTime = 0f;
				while (idx < total && !IsLoadCancelled(loadGen))
				{
					if (instance == null || instance.decManager == null)
						yield break;

					float frameStart = Time.realtimeSinceStartup;
					int end = Math.Min(total, idx + MaxDecosPerFrame);
					while (idx < end && !IsLoadCancelled(loadGen))
					{
						var nextEv = activeDecos[idx];
						string? imgKey = null;
						bool hasImageEv = (nextEv.eventType == LevelEventType.AddDecoration || nextEv.eventType == LevelEventType.AddParticle)
							&& nextEv.data != null
							&& nextEv.data.TryGetValue("decorationImage", out var imgObj)
							&& imgObj is string s
							&& !string.IsNullOrEmpty(s)
							&& !s.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)
							&& (imgKey = s) != null;

						string? imgNormPath = hasImageEv ? NormalizePath(Path.Combine(levelDir, imgKey!)) : null;

						if (hasImageEv && IsImageWaitingForPrefetch(instance, levelDir, imgKey))
						{
							if (waitingIdx != idx)
							{
								waitingIdx = idx;
								waitStartTime = Time.realtimeSinceStartup;
							}
							if (Time.realtimeSinceStartup - waitStartTime < MaxPrefetchWaitSeconds)
								break;

							Main.Logger?.Warning($"[FastLoad] Prefetch wait timed out for '{imgKey}', loading synchronously");
							if (imgNormPath != null)
								_pendingPrefetch.TryRemove(imgNormPath, out _);
						}

						waitingIdx = -1;
						idx++;
						try
						{
							instance.decManager.CreateDecoration(nextEv, out _);
						}
						catch (Exception ex)
						{
							Main.Logger?.Error($"[FastLoad] Failed to create decoration: {ex}");
							throw;
						}
						finally
						{
							ReleaseUnusedPrefetch(imgNormPath);
						}
						if (Time.realtimeSinceStartup - frameStart > DecoTimeBudgetSeconds)
							break;
					}

					if (idx < total && !IsLoadCancelled(loadGen))
					{
						float now = Time.realtimeSinceStartup;
						if (now - lastProgressTime >= ProgressUpdateIntervalSeconds)
						{
							lastProgressTime = now;
							VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingDecorationsProgress", idx, total));
						}
						yield return null;
					}
				}

				long decoMs = sw.ElapsedMilliseconds;
				int mIdx = 0;
				int mTotal = moveDecImages.Count;
				waitingIdx = -1;
				waitStartTime = 0f;
				if (!IsLoadCancelled(loadGen) && instance != null && instance.imgHolder != null && mTotal > 0)
				{
					VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingMoveDecImagesProgress", 0, mTotal));
					lastProgressTime = Time.realtimeSinceStartup;
					while (mIdx < mTotal && !IsLoadCancelled(loadGen))
					{
						if (instance == null || instance.imgHolder == null)
							yield break;

						float frameStart = Time.realtimeSinceStartup;
						while (mIdx < mTotal && !IsLoadCancelled(loadGen))
						{
							var (key, path) = moveDecImages[mIdx];
							if (IsImageWaitingForPrefetch(instance, levelDir, key))
							{
								if (waitingIdx != mIdx)
								{
									waitingIdx = mIdx;
									waitStartTime = Time.realtimeSinceStartup;
								}
								if (Time.realtimeSinceStartup - waitStartTime < MaxPrefetchWaitSeconds)
									break;

								Main.Logger?.Warning($"[FastLoad] Prefetch wait timed out for '{key}', loading synchronously");
								_pendingPrefetch.TryRemove(path, out _);
							}

							waitingIdx = -1;
							mIdx++;
							try
							{
								instance.imgHolder.AddSprite(key, path, out _);
							}
							catch (Exception ex)
							{
								Main.Logger?.Error($"[FastLoad] Failed to load MoveDecoration image {key}: {ex.Message}");
								throw;
							}
							finally
							{
								ReleaseUnusedPrefetch(path);
							}
							if (Time.realtimeSinceStartup - frameStart > DecoTimeBudgetSeconds)
								break;
						}

						if (mIdx < mTotal && !IsLoadCancelled(loadGen))
						{
							float now = Time.realtimeSinceStartup;
							if (now - lastProgressTime >= ProgressUpdateIntervalSeconds)
							{
								lastProgressTime = now;
								VRAMNotificationUI.UpdateProgress(Localization.Get("LoadingMoveDecImagesProgress", mIdx, mTotal));
							}
							yield return null;
						}
					}
				}

				sw.Stop();
				bool wasCancelled = IsLoadCancelled(loadGen);
				_workCompleted = !wasCancelled && idx == total && mIdx == mTotal;
				Main.Logger?.Log($"[FastLoad] {(wasCancelled ? "Cancelled" : "Completed")} {idx}/{total} decos ({decoMs}ms) + {mIdx}/{mTotal} moveDecImages ({sw.ElapsedMilliseconds - decoMs}ms) | prefetchedHits={_prefetchedHits}/{uniqueImageCount} | total={sw.ElapsedMilliseconds} ms");
			}
		}

		[HarmonyPatch(typeof(scnGame), "OnDestroy")]
		public static class CancelOnDestroyPatch
		{
			[HarmonyPrefix]
			public static void Prefix(scnGame __instance)
			{
				if (ReferenceEquals(_load?.Game, __instance))
				{
					_loadGeneration++;
					_cancelled = true;
					CleanupLoadState(resume: false);
				}
			}
		}

		#endregion
	}
}
