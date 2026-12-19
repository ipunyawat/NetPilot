using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>
/// The "Simulation" tab: a 3D room where the user places access points, obstacles and the client.
/// This file holds the side panel and the edits; the camera, mouse and drawing are in SimulationView.Scene.cs,
/// following the real signal in SimulationView.Live.cs.
/// </summary>
public partial class SimulationView
{
    private enum Kind { None, Client, Ap, Box, Wall }
    private readonly record struct Item(Kind Kind, int Index = 0);
    private enum Prop { Power, Height, Width, Depth }

    private SimScene _scene = SimScene.Example;
    private readonly Stack<SimScene> _undo = new();
    /// <summary>What the last change was, so one drag or slider movement is a single undo step.</summary>
    private string? _changeKey;
    private Item _selected;
    private bool _syncing;
    private (string Name, int Rssi, SimBand Band)? _measured;
    private readonly List<(StackPanel Row, TextBlock Value, Slider Slider, Prop Prop)> _sliders = [];

    /// <summary>Raised on every change the user makes.</summary>
    public event Action<SimScene>? SceneChanged;

    public SimulationView()
    {
        InitializeComponent();
        Viewport.Children.Add(new ModelVisual3D { Content = _model });
        foreach (var m in Enum.GetValues<SimMaterial>())
        {
            var item = new ComboBoxItem { Tag = m };
            item.SetResourceReference(ContentProperty, "S.sim.mat." + m);
            MaterialBox.Items.Add(item);
        }
        foreach (var p in Enum.GetValues<Prop>()) AddSlider(p);
        var stops = new GradientStopCollection();
        for (var i = 0; i <= 6; i++) stops.Add(new(HeatColor(-90 + i * 10), i / 6.0));
        Legend.Background = new LinearGradientBrush(stops, 0);
        // The 3D content is only built while the tab is on screen.
        IsVisibleChanged += (_, _) => Refresh();
        _glide.Tick += (_, _) => OnGlide();
    }

    public void Load(SimScene? scene)
    {
        _scene = (scene ?? SimScene.Example).Normalize();
        Refresh();
    }

    /// <summary>The real signal of the Wi-Fi adapter in use, shown next to the estimate.</summary>
    public void SetMeasured(string name, WifiInfo? wifi)
    {
        (string, int, SimBand)? now = wifi is null ? null : (name, wifi.Rssi, wifi.Band switch
        {
            "2.4 GHz" => SimBand.Ghz24,
            "6 GHz" => SimBand.Ghz6,
            _ => SimBand.Ghz5
        });
        var same = Equals(now, _measured);
        _measured = now;
        if (!same && IsVisible) ShowPanel();
        if (LiveOn) Track(); // also when unchanged: the smoothed value is still catching up
    }

    public void Refresh()
    {
        if (!IsVisible) return;
        BuildHeat();
        UpdateCamera();
        Draw();
        ShowPanel();
    }

    private void Change(SimScene scene, string key)
    {
        if (key != _changeKey) _undo.Push(_scene);
        _changeKey = key;
        _scene = scene.Normalize();
        Refresh();
        SceneChanged?.Invoke(_scene);
    }

    /// <summary>A change that is an undo step of its own, after which <paramref name="select"/> is selected.</summary>
    private void ChangeOnce(SimScene scene, Item select)
    {
        _changeKey = null;
        _selected = select;
        Change(scene, "once");
        _changeKey = null;
    }

    private void Select(Item item)
    {
        if (item == _selected) return;
        _changeKey = null;
        _selected = item;
        Draw();
        ShowPanel();
    }

    private static IReadOnlyList<T> Replace<T>(IReadOnlyList<T> list, int index, T item) => [.. list.Select((x, i) => i == index ? item : x)];
    private static IReadOnlyList<T> Without<T>(IReadOnlyList<T> list, int index) => [.. list.Where((_, i) => i != index)];

    private SimScene WithAp(int i, Func<SimAp, SimAp> edit) => _scene with { Aps = Replace(_scene.Aps, i, edit(_scene.Aps[i])) };
    private SimScene WithBox(int i, Func<SimBox, SimBox> edit) => _scene with { Boxes = Replace(_scene.Boxes, i, edit(_scene.Boxes[i])) };
    private SimScene WithWall(int i, Func<SimWall, SimWall> edit) => _scene with { Walls = Replace(_scene.Walls, i, edit(_scene.Walls[i])) };

    // ---- Side panel ----

