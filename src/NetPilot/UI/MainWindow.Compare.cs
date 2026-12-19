using System.Windows;
using System.Windows.Controls;
using NetPilot.Core;

namespace NetPilot.UI;

public sealed record CompareRowView(string Label, string A, string B, Visibility AWins, Visibility BWins)
{
    public FontWeight AWeight => AWins == Visibility.Visible ? FontWeights.SemiBold : FontWeights.Normal;
    public FontWeight BWeight => BWins == Visibility.Visible ? FontWeights.SemiBold : FontWeights.Normal;
}

/// <summary>The "Compare" tab: two adapters side by side and a verdict.</summary>
public partial class MainWindow
{
    private List<AdapterChoice> _comparable = [];
    private Guid? _compareA, _compareB, _compareWinner;

    private void SetComparable(List<AdapterChoice> adapters)
    {
        if (adapters.SequenceEqual(_comparable)) return;
        _comparable = adapters;
        if (adapters.All(a => a.Id != _compareA)) _compareA = adapters.FirstOrDefault(a => a.Id != _compareB)?.Id;
        if (adapters.All(a => a.Id != _compareB)) _compareB = adapters.FirstOrDefault(a => a.Id != _compareA)?.Id;
        ShowCompareChoice();
    }

    private void ShowCompareChoice()
    {
        _syncing = true;
        CompareA.ItemsSource = CompareB.ItemsSource = _comparable;
        CompareA.SelectedItem = _comparable.Find(a => a.Id == _compareA);
        CompareB.SelectedItem = _comparable.Find(a => a.Id == _compareB);
        _syncing = false;
    }

    private void OnCompareChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_ready) return;
        var a = (CompareA.SelectedItem as AdapterChoice)?.Id;
        var b = (CompareB.SelectedItem as AdapterChoice)?.Id;
        // Picking the adapter already on the other side swaps the two.
        if (a == b) (a, b) = (_compareB, _compareA);
        (_compareA, _compareB) = (a, b);
        ShowCompareChoice();
        RenderCompare();
    }

    private void RenderCompare()
    {
        if (Tabs.SelectedIndex != 2) return; // drawn when the tab is opened
        var all = _monitor.Latest?.Adapters;
        var a = all?.FirstOrDefault(x => x.Id == _compareA);
        var b = all?.FirstOrDefault(x => x.Id == _compareB);
        var ready = a is not null && b is not null;
        CompareBody.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        CompareNeedTwo.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        if (a is null || b is null) return;

        var speedA = _monitor.SpeedResults.GetValueOrDefault(a.Id);
        var speedB = _monitor.SpeedResults.GetValueOrDefault(b.Id);
        var result = AdapterComparer.Compare(a, speedA, b, speedB);
        CompareRows.ItemsSource = result.Rows.Select(r => new CompareRowView(L.T("cmp." + r.Metric), Format(r.Metric, r.A), Format(r.Metric, r.B),
            r.Winner < 0 ? Visibility.Visible : Visibility.Collapsed, r.Winner > 0 ? Visibility.Visible : Visibility.Collapsed)).ToList();

        var winner = result.Winner switch { < 0 => a, > 0 => b, _ => null };
        _compareWinner = winner?.Id;
        CompareVerdict.Text = result.Winner is null ? L.T("cmp.noData") : winner is null ? L.T("cmp.tie") : L.F("cmp.better", winner.Name);

        var running = speedA is { Running: true } ? (a, speedA) : speedB is { Running: true } ? (b, speedB) : default((AdapterInfo, SpeedState)?);
        if (running is var (adapter, state))
        {
            // Half-finished numbers would make the verdict flip back and forth.
            CompareVerdict.Text = adapter.Name;
            CompareReason.Text = L.T("speedtest." + state.Phase);
        }
        else if (result.OnlyOneOnline) CompareReason.Text = L.T("cmp.onlyOne");
        else
        {
            var reasons = result.Rows.Where(r => r.Weight > 0 && r.Winner != 0 && r.Winner == result.Winner)
                .OrderByDescending(r => Math.Abs(r.Advantage) * r.Weight).Take(3).Select(r => L.T("cmp." + r.Metric)).ToList();
            var failed = speedA is { Phase: SpeedPhase.Failed } ? (a, speedA) : speedB is { Phase: SpeedPhase.Failed } ? (b, speedB) : default((AdapterInfo, SpeedState)?);
            CompareReason.Text = string.Join(" · ", new[]
            {
                reasons.Count > 0 ? L.F("cmp.because", string.Join(", ", reasons)) : "",
                failed is var (which, why) ? $"{which.Name}: {(why.RetryAt is { } at ? AdapterViewModel.LimitedText(at) : L.T("speedtest.Failed"))}"
                    : speedA is { Phase: SpeedPhase.Done } && speedB is { Phase: SpeedPhase.Done } && speedA.Server != speedB.Server ? L.T("cmp.servers")
                    : result.Preliminary ? L.T("cmp.preliminary") : ""
            }.Where(x => x.Length > 0));
        }

        CompareUse.Content = winner is null ? "" : L.F("use.named", winner.Name);
        CompareUse.Visibility = winner is { Online: true, IsActive: false } && running is null ? Visibility.Visible : Visibility.Collapsed;
        CompareTest.Content = L.T(_speedCancel is null ? "cmp.test" : "speedtest.stop");
        CompareTest.IsEnabled = _speedCancel is not null || (a.Online && b.Online && SpeedTest.BlockedUntil is null);
    }

    private static string Format(CompareMetric metric, double? value) => value is not { } v ? "–" : metric switch
    {
        CompareMetric.Latency or CompareMetric.Jitter => $"{v:0.0} ms",
        CompareMetric.Loss => $"{v:0}%",
        CompareMetric.Signal => $"{v:0} dBm",
        _ => v < 10 ? $"{v:0.0} Mbps" : $"{v:0} Mbps"
    };

    /// <summary>One after the other: run together, the two would compete for the same internet line.</summary>
    private async void OnCompareTest(object sender, RoutedEventArgs e)
    {
        if (_speedCancel is { } running) { running.Cancel(); return; }
        if (_compareA is { } a && _compareB is { } b && await RunSpeedTest(a))
            await RunSpeedTest(b, _monitor.SpeedResults.GetValueOrDefault(a)?.Server);
    }

    private void OnCompareUse(object sender, RoutedEventArgs e)
    {
        if (_compareWinner is { } id) _monitor.Select(id);
    }
}
