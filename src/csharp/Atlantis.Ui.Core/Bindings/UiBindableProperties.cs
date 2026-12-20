using System;

namespace Atlantis.Ui.Core.Bindings;

public enum UiBindingSemantic : byte
{
    Text = 0,
    Numeric = 1,
    Bool = 2,
    Collection = 3,
}

public enum UiBindingApplyMode : byte
{
    Text = 0,
    ProgressValue = 1,
    Visible = 2,
    Disabled = 3,
    ControllerPage = 4,
    Opacity = 5,
    BoolValue = 6,
    IntValue = 7,
    CollectionItems = 8,
    SelectedKey = 9,
    OpenState = 10,
}

// Single source of truth for runtime-supported bindable widget properties shared by validation and evaluation (Spec 0252 R6, Spec 0255 R1).
public static class UiBindableProperties
{
    public static bool TryResolve(
        string widgetType,
        string prop,
        out UiBindingSemantic semantic,
        out UiBindingApplyMode applyMode)
    {
        if (prop.StartsWith("controller.", StringComparison.Ordinal) && prop.Length > "controller.".Length)
        {
            semantic = UiBindingSemantic.Text;
            applyMode = UiBindingApplyMode.ControllerPage;
            return true;
        }

        if (prop is "visible" or "visibleWhen")
        {
            semantic = UiBindingSemantic.Bool;
            applyMode = UiBindingApplyMode.Visible;
            return true;
        }

        if (prop == "opacity")
        {
            semantic = UiBindingSemantic.Numeric;
            applyMode = UiBindingApplyMode.Opacity;
            return true;
        }

        switch (widgetType)
        {
            case "Text":
                if (prop is "text" or "value") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                if (prop is "seconds") { semantic = UiBindingSemantic.Numeric; applyMode = UiBindingApplyMode.Text; return true; }
                break;
            case "Button":
                if (prop is "label" or "text") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                if (prop is "disabled") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.Disabled; return true; }
                break;
            case "ProgressBar":
                if (prop is "value" or "passed" or "total") { semantic = UiBindingSemantic.Numeric; applyMode = UiBindingApplyMode.ProgressValue; return true; }
                break;
            case "Toggle":
                if (prop == "checked") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.BoolValue; return true; }
                if (prop is "label" or "text") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                if (prop == "disabled") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.Disabled; return true; }
                break;
            case "Slider":
                if (prop == "value") { semantic = UiBindingSemantic.Numeric; applyMode = UiBindingApplyMode.ProgressValue; return true; }
                if (prop == "disabled") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.Disabled; return true; }
                break;
            case "Dropdown":
                if (prop == "selectedIndex") { semantic = UiBindingSemantic.Numeric; applyMode = UiBindingApplyMode.IntValue; return true; }
                if (prop == "disabled") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.Disabled; return true; }
                break;
            case "InputField":
                if (prop == "text") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                if (prop == "disabled") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.Disabled; return true; }
                break;
            case "List":
            case "Grid":
                if (prop is "items" or "dataSource") { semantic = UiBindingSemantic.Collection; applyMode = UiBindingApplyMode.CollectionItems; return true; }
                if (prop == "selectedKey") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.SelectedKey; return true; }
                break;
            case "Window":
            case "Modal":
                if (prop == "open") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.OpenState; return true; }
                if (prop == "title") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                break;
            case "Popup":
                if (prop == "open") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.OpenState; return true; }
                break;
            case "Tooltip":
                if (prop == "open") { semantic = UiBindingSemantic.Bool; applyMode = UiBindingApplyMode.OpenState; return true; }
                if (prop is "text" or "value") { semantic = UiBindingSemantic.Text; applyMode = UiBindingApplyMode.Text; return true; }
                break;
        }

        semantic = UiBindingSemantic.Text;
        applyMode = UiBindingApplyMode.Text;
        return false;
    }

    public static bool IsSourceKindCompatible(UiBindingSemantic semantic, UiPropKind sourceKind) => semantic switch
    {
        UiBindingSemantic.Numeric => sourceKind is UiPropKind.Int or UiPropKind.Double,
        UiBindingSemantic.Bool => sourceKind is UiPropKind.Bool,
        UiBindingSemantic.Text => sourceKind is UiPropKind.String or UiPropKind.Int or UiPropKind.Double or UiPropKind.Bool,
        UiBindingSemantic.Collection => sourceKind is UiPropKind.StringList or UiPropKind.String,
        _ => false,
    };
}