    private void AddSlider(Prop prop)
    {
        var label = new TextBlock { Style = (Style)FindResource("Caption") };
        label.SetResourceReference(TextBlock.TextProperty, "S.sim." + prop);
        var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
        var slider = new Slider { IsSnapToTickEnabled = true, Margin = new Thickness(0, 2, 0, 8) };
        slider.SetResourceReference(AutomationProperties.NameProperty, "S.sim." + prop);
        slider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            if (_selected.Kind == Kind.None) _userZoomed = false; // keep the whole room in view while resizing it
            Change(With(prop, e.NewValue), $"{prop} {_selected}");
        };
        slider.LostMouseCapture += (_, _) => _changeKey = null;
        var row = new StackPanel();
        row.Children.Add(new Grid { Children = { label, value } });
        row.Children.Add(slider);
        Sliders.Children.Add(row);
        _sliders.Add((row, value, slider, prop));
    }

    /// <returns>null when the selected thing has no such property.</returns>
    private (double Value, double Min, double Max, double Step)? Get(Prop prop)
    {
        const double top = SimScene.WallHeight;
        var i = _selected.Index;
        return (_selected.Kind, prop) switch
        {
            (Kind.Ap, Prop.Power) => (_scene.Aps[i].PowerDbm, 0, 36, 1),
            (Kind.Ap, Prop.Height) => (_scene.Aps[i].Height, 0, top, 0.1),
            (Kind.Client, Prop.Height) => (_scene.Client.Height, 0, top, 0.1),
            (Kind.Box, Prop.Height) => (_scene.Boxes[i].Height, 0.2, top, 0.1),
            (Kind.Box, Prop.Width) => (_scene.Boxes[i].Width, 0.2, 5, 0.1),
            (Kind.Box, Prop.Depth) => (_scene.Boxes[i].Depth, 0.2, 5, 0.1),
            (Kind.None, Prop.Width) => (_scene.Width, SimScene.MinRoom, SimScene.MaxRoom, 0.5),
            (Kind.None, Prop.Depth) => (_scene.Depth, SimScene.MinRoom, SimScene.MaxRoom, 0.5),
            _ => null
        };
    }

    private SimScene With(Prop prop, double v)
    {
        var i = _selected.Index;
        return (_selected.Kind, prop) switch
        {
            (Kind.Ap, Prop.Power) => WithAp(i, a => a with { PowerDbm = v }),
            (Kind.Ap, Prop.Height) => WithAp(i, a => a with { Height = v }),
            (Kind.Client, Prop.Height) => _scene with { Client = _scene.Client with { Height = v } },
            (Kind.Box, Prop.Height) => WithBox(i, b => b with { Height = v }),
            (Kind.Box, Prop.Width) => WithBox(i, b => b with { Width = v }),
            (Kind.Box, Prop.Depth) => WithBox(i, b => b with { Depth = v }),
            (Kind.None, Prop.Width) => _scene with { Width = v },
            (Kind.None, Prop.Depth) => _scene with { Depth = v },
            _ => _scene
        };
    }

    private SimLink LinkTo(SimAp ap) => SignalSim.Link(_scene, ap, _scene.Client.X, _scene.Client.Z, _scene.Client.Height);

    private static string Grade(double rssi) =>
        L.T(rssi >= -55 ? "sim.great" : rssi >= -67 ? "sim.good" : rssi >= -75 ? "sim.fair" : rssi >= -85 ? "sim.weak" : "sim.none");

    private void ShowPanel()
    {
        _syncing = true;
        var links = _scene.Aps.Select(LinkTo).ToList();
        double? best = links.Count > 0 ? links.Max(l => l.Rssi) : null;
        Result.Text = best is { } r ? $"{r:0} dBm" : "–";
        Links.Text = best is not { } b ? L.T("sim.noAp") : Grade(b) + "\n" + string.Join("\n", links.Select((l, i) =>
            $"AP {i + 1}: {l.Rssi:0} dBm · {SignalSim.DistanceText(l.Distance)}" + (l.Crossed > 0 ? " · " + L.F("sim.through", l.Crossed, l.ObstacleDb) : "")));

        MeasuredPanel.Visibility = _measured is null ? Visibility.Collapsed : Visibility.Visible;
        if (_measured is var (name, rssi, band)) Measured.Text = L.F("sim.measured", name, rssi, BandText(band));
        Calibrate.IsEnabled = links.Count > 0;

        SelectedName.Text = _selected.Kind switch
        {
            Kind.Ap => $"AP {_selected.Index + 1}",
            Kind.Client => L.T("sim.client"),
            Kind.Box => L.T("sim.box"),
            Kind.Wall => L.T("sim.wall"),
            _ => L.T("sim.room")
        };
        SimMaterial? material = _selected.Kind switch
        {
            Kind.Wall => _scene.Walls[_selected.Index].Material,
            Kind.Box => _scene.Boxes[_selected.Index].Material,
            _ => null
        };
        MaterialBox.Visibility = material is null ? Visibility.Collapsed : Visibility.Visible;
        if (material is { } m) MaterialBox.SelectedIndex = (int)m;
        foreach (var (row, value, slider, prop) in _sliders)
        {
            var p = Get(prop);
            row.Visibility = p is null ? Visibility.Collapsed : Visibility.Visible;
            if (p is not var (v, min, max, step)) continue;
            slider.Maximum = max;
            slider.Minimum = min;
            slider.TickFrequency = slider.SmallChange = slider.LargeChange = step;
            slider.Value = v;
            value.Text = prop == Prop.Power ? $"{v:0} dBm" : SignalSim.DistanceText(v);
        }
        Delete.Visibility = _selected.Kind is Kind.Ap or Kind.Box or Kind.Wall ? Visibility.Visible : Visibility.Collapsed;

        BandBox.SelectedIndex = (int)_scene.Band;
        Undo.IsEnabled = _undo.Count > 0;
        AddAp.IsEnabled = _scene.Aps.Count < SimScene.MaxAps;
        AddBox.IsEnabled = _scene.Boxes.Count < SimScene.MaxObstacles;
        DrawWall.IsEnabled = _scene.Walls.Count < SimScene.MaxObstacles;
        if (!DrawWall.IsEnabled) DrawWall.IsChecked = false;
        Hint.Text = L.T(DrawWall.IsChecked == true ? "sim.hint.wall" : "sim.hint");
        _syncing = false;
    }

    private static string BandText(SimBand b) => b switch { SimBand.Ghz24 => "2.4 GHz", SimBand.Ghz5 => "5 GHz", _ => "6 GHz" };

    // ---- Edits ----

    private void OnBand(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && BandBox.SelectedIndex >= 0) ChangeOnce(_scene with { Band = (SimBand)BandBox.SelectedIndex }, _selected);
    }

    private void OnMaterial(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || (MaterialBox.SelectedItem as ComboBoxItem)?.Tag is not SimMaterial m) return;
        if (_selected.Kind == Kind.Wall) ChangeOnce(WithWall(_selected.Index, w => w with { Material = m }), _selected);
        else if (_selected.Kind == Kind.Box) ChangeOnce(WithBox(_selected.Index, b => b with { Material = m }), _selected);
    }

    private void OnAddAp(object sender, RoutedEventArgs e) =>
        Add(_scene with { Aps = [.. _scene.Aps, new(_scene.Width / 2, _scene.Depth / 2, 1.2, 23)] }, new(Kind.Ap, _scene.Aps.Count));

    private void OnAddBox(object sender, RoutedEventArgs e) =>
        Add(_scene with { Boxes = [.. _scene.Boxes, new(_scene.Width / 2, _scene.Depth / 2, 1, 0.6, 1.8, SimMaterial.Wood)] }, new(Kind.Box, _scene.Boxes.Count));

    private void Add(SimScene scene, Item item)
    {
        DrawWall.IsChecked = false;
        ChangeOnce(scene, item);
        Surface.Focus(); // the arrow keys move it from here
    }

    private void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        var i = _selected.Index;
        var scene = _selected.Kind switch
        {
            Kind.Ap => _scene with { Aps = Without(_scene.Aps, i) },
            Kind.Box => _scene with { Boxes = Without(_scene.Boxes, i) },
            Kind.Wall => _scene with { Walls = Without(_scene.Walls, i) },
            _ => null
        };
        if (scene is not null) ChangeOnce(scene, default);
    }

    private void OnUndo(object sender, RoutedEventArgs e) => UndoLast();

    private void UndoLast()
    {
        if (_drag != Drag.None || !_undo.TryPop(out var previous)) return;
        _selected = default;
        _changeKey = null;
        _scene = previous;
        _reanchor = true;
        Refresh();
        SceneChanged?.Invoke(_scene);
    }

    private void OnExample(object sender, RoutedEventArgs e)
    {
        ResetView();
        ChangeOnce(SimScene.Example, default);
    }

    private void OnDrawWall(object sender, RoutedEventArgs e) { if (!_syncing) ShowPanel(); }

    /// <summary>Sets the power of the AP the client hears best so that the estimate equals the real signal.</summary>
    private void OnCalibrate(object sender, RoutedEventArgs e) => MatchReal();

    private void MatchReal()
    {
        if (_measured is not var (_, rssi, band) || _scene.Aps.Count == 0) return;
        ChangeOnce(Matched(_scene with { Band = band }, rssi, out var power), _selected);
        // Outside what a real AP can radiate, the layout itself must be off.
        if (power is < 0 or > 36) Measured.Text += "\n" + L.T("sim.calibrate.off");
    }

    private static SimScene Matched(SimScene scene, double rssi, out double power)
    {
        var i = StrongestAp(scene);
        var ap = scene.Aps[i];
        power = Math.Round(ap.PowerDbm + rssi - SignalSim.Link(scene, ap, scene.Client.X, scene.Client.Z, scene.Client.Height).Rssi);
        return scene with { Aps = Replace(scene.Aps, i, ap with { PowerDbm = power }) };
    }

    /// <summary>Index of the AP the client hears best. Needs at least one.</summary>
    private static int StrongestAp(SimScene s) => Enumerable.Range(0, s.Aps.Count)
        .MaxBy(i => SignalSim.Link(s, s.Aps[i], s.Client.X, s.Client.Z, s.Client.Height).Rssi);
}
