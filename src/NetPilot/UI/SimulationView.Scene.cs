using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>Camera, mouse and drawing of the simulated room.</summary>
public partial class SimulationView
{
    private enum Drag { None, Orbit, Move, Wall }

    /// <summary>Things snap to this many metres; walls more coarsely, so their ends meet.</summary>
    private const double GridStep = 0.05, WallStep = 0.25;
    /// <summary>What the camera turns around. Below the floor, so the room sits above the hint and the legend.</summary>
    private Point3D Target => new(0, 0.6 - 0.15 * _scene.Depth, 0);

    private double _yaw = 25, _pitch = 50, _distance = 15;
    /// <summary>Until the user turns or zooms, the camera keeps the whole room in view.</summary>
    private bool _userZoomed;
    private Vector3D _forward, _right, _up;

    private Drag _drag;
    private Point _last;
    private (double X, double Z) _dragOffset, _wallStart, _wallEnd;

    private readonly Model3DGroup _model = new();
    private readonly Dictionary<Model3D, Item> _items = [];
    private Brush _heat = Brushes.Gray;

    // ---- Camera ----

    private double HalfFov => Math.Tan(Camera.FieldOfView * Math.PI / 360);

    private void OnResetView(object sender, RoutedEventArgs e) => ResetView();

    private void ResetView()
    {
        (_yaw, _pitch, _userZoomed) = (25, 50, false);
        UpdateCamera();
        Draw();
    }

    private void UpdateCamera()
    {
        double yaw = _yaw * Math.PI / 180, pitch = _pitch * Math.PI / 180;
        var back = new Vector3D(Math.Cos(pitch) * Math.Sin(yaw), Math.Sin(pitch), Math.Cos(pitch) * Math.Cos(yaw));
        _forward = -back;
        _right = new Vector3D(Math.Cos(yaw), 0, -Math.Sin(yaw));
        _up = Vector3D.CrossProduct(_right, _forward);
        if (!_userZoomed && Surface.ActualWidth > 0)
        {
            // Closest distance at which every corner of the room is in view.
            double w = _scene.Width / 2, d = _scene.Depth / 2, aspect = Math.Max(0.2, Surface.ActualHeight / Surface.ActualWidth);
            _distance = 2;
            foreach (var x in new[] { -w, w })
                foreach (var y in new[] { 0, SimScene.WallHeight })
                    foreach (var z in new[] { -d, d })
                    {
                        var v = new Point3D(x, y, z) - Target;
                        var need = Math.Max(Math.Abs(Vector3D.DotProduct(v, _right)), Math.Abs(Vector3D.DotProduct(v, _up)) / aspect) / HalfFov;
                        _distance = Math.Max(_distance, need * 1.08 - Vector3D.DotProduct(v, _forward));
                    }
        }
        Camera.Position = Target + back * _distance;
        Camera.LookDirection = _forward;
    }

    private Point? Project(Point3D p)
    {
        var v = p - Camera.Position;
        var depth = Vector3D.DotProduct(v, _forward);
        if (depth < 0.1) return null;
        var scale = Surface.ActualWidth / 2 / (depth * HalfFov);
        return new(Surface.ActualWidth / 2 + Vector3D.DotProduct(v, _right) * scale, Surface.ActualHeight / 2 - Vector3D.DotProduct(v, _up) * scale);
    }

    /// <summary>The spot under the mouse on a horizontal plane, in scene coordinates.</summary>
    private (double X, double Z)? OnPlane(Point mouse, double height)
    {
        var half = Surface.ActualWidth / 2;
        var ray = _forward + _right * ((mouse.X - half) / half * HalfFov) + _up * ((Surface.ActualHeight / 2 - mouse.Y) / half * HalfFov);
        var t = (height - Camera.Position.Y) / ray.Y;
        if (!double.IsFinite(t) || t <= 0) return null; // at or above the horizon
        var p = Camera.Position + ray * t;
        return (p.X + _scene.Width / 2, p.Z + _scene.Depth / 2);
    }

    // ---- Mouse and keyboard ----

    private Item Pick(Point mouse)
    {
        var hits = new List<Item>();
        VisualTreeHelper.HitTest(Viewport, null, r =>
        {
            if (r is RayHitTestResult { ModelHit: { } m } && _items.TryGetValue(m, out var item)) hits.Add(item);
            return HitTestResultBehavior.Continue;
        }, new PointHitTestParameters(mouse));
        // Walls are see-through, so whatever stands behind one can still be picked. The order of Kind is the priority.
        return hits.Count == 0 ? default : hits.MinBy(h => h.Kind);
    }

