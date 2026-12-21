using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Ui.Core.Bindings;

// Compiled zero-allocation-steady-state binding evaluator bridging UiDataContext to UiRuntimeNode overrides.
public sealed class UiBindingEvaluator
{
    private enum BindingTargetKind : byte { Text, Number, Opacity, Visible, VisibleNot, Disabled, DisabledNot, ControllerPage, BoolValue, BoolValueNot, IntValue, CollectionItems, SelectedKey, OpenState, OpenStateNot }

    private struct CompiledBinding
    {
        public UiRuntimeNode Node;
        public BindingTargetKind TargetKind;
        public UiPortId PortId;
        public string? Format;
        public string? LabelKey;
        public string? Placeholder;
        public string? ControllerName;
        public ulong LastVersion;
        public bool Initialized;
    }

    private readonly List<CompiledBinding> _bindings = new();
    private readonly List<(UiRuntimeNode Node, string TextKey, bool IsPlaceholder)> _staticLocalized = new();
    private readonly UiProjectCatalog? _catalog;
    private string _locale;

    public UiBindingEvaluator(UiRuntimeNode root, UiDataContext data, UiProjectCatalog? catalog, string locale, List<UiDiagnostic> diagnostics)
    {
        _catalog = catalog;
        _locale = locale;
        CompileRecursive(root, data, diagnostics);
    }

    public void SetLocale(string locale)
    {
        if (string.Equals(_locale, locale, StringComparison.OrdinalIgnoreCase)) return;
        _locale = locale;
        for (int i = 0; i < _bindings.Count; ++i)
        {
            CompiledBinding b = _bindings[i];
            b.Initialized = false;
            _bindings[i] = b;
        }
    }

    public void ApplyStaticLocalization(ref bool layoutDirty)
    {
        if (_catalog is null) return;
        for (int i = 0; i < _staticLocalized.Count; ++i)
        {
            var (node, key, isPlaceholder) = _staticLocalized[i];
            string? resolved = _catalog.ResolveLocalizedText(_locale, key);
            if (resolved is null) continue;
            if (isPlaceholder)
            {
                if (!string.Equals(node.RuntimePlaceholderOverride, resolved, StringComparison.Ordinal))
                {
                    node.RuntimePlaceholderOverride = resolved;
                    layoutDirty = true;
                }
            }
            else if (!string.Equals(node.RuntimeTextOverride, resolved, StringComparison.Ordinal))
            {
                node.RuntimeTextOverride = resolved;
                layoutDirty = true;
            }
        }
    }

