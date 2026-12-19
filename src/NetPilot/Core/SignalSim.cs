namespace NetPilot.Core;

public enum SimMaterial { Drywall, Wood, Glass, Brick, Concrete, Metal }
public enum SimBand { Ghz24, Ghz5, Ghz6 }

// Positions are metres on the floor: X to the right, Z towards the viewer, (0, 0) in the far left corner.
public sealed record SimWall(double X1, double Z1, double X2, double Z2, SimMaterial Material);
/// <summary>Furniture and the like: a box standing on the floor, positioned by its centre.</summary>
public sealed record SimBox(double X, double Z, double Width, double Depth, double Height, SimMaterial Material);
/// <param name="PowerDbm">Radiated power including antenna gain (EIRP).</param>
public sealed record SimAp(double X, double Z, double Height, double PowerDbm);
public sealed record SimClient(double X, double Z, double Height);

/// <summary>A room with access points, one client and obstacles. Immutable, so it can be saved from any thread.</summary>
public sealed record SimScene
{
    public const double WallHeight = 2.7, MinRoom = 3, MaxRoom = 40;
    public const int MaxAps = 6, MaxObstacles = 60;

    public double Width { get; init; } = 10;
    public double Depth { get; init; } = 8;
    public SimBand Band { get; init; } = SimBand.Ghz5;
    public IReadOnlyList<SimWall> Walls { get; init; } = [];
    public IReadOnlyList<SimBox> Boxes { get; init; } = [];
    public IReadOnlyList<SimAp> Aps { get; init; } = [];
    public SimClient Client { get; init; } = new(8, 6.5, 0.8);

    public static SimScene Example { get; } = new()
    {
        Walls =
        [
            new(6, 0, 6, 3, SimMaterial.Brick), new(6, 4, 6, 8, SimMaterial.Brick), // a doorway in between
            new(6, 4, 10, 4, SimMaterial.Drywall)
        ],
        Boxes = [new(3, 7.5, 1.6, 0.6, 1.9, SimMaterial.Wood)],
        Aps = [new(1.5, 1.5, 1.2, 23)]
    };

    /// <summary>Makes a scene from a hand-edited or older file safe to draw; also pulls everything inside a smaller room.</summary>
    public SimScene Normalize()
    {
        double w = Fit(Width, MinRoom, MaxRoom), d = Fit(Depth, MinRoom, MaxRoom);
        return this with
        {
            Width = w,
            Depth = d,
            Walls = [.. (Walls ?? []).OfType<SimWall>().Take(MaxObstacles)
                .Select(x => x with { X1 = Fit(x.X1, 0, w), X2 = Fit(x.X2, 0, w), Z1 = Fit(x.Z1, 0, d), Z2 = Fit(x.Z2, 0, d) })
                .Where(x => Math.Abs(x.X1 - x.X2) + Math.Abs(x.Z1 - x.Z2) > 0.1)],
            Boxes = [.. (Boxes ?? []).OfType<SimBox>().Take(MaxObstacles).Select(x => x with
            {
                X = Fit(x.X, 0, w), Z = Fit(x.Z, 0, d),
                Width = Fit(x.Width, 0.2, 5), Depth = Fit(x.Depth, 0.2, 5), Height = Fit(x.Height, 0.2, WallHeight)
            })],
            Aps = [.. (Aps ?? []).OfType<SimAp>().Take(MaxAps).Select(x => x with
            {
                X = Fit(x.X, 0, w), Z = Fit(x.Z, 0, d), Height = Fit(x.Height, 0, WallHeight), PowerDbm = Fit(x.PowerDbm, 0, 36)
            })],
            Client = Client is { } c ? new(Fit(c.X, 0, w), Fit(c.Z, 0, d), Fit(c.Height, 0, WallHeight)) : new(w / 2, d / 2, 0.8)
        };
    }

    private static double Fit(double v, double min, double max) => double.IsFinite(v) ? Math.Clamp(v, min, max) : min;
}

/// <param name="Crossed">Walls and objects in the way.</param>
/// <param name="ObstacleDb">What they cost in total.</param>
public readonly record struct SimLink(double Rssi, double Distance, int Crossed, double ObstacleDb);

/// <summary>
/// Multi-wall model: free-space loss plus a fixed loss for each obstacle on the straight line. Reflections, interference
/// and antenna patterns are left out, so results are rough estimates.
/// </summary>
public static class SignalSim
{
    /// <summary>Typical one-way loss in dB at 2.4, 5 and 6 GHz.</summary>
    public static double LossDb(SimMaterial material, SimBand band)
    {
        var (a, b, c) = material switch
        {
            SimMaterial.Drywall => (3, 4, 5),
            SimMaterial.Wood => (4, 6, 7),
            SimMaterial.Glass => (3, 6, 7),
            SimMaterial.Brick => (8, 14, 16),
            SimMaterial.Concrete => (15, 25, 28),
            _ => (30, 35, 38)
        };
        return band switch { SimBand.Ghz24 => a, SimBand.Ghz5 => b, _ => c };
    }

