using System;
using System.Collections.Generic;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace Iridium.Patches
{
	/// <summary>
	/// 极端情况优化补丁 - 针对大量并发事件（如14万事件，12万MoveTrack/MoveDecoration）
	/// Groups large effects without carrying requests into a later game update.
	/// </summary>
	public static class ExtremeOptimizationPatches
	{
		#region Configuration

		private const int BATCH_THRESHOLD = 50; // 触发批量处理的事件数量阈值

		#endregion

		#region Tween Batch Processing

		/// <summary>
		/// Drains requests on the current call, including any that are queued reentrantly.
		/// </summary>
		private static class TweenBatchQueue
		{
			private static readonly Queue<TweenRequest> _pendingTweens = new Queue<TweenRequest>();
			private static bool _isProcessing = false;

			public static void Enqueue(TweenRequest request)
			{
				_pendingTweens.Enqueue(request);
				if (!_isProcessing)
				{
					StartProcessing();
				}
			}

			public static void StartProcessing()
			{
				if (_isProcessing) return;
				_isProcessing = true;
				try
				{
					while (_pendingTweens.Count > 0)
						_pendingTweens.Dequeue().Execute();
				}
				finally
				{
					_pendingTweens.Clear();
					_isProcessing = false;
				}
			}

			public static void Clear()
			{
				_pendingTweens.Clear();
			}

			public static int PendingCount => _pendingTweens.Count;
		}

		/// <summary>
		/// Tween请求 - 封装Tween创建逻辑
		/// </summary>
		private abstract class TweenRequest
		{
			public abstract void Execute();
		}

		private class MoveFloorRequest : TweenRequest
		{
			private readonly Transform _transform;
			private readonly float _targetX;
			private readonly float _targetY;
			private readonly float _targetRotZ;
			private readonly float _targetScaleX;
			private readonly float _targetScaleY;
			private readonly float _duration;
			private readonly Ease _ease;
			private readonly bool _positionUsed;
			private readonly bool _rotationUsed;
			private readonly bool _scaleUsed;

			public MoveFloorRequest(Transform transform, float targetX, float targetY, float targetRotZ,
				float targetScaleX, float targetScaleY, float duration, Ease ease,
				bool positionUsed, bool rotationUsed, bool scaleUsed)
			{
				_transform = transform;
				_targetX = targetX;
				_targetY = targetY;
				_targetRotZ = targetRotZ;
				_targetScaleX = targetScaleX;
				_targetScaleY = targetScaleY;
				_duration = duration;
				_ease = ease;
				_positionUsed = positionUsed;
				_rotationUsed = rotationUsed;
				_scaleUsed = scaleUsed;
			}

			public override void Execute()
			{
				try
				{
					if (_positionUsed)
					{
						if (!Mathf.Approximately(_transform.position.x, _targetX))
							DOTween.To(() => _transform.position.x, x => _transform.position = new Vector3(x, _transform.position.y, _transform.position.z),
								_targetX, _duration).SetEase(_ease);
						if (!Mathf.Approximately(_transform.position.y, _targetY))
							DOTween.To(() => _transform.position.y, y => _transform.position = new Vector3(_transform.position.x, y, _transform.position.z),
								_targetY, _duration).SetEase(_ease);
					}

					if (_rotationUsed)
					{
						if (!Mathf.Approximately(_transform.eulerAngles.z, _targetRotZ))
							_transform.DORotate(new Vector3(0, 0, _targetRotZ), _duration).SetEase(_ease);
					}

					if (_scaleUsed)
					{
						if (!Mathf.Approximately(_transform.localScale.x, _targetScaleX))
							_transform.DOScaleX(_targetScaleX, _duration).SetEase(_ease);
						if (!Mathf.Approximately(_transform.localScale.y, _targetScaleY))
							_transform.DOScaleY(_targetScaleY, _duration).SetEase(_ease);
					}
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[ExtremeOpt] MoveFloorRequest failed: {e}");
				}
			}
		}

		#endregion

		#region MoveTrack Extreme Optimization

		/// <summary>
		/// 极端优化版的MoveFloor - 检测到大量事件时批量处理
		/// </summary>
		[HarmonyPatch(typeof(ffxMoveFloorPlus), nameof(ffxMoveFloorPlus.StartEffect))]
		public static class ExtremeMoveFloorPatch
		{
			public static bool Prefix(ffxMoveFloorPlus __instance)
			{
				if (!Main.Settings.optimizer.enableOptimizer ||
					!Main.Settings.optimizer.optimizeMoveTrack)
					return true;

                bool dispatched = false;
                try
				{
					__instance.AdjustDurationForHardbake();

					int startIdx = __instance.start;
					int endIdx = __instance.end;
					if (endIdx < startIdx)
					{
						int temp = startIdx;
						startIdx = endIdx;
						endIdx = temp;
					}

					int floorCount = endIdx - startIdx + 1;

					// 检测是否是极端情况（大量并发事件）
					bool isExtremeCase = floorCount > BATCH_THRESHOLD;

					Vector3 posOffset = new Vector3(__instance.targetPos.x, __instance.targetPos.y, 0f);
					float rotZ = __instance.targetRot;
					Vector3 scaleTarget = new Vector3(__instance.targetScaleV2.x, __instance.targetScaleV2.y, 1f);

					var floors = ADOBase.lm.listFloors;
					int count = floors.Count;
					int step = 1 + __instance.gapLength;

					if (isExtremeCase)
					{
						// 同次调用内处理，避免重试后残留请求
                        dispatched = true;
						ProcessExtremeMoveFloor(__instance, floors, startIdx, endIdx, step, count,
							posOffset, rotZ, scaleTarget);
						return false;
					}
					else
					{
						// 普通情况：立即处理（使用现有的优化）
						return true;
					}
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[ExtremeOpt] MoveFloor failed: {e}");
                    // Once any custom tween may have been created, do not run the
                    // original effect as well.
                    return !dispatched;
				}
			}

			private static void ProcessExtremeMoveFloor(ffxMoveFloorPlus instance, List<scrFloor> floors,
				int startIdx, int endIdx, int step, int count,
				Vector3 posOffset, float rotZ, Vector3 scaleTarget)
			{
				int processed = 0;

				for (int i = startIdx; i <= endIdx && i < count; i += step)
				{
					scrFloor target = floors[i];
					Transform targetTransform = target.transform;

					Vector3 targetPos = target.startPos + posOffset;
					float finalRotZ = (target.startRot + new Vector3(0, 0, rotZ)).z;

					// 创建Tween请求
					var request = new MoveFloorRequest(
						targetTransform,
						instance.positionUsed ? targetPos.x : targetTransform.position.x,
						instance.positionUsed ? targetPos.y : targetTransform.position.y,
						instance.rotationUsed ? finalRotZ : targetTransform.eulerAngles.z,
						instance.scaleUsed ? scaleTarget.x : targetTransform.localScale.x,
						instance.scaleUsed ? scaleTarget.y : targetTransform.localScale.y,
						instance.duration,
						instance.ease,
						instance.positionUsed,
						instance.rotationUsed,
						instance.scaleUsed
					);

					TweenBatchQueue.Enqueue(request);

					processed++;
				}

				Main.Logger?.Log($"[ExtremeOpt] Processed {processed} MoveFloor events in batches");
			}
		}

		#endregion

		#region MoveDecoration Extreme Optimization

		/// <summary>
		/// 极端优化版的MoveDecoration - 检测到大量事件时批量处理
		/// </summary>
		[HarmonyPatch(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.StartEffect))]
		public static class ExtremeMoveDecorPatch
		{
			public static bool Prefix(ffxMoveDecorationsPlus __instance)
			{
				if (!Main.Settings.optimizer.enableOptimizer ||
					!Main.Settings.optimizer.optimizeMoveDecorations)
					return true;

                bool dispatched = false;
                try
				{
					__instance.AdjustDurationForHardbake();

					// 计算受影响的装饰物数量
					int decorCount = 0;
					if (__instance.targetTags != null)
					{
						foreach (string tag in __instance.targetTags)
						{
							if (__instance.decManager != null &&
							    __instance.decManager.taggedDecorations != null &&
							    __instance.decManager.taggedDecorations.ContainsKey(tag))
							{
								decorCount += __instance.decManager.taggedDecorations[tag].Count;
							}
						}
					}

					// 检测是否是极端情况（大量装饰物）
					bool isExtremeCase = decorCount > BATCH_THRESHOLD;

					if (isExtremeCase)
					{
						// 同次调用内处理，避免重试后残留请求
                        dispatched = true;
						ProcessExtremeMoveDecor(__instance);
						return false;
					}
					else
					{
						// 普通情况：立即处理
						return true;
					}
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[ExtremeOpt] MoveDecor failed: {e}");
                    return !dispatched;
				}
			}

			private static void ProcessExtremeMoveDecor(ffxMoveDecorationsPlus instance)
					{
						var decorManager = scnGame.suitableDecManager;
						if (decorManager == null) return;
			
						Vector3 targetPos = instance.targetPos;
						float duration = instance.duration;
						Ease ease = instance.ease;
			
						// 收集所有受影响的装饰物
						List<scrDecoration> allDecors = new List<scrDecoration>();
						foreach (string tag in instance.targetTags)
						{
							if (decorManager.taggedDecorations.TryGetValue(tag, out var taggedList))
							{
								foreach (var decor in taggedList)
								{
									if (!allDecors.Contains(decor))
									{
										allDecors.Add(decor);
									}
								}
							}
						}
			
						int processed = 0;
			
						foreach (var decor in allDecors)
						{
							if (decor == null || decor.transform == null) continue;
			
							DecorationResetPatch.MarkTouched(decor);
							EnqueueMoveDecorTween(decor.transform, targetPos, duration, ease);
			
							processed++;
						}
			
						Main.Logger?.Log($"[ExtremeOpt] Processed {processed} MoveDecor events in batches");
					}
			private static void EnqueueMoveDecorTween(Transform transform, Vector3 targetPos, float duration, Ease ease)
			{
				TweenBatchQueue.Enqueue(new MoveDecorRequest(transform, targetPos, duration, ease));
			}
		}

		private class MoveDecorRequest : TweenRequest
		{
			private readonly Transform _transform;
			private readonly Vector3 _targetPos;
			private readonly float _duration;
			private readonly Ease _ease;

			public MoveDecorRequest(Transform transform, Vector3 targetPos, float duration, Ease ease)
			{
				_transform = transform;
				_targetPos = targetPos;
				_duration = duration;
				_ease = ease;
			}

			public override void Execute()
			{
				try
				{
					if (_transform == null) return;

					_transform.DOMove(_targetPos, _duration).SetEase(_ease);
				}
				catch (Exception e)
				{
					Main.Logger?.Error($"[ExtremeOpt] MoveDecorRequest failed: {e}");
				}
			}
		}

		#endregion

		#region Update Hook - 持续处理待处理的Tween

		/// <summary>
		/// 每帧处理待处理的Tween
		/// </summary>
		[HarmonyPatch(typeof(scnGame), "Update")]
		public static class ProcessPendingTweensPatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				if (!Main.Settings.optimizer.enableOptimizer) return;

				// 持续处理待处理的Tween
				if (TweenBatchQueue.PendingCount > 0)
				{
					TweenBatchQueue.StartProcessing();
				}
			}
		}

		#endregion

		#region Cleanup

		/// <summary>
		/// 清理批处理队列
		/// </summary>
		[HarmonyPatch(typeof(scnGame), "OnDestroy")]
		public static class CleanupBatchQueuePatch
		{
			[HarmonyPostfix]
			public static void Postfix()
			{
				TweenBatchQueue.Clear();
				Main.Logger?.Log("[ExtremeOpt] Cleared batch queue");
			}
		}

		#endregion
	}
}
