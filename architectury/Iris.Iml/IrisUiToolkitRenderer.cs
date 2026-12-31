using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.UIElements;

namespace Iris.Iml
{
    /// <summary>
    /// Third <see cref="IImlRenderer"/> backend targeting Unity's retained-mode UI Toolkit
    /// (UIElements). Renders native vector rounded borders, crisp text, flex layout, and
    /// Material Design 3 styling using the exact same <c>.iml</c> documents and bindings as
    /// IMGUI (<see cref="IrisGuiRenderer"/>) and UGUI (<see cref="IrisGoRenderer"/>).
    /// </summary>
    public class IrisUiToolkitRenderer : IImlRenderer, IDisposable
    {
        public string CurrentFilePath { get; private set; } = string.Empty;
        public Action<string> LogDelegate { get; set; } = _ => { };
        public Transform? ParentTransform { get; set; }
        public GameObject? RootObject => _rootGo;

        private readonly ImlParser _parser = new();
        private readonly Dictionary<string, Action> _handlers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Action<object>> _argHandlers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<object[], object>> _functions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Action<Rect, RendererInternal.DrawArgs>> _drawHandlers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImlStyle> _styles = new(StringComparer.OrdinalIgnoreCase);

        private BindingContext? _context;
        private ExpressionEvaluator? _evaluator;
        private ImlDocument? _document;
        private GameObject? _rootGo;
        private UIDocument? _uiDocument;
        private PanelSettings? _panelSettings;
        private VisualElement? _host;
        private bool _disposed;

        /// <summary>Safely checks whether UIElements runtime hosting is available on this Unity build.</summary>
        public static bool IsAvailable()
        {
            try
            {
                return typeof(UIDocument) != null && typeof(PanelSettings) != null && typeof(VisualElement) != null;
            }
            catch
            {
                return false;
            }
        }

        public IrisUiToolkitRenderer()
        {
            Md3Theme.ThemeChanged += OnThemeChanged;
        }

        private void OnThemeChanged()
        {
            if (!_disposed && _document != null)
                Rebuild();
        }

        public void SetDataContext(object data)
        {
            _context = data as BindingContext ?? new BindingContext(data);
            _evaluator = new ExpressionEvaluator(_context);
            foreach (var kv in _functions)
                _evaluator.RegisterFunction(kv.Key, kv.Value);
        }

        public void RegisterHandler(string name, Action handler) => _handlers[name] = handler;
        public void RegisterHandler(string name, Action<object> handler) => _argHandlers[name] = handler;
        public void RegisterFunction(string name, Func<object[], object> func)
        {
            _functions[name] = func;
            _evaluator?.RegisterFunction(name, func);
        }
        public void RegisterDrawHandler(string name, Action<Rect, RendererInternal.DrawArgs> handler) => _drawHandlers[name] = handler;
        public void SetHotReload(bool enabled) { }
        public void SetLayout(IIrrLayout layout) { }

        public void LoadFile(string filePath)
        {
            CurrentFilePath = filePath;
            _document = _parser.Parse(filePath);
            CollectStyles(_document);
            Rebuild();
        }

        public void LoadContent(string imlContent, string basePath = "")
        {
            CurrentFilePath = string.IsNullOrEmpty(basePath) ? CurrentFilePath : Path.Combine(basePath, "_generated.iml");
            _document = _parser.ParseContent(imlContent, basePath);
            CollectStyles(_document);
            Rebuild();
        }

        public void Render(string filePath)
        {
            if (CurrentFilePath != filePath || _document == null)
                LoadFile(filePath);
        }

        /// <summary>UIToolkit is retained-mode; OnGUI is a no-op.</summary>
        public void OnGUI() { }

