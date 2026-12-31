using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Iridium.UI
{
    /// <summary>
    /// UGUI settings window (dimmer, title bar, drag/resize, content slot) hosting
    /// <see cref="Iris.Iml.IrisGoRenderer"/>.
    /// Mirrored in v2 as an IMGUI window: the loader assemblies are built against v2 but
    /// ship with every game version, so the loaded Iridium assembly decides the flavour.
    /// </summary>
    public static class PanelShell
    {
        private const float TitleBarHeight = 28f;
        private const float CloseButtonSize = 28f;
        private const float Margin = 20f;
        // Theme tokens come from the shared UGUI toolkit (UI/Layout.cs) so the window
        // chrome and the settings tree stay on the same palette.
        private static Color BackdropColor => Layout.Backdrop;
        private static Color PanelColor => Layout.Window;
        private static Color TitleColor => Layout.TextTitle;
        private static Color CloseColor => Layout.TextNormal;
        private static Color CloseHover => Layout.Accent;

        private static GameObject? _root;
        private static RectTransform? _panel;
        private static CanvasGroup? _panelCanvasGroup;
        private static RectTransform? _content;
        private static Text? _titleLabel;
        private static bool _visible;
        private static bool _contentAttached;
        private static bool _geometryRestored;
        private static bool _interacting;
        private static bool _warnedMissingSettings;

        public static bool IsVisible => _visible;

        /// <summary>RectTransform the settings tree parents itself to. Null until shown.</summary>
        public static RectTransform? Content => _content;

        /// <summary>Called once when the mod is enabled / the panel is created.</summary>
        public static void Show()
        {
            var settings = Main.Settings;
            if (settings == null) return;
            // "umm" mode has no standalone panel: its settings live in UMM's own page.
            if (settings.EffectiveUiImplementation == Settings.UiImplementationUmm) return;
            EnsureShell();
            SetVisible(true);
        }

        public static void SetVisible(bool visible)
        {
            if (visible)
            {
                var settings = Main.Settings;
                if (settings != null)
                {
                    if (settings.EffectiveUiImplementation == Settings.UiImplementationUmm) return;
                    // The implementation is latched when a surface opens, so changing the
                    // setting never tears down the UI the user is currently looking at.
                    settings.LatchUiImplementation();
                }
            }

            EnsureShell();
            if (_root == null) return; // Settings not ready yet; nothing to toggle.
            if (_visible == visible) return;
            _visible = visible;
            _root.SetActive(visible);
            if (visible)
            {
                if (_panel != null && _panelCanvasGroup != null)
                    PanelOpenTransition.Play(_panel, _panelCanvasGroup);
            }
            else
            {
                // Persist what the user changed before the panel went away: the IMGUI
                // path used to flush every frame, UGUI has no such frame.
                SaveGeometry();
            }
        }

        public static void Toggle()
        {
            if (_visible) SetVisible(false);
            else Show();
        }

        /// <summary>
        /// Per-frame host hook (wired from every loader's update). Owns the panel hotkey
        /// and keeps the settings tree in sync with the data context.
        /// </summary>
        public static void Tick(float dt)
        {
            // Stay lazy: nothing is built until the panel is actually opened.
            // While the user records a new hotkey in the settings UI, don't act on it —
            // otherwise binding e.g. Ctrl+F9 would immediately close the panel.
            bool capturing = Main.Settings != null && Main.Settings.IsCapturingHotkey;
            var hotkey = Main.Settings?.panelToggleHotkey;
            if (!capturing && !string.IsNullOrEmpty(hotkey) && CheckHotkey(hotkey!))
            {
                // In "umm" mode the hotkey may only close an already open panel; it never
                // opens one (the settings live in UMM's page).
                var settings = Main.Settings;
                bool ummMode = settings != null && settings.EffectiveUiImplementation == Settings.UiImplementationUmm;
                if (_visible) SetVisible(false);
                else if (!ummMode) Show();
            }

            if (_visible && _root != null)
            {
                var scaler = _root.GetComponent<CanvasScaler>();
                float wantScale = Mathf.Clamp(Iris.Iml.Md3Theme.UiScale, 0.75f, 1.5f);
                if (scaler != null && Mathf.Abs(scaler.scaleFactor - wantScale) > 0.01f)
                    scaler.scaleFactor = wantScale;
                if (_panel != null)
                {
                    var pImg = _panel.GetComponent<Image>();
                    if (pImg != null)
                    {
                        pImg.color = Iris.Iml.Md3Theme.Current.Surface;
                        if (pImg.sprite == null || pImg.sprite.texture == null)
                            pImg.sprite = Iris.Iml.IrisGoRenderer.RoundedSprite(20);
                    }
                }
                var bdTr = _root.transform.Find("Backdrop");
                if (bdTr != null)
                {
                    var bdImg = bdTr.GetComponent<Image>();
                    if (bdImg != null) bdImg.color = Iris.Iml.Md3Theme.Current.Scrim;
                }
                if (_titleLabel != null)
                    _titleLabel.color = Iris.Iml.Md3Theme.Current.OnSurface;
                LayoutPanel();
            }
        }

        /// <summary>
        /// IMGUI frame hook. The settings tree itself is UGUI, but managers that draw their
        /// own settings page (UMM, MiniModLoader) get the explanation text here; the other
        /// loaders call this every OnGUI frame and must stay silent.
        /// </summary>
        public static void RenderGui(Action imGuiContent, bool hostIsImGuiPage)
        {
            if (hostIsImGuiPage) imGuiContent?.Invoke();
        }

        public static void Dispose()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _panel = null;
            _panelCanvasGroup = null;
            _content = null;
            _titleLabel = null;
            _visible = false;
            _contentAttached = false;
            _geometryRestored = false;
        }

        // ---- construction ----

        private static void EnsureShell()
        {
            if (_root != null) return;
            if (Main.Settings == null)
            {
                if (!_warnedMissingSettings)
                {
                    _warnedMissingSettings = true;
                    Main.Logger?.Warning("[PanelShell] Settings not initialized, panel disabled");
                }
                return;
            }

            _root = new GameObject("IridiumPanel", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(_root);

            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32760;
            canvas.pixelPerfect = true;
            var scaler = _root.AddComponent<CanvasScaler>();
            // ConstantPixelSize + pixelPerfect eliminates non-integer bitmap downscaling blur
            // (previously ScaleWithScreenSize 1920x1080 blurred text & 1px borders on 1440x900).
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = Mathf.Clamp(Main.Settings?.appearance?.uiScale ?? 1.0f, 0.75f, 1.5f);
            _root.AddComponent<GraphicRaycaster>();
            EnsureEventSystem();

            // Dimmer: swallows clicks so the panel behaves like a modal.
            var backdrop = new GameObject("Backdrop", typeof(RectTransform));
            var backdropImg = backdrop.AddComponent<Image>();
            backdropImg.color = BackdropColor;
            Stretch(backdrop.GetComponent<RectTransform>());
            backdrop.transform.SetParent(_root.transform, false);
            var blocker = backdrop.AddComponent<PanelDragRelay>();
            blocker.DragTarget = null; // click-only (dismiss)

            // Window
            _panel = new GameObject("Window", typeof(RectTransform)).GetComponent<RectTransform>();
            _panel.SetParent(_root.transform, false);
            var panelImg = _panel.gameObject.AddComponent<Image>();
            panelImg.color = Iris.Iml.Md3Theme.Current.Surface;
            panelImg.sprite = Iris.Iml.IrisGoRenderer.RoundedSprite(20);
            panelImg.type = Image.Type.Sliced;
            _panelCanvasGroup = _panel.gameObject.AddComponent<CanvasGroup>();

            // Minimal top drag strip (no duplicate title — Navigation Rail owns "Iridium" + version)
            var titleBar = new GameObject("TitleBar", typeof(RectTransform));
            var titleRect = titleBar.GetComponent<RectTransform>();
            titleRect.anchorMin = new Vector2(0f, 1f);
            titleRect.anchorMax = new Vector2(1f, 1f);
            titleRect.pivot = new Vector2(0.5f, 1f);
            titleRect.offsetMin = new Vector2(0f, -TitleBarHeight);
            titleRect.offsetMax = Vector2.zero;
            var titleHit = titleBar.AddComponent<Image>();
            titleHit.color = new Color(1f, 1f, 1f, 0.001f);
            titleHit.raycastTarget = true;
            titleHit.useGUILayout = false;
            titleBar.transform.SetParent(_panel, false);

            var drag = titleBar.AddComponent<PanelDragRelay>();
            drag.DragTarget = _panel;

            var closeGo = new GameObject("CloseButton", typeof(RectTransform));
            var closeImg = closeGo.AddComponent<Image>();
            closeImg.sprite = Iris.Iml.IrisGoRenderer.RoundedSprite(14);
            closeImg.type = Image.Type.Sliced;
            closeImg.color = Color.clear;
            var closeBtn = closeGo.AddComponent<Button>();
            closeBtn.targetGraphic = closeImg;
            var onSurf = Iris.Iml.Md3Theme.Current.OnSurface;
            var closeColors = closeBtn.colors;
            closeColors.normalColor = Color.clear;
            closeColors.highlightedColor = new Color(onSurf.r, onSurf.g, onSurf.b, 0.10f);
            closeColors.pressedColor = new Color(onSurf.r, onSurf.g, onSurf.b, 0.16f);
            closeBtn.colors = closeColors;
            closeBtn.onClick.AddListener(() => SetVisible(false));
            var closeRect = closeGo.GetComponent<RectTransform>();
            closeRect.anchorMin = new Vector2(1f, 1f);
            closeRect.anchorMax = new Vector2(1f, 1f);
            closeRect.pivot = new Vector2(1f, 1f);
            closeRect.sizeDelta = new Vector2(CloseButtonSize, CloseButtonSize);
            closeRect.anchoredPosition = new Vector2(-10f, -6f);
            closeGo.transform.SetParent(titleBar.transform, false);

            var closeLabel = new GameObject("Label", typeof(RectTransform)).AddComponent<Text>();
            closeLabel.text = "\u00d7";
            closeLabel.font = Layout.FontFor(closeLabel.text);
            closeLabel.fontSize = 22;
            closeLabel.color = Iris.Iml.Md3Theme.Current.OnSurfaceVariant;
            closeLabel.alignment = TextAnchor.MiddleCenter;
            closeLabel.raycastTarget = false;
            Stretch(closeLabel.rectTransform);
            closeLabel.transform.SetParent(closeGo.transform, false);

            // Content area hosting the settings tree. The IML brings its own <ScrollView>
            // for the long option list, so the panel body itself does not scroll: one
            // scroll authority only (nested ScrollRects steal each other's wheel input
            // and make content height impossible to reason about).
            var contentGo = new GameObject("Content", typeof(RectTransform));
            var contentLayout = contentGo.AddComponent<VerticalLayoutGroup>();
            contentLayout.childControlWidth = true;
            contentLayout.childControlHeight = true;
            // "control" = use the child's preferred size; "forceExpand" = stretch it to
            // fill. Width must be forced (full-width rows), height must not (rows hug).
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = true;
            contentLayout.childAlignment = TextAnchor.UpperLeft;
            contentLayout.padding = new RectOffset(0, 0, 0, 0);
            _content = contentGo.GetComponent<RectTransform>();
            _content.anchorMin = Vector2.zero;
            _content.anchorMax = Vector2.one;
            _content.pivot = new Vector2(0.5f, 1f);
            _content.offsetMin = new Vector2(0f, 0f);
            _content.offsetMax = new Vector2(0f, -TitleBarHeight);
            contentGo.transform.SetParent(_panel, false);

            // Resize handles (Windows-style): every edge and corner drags independently.
            // They live on the panel so they follow it, and corners are added last so they
            // win the raycast over the (overlapping) edge strips.
            const float edgeThickness = 7f;
            const float cornerSize = 14f;

            AddResizeHandle(_panel, "ResizeLeft",
                new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f),
                new Vector2(edgeThickness, 0f), Vector2.zero, ResizeEdge.Left);
            AddResizeHandle(_panel, "ResizeRight",
                new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f),
                new Vector2(edgeThickness, 0f), Vector2.zero, ResizeEdge.Right);
            AddResizeHandle(_panel, "ResizeTop",
                new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0f, edgeThickness), Vector2.zero, ResizeEdge.Top);
            AddResizeHandle(_panel, "ResizeBottom",
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0.5f, 0f),
                new Vector2(0f, edgeThickness), Vector2.zero, ResizeEdge.Bottom);

            AddResizeHandle(_panel, "ResizeTopLeft",
                new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(cornerSize, cornerSize), Vector2.zero, ResizeEdge.TopLeft);
            AddResizeHandle(_panel, "ResizeTopRight",
                new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(1f, 1f),
                new Vector2(cornerSize, cornerSize), Vector2.zero, ResizeEdge.TopRight);
            AddResizeHandle(_panel, "ResizeBottomLeft",
                new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f),
                new Vector2(cornerSize, cornerSize), Vector2.zero, ResizeEdge.BottomLeft);
            AddResizeHandle(_panel, "ResizeBottomRight",
                new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(1f, 0f),
                new Vector2(cornerSize, cornerSize), Vector2.zero, ResizeEdge.BottomRight);

            _root.SetActive(_visible);
            LayoutPanel();
        }

        private static void EnsureEventSystem()
        {
            // UGUI needs exactly one EventSystem to route pointer events. The game may
            // already provide one (or a legacy input module); only create ours if not.
            if (UnityEngine.Object.FindObjectOfType<EventSystem>() != null) return;
            var esGo = new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            UnityEngine.Object.DontDestroyOnLoad(esGo);
        }

        private static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        /// <summary>
        /// Restores the window geometry once, then leaves position/size to the user.
        /// </summary>
        private static void LayoutPanel()
        {
            if (_panel == null) return;

            if (!_geometryRestored)
            {
                _geometryRestored = true;
                RestoreGeometry();
            }

            // Never re-position the window while the user is dragging it: a per-frame
            // clamp would pull it away from the cursor.
            if (!_interacting) ClampPanel();

            AttachSettingsContent();

            // Reflow live: the content must follow the window edge while dragging.
            // (The list height is only touched when it really changes, see below.)
            FitSettingsScrollView();
        }

        private static void ClampPanel()
        {
            if (_panel == null) return;
            _panel.sizeDelta = new Vector2(
                Mathf.Max(_panel.sizeDelta.x, MinWidth),
                Mathf.Max(_panel.sizeDelta.y, MinHeight));
            _panel.anchoredPosition = ClampKeepVisible(_panel.anchoredPosition, _panel.sizeDelta);
        }

        /// <summary>
        /// Stretch the IML's own list <see cref="ScrollRect"/> to whatever vertical space
        /// is left in the window, so the list grows with the window (and with resizing)
        /// instead of sitting at the IML's fixed height.
        /// </summary>
        private static void FitSettingsScrollView()
        {
            if (_content == null || _panel == null) return;
            var scroll = _content.GetComponentInChildren<ScrollRect>(true);
            if (scroll == null) return;
            var le = scroll.GetComponent<LayoutElement>();
            if (le == null) return;

            // Minimal chrome overhead: top drag strip (28px) + pill search bar + outer padding.
            float chrome = 78f;
            float wanted = Mathf.Max(_panel.rect.height - TitleBarHeight - chrome, 240f);
            if (Mathf.Abs(le.preferredHeight - wanted) < 0.5f) return;
            le.preferredHeight = wanted;
            le.minHeight = wanted;
        }

        /// <summary>Hand the settings renderer the scroll view's content slot (once).</summary>
        private static void AttachSettingsContent()
        {
            if (_contentAttached || _content == null || Main.Settings == null) return;
            if (!Main.Settings.AttachUi(_content)) return;
            _contentAttached = true;
        }

        private static bool CheckHotkey(string hotkey)
        {
            if (string.IsNullOrEmpty(hotkey)) return false;

            var parts = hotkey.Split('+');
            KeyCode? targetKey = null;
            bool needCtrl = false, needAlt = false, needShift = false;

            foreach (var part in parts)
            {
                var p = part.Trim();
                if (string.IsNullOrEmpty(p)) continue;

                switch (p.ToLowerInvariant())
                {
                    case "ctrl": needCtrl = true; break;
                    case "alt": needAlt = true; break;
                    case "shift": needShift = true; break;
                    default:
                        if (Enum.TryParse<KeyCode>(p, ignoreCase: true, out var kc)) targetKey = kc;
                        break;
                }
            }

            if (targetKey == null) return false;

            if (needCtrl && !(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))) return false;
            if (needAlt && !(Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt))) return false;
            if (needShift && !(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))) return false;

            return Input.GetKeyDown(targetKey.Value);
        }

        private static void AddResizeHandle(
            RectTransform panel, string name,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot,
            Vector2 size, Vector2 position, ResizeEdge edge)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var img = go.AddComponent<Image>();
            img.color = new Color(1f, 1f, 1f, 0.002f); // invisible but raycastable
            img.raycastTarget = true;
            img.useGUILayout = false;

            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.pivot = pivot;
            rect.sizeDelta = size;
            rect.anchoredPosition = position;

            go.AddComponent<PanelResizeRelay>().Init(panel, edge);
            go.transform.SetParent(panel, false);
        }

        private enum ResizeEdge { Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

        /// <summary>
        /// Windows-style edge/corner resizing: the opposite edge stays put, the result is
        /// clamped to the minimum size and to the canvas bounds.
        /// </summary>
        private class PanelResizeRelay : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler
        {
            private RectTransform _target;
            private ResizeEdge _edge;
            private Vector2 _pressScreen;
            private Vector2 _pressSize;
            private Vector2 _pressPosition;

            public void Init(RectTransform target, ResizeEdge edge)
            {
                _target = target;
                _edge = edge;
            }

            public void OnPointerDown(PointerEventData eventData)
            {
                if (_target == null) return;
                _pressed = true;
                _interacting = true;
                _pressScreen = ScreenToCanvas(eventData);
                _pressSize = _target.sizeDelta;
                _pressPosition = _target.anchoredPosition;
            }

            public void OnDrag(PointerEventData eventData)
            {
                if (_target == null) return;

                var delta = ScreenToCanvas(eventData) - _pressScreen;
                float width = _pressSize.x;
                float height = _pressSize.y;
                float x = _pressPosition.x;
                float y = _pressPosition.y;

                bool left = _edge is ResizeEdge.Left or ResizeEdge.TopLeft or ResizeEdge.BottomLeft;
                bool right = _edge is ResizeEdge.Right or ResizeEdge.TopRight or ResizeEdge.BottomRight;
                bool top = _edge is ResizeEdge.Top or ResizeEdge.TopLeft or ResizeEdge.TopRight;
                bool bottom = _edge is ResizeEdge.Bottom or ResizeEdge.BottomLeft or ResizeEdge.BottomRight;

                if (left)
                {
                    float applied = Mathf.Min(delta.x, width - MinWidth); // stop at minimum width
                    width -= applied;
                    x += applied / 2f;
                }
                else if (right)
                {
                    width = Mathf.Max(width + delta.x, MinWidth);
                }

                if (top)
                {
                    height = Mathf.Max(height + delta.y, MinHeight);
                }
                else if (bottom)
                {
                    float applied = Mathf.Max(delta.y, MinHeight - height);
                    height -= applied;
                    y += applied / 2f;
                }

                // The grabbed edge tracks the cursor exactly: no clamping of the opposite
                // edge, so the window may extend past the screen like a real Windows
                // window (it used to be pushed back and felt laggy).
                _target.sizeDelta = new Vector2(width, height);
                _target.anchoredPosition = new Vector2(x, y);
            }

            public void OnPointerUp(PointerEventData eventData)
            {
                _pressed = false;
                _interacting = false;
                if (_target != null) _target.anchoredPosition = ClampKeepVisible(_target.anchoredPosition, _target.sizeDelta);
                SaveGeometry();
            }

            private bool _pressed;

            /// <summary>Screen point → canvas-local point, i.e. the same space as anchoredPosition.</summary>
            private Vector2 ScreenToCanvas(PointerEventData eventData)
            {
                var canvas = GetComponentInParent<Canvas>();
                if (canvas != null && canvas.rootCanvas != null)
                {
                    var canvasRect = canvas.rootCanvas.transform as RectTransform;
                    if (canvasRect != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(
                            canvasRect, eventData.position, eventData.pressEventCamera, out var local))
                    {
                        return local;
                    }
                }
                return eventData.position;
            }
        }

        private const float MinWidth = 680f;
        private const float MinHeight = 440f;

        /// <summary>
        /// Default (never-saved) window size in canvas units. The settings content
        /// (search row + tab bar + list + title bar) is designed around ~1280×840, so the
        /// fallback geometry takes min(screen share, this design size): small screens keep
        /// the percentage fit, while on large screens (e.g. 4K fullscreen, where the canvas
        /// is exactly 1920×1080) the window no longer stretches to 92%×90% of the monitor —
        /// the root cause of the "first open fills the whole 4K screen" report.
        /// </summary>
        private const float DefaultWidth = 958f;
        private const float DefaultHeight = 701f;
        private const float DefaultAspect = DefaultWidth / DefaultHeight;

        /// <summary>
        /// Keeps the window usable: at least <see cref="KeepVisible"/> canvas units of it
        /// stay on screen. Unlike a hard clamp this lets the window overhang the edges
        /// (Windows behaviour) so dragging the chrome does not fight the cursor.
        /// </summary>
        private static Vector2 ClampKeepVisible(Vector2 position, Vector2 size)
        {
            float canvasW = 1920f, canvasH = 1080f;
            if (_root != null && _root.transform is RectTransform canvasRect
                && canvasRect.rect.width > 1f && canvasRect.rect.height > 1f)
            {
                canvasW = canvasRect.rect.width;
                canvasH = canvasRect.rect.height;
            }

            const float KeepVisible = 120f;
            float limitX = Mathf.Max(0f, (canvasW + size.x) / 2f - KeepVisible);
            float limitY = Mathf.Max(0f, (canvasH + size.y) / 2f - KeepVisible);
            return new Vector2(
                Mathf.Clamp(position.x, -limitX, limitX),
                Mathf.Clamp(position.y, -limitY, limitY));
        }

        /// <summary>Restore-time clamp: keep a freshly restored window fully on screen.</summary>
        private static Vector2 ClampIntoCanvas(Vector2 position, Vector2 size)
        {
            float canvasW = 1920f, canvasH = 1080f;
            if (_root != null && _root.transform is RectTransform canvasRect
                && canvasRect.rect.width > 1f && canvasRect.rect.height > 1f)
            {
                canvasW = canvasRect.rect.width;
                canvasH = canvasRect.rect.height;
            }

            float limitX = Mathf.Max(0f, (canvasW - size.x) / 2f);
            float limitY = Mathf.Max(0f, (canvasH - size.y) / 2f);
            return new Vector2(
                Mathf.Clamp(position.x, -limitX, limitX),
                Mathf.Clamp(position.y, -limitY, limitY));
        }

        // ---- geometry persistence ----

        private static void SaveGeometry()
        {
            if (_panel == null || Main.Settings == null) return;
            Main.Settings.SetWindowRect(
                _panel.anchoredPosition.x, _panel.anchoredPosition.y,
                _panel.sizeDelta.x, _panel.sizeDelta.y);
            Main.Settings.Save();
        }

        /// <summary>Restore the saved window position/size, or use the default layout.</summary>
        private static void RestoreGeometry()
        {
            if (_panel == null) return;

            float canvasW = 1920f, canvasH = 1080f;
            if (_root != null && _root.transform is RectTransform canvasRect
                && canvasRect.rect.width > 1f && canvasRect.rect.height > 1f)
            {
                canvasW = canvasRect.rect.width;
                canvasH = canvasRect.rect.height;
            }

            _panel.anchorMin = new Vector2(0.5f, 0.5f);
            _panel.anchorMax = new Vector2(0.5f, 0.5f);
            _panel.pivot = new Vector2(0.5f, 0.5f);

            float x = 0f, y = 0f;
            // Proportional default size matching 958x701 at 1440x900 (~78% height, 1.367 aspect),
            // automatically scaling up or down on larger/smaller displays.
            float h = Mathf.Clamp(canvasH * 0.78f, Mathf.Min(MinHeight, canvasH), canvasH * 0.92f);
            float w = h * DefaultAspect;
            if (w > canvasW * 0.92f)
            {
                w = canvasW * 0.92f;
                h = w / DefaultAspect;
            }
            w = Mathf.Clamp(w, Mathf.Min(MinWidth, canvasW), canvasW);
            h = Mathf.Clamp(h, Mathf.Min(MinHeight, canvasH), canvasH);

            if (Main.Settings != null && Main.Settings.HasWindowRect)
            {
                Main.Settings.GetWindowRect(out x, out y, out w, out h);
                // A save from another resolution/device can exceed the current canvas.
                // Clamp the SIZE back too: ClampIntoCanvas below only clamps the position,
                // so an oversized save used to render wider than the screen with both
                // edges cut off.
                w = Mathf.Clamp(w, Mathf.Min(MinWidth, canvasW), canvasW);
                h = Mathf.Clamp(h, Mathf.Min(MinHeight, canvasH), canvasH);
            }

            _panel.sizeDelta = new Vector2(w, h);
            _panel.anchoredPosition = ClampIntoCanvas(new Vector2(x, y), _panel.sizeDelta);
        }

        /// <summary>Title-bar dragging / dimmer dismissal.</summary>
        private class PanelDragRelay : MonoBehaviour, IPointerDownHandler, IPointerClickHandler, IDragHandler, IPointerUpHandler
        {
            public RectTransform? DragTarget;

            private Vector2 _pressScreenPos;
            private Vector2 _pressAnchoredPos;
            private bool _dragging;

            public void OnPointerDown(PointerEventData eventData)
            {
                _dragging = false;
                if (DragTarget == null) return;
                _pressScreenPos = ScreenToCanvas(eventData);
                _pressAnchoredPos = DragTarget.anchoredPosition;
                _interacting = true;
            }

            public void OnDrag(PointerEventData eventData)
            {
                if (DragTarget == null) return;
                if (!eventData.dragging) return;
                _dragging = true;

                // Both points are in canvas-local space, exactly like anchoredPosition.
                var delta = ScreenToCanvas(eventData) - _pressScreenPos;
                DragTarget.anchoredPosition = ClampKeepVisible(_pressAnchoredPos + delta, DragTarget.sizeDelta);
            }

            public void OnPointerUp(PointerEventData eventData)
            {
                _interacting = false;
                if (_dragging) SaveGeometry();
                _dragging = false;
            }

            public void OnPointerClick(PointerEventData eventData)
            {
                // A press on the dimmer that never turned into a drag dismisses the panel.
                if (DragTarget == null && !_dragging && eventData.button == PointerEventData.InputButton.Left)
                    SetVisible(false);
            }

            private Vector2 ScreenToCanvas(PointerEventData eventData)
            {
                var canvas = GetComponentInParent<Canvas>();
                if (canvas != null && canvas.rootCanvas != null)
                {
                    var canvasRect = canvas.rootCanvas.transform as RectTransform;
                    if (canvasRect != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(
                            canvasRect, eventData.position, eventData.pressEventCamera, out var local))
                    {
                        return local;
                    }
                }
                return eventData.position;
            }
        }

        private sealed class PanelOpenTransition : MonoBehaviour
        {
            private RectTransform _target = null!;
            private CanvasGroup _group = null!;
            private float _elapsed;
            private bool _playing;
            private const float Duration = 0.18f;

            public static void Play(RectTransform target, CanvasGroup group)
            {
                if (target == null || group == null) return;
                var existing = target.GetComponent<PanelOpenTransition>() ?? target.gameObject.AddComponent<PanelOpenTransition>();
                existing._target = target;
                existing._group = group;
                float speed = Iris.Iml.Md3Theme.AnimationSpeed;
                if (speed <= 0.01f)
                {
                    group.alpha = 1f;
                    target.localScale = Vector3.one;
                    existing._playing = false;
                    return;
                }
                existing._elapsed = 0f;
                existing._playing = true;
                group.alpha = 0f;
                target.localScale = new Vector3(0.96f, 0.96f, 1f);
            }

            private void Update()
            {
                if (!_playing || _target == null || _group == null) return;
                float speed = Iris.Iml.Md3Theme.AnimationSpeed;
                float dur = speed <= 0.01f ? 0.001f : Duration / speed;
                _elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(_elapsed / dur);
                float e = Iris.Iml.ImlMotionState.Evaluate(Iris.Iml.Md3Easing.EmphasizedDecelerate, t);
                _group.alpha = Mathf.Clamp01(e);
                float s = Mathf.LerpUnclamped(0.96f, 1f, e);
                _target.localScale = new Vector3(s, s, 1f);
                if (t >= 1f)
                {
                    _group.alpha = 1f;
                    _target.localScale = Vector3.one;
                    _playing = false;
                    Destroy(this);
                }
            }
        }
    }
}
