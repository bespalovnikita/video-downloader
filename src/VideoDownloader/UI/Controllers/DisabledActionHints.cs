using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Binding=System.Windows.Data.Binding;

namespace VideoDownloader.Native;

internal static class DisabledActionHints
{
    internal static readonly DependencyProperty EnabledProperty=DependencyProperty.RegisterAttached(
        "Enabled",typeof(bool),typeof(DisabledActionHints),
        new FrameworkPropertyMetadata(true,FrameworkPropertyMetadataOptions.Inherits));

    private static readonly DependencyProperty HintProperty=DependencyProperty.RegisterAttached(
        "Hint",typeof(Hint),typeof(DisabledActionHints));

    private sealed record Hint(object? RegularTip,string RegularHelp,string Reason);

    internal static void FollowOwner(DependencyObject element,DependencyObject owner) =>
        BindingOperations.SetBinding(element,EnabledProperty,new Binding{Source=owner,Path=new PropertyPath(EnabledProperty)});

    internal static void UsePreference(FrameworkElement element)
    {
        if(!BindingOperations.IsDataBound(element,ToolTipService.ShowOnDisabledProperty))
            BindingOperations.SetBinding(element,ToolTipService.ShowOnDisabledProperty,
                new Binding{Source=element,Path=new PropertyPath(EnabledProperty)});
    }

    internal static void SetReason(FrameworkElement element,string? reason)
    {
        var current=(Hint?)element.GetValue(HintProperty);
        if(element.IsEnabled || reason is null)
        {
            if(current is null)return;
            if(Equals(element.ToolTip,current.Reason))
                element.SetCurrentValue(FrameworkElement.ToolTipProperty,current.RegularTip);
            if(AutomationProperties.GetHelpText(element)==current.Reason)
                element.SetCurrentValue(AutomationProperties.HelpTextProperty,current.RegularHelp);
            element.ClearValue(HintProperty);
            return;
        }

        if(current is not null && current.Reason==reason && Equals(element.ToolTip,reason))return;
        var tip=current is not null && Equals(element.ToolTip,current.Reason)?current.RegularTip:element.ToolTip;
        var help=current?.RegularHelp??AutomationProperties.GetHelpText(element);
        element.SetValue(HintProperty,new Hint(tip,help,reason));
        element.SetCurrentValue(FrameworkElement.ToolTipProperty,reason);
        element.SetCurrentValue(AutomationProperties.HelpTextProperty,reason);
        UsePreference(element);
    }
}