        public void SetVisible(bool visible)
        {
            if (_host != null)
                _host.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        public void EnsureHost(int sortingOrder = 32761)
        {
            if (_rootGo != null) return;
            _rootGo = new GameObject("IridiumUiToolkitHost");
            if (ParentTransform != null)
                _rootGo.transform.SetParent(ParentTransform, false);
            else
                UnityEngine.Object.DontDestroyOnLoad(_rootGo);

            _panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            _panelSettings.hideFlags = HideFlags.HideAndDontSave;
            _panelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            _panelSettings.scale = Md3Theme.UiScale;
            _panelSettings.sortingOrder = sortingOrder;

            _uiDocument = _rootGo.AddComponent<UIDocument>();
            _uiDocument.panelSettings = _panelSettings;
            _host = _uiDocument.rootVisualElement;
            ApplyHostTheme();
        }

        private void ApplyHostTheme()
        {
            if (_host == null) return;
            _host.style.flexGrow = 1f;
            _host.style.justifyContent = Justify.Center;
            _host.style.alignItems = Align.Center;
            _host.style.backgroundColor = new StyleColor(Md3Theme.Current.Scrim);
            if (_panelSettings != null)
                _panelSettings.scale = Md3Theme.UiScale;
        }

        public void Rebuild()
        {
            if (_disposed || _document?.Root == null) return;
            EnsureHost();
            if (_host == null) return;
            ApplyHostTheme();
            _host.Clear();

            var card = new VisualElement();
            card.style.backgroundColor = new StyleColor(Md3Theme.Current.SurfaceContainerLow);
            card.style.borderTopLeftRadius = Md3Theme.ResolveShapeRadius(24f);
            card.style.borderTopRightRadius = Md3Theme.ResolveShapeRadius(24f);
            card.style.borderBottomLeftRadius = Md3Theme.ResolveShapeRadius(24f);
            card.style.borderBottomRightRadius = Md3Theme.ResolveShapeRadius(24f);
            card.style.paddingTop = 16f;
            card.style.paddingBottom = 16f;
            card.style.paddingLeft = 16f;
            card.style.paddingRight = 16f;
            card.style.maxWidth = Length.Percent(92f);
            card.style.maxHeight = Length.Percent(90f);
            card.style.minWidth = 720f;
            card.style.minHeight = 460f;
            card.style.flexDirection = FlexDirection.Column;
            BuildElement(_document.Root, card);
            _host.Add(card);
        }

        private void CollectStyles(ImlDocument? doc)
        {
            _styles.Clear();
            if (doc?.Root == null) return;
            CollectStylesRecursive(doc.Root);
        }

        private void CollectStylesRecursive(ImlElement el)
        {
            if (string.Equals(el.TagName, "Style", StringComparison.OrdinalIgnoreCase))
            {
                string name = el.GetString("name");
                if (!string.IsNullOrEmpty(name))
                {
                    var st = new ImlStyle();
                    foreach (var childObj in el.Children)
                    {
                        if (childObj is ImlElement child && string.Equals(child.TagName, "Setter", StringComparison.OrdinalIgnoreCase))
                        {
                            string prop = child.GetString("property");
                            string val = child.GetString("value");
                            if (!string.IsNullOrEmpty(prop))
                                st.Setters[prop] = val;
                        }
                    }
                    _styles[name] = st;
                }
                return;
            }
            foreach (var childObj in el.Children)
                if (childObj is ImlElement child)
                    CollectStylesRecursive(child);
        }

        private void BuildElement(ImlElement el, VisualElement parent)
        {
            if (el == null) return;
            string tag = el.TagName ?? string.Empty;

            if (tag == "If")
            {
                if (el.HasAttribute("condition") && !ToBool(EvalAttr(el, "condition"))) return;
                BuildChildElements(el, parent);
                return;
            }

            switch (tag)
            {
                case "Resources":
                case "Style":
                case "Template":
                case "StyleSelector":
                case "References":
                case "Slot":
                case "Case":
                    return;

                case "Iris":
                case "":
                    BuildChildElements(el, parent);
                    return;

                case "VBox":
                case "HBox":
                case "View":
                {
                    var box = new VisualElement();
                    box.style.flexDirection = tag == "HBox" ? FlexDirection.Row : FlexDirection.Column;
                    if (tag == "HBox") box.style.alignItems = Align.Center;
                    ApplyCommonStyle(box, el);
                    BuildChildElements(el, box);
                    parent.Add(box);
                    return;
                }

                case "ScrollView":
                {
                    var sv = new ScrollView(ScrollViewMode.Vertical);
                    sv.style.flexGrow = 1f;
                    ApplyCommonStyle(sv, el);
                    BuildChildElements(el, sv);
                    parent.Add(sv);
                    return;
                }

                case "Text":
                case "Link":
                {
                    var lbl = new Label(EvalString(el, "text"));
                    lbl.style.color = new StyleColor(tag == "Link" ? Md3Theme.Current.Primary : Md3Theme.Current.OnSurface);
                    lbl.style.fontSize = 14f;
                    lbl.style.whiteSpace = WhiteSpace.Normal;
                    ApplyCommonStyle(lbl, el);
                    parent.Add(lbl);
                    return;
                }

                case "Button":
                {
                    string text = EvalString(el, "text");
                    string iconName = EvalString(el, "icon");
                    var btn = new Button(() => InvokeClick(el)) { text = string.IsNullOrEmpty(iconName) ? text : "" };
                    var baseBg = Md3Theme.Current.SecondaryContainer;
                    var baseFg = Md3Theme.Current.OnSecondaryContainer;
                    string cls = EvalString(el, "class");
                    if (cls.Contains("primary"))
                    {
                        baseBg = Md3Theme.Current.Primary;
                        baseFg = Md3Theme.Current.OnPrimary;
                    }
                    else if (cls == "md3-nav")
                    {
                        baseBg = Color.clear;
                        baseFg = Md3Theme.Current.OnSurfaceVariant;
                    }
                    btn.style.backgroundColor = new StyleColor(baseBg);
                    btn.style.color = new StyleColor(baseFg);
                    btn.style.borderTopLeftRadius = Md3Theme.ResolveShapeRadius(20f);
                    btn.style.borderTopRightRadius = Md3Theme.ResolveShapeRadius(20f);
                    btn.style.borderBottomLeftRadius = Md3Theme.ResolveShapeRadius(20f);
                    btn.style.borderBottomRightRadius = Md3Theme.ResolveShapeRadius(20f);
                    btn.style.borderTopWidth = 0f;
                    btn.style.borderBottomWidth = 0f;
                    btn.style.borderLeftWidth = 0f;
                    btn.style.borderRightWidth = 0f;
                    btn.style.paddingLeft = 16f;
                    btn.style.paddingRight = 16f;
                    btn.style.paddingTop = 8f;
                    btn.style.paddingBottom = 8f;
                    if (!string.IsNullOrEmpty(iconName))
                    {
                        btn.style.flexDirection = FlexDirection.Row;
                        btn.style.alignItems = Align.Center;
                        var ico = new VisualElement();
                        ico.style.width = 18f;
                        ico.style.height = 18f;
                        ico.style.marginRight = 10f;
                        ico.style.backgroundImage = new StyleBackground(GuiTextureFactory.GetMd3Icon(iconName, 18, baseFg));
                        btn.Add(ico);
                        var lbl = new Label(text);
                        lbl.style.color = new StyleColor(baseFg);
                        lbl.style.fontSize = 13f;
                        btn.Add(lbl);
                    }
                    AttachStateLayer(btn, baseBg, baseFg);
                    ApplyCommonStyle(btn, el);
                    parent.Add(btn);
                    return;
                }

                case "Switch":
                {
                    bool val = ToBool(EvalAttr(el, "value") ?? EvalAttr(el, "checked"));
                    var md3 = Md3Theme.Current;
                    var sw = new VisualElement();
                    sw.style.width = 48f;
                    sw.style.height = 28f;
                    sw.style.borderTopLeftRadius = 14f;
                    sw.style.borderTopRightRadius = 14f;
                    sw.style.borderBottomLeftRadius = 14f;
                    sw.style.borderBottomRightRadius = 14f;
                    sw.style.backgroundColor = new StyleColor(val ? md3.Primary : md3.SurfaceContainerHighest);
                    sw.style.borderTopWidth = sw.style.borderBottomWidth = sw.style.borderLeftWidth = sw.style.borderRightWidth = val ? 0f : 2f;
                    sw.style.borderTopColor = sw.style.borderBottomColor = sw.style.borderLeftColor = sw.style.borderRightColor = new StyleColor(md3.Outline);
                    sw.style.justifyContent = Justify.Center;
                    var thumb = new VisualElement();
                    float td = val ? 22f : 14f;
                    thumb.style.width = td;
                    thumb.style.height = td;
                    thumb.style.borderTopLeftRadius = td * 0.5f;
                    thumb.style.borderTopRightRadius = td * 0.5f;
                    thumb.style.borderBottomLeftRadius = td * 0.5f;
                    thumb.style.borderBottomRightRadius = td * 0.5f;
                    thumb.style.backgroundColor = new StyleColor(val ? md3.OnPrimary : md3.Outline);
                    thumb.style.marginLeft = val ? 23f : 5f;
                    sw.Add(thumb);
                    sw.RegisterCallback<MouseDownEvent>(_ => { val = !val; InvokeChanged(el, val); Rebuild(); });
                    ApplyCommonStyle(sw, el);
                    parent.Add(sw);
                    return;
                }

                case "Checkbox":
                {
                    bool init = ToBool(EvalAttr(el, "value") ?? EvalAttr(el, "checked"));
                    var toggle = new Toggle(EvalString(el, "text")) { value = init };
                    toggle.style.color = new StyleColor(Md3Theme.Current.OnSurface);
                    toggle.RegisterValueChangedCallback(evt => InvokeChanged(el, evt.newValue));
                    ApplyCommonStyle(toggle, el);
                    parent.Add(toggle);
                    return;
                }

                case "Slider":
                {
                    float min = ToFloat(EvalAttr(el, "min"), 0f);
                    float max = ToFloat(EvalAttr(el, "max"), 1f);
                    float val = ToFloat(EvalAttr(el, "value"), min);
                    var slider = new Slider(min, max) { value = val };
                    slider.style.flexGrow = 1f;
                    slider.RegisterValueChangedCallback(evt => InvokeChanged(el, evt.newValue));
                    ApplyCommonStyle(slider, el);
                    parent.Add(slider);
                    return;
                }

                case "TextField":
                case "TextArea":
                {
                    var tf = new TextField { value = EvalString(el, "value"), multiline = tag == "TextArea" };
                    tf.style.backgroundColor = new StyleColor(Md3Theme.Current.SurfaceContainerHighest);
                    tf.style.color = new StyleColor(Md3Theme.Current.OnSurface);
                    tf.style.borderTopLeftRadius = Md3Theme.ResolveShapeRadius(12f);
                    tf.style.borderTopRightRadius = Md3Theme.ResolveShapeRadius(12f);
                    tf.style.borderBottomLeftRadius = Md3Theme.ResolveShapeRadius(12f);
                    tf.style.borderBottomRightRadius = Md3Theme.ResolveShapeRadius(12f);
                    tf.RegisterValueChangedCallback(evt => InvokeChanged(el, evt.newValue));
                    ApplyCommonStyle(tf, el);
                    parent.Add(tf);
                    return;
                }

                case "ProgressBar":
                {
                    float rawVal = ToFloat(EvalAttr(el, "value"), 0f);
                    float val = Mathf.Clamp01(rawVal);
                    var md3 = Md3Theme.Current;
                    var row = new VisualElement();
                    row.style.flexDirection = FlexDirection.Row;
                    row.style.alignItems = Align.Center;
                    row.style.height = 6f;
                    row.style.flexGrow = 1f;

                    if (val > 0.005f)
                    {
                        var active = new VisualElement();
                        active.style.height = 6f;
                        active.style.width = Length.Percent(val * 100f);
                        active.style.backgroundColor = new StyleColor(md3.Primary);
                        active.style.borderTopLeftRadius = active.style.borderTopRightRadius = active.style.borderBottomLeftRadius = active.style.borderBottomRightRadius = 3f;
                        if (val < 0.995f) active.style.marginRight = 4f;
                        row.Add(active);
                    }
                    if (val < 0.995f)
                    {
                        var track = new VisualElement();
                        track.style.height = 6f;
                        track.style.flexGrow = 1f;
                        track.style.backgroundColor = new StyleColor(md3.SecondaryContainer);
                        track.style.borderTopLeftRadius = track.style.borderTopRightRadius = track.style.borderBottomLeftRadius = track.style.borderBottomRightRadius = 3f;
                        track.style.justifyContent = Justify.Center;
                        track.style.alignItems = Align.FlexEnd;
                        var dot = new VisualElement();
                        dot.style.width = 4f;
                        dot.style.height = 4f;
                        dot.style.marginRight = 1f;
                        dot.style.backgroundColor = new StyleColor(md3.Primary);
                        dot.style.borderTopLeftRadius = dot.style.borderTopRightRadius = dot.style.borderBottomLeftRadius = dot.style.borderBottomRightRadius = 2f;
                        track.Add(dot);
                        row.Add(track);
                    }
                    ApplyCommonStyle(row, el);
                    parent.Add(row);
                    return;
                }

                case "Separator":
                {
                    var sep = new VisualElement();
                    sep.style.height = 1f;
                    sep.style.backgroundColor = new StyleColor(Md3Theme.Current.OutlineVariant);
                    sep.style.marginTop = 6f;
                    sep.style.marginBottom = 6f;
                    parent.Add(sep);
                    return;
                }

                case "Fill":
                {
                    var fill = new VisualElement();
                    fill.style.flexGrow = 1f;
                    parent.Add(fill);
                    return;
                }

                case "Spacer":
                case "Box":
                {
                    var sp = new VisualElement();
                    float w = ToFloat(EvalAttr(el, "width"), 0f);
                    float h = ToFloat(EvalAttr(el, "height"), 8f);
                    if (w > 0f) sp.style.width = w;
                    if (h > 0f) sp.style.height = h;
                    parent.Add(sp);
                    return;
                }

                case "Icon":
                {
                    string name = EvalString(el, "type");
                    if (string.IsNullOrEmpty(name)) name = EvalString(el, "name");
                    int size = Mathf.RoundToInt(ToFloat(EvalAttr(el, "size"), 20f));
                    var img = new VisualElement();
                    img.style.width = size;
                    img.style.height = size;
                    var tex = GuiTextureFactory.GetMd3Icon(name, size, Md3Theme.Current.OnSurfaceVariant);
                    img.style.backgroundImage = new StyleBackground(tex);
                    ApplyCommonStyle(img, el);
                    parent.Add(img);
                    return;
                }

                case "Reference":
                {
                    string p = el.GetString("path");
                    if (string.IsNullOrEmpty(p)) return;
                    if (p.StartsWith("@", StringComparison.Ordinal) && !string.IsNullOrEmpty(CurrentFilePath))
                        p = Path.Combine(Path.GetDirectoryName(CurrentFilePath) ?? "", p.Substring(1));
                    if (!File.Exists(p)) return;
                    var sub = _parser.Parse(p);
                    if (sub?.Root != null)
                    {
                        CollectStylesRecursive(sub.Root);
                        BuildElement(sub.Root, parent);
                    }
                    return;
                }

                default:
                    BuildChildElements(el, parent);
                    return;
            }
        }

        private void BuildChildElements(ImlElement el, VisualElement parent)
        {
            foreach (var c in el.Children)
            {
                if (c is ImlElement ce)
                    BuildElement(ce, parent);
            }
        }

        private static void AttachStateLayer(VisualElement ve, Color baseBg, Color onColor)
        {
            ve.RegisterCallback<MouseEnterEvent>(_ =>
                ve.style.backgroundColor = new StyleColor(Md3ColorScheme.ApplyStateLayer(baseBg, onColor, 0.08f)));
            ve.RegisterCallback<MouseDownEvent>(_ =>
                ve.style.backgroundColor = new StyleColor(Md3ColorScheme.ApplyStateLayer(baseBg, onColor, 0.14f)));
            ve.RegisterCallback<MouseUpEvent>(_ =>
                ve.style.backgroundColor = new StyleColor(Md3ColorScheme.ApplyStateLayer(baseBg, onColor, 0.08f)));
            ve.RegisterCallback<MouseLeaveEvent>(_ =>
                ve.style.backgroundColor = new StyleColor(baseBg));
        }

        private void ApplyCommonStyle(VisualElement ve, ImlElement el)
        {
            string styleName = el.GetString("style");
            if (!string.IsNullOrEmpty(styleName) && _styles.TryGetValue(styleName, out var st))
            {
                foreach (var kv in st.Setters)
                    ApplySetter(ve, kv.Key, Md3Theme.ResolveToken(kv.Value));
            }
            string wAttr = el.GetString("width");
            if (!string.IsNullOrEmpty(wAttr) && float.TryParse(Md3Theme.ResolveToken(wAttr), NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
                ve.style.width = w;
            string hAttr = el.GetString("height");
            if (!string.IsNullOrEmpty(hAttr) && float.TryParse(Md3Theme.ResolveToken(hAttr), NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
                ve.style.height = h;
        }

        private static void ApplySetter(VisualElement ve, string prop, string val)
        {
            switch (prop)
            {
                case "background":
                    if (ColorUtility.TryParseHtmlString(val, out var bg)) ve.style.backgroundColor = new StyleColor(bg);
                    break;
                case "color":
                    if (ColorUtility.TryParseHtmlString(val, out var fg)) ve.style.color = new StyleColor(fg);
                    break;
                case "radius":
                    if (val.IndexOf(',') >= 0)
                    {
                        var rParts = val.Split(',');
                        float cs = Md3Theme.CornerScale;
                        float tl = (rParts.Length > 0 && float.TryParse(rParts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v0)) ? v0 * cs : 0f;
                        float tr = (rParts.Length > 1 && float.TryParse(rParts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v1)) ? v1 * cs : tl;
                        float br = (rParts.Length > 2 && float.TryParse(rParts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v2)) ? v2 * cs : tl;
                        float bl = (rParts.Length > 3 && float.TryParse(rParts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v3)) ? v3 * cs : tr;
                        ve.style.borderTopLeftRadius = tl;
                        ve.style.borderTopRightRadius = tr;
                        ve.style.borderBottomRightRadius = br;
                        ve.style.borderBottomLeftRadius = bl;
                    }
                    else if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
                    {
                        ve.style.borderTopLeftRadius = r;
                        ve.style.borderTopRightRadius = r;
                        ve.style.borderBottomLeftRadius = r;
                        ve.style.borderBottomRightRadius = r;
                    }
                    break;
                case "fontSize":
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var fs))
                        ve.style.fontSize = fs;
                    break;
                case "width":
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
                        ve.style.width = w;
                    break;
                case "height":
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
                        ve.style.height = h;
                    break;
                case "flexGrow":
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var fgrow))
                        ve.style.flexGrow = fgrow;
                    break;
            }
        }

        private object? EvalAttr(ImlElement el, string name)
        {
            if (!el.Attributes.TryGetValue(name, out var attr) || attr == null) return null;
            if (attr.Type == AttributeType.Expression && _evaluator != null)
            {
                try { return _evaluator.Evaluate(attr.Expression); }
                catch { return null; }
            }
            if (attr.Type == AttributeType.Boolean) return attr.BoolValue;
            return attr.StringValue;
        }

        private string EvalString(ImlElement el, string name)
        {
            var v = EvalAttr(el, name);
            return v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
        }

        private static bool ToBool(object? v)
        {
            if (v is bool b) return b;
            if (v is string s) return s.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (v is int i) return i != 0;
            if (v is long l) return l != 0;
            return v != null;
        }

        private static float ToFloat(object? v, float fallback)
        {
            if (v == null) return fallback;
            if (v is float f) return f;
            if (v is double d) return (float)d;
            if (v is int i) return i;
            if (v is long l) return l;
            if (float.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return fallback;
        }

        private void InvokeClick(ImlElement el)
        {
            string h = el.GetString("on-click");
            if (string.IsNullOrEmpty(h)) return;
            if (_handlers.TryGetValue(h, out var act)) { act(); return; }
            int paren = h.IndexOf('(');
            if (paren > 0 && h.EndsWith(")", StringComparison.Ordinal))
            {
                string name = h.Substring(0, paren).Trim();
                string argRaw = h.Substring(paren + 1, h.Length - paren - 2).Trim().Trim('\'', '"');
                if (_argHandlers.TryGetValue(name, out var argAct))
                    argAct(argRaw);
            }
        }

        private void InvokeChanged(ImlElement el, object value)
        {
            string h = el.GetString("on-changed");
            if (string.IsNullOrEmpty(h)) return;
            if (_argHandlers.TryGetValue(h, out var argAct)) { argAct(value); return; }
            if (_handlers.TryGetValue(h, out var act)) act();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Md3Theme.ThemeChanged -= OnThemeChanged;
            if (_panelSettings != null) UnityEngine.Object.Destroy(_panelSettings);
            if (_rootGo != null) UnityEngine.Object.Destroy(_rootGo);
            _panelSettings = null;
            _uiDocument = null;
            _host = null;
            _rootGo = null;
        }
    }
}
