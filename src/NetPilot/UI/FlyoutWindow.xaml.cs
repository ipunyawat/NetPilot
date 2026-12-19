using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using NetPilot.Core;
using Wpf.Ui.Appearance;

namespace NetPilot.UI;

public partial class FlyoutWindow
{
    private readonly NetMonitor _monitor;
    private readonly Action _openMain;
    private readonly ObservableCollection<AdapterViewModel> _items = [];
    private bool _closing, _syncing;

    public FlyoutWindow(NetMonitor monitor, Action openMain)
    {
        _monitor = monitor;
        _openMain = openMain;
        ApplicationThemeManager.ApplySystemTheme();
        InitializeComponent();
        List.ItemsSource = _items;
        SizeChanged += (_, _) => Place();
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => Dismiss();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
    }

    private void Dismiss() { if (!_closing) Close(); }

    /// <summary>Bottom right, just above the taskbar, like the Windows 11 quick settings flyout.</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
    }

    public void Render(Snapshot s)
    {
        AdapterList.Sync(_items, s.Adapters.Where(a => a.IsPhysical), s.Target);
        Empty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _syncing = true;
        Auto.IsChecked = s.Mode == SelectionMode.Auto;
        _syncing = false;
    }

    private void OnSelect(object sender, RoutedEventArgs e) => _monitor.Select((Guid)((FrameworkElement)sender).Tag);
    private void OnAuto(object sender, RoutedEventArgs e) { if (!_syncing) _monitor.SetAuto(Auto.IsChecked == true); }
    private void OnOpen(object sender, RoutedEventArgs e) { Dismiss(); _openMain(); }
}
