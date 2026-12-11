using Microsoft.UI.Xaml;

namespace MSHCMedLIS.App;

// Bound by every realized row, so one saved preference collapses the monitoring column at once.
// A dependency object because WinUI 3 can only instantiate XAML types that are Windows Runtime activatable.
public sealed partial class MonitoringColumnsState : DependencyObject
{
    public static readonly DependencyProperty MonitoringVisibleProperty = DependencyProperty.Register(
        nameof(MonitoringVisible), typeof(bool), typeof(MonitoringColumnsState), new PropertyMetadata(true));

    public bool MonitoringVisible
    {
        get => (bool)GetValue(MonitoringVisibleProperty);
        set => SetValue(MonitoringVisibleProperty, value);
    }
}