    private (double X, double Z) PositionOf(Item i) => i.Kind switch
    {
        Kind.Ap => (_scene.Aps[i.Index].X, _scene.Aps[i.Index].Z),
        Kind.Client => (_scene.Client.X, _scene.Client.Z),
        Kind.Box => (_scene.Boxes[i.Index].X, _scene.Boxes[i.Index].Z),
        Kind.Wall => (_scene.Walls[i.Index].X1, _scene.Walls[i.Index].Z1),
        _ => default
    };

    private double HeightOf(Item i) => i.Kind switch
    {
        Kind.Ap => _scene.Aps[i.Index].Height,
        Kind.Client => _scene.Client.Height,
        _ => 0
    };

    private (double X, double Z) Snap(double x, double z, double step) =>
        (Math.Clamp(Math.Round(x / step) * step, 0, _scene.Width), Math.Clamp(Math.Round(z / step) * step, 0, _scene.Depth));

    private static double StepOf(Item i) => i.Kind == Kind.Wall ? WallStep : GridStep;

    private void MoveTo(Item item, double toX, double toZ)
    {
        var from = PositionOf(item);
        var (x, z) = Snap(toX, toZ, StepOf(item));
        if (item.Kind == Kind.Wall)
        {
            // Moves as a whole: stops at the edge of the room instead of bending.
            var w = _scene.Walls[item.Index];
            x = Math.Clamp(x, w.X1 - Math.Min(w.X1, w.X2), w.X1 + _scene.Width - Math.Max(w.X1, w.X2));
            z = Math.Clamp(z, w.Z1 - Math.Min(w.Z1, w.Z2), w.Z1 + _scene.Depth - Math.Max(w.Z1, w.Z2));
        }
        if ((x, z) == from) return;
        _reanchor = true;
        Change(item.Kind switch
        {
            Kind.Ap => WithAp(item.Index, a => a with { X = x, Z = z }),
            Kind.Client => _scene with { Client = _scene.Client with { X = x, Z = z } },
            Kind.Box => WithBox(item.Index, b => b with { X = x, Z = z }),
            Kind.Wall => WithWall(item.Index, w => w with { X1 = x, Z1 = z, X2 = w.X2 + x - w.X1, Z2 = w.Z2 + z - w.Z1 }),
            _ => _scene
        }, $"move {item}");
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        Surface.Focus();
        e.Handled = true;
        if (_drag != Drag.None) return;
        _last = e.GetPosition(Surface);
        _changeKey = null;
        var drag = Drag.Orbit;
        if (e.ChangedButton == MouseButton.Left)
        {
            if (DrawWall.IsChecked == true)
            {
                if (OnPlane(_last, 0) is not var (x, z)) return;
                _wallStart = _wallEnd = Snap(x, z, WallStep);
                drag = Drag.Wall;
            }
            else
            {
                var item = Pick(_last);
                // Walls fill much of the view, so one has to be selected first; otherwise turning the view would move walls.
                var movable = item.Kind != Kind.None && (item.Kind != Kind.Wall || item == _selected);
                Select(item);
                if (movable && OnPlane(_last, HeightOf(item)) is var (x, z))
                {
                    var at = PositionOf(item);
                    _dragOffset = (at.X - x, at.Z - z);
                    drag = Drag.Move;
                }
            }
        }
        if (Surface.CaptureMouse()) _drag = drag;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_drag == Drag.None) return;
        var p = e.GetPosition(Surface);
        if (p == _last) return;
        switch (_drag)
        {
            case Drag.Orbit:
                _yaw -= (p.X - _last.X) * 0.4;
                _pitch = Math.Clamp(_pitch + (p.Y - _last.Y) * 0.4, 8, 88);
                _userZoomed = true;
                UpdateCamera();
                Draw();
                break;
            case Drag.Move when OnPlane(p, HeightOf(_selected)) is var (x, z):
                MoveTo(_selected, x + _dragOffset.X, z + _dragOffset.Z);
                break;
            case Drag.Wall when OnPlane(p, 0) is var (x, z):
                _wallEnd = Snap(x, z, WallStep);
                Draw();
                break;
        }
        _last = p;
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == Drag.Wall)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            _drag = Drag.None;
            if (_wallStart != _wallEnd)
                ChangeOnce(_scene with { Walls = [.. _scene.Walls, new(_wallStart.X, _wallStart.Z, _wallEnd.X, _wallEnd.Z, SimMaterial.Brick)] },
                    new(Kind.Wall, _scene.Walls.Count));
        }
        Surface.ReleaseMouseCapture();
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        var drawing = _drag == Drag.Wall;
        _drag = Drag.None;
        _changeKey = null;
        if (drawing) Draw();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        _distance = Math.Clamp(_distance * Math.Pow(0.999, e.Delta), 2, 120);
        _userZoomed = true;
        UpdateCamera();
        Draw();
        e.Handled = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var (dx, dz) = e.Key switch { Key.Left => (-1, 0), Key.Right => (1, 0), Key.Up => (0, -1), Key.Down => (0, 1), _ => (0, 0) };
        if ((dx, dz) != (0, 0))
        {
            if (_selected.Kind == Kind.None) return;
            var (x, z) = PositionOf(_selected);
            MoveTo(_selected, x + dx * StepOf(_selected), z + dz * StepOf(_selected));
        }
        else if (e.Key == Key.Delete && _drag == Drag.None) DeleteSelected();
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) UndoLast();
        else if (e.Key == Key.Escape)
        {
            DrawWall.IsChecked = false;
            Surface.ReleaseMouseCapture();
            Select(default);
        }
        else return;
        e.Handled = true;
    }

    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        UpdateCamera();
        Draw();
    }

    // ---- Drawing ----

    private static readonly (double At, Color Color)[] HeatStops =
    [
        (-90, Color.FromRgb(0x5B, 0x1A, 0x2E)), (-80, Color.FromRgb(0xC6, 0x2F, 0x35)), (-70, Color.FromRgb(0xE8, 0x8B, 0x1E)),
        (-60, Color.FromRgb(0xD9, 0xCB, 0x3A)), (-50, Color.FromRgb(0x4C, 0xB3, 0x50)), (-30, Color.FromRgb(0x16, 0x8A, 0x6B))
    ];

    private static Color HeatColor(double rssi)
    {
        rssi = Math.Clamp(rssi, HeatStops[0].At, HeatStops[^1].At);
        var i = 1;
        while (rssi > HeatStops[i].At) i++;
        var (a, b) = (HeatStops[i - 1], HeatStops[i]);
        var t = (rssi - a.At) / (b.At - a.At);
        byte Mix(byte x, byte y) => (byte)(x + (y - x) * t);
        return Color.FromRgb(Mix(a.Color.R, b.Color.R), Mix(a.Color.G, b.Color.G), Mix(a.Color.B, b.Color.B));
    }

    /// <summary>Signal all over the floor, at the height of the client.</summary>
    private void BuildHeat()
    {
        var cell = Math.Max(0.15, Math.Max(_scene.Width, _scene.Depth) / 80);
        int w = (int)Math.Ceiling(_scene.Width / cell), h = (int)Math.Ceiling(_scene.Depth / cell);
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var rssi = SignalSim.Best(_scene, (x + 0.5) * _scene.Width / w, (y + 0.5) * _scene.Depth / h, _scene.Client.Height);
                var c = rssi is { } r ? HeatColor(r) : Color.FromRgb(0x60, 0x60, 0x60);
                var i = (y * w + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (c.B, c.G, c.R, 255);
            }
        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bitmap.Freeze();
        _heat = new ImageBrush(bitmap);
        _heat.Freeze();
    }

    private static Color MaterialColor(SimMaterial m) => m switch
    {
        SimMaterial.Drywall => Color.FromRgb(0xE6, 0xE1, 0xD6),
        SimMaterial.Wood => Color.FromRgb(0xB0, 0x7A, 0x45),
        SimMaterial.Glass => Color.FromRgb(0x8F, 0xD3, 0xE8),
        SimMaterial.Brick => Color.FromRgb(0xB5, 0x55, 0x3C),
        SimMaterial.Concrete => Color.FromRgb(0x8C, 0x90, 0x94),
        _ => Color.FromRgb(0x5F, 0x73, 0x8A)
    };

    private static readonly Color ApColor = Color.FromRgb(0x2F, 0x7C, 0xF6), ClientColor = Color.FromRgb(0xA4, 0x55, 0xE8),
        SelectedColor = Color.FromRgb(0x20, 0xE0, 0xFF), LineLabelColor = Color.FromRgb(0x30, 0x34, 0x3A);

    private void Draw()
    {
        _model.Children.Clear();
        _items.Clear();
        Labels.Children.Clear();
        if (!IsVisible || Surface.ActualWidth < 1) return;

        _model.Children.Add(new AmbientLight(Color.FromRgb(0x80, 0x80, 0x80)));
        _model.Children.Add(new DirectionalLight(Color.FromRgb(0x90, 0x90, 0x90), new(-0.5, -1, -0.35)));
        DrawFloor();

        // The client is a laptop on a thin stand.
        var client = new Item(Kind.Client);
        var c = _scene.Client;
        AddBoxModel(client, c.X, c.Z, 0.05, c.Height, 0.05, 0, 0, ClientColor, 255);
        AddBoxModel(client, c.X, c.Z, 0.5, 0.05, 0.36, c.Height, 0, ClientColor, 255);
        AddBoxModel(client, c.X, c.Z - 0.17, 0.5, 0.34, 0.04, c.Height + 0.05, 0, ClientColor, 255);

        var links = _scene.Aps.Select(LinkTo).ToList();
        var best = links.Count == 0 ? 0 : links.Max(l => l.Rssi);
        for (var i = 0; i < links.Count; i++)
        {
            var (item, ap) = (new Item(Kind.Ap, i), _scene.Aps[i]);
            AddBoxModel(item, ap.X, ap.Z, 0.05, ap.Height, 0.05, 0, 0, ApColor, 255);
            AddBoxModel(item, ap.X, ap.Z, 0.5, 0.1, 0.34, ap.Height, 0, ApColor, 255);
            AddBoxModel(item, ap.X - 0.2, ap.Z - 0.12, 0.05, 0.4, 0.05, ap.Height + 0.1, 0, ApColor, 255);
            AddBoxModel(item, ap.X + 0.2, ap.Z - 0.12, 0.05, 0.4, 0.05, ap.Height + 0.1, 0, ApColor, 255);
            AddBeam(World(ap.X, ap.Height + 0.05, ap.Z), World(c.X, c.Height + 0.1, c.Z), links[i].Rssi == best ? 0.07 : 0.03, HeatColor(links[i].Rssi));
        }

        // See-through things last and from back to front, or they would hide each other.
        var clear = new List<(Point3D At, Action Add)>();
        foreach (var (b, i) in _scene.Boxes.Select((b, i) => (b, i)))
            clear.Add((World(b.X, b.Height / 2, b.Z),
                () => AddBoxModel(new(Kind.Box, i), b.X, b.Z, b.Width, b.Height, b.Depth, 0, 0, MaterialColor(b.Material), 0xD0)));
        foreach (var (w, i) in _scene.Walls.Select((w, i) => (w, i)))
            clear.Add((World((w.X1 + w.X2) / 2, SimScene.WallHeight / 2, (w.Z1 + w.Z2) / 2), () => AddWall(new(Kind.Wall, i), w)));
        if (_drag == Drag.Wall && _wallStart != _wallEnd)
            clear.Add((Camera.Position, () => AddWall(default, new(_wallStart.X, _wallStart.Z, _wallEnd.X, _wallEnd.Z, SimMaterial.Brick))));
        foreach (var x in clear.OrderByDescending(x => (x.At - Camera.Position).LengthSquared)) x.Add();

        for (var i = 0; i < links.Count; i++)
        {
            var ap = _scene.Aps[i];
            AddLabel(SignalSim.DistanceText(links[i].Distance), (ap.X + c.X) / 2, (ap.Height + c.Height) / 2, (ap.Z + c.Z) / 2, LineLabelColor, below: true);
            AddLabel($"AP {i + 1}", ap.X, ap.Height + 0.6, ap.Z, ApColor);
        }
        AddLabel(L.T("sim.client") + (links.Count == 0 ? "" : $"  {best:0} dBm"), c.X, c.Height + 0.5, c.Z, ClientColor);
    }

    private Point3D World(double x, double y, double z) => new(x - _scene.Width / 2, y, z - _scene.Depth / 2);

    private void DrawFloor()
    {
        double w = _scene.Width / 2, d = _scene.Depth / 2;
        var mesh = new MeshGeometry3D
        {
            Positions = [new(-w, 0, -d), new(w, 0, -d), new(w, 0, d), new(-w, 0, d)],
            TextureCoordinates = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            TriangleIndices = [0, 2, 1, 0, 3, 2]
        };
        AddBoxModel(default, _scene.Width / 2, _scene.Depth / 2, _scene.Width + 0.2, 0.1, _scene.Depth + 0.2, -0.12, 0, Color.FromRgb(0x55, 0x58, 0x5C), 255);
        _model.Children.Add(new GeometryModel3D(mesh, Glowing(_heat)));
    }

    /// <summary>Not affected by the lights, so signal colours match the legend.</summary>
    private static MaterialGroup Glowing(Brush brush) => new() { Children = { new DiffuseMaterial(Brushes.Black), new EmissiveMaterial(brush) } };

    private void AddWall(Item item, SimWall w)
    {
        double dx = w.X2 - w.X1, dz = w.Z2 - w.Z1;
        AddBoxModel(item, (w.X1 + w.X2) / 2, (w.Z1 + w.Z2) / 2, Math.Sqrt(dx * dx + dz * dz), SimScene.WallHeight, 0.12, 0,
            -Math.Atan2(dz, dx) * 180 / Math.PI, MaterialColor(w.Material), w.Material == SimMaterial.Glass ? (byte)0x58 : (byte)0xA0);
    }

    /// <summary>A box standing at height y, centred on (x, z) and turned around the vertical axis.</summary>
    private void AddBoxModel(Item item, double x, double z, double width, double height, double depth, double y, double angle, Color color, byte alpha)
    {
        if (item.Kind != Kind.None && item == _selected) (color, alpha) = (SelectedColor, Math.Max(alpha, (byte)0xC0));
        color.A = alpha;
        var model = new GeometryModel3D(UnitBox, new DiffuseMaterial(new SolidColorBrush(color)))
        {
            Transform = Placed(World(x, y, z), width, Math.Max(height, 0.001), depth, new(0, 1, 0), angle)
        };
        _model.Children.Add(model);
        if (item.Kind != Kind.None) _items[model] = item;
    }

    private void AddBeam(Point3D from, Point3D to, double thickness, Color color)
    {
        var v = to - from;
        if (v.Length < 0.01) return;
        // The unit box stands upright: stretch it to length, then tip it into the direction of the beam.
        var upright = new Vector3D(0, 1, 0);
        var axis = Vector3D.CrossProduct(upright, v);
        if (axis.Length < 1e-6) axis = new(1, 0, 0);
        _model.Children.Add(new GeometryModel3D(UnitBox, Glowing(new SolidColorBrush(color)))
        {
            Transform = Placed(from, thickness, v.Length, thickness, axis, Vector3D.AngleBetween(upright, v))
        });
    }

    private static Transform3DGroup Placed(Point3D at, double width, double height, double depth, Vector3D axis, double angle) => new()
    {
        Children =
        {
            new ScaleTransform3D(width, height, depth),
            new RotateTransform3D(new AxisAngleRotation3D(axis, angle)),
            new TranslateTransform3D(at.X, at.Y, at.Z)
        }
    };

    private static readonly MeshGeometry3D UnitBox = CreateUnitBox();

    /// <summary>1 x 1 x 1, standing on the origin. Each face has its own corners, for flat shading.</summary>
    private static MeshGeometry3D CreateUnitBox()
    {
        var mesh = new MeshGeometry3D();
        foreach (var n in new Vector3D[] { new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1) })
        {
            var u = n.Y != 0 ? new Vector3D(1, 0, 0) : new Vector3D(0, 1, 0);
            var v = Vector3D.CrossProduct(n, u);
            var centre = new Point3D(0, 0.5, 0) + n / 2;
            var first = mesh.Positions.Count;
            foreach (var corner in new[] { -u - v, u - v, u + v, -u + v })
            {
                mesh.Positions.Add(centre + corner / 2);
                mesh.Normals.Add(n);
            }
            foreach (var i in new[] { 0, 1, 2, 0, 2, 3 }) mesh.TriangleIndices.Add(first + i);
        }
        mesh.Freeze();
        return mesh;
    }

    private void AddLabel(string text, double x, double y, double z, Color color, bool below = false)
    {
        if (Project(World(x, y, z)) is not { } p) return;
        color.A = 0xE0;
        var label = new Border
        {
            Background = new SolidColorBrush(color),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 2),
            Child = new TextBlock { Text = text, FontSize = 12, Foreground = Brushes.White }
        };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(label, p.X - label.DesiredSize.Width / 2);
        Canvas.SetTop(label, below ? p.Y + 4 : p.Y - label.DesiredSize.Height);
        Labels.Children.Add(label);
    }
}
