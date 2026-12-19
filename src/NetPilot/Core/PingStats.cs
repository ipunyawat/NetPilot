namespace NetPilot.Core;

/// <summary>Rolling window of the last 20 ping results.</summary>
public sealed class PingStats
{
    private const int Capacity = 20;
    private readonly Queue<int?> _samples = new();
    public int ConsecutiveFails { get; private set; }
    public bool HasSamples => _samples.Count > 0;

    public void Add(int? ms)
    {
        _samples.Enqueue(ms);
        if (_samples.Count > Capacity) _samples.Dequeue();
        ConsecutiveFails = ms is null ? ConsecutiveFails + 1 : 0;
    }

    public PingInfo? Info
    {
        get
        {
            if (_samples.Count == 0) return null;
            var ok = _samples.Where(s => s is not null).Select(s => (double)s!.Value).ToList();
            double? jitter = ok.Count < 2 ? null : ok.Zip(ok.Skip(1), (a, b) => Math.Abs(a - b)).Average();
            return new PingInfo(_samples.Last(), ok.Count == 0 ? null : ok.Average(), jitter,
                100.0 * (_samples.Count - ok.Count) / _samples.Count);
        }
    }
}