    public void Evaluate(UiDataContext data, UiControllerState controllers, Func<string, UiRuntimeNode?> findNode, ref bool layoutDirty, ref bool visualDirty, Action<string, bool>? setDisabled = null)
    {
        for (int i = 0; i < _bindings.Count; ++i)
        {
            CompiledBinding b = _bindings[i];
            ulong ver = data.GetVersion(b.PortId);
            if (b.Initialized && ver == b.LastVersion) continue;

            b.LastVersion = ver;
            b.Initialized = true;
            _bindings[i] = b;

            bool hasVal = data.HasValue(b.PortId);
            switch (b.TargetKind)
            {
                case BindingTargetKind.Number:
                {
                    double num = hasVal ? data.GetFloat(b.PortId) : 0.0;
                    if (!b.Node.RuntimeNumberOverride.HasValue || Math.Abs(b.Node.RuntimeNumberOverride.Value - num) > 1e-6)
                    {
                        b.Node.RuntimeNumberOverride = num;
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.Opacity:
                {
                    float op = hasVal ? Math.Clamp((float)data.GetFloat(b.PortId), 0f, 1f) : 1f;
                    if (!b.Node.RuntimeOpacityOverride.HasValue || MathF.Abs(b.Node.RuntimeOpacityOverride.Value - op) > 1e-4f)
                    {
                        b.Node.RuntimeOpacityOverride = op;
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.Visible or BindingTargetKind.VisibleNot:
                {
                    bool raw = hasVal && data.GetBool(b.PortId);
                    bool vis = b.TargetKind == BindingTargetKind.Visible ? raw : !raw;
                    if (b.Node.RuntimeVisibleOverride != vis)
                    {
                        b.Node.RuntimeVisibleOverride = vis;
                        layoutDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.Disabled or BindingTargetKind.DisabledNot:
                {
                    bool raw = hasVal && data.GetBool(b.PortId);
                    bool dis = b.TargetKind == BindingTargetKind.Disabled ? raw : !raw;
                    if (setDisabled is not null)
                    {
                        if (b.Node.RuntimeDisabledOverride != dis)
                            setDisabled(b.Node.Id, dis);
                    }
                    else if (b.Node.RuntimeDisabledOverride != dis)
                    {
                        b.Node.RuntimeDisabledOverride = dis;
                        b.Node.IsDisabled = dis;
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.ControllerPage:
                {
                    if (hasVal && !string.IsNullOrEmpty(b.ControllerName))
                    {
                        string page = data.GetKind(b.PortId) == UiPropKind.Bool
                            ? (data.GetBool(b.PortId) ? "true" : "false")
                            : data.GetString(b.PortId);
                        controllers.TrySetPage(b.ControllerName, page, findNode, out bool lc, out bool vc, setDisabled);
                        if (lc) layoutDirty = true;
                        if (vc) visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.BoolValue or BindingTargetKind.BoolValueNot:
                {
                    bool raw = hasVal && data.GetBool(b.PortId);
                    bool val = b.TargetKind == BindingTargetKind.BoolValue ? raw : !raw;
                    if (b.Node.RuntimeBoolOverride != val)
                    {
                        b.Node.RuntimeBoolOverride = val;
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.IntValue:
                {
                    int iv = hasVal ? (int)data.GetInt(b.PortId) : 0;
                    if (b.Node.RuntimeIntOverride != iv)
                    {
                        b.Node.RuntimeIntOverride = iv;
                        layoutDirty = true;
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.CollectionItems:
                {
                    b.Node.HasBoundItems = hasVal;
                    IReadOnlyList<UiCollectionItem> items = hasVal ? data.GetItems(b.PortId) : Array.Empty<UiCollectionItem>();
                    b.Node.RuntimeItemsOverride = items;
                    b.Node.OnCollectionItemsChanged?.Invoke(items);
                    layoutDirty = true;
                    visualDirty = true;
                    break;
                }
                case BindingTargetKind.SelectedKey:
                {
                    string key = hasVal ? data.GetString(b.PortId) : string.Empty;
                    if (!string.Equals(b.Node.SelectedItemKey, key, StringComparison.Ordinal))
                    {
                        b.Node.SelectedItemKey = key;
                        b.Node.OnSelectedKeyChanged?.Invoke(key);
                        visualDirty = true;
                    }
                    break;
                }
                case BindingTargetKind.OpenState or BindingTargetKind.OpenStateNot:
                {
                    bool raw = hasVal && data.GetBool(b.PortId);
                    bool open = b.TargetKind == BindingTargetKind.OpenState ? raw : !raw;
                    if (b.Node.RuntimeOpenOverride != open)
                    {
                        b.Node.RuntimeOpenOverride = open;
                        layoutDirty = true;
                    }
                    break;
                }
                default:
                {
                    string formatted = FormatTextValue(data, b, hasVal);
                    if (!string.Equals(b.Node.RuntimeTextOverride, formatted, StringComparison.Ordinal))
                    {
                        b.Node.RuntimeTextOverride = formatted;
                        layoutDirty = true;
                    }
                    break;
                }
            }
        }
    }

    private string FormatTextValue(UiDataContext data, in CompiledBinding b, bool hasVal)
    {
        if (!hasVal) return b.Placeholder ?? "--";

        string? template = !string.IsNullOrEmpty(b.LabelKey) ? _catalog?.ResolveLocalizedText(_locale, b.LabelKey) : null;
        string? fmt = template ?? b.Format;
        UiPropKind kind = data.GetKind(b.PortId);

        if (!string.IsNullOrEmpty(fmt))
        {
            return kind switch
            {
                UiPropKind.Int => string.Format(CultureInfo.InvariantCulture, fmt, data.GetInt(b.PortId)),
                UiPropKind.Double => string.Format(CultureInfo.InvariantCulture, fmt, data.GetFloat(b.PortId)),
                UiPropKind.Bool => string.Format(CultureInfo.InvariantCulture, fmt, data.GetBool(b.PortId)),
                _ => string.Format(CultureInfo.InvariantCulture, fmt, data.GetString(b.PortId)),
            };
        }

        return kind switch
        {
            UiPropKind.Int => data.GetInt(b.PortId).ToString(CultureInfo.InvariantCulture),
            UiPropKind.Double => data.GetFloat(b.PortId).ToString("F2", CultureInfo.InvariantCulture),
            UiPropKind.Bool => data.GetBool(b.PortId) ? "true" : "false",
            _ => data.GetString(b.PortId),
        };
    }

    private void CompileRecursive(UiRuntimeNode node, UiDataContext data, List<UiDiagnostic> diagnostics)
    {
        string? labelKey = node.Source.Props.TryGetValue("labelKey", out UiPropValue? lkp) && lkp.Kind == UiPropKind.String && !string.IsNullOrEmpty(lkp.AsString())
            ? lkp.AsString()
            : (node.Source.Props.TryGetValue("textKey", out UiPropValue? tkp) && tkp.Kind == UiPropKind.String && !string.IsNullOrEmpty(tkp.AsString())
                ? tkp.AsString()
                : (node.Source.Props.TryGetValue("titleKey", out UiPropValue? ttkp) && ttkp.Kind == UiPropKind.String && !string.IsNullOrEmpty(ttkp.AsString()) ? ttkp.AsString() : null));

        bool hasTextBinding = false;
        foreach (var kv in node.Source.Bindings)
        {
            string targetPort = kv.Key;
            string sourceExpr = kv.Value;
            bool negate = sourceExpr.StartsWith('!');
            string portName = negate ? sourceExpr.Substring(1) : sourceExpr;

            UiCatalogDataPort? catalogPort = null;
            if (_catalog is not null && !_catalog.DataPorts.TryGetValue(portName, out catalogPort) && _catalog.DataPorts.Count > 0)
            {
                diagnostics.Add(UiDiagnostic.Warning(UiErrorCode.UnknownPort, $"Data port '{portName}' is not declared in ui_catalog.json.", nodeId: node.Id, property: targetPort));
            }

            string widgetType = node.Source.Type ?? "Panel";
            if (!UiBindableProperties.TryResolve(widgetType, targetPort, out _, out UiBindingApplyMode applyMode))
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unsupported binding target '{targetPort}' on '{widgetType}' node '{node.Id}'.", nodeId: node.Id, property: targetPort));
                continue;
            }

            UiPropKind kind = catalogPort?.Kind ?? InferKind(targetPort, widgetType);
            UiPortId pid = data.RegisterPort(portName, kind);

            BindingTargetKind targetKind;
            string? ctrlName = null;
            switch (applyMode)
            {
                case UiBindingApplyMode.Visible:
                    targetKind = negate ? BindingTargetKind.VisibleNot : BindingTargetKind.Visible;
                    break;
                case UiBindingApplyMode.Disabled:
                    targetKind = negate ? BindingTargetKind.DisabledNot : BindingTargetKind.Disabled;
                    break;
                case UiBindingApplyMode.ControllerPage:
                    targetKind = BindingTargetKind.ControllerPage;
                    ctrlName = targetPort.Substring("controller.".Length);
                    break;
                case UiBindingApplyMode.ProgressValue:
                    targetKind = BindingTargetKind.Number;
                    break;
                case UiBindingApplyMode.Opacity:
                    targetKind = BindingTargetKind.Opacity;
                    break;
                case UiBindingApplyMode.BoolValue:
                    targetKind = negate ? BindingTargetKind.BoolValueNot : BindingTargetKind.BoolValue;
                    break;
                case UiBindingApplyMode.IntValue:
                    targetKind = BindingTargetKind.IntValue;
                    break;
                case UiBindingApplyMode.CollectionItems:
                    targetKind = BindingTargetKind.CollectionItems;
                    break;
                case UiBindingApplyMode.SelectedKey:
                    targetKind = BindingTargetKind.SelectedKey;
                    break;
                case UiBindingApplyMode.OpenState:
                    targetKind = negate ? BindingTargetKind.OpenStateNot : BindingTargetKind.OpenState;
                    break;
                default:
                    targetKind = BindingTargetKind.Text;
                    hasTextBinding = true;
                    break;
            }

            _bindings.Add(new CompiledBinding
            {
                Node = node,
                TargetKind = targetKind,
                PortId = pid,
                Format = catalogPort?.Format,
                LabelKey = labelKey,
                Placeholder = catalogPort?.Placeholder,
                ControllerName = ctrlName,
            });
        }

        // Auto-wire List/Grid dataSource prop to a collection port when not already explicitly bound via bindings["items"] (Spec 0255 R2).
        if (node.Source.Type is "List" or "Grid" &&
            !node.Source.Bindings.ContainsKey("items") &&
            !node.Source.Bindings.ContainsKey("dataSource") &&
            node.Source.Props.TryGetValue("dataSource", out UiPropValue? dsProp) &&
            dsProp.Kind == UiPropKind.String &&
            !string.IsNullOrWhiteSpace(dsProp.AsString()))
        {
            UiPortId dsPid = data.RegisterPort(dsProp.AsString().Trim(), UiPropKind.StringList);
            _bindings.Add(new CompiledBinding { Node = node, TargetKind = BindingTargetKind.CollectionItems, PortId = dsPid });
        }

        // Static textKey/labelKey translation stays active whenever no text-producing binding owns the node text (Spec 0254 R6).
        if (!hasTextBinding)
        {
            if (node.Source.Props.TryGetValue("textKey", out UiPropValue? tk) && tk.Kind == UiPropKind.String && !string.IsNullOrEmpty(tk.AsString()))
                _staticLocalized.Add((node, tk.AsString(), false));
            else if (node.Source.Props.TryGetValue("labelKey", out UiPropValue? lk) && lk.Kind == UiPropKind.String && !string.IsNullOrEmpty(lk.AsString()))
                _staticLocalized.Add((node, lk.AsString(), false));
            else if (node.Source.Props.TryGetValue("titleKey", out UiPropValue? ttk) && ttk.Kind == UiPropKind.String && !string.IsNullOrEmpty(ttk.AsString()))
                _staticLocalized.Add((node, ttk.AsString(), false));
        }
        if (node.Source.Props.TryGetValue("placeholderKey", out UiPropValue? pk) && pk.Kind == UiPropKind.String && !string.IsNullOrEmpty(pk.AsString()))
            _staticLocalized.Add((node, pk.AsString(), true));

        foreach (UiRuntimeNode child in node.Children) CompileRecursive(child, data, diagnostics);
    }

    private static UiPropKind InferKind(string targetPort, string? widgetType) =>
        targetPort is "visibleWhen" or "visible" or "disabled" or "checked" or "open" ? UiPropKind.Bool :
        targetPort == "selectedIndex" ? UiPropKind.Int :
        targetPort is "items" or "dataSource" ? UiPropKind.StringList :
        targetPort == "opacity" || (targetPort is "value" or "seconds" && widgetType is "ProgressBar" or "Slider") ? UiPropKind.Double :
        UiPropKind.String;
}
