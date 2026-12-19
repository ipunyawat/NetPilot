using System.Windows;
using System.Windows.Threading;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>
/// Moves the client with the real signal. Signal strength tells distance but not direction, so the place where the user
/// put the client is taken as true, and from there it only moves along the line from the access point.
/// </summary>
public partial class SimulationView
{
    private const double Smoothing = 0.4; // weight of a new reading; single readings jump by several dB
    private readonly DispatcherTimer _glide = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private (double X, double Z) _liveTarget;
    private double? _liveRssi;
    private int _liveAp;
    /// <summary>What rounding and the limits of the AP's power leave between estimate and reality at the reference
    /// position; without it the client would creep away from there under a steady signal.</summary>
    private double _liveOffset;
    /// <summary>The user moved something by hand: the new layout becomes the reference at the next reading.</summary>
    private bool _reanchor;

    private bool LiveOn => Live.IsChecked == true;

    private void OnLive(object sender, RoutedEventArgs e)
    {
        _glide.Stop();
        _liveRssi = null;
        _reanchor = false;
        if (!LiveOn)
        {
            SceneChanged?.Invoke(_scene); // where it ended up; not saved while moving
            return;
        }
        if (_measured is null || _scene.Aps.Count == 0) { _reanchor = true; return; }
        MatchReal();
        Anchor(_measured.Value.Rssi);
    }

    private void Anchor(double rssi)
    {
        _reanchor = false;
        _liveRssi = rssi;
        _liveAp = StrongestAp(_scene);
        _liveOffset = LinkTo(_scene.Aps[_liveAp]).Rssi - rssi;
    }

    /// <summary>Called with every new reading of the real signal.</summary>
    private void Track()
    {
        if (_measured is not var (_, rssi, band)) { _liveRssi = null; return; }
        if (_drag != Drag.None || _scene.Aps.Count == 0) return;

        if (_reanchor || _scene.Band != band || _liveAp >= _scene.Aps.Count)
        {
            _glide.Stop();
            _scene = Matched(_scene with { Band = band }, rssi, out _).Normalize();
            Anchor(rssi);
            Refresh();
            return;
        }
        _liveRssi = _liveRssi is { } old ? old + (rssi - old) * Smoothing : rssi;
        _liveTarget = SignalSim.Locate(_scene, _scene.Aps[_liveAp], _liveRssi.Value + _liveOffset);
        _glide.Start();
    }

    private void OnGlide()
    {
        if (_drag != Drag.None || _reanchor) { _glide.Stop(); return; }
        double dx = _liveTarget.X - _scene.Client.X, dz = _liveTarget.Z - _scene.Client.Z;
        var done = !IsVisible || Math.Abs(dx) + Math.Abs(dz) < 0.02;
        var step = done ? 1 : 0.2;
        _scene = _scene with { Client = _scene.Client with { X = _scene.Client.X + dx * step, Z = _scene.Client.Z + dz * step } };
        if (done) _glide.Stop();
        if (!IsVisible) return;
        Draw(); // the floor colours do not depend on where the client is
        ShowPanel();
    }
}