    private static double FrequencyMhz(SimBand band) => band switch { SimBand.Ghz24 => 2440, SimBand.Ghz5 => 5500, _ => 6200 };

    public static SimLink Link(SimScene s, SimAp ap, double x, double z, double height)
    {
        double dx = x - ap.X, dy = height - ap.Height, dz = z - ap.Z;
        var distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        var crossed = 0;
        double loss = 0;
        foreach (var w in s.Walls)
            if (Crosses(ap.X, ap.Z, x, z, w)) { crossed++; loss += LossDb(w.Material, s.Band); }
        foreach (var b in s.Boxes)
            if (Passes(ap, dx, dy, dz, b)) { crossed++; loss += LossDb(b.Material, s.Band); }
        // Free-space formula; below half a metre it no longer holds.
        var free = 20 * Math.Log10(Math.Max(distance, 0.5)) + 20 * Math.Log10(FrequencyMhz(s.Band)) - 27.55;
        return new(ap.PowerDbm - free - loss, distance, crossed, loss);
    }

    /// <summary>Signal of the strongest access point, or null without any.</summary>
    public static double? Best(SimScene s, double x, double z, double height)
    {
        double? best = null;
        foreach (var ap in s.Aps)
            if (Link(s, ap, x, z, height).Rssi is var r && !(best >= r)) best = r;
        return best;
    }

    /// <summary>Where on the line from the access point through the client the signal would be closest to
    /// <paramref name="rssi"/>; of equally good places, the one nearest to the client.</summary>
    public static (double X, double Z) Locate(SimScene s, SimAp ap, double rssi)
    {
        double dx = s.Client.X - ap.X, dz = s.Client.Z - ap.Z;
        var now = Math.Sqrt(dx * dx + dz * dz);
        if (now < 0.01)
        {
            // Right on the access point there is no line yet: head for the middle of the room.
            (dx, dz) = (s.Width / 2 - ap.X, s.Depth / 2 - ap.Z);
            if (Math.Abs(dx) + Math.Abs(dz) < 0.01) (dx, dz) = (1, 0);
        }
        var length = Math.Sqrt(dx * dx + dz * dz);
        (dx, dz) = (dx / length, dz / length);

        const double step = 0.05;
        var best = (Error: double.MaxValue, Away: 0.0, X: s.Client.X, Z: s.Client.Z);
        for (var d = step; ; d += step)
        {
            double x = ap.X + dx * d, z = ap.Z + dz * d;
            if (x < 0 || z < 0 || x > s.Width || z > s.Depth) break;
            var (error, away) = (Math.Abs(Link(s, ap, x, z, s.Client.Height).Rssi - rssi), Math.Abs(d - now));
            if (error < best.Error - 1e-6 || error < best.Error + 1e-6 && away < best.Away) best = (error, away, x, z);
        }
        return (best.X, best.Z);
    }

    /// <summary>Centimetres below a metre, metres from there on.</summary>
    public static string DistanceText(double metres) => Math.Round(metres * 100) < 100 ? $"{metres * 100:0} cm" : $"{metres:0.0} m";

    private static bool Crosses(double ax, double az, double bx, double bz, SimWall w)
    {
        static double Side(double px, double pz, double qx, double qz, double rx, double rz) => (qx - px) * (rz - pz) - (qz - pz) * (rx - px);
        return Side(ax, az, bx, bz, w.X1, w.Z1) > 0 != Side(ax, az, bx, bz, w.X2, w.Z2) > 0
            && Side(w.X1, w.Z1, w.X2, w.Z2, ax, az) > 0 != Side(w.X1, w.Z1, w.X2, w.Z2, bx, bz) > 0;
    }

    /// <summary>Slab test in three dimensions, so a signal can pass over low furniture.</summary>
    private static bool Passes(SimAp ap, double dx, double dy, double dz, SimBox b)
    {
        double from = 0, to = 1;
        return Clip(ap.X, dx, b.X - b.Width / 2, b.X + b.Width / 2, ref from, ref to)
            && Clip(ap.Height, dy, 0, b.Height, ref from, ref to)
            && Clip(ap.Z, dz, b.Z - b.Depth / 2, b.Z + b.Depth / 2, ref from, ref to);

        static bool Clip(double start, double delta, double min, double max, ref double from, ref double to)
        {
            if (Math.Abs(delta) < 1e-9) return start > min && start < max;
            double a = (min - start) / delta, b = (max - start) / delta;
            from = Math.Max(from, Math.Min(a, b));
            to = Math.Min(to, Math.Max(a, b));
            return from < to;
        }
    }
}
