using System;

namespace Atlantis.Ui.Core.Bindings;

public enum UiBindingSemantic : byte
{
    Text = 0,
    Numeric = 1,
    Bool = 2,
}

public enum UiBindingApplyMode : byte
{
    Text = 0,
    ProgressValue = 1,
    Visible = 2,
    Disabled = 3,
    ControllerPage = 4,
    Opacity = 5,
}

// Single source of truth for runtime-supported bindable widget properties shared by validation and evaluation (Spec 0252 R6).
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
        _ => false,
    };
}
