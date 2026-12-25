using System.Collections.Generic;
using UnityEngine;
using static Iridium.UI.IridiumLayout;
using Iridium.Patches;

namespace Iridium.UI
{
    public class VRAMNotificationUI : MonoBehaviour
    {
        private static VRAMNotificationUI? _instance;
        private string _message = "";
        private float _timer = 0f;
        private bool _isPersistent = false;
        private string? _pendingToast = null;
        private const float FadeDuration = 0.5f;
        private const float DisplayDuration = 2.5f;
        private SizesGroup.Holder _sizesHolder = new();

        public static void Show(string message)
        {
            EnsureInstance();
            if (_instance!._isPersistent)
            {
                _instance._pendingToast = message;
                return;
            }
            _instance._message = message;
            _instance._isPersistent = false;
            _instance._timer = FadeDuration + DisplayDuration + FadeDuration;
        }

        public static void ShowPersistent(string message)
        {
            EnsureInstance();
            _instance!._pendingToast = null;
            _instance._message = message;
            _instance._isPersistent = true;
            _instance._timer = float.MaxValue;
        }

        public static void UpdateProgress(string message)
        {
            if (_instance == null) return;
            _instance._message = message;
            _instance._isPersistent = true;
            _instance._timer = float.MaxValue;
        }

        public static void Complete()
        {
            if (_instance == null) return;
            _instance._isPersistent = false;
            if (!string.IsNullOrEmpty(_instance._pendingToast))
            {
                string toast = _instance._pendingToast!;
                _instance._pendingToast = null;
                Show(toast);
                return;
            }
            _instance._timer = FadeDuration + DisplayDuration + FadeDuration;
        }

        private static void EnsureInstance()
        {
            if (_instance == null)
            {
                var go = new GameObject("Iridium_VRAMNotification");
                _instance = go.AddComponent<VRAMNotificationUI>();
                DontDestroyOnLoad(go);
            }
        }

        private void OnGUI()
        {
            if (_timer <= 0f) return;

            EnsureTexturesAlive();

            float alpha = 1f;
            if (!_isPersistent)
            {
                if (_timer > DisplayDuration + FadeDuration)
                    alpha = (FadeDuration + DisplayDuration + FadeDuration - _timer) / FadeDuration;
                else if (_timer < FadeDuration)
                    alpha = _timer / FadeDuration;
            }

            GUI.color = new Color(1f, 1f, 1f, alpha);

            var sizes = _sizesHolder.Begin();

            var elements = new List<Element>
            {
                Icon(_isPersistent ? IconStyle.Information : IconStyle.Success),
                Text(_message, TextStyle.Normal, WidthMax)
            };

            if (_isPersistent && (LoadingOptimizationPatches.FrameSpreadDecorationLoadingPatch.IsLoading
                || Iridium.Patches.Optimizer.FastChartLoadingPatch.IsLoading))
            {
                elements.Add(Icon(IconStyle.Stop, () =>
                {
                    LoadingOptimizationPatches.FrameSpreadDecorationLoadingPatch.Cancel();
                    Iridium.Patches.Optimizer.FastChartLoadingPatch.Cancel();
                }, MinWidth(24)));
            }

            IridiumLayout.Render(
                Area(new Rect(20, 20, 420, 50),
                    HBox(ContainerStyle.Background, sizes, WidthMax, elements.ToArray())
                )
            );

            GUI.color = Color.white;
        }

        private void Update()
        {
            if (_timer > 0f && !_isPersistent) _timer -= Time.deltaTime;
        }
    }
}
