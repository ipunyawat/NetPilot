using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace NetPilot.Core;

public enum SpeedPhase { Connecting, Download, Upload, Done, Failed }

/// <summary>Progress and result of one test. Only touched on the UI thread.</summary>
public sealed class SpeedState
{
    public SpeedPhase Phase { get; set; } = SpeedPhase.Connecting;
    public double? DownMbps { get; set; }
    public double? UpMbps { get; set; }
    /// <summary>Live values of the phase being drawn.</summary>
    public IReadOnlyList<double> Points { get; set; } = [];
    public long BytesUsed { get; set; }
    public DateTime FinishedAt { get; set; }
    /// <summary>Every server refused because of too many recent tests; set to when to try again.</summary>
    public DateTime? RetryAt { get; set; }
    /// <summary>Name of the server measured against. Results from different servers are not comparable.</summary>
    public string? Server { get; set; }
    public bool Running => Phase is SpeedPhase.Connecting or SpeedPhase.Download or SpeedPhase.Upload;
}

/// <summary>Turns a running byte counter into a live speed and a final average.</summary>
public sealed class SpeedMeter
{
    /// <summary>TCP is still ramping up at the start; that part is left out of the final average.</summary>
    public const double WarmupSeconds = 2;
    private readonly List<(double Time, long Bytes)> _samples = [(0, 0)];

    public void Add(double seconds, long totalBytes) => _samples.Add((seconds, totalBytes));
    /// <summary>Speed over the last second.</summary>
    public double LiveMbps => Between(_samples[^1].Time - 1);
    public double AverageMbps => Between(WarmupSeconds);

    private double Between(double from)
    {
        var end = _samples[^1];
        var start = _samples.LastOrDefault(s => s.Time <= from && s.Time < end.Time, _samples[0]);
        return end.Time <= start.Time ? 0 : (end.Bytes - start.Bytes) * 8 / 1e6 / (end.Time - start.Time);
    }
}

public sealed record SpeedServer(string Name, string DownloadUrl, string UploadUrl);

/// <summary>The server answered 429.</summary>
public sealed class RateLimitedException(DateTime retryAt) : Exception($"Rate limited until {retryAt:HH:mm:ss}")
{
    public DateTime RetryAt { get; } = retryAt;
}

/// <summary>
/// Download then upload against a public speed test server, over parallel connections tied to one adapter.
/// A server that answers 429 is left alone until its Retry-After has passed, and the next one is used instead. Binding the source address is not enough for TCP: network filter software can re-send the data packets
/// along the default route with another source address, which stalls the connection. IP_UNICAST_IF prevents that.
/// </summary>
public static class SpeedTest
{
    // Few, large requests: servers count them. Cloudflare answers 403 from 100 MB.
    private const int Streams = 4, RequestBytes = 90_000_000;
    /// <summary>In order of preference.</summary>
    public static readonly IReadOnlyList<SpeedServer> Servers =
    [
        new("Cloudflare", $"https://speed.cloudflare.com/__down?bytes={RequestBytes}", "https://speed.cloudflare.com/__up"),
        new("Apple", "https://mensura.cdn-apple.com/api/v1/gm/large", "https://mensura.cdn-apple.com/api/v1/gm/slurp")
    ];
    /// <summary>When each refusing server may be asked again. Only touched on the UI thread.</summary>
    private static readonly Dictionary<SpeedServer, DateTime> Cooldown = [];
    private const SocketOptionName IP_UNICAST_IF = (SocketOptionName)31;
    private static readonly TimeSpan PhaseLength = TimeSpan.FromSeconds(7);

    /// <summary>Set while every server is refusing.</summary>
    public static DateTime? BlockedUntil =>
        Servers.Min(s => Cooldown.GetValueOrDefault(s)) is var until && until > DateTime.Now ? until : null;

    /// <summary>How long to stay away after a 429. Kept within reason whatever the server says.</summary>
    public static TimeSpan RetryDelay(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        var delay = header?.Delta ?? header?.Date - now ?? TimeSpan.FromSeconds(60);
        return TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 5, 3600));
    }

    /// <summary>Call on the UI thread: <paramref name="state"/> is updated and <paramref name="changed"/> raised there.</summary>
    /// <param name="prefer">Name of the server to try first, so two adapters can be measured against the same one.</param>
    /// <exception cref="RateLimitedException">Every server is refusing.</exception>
    public static async Task Run(IPAddress source, uint interfaceIndex, SpeedState state, Action changed, string? prefer, CancellationToken ct)
    {
        using var http = CreateClient(source, interfaceIndex);
        foreach (var server in Servers.OrderByDescending(s => s.Name == prefer))
        {
            if (Cooldown.GetValueOrDefault(server) > DateTime.Now) continue;
            // Both directions start over on the next server: one result never mixes two servers.
            state.Server = server.Name;
            state.Phase = SpeedPhase.Connecting;
            state.DownMbps = state.UpMbps = null;
            state.Points = [];
            try
            {
                state.DownMbps = await Measure(SpeedPhase.Download, (add, t) => Download(http, server, add, t), v => state.DownMbps = v, state, changed, ct);
                state.UpMbps = await Measure(SpeedPhase.Upload, (add, t) => Upload(http, server, add, t), v => state.UpMbps = v, state, changed, ct);
            }
            catch (RateLimitedException e)
            {
                Cooldown[server] = e.RetryAt;
                Log.Info($"Speed test: {server.Name} is rate limiting until {e.RetryAt:HH:mm:ss}");
                continue;
            }
            state.Phase = SpeedPhase.Done;
            state.FinishedAt = DateTime.Now;
            changed();
            return;
        }
        throw new RateLimitedException(Servers.Min(s => Cooldown.GetValueOrDefault(s)));
    }

    private static HttpClient CreateClient(IPAddress source, uint interfaceIndex) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, IP_UNICAST_IF, IPAddress.HostToNetworkOrder((int)interfaceIndex));
                socket.Bind(new IPEndPoint(source, 0));
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, true);
            }
            catch { socket.Dispose(); throw; }
        }
    })
    { Timeout = Timeout.InfiniteTimeSpan }; // HTTP/1.1 by default: one TCP connection per stream

    private static async Task<double> Measure(SpeedPhase phase, Func<Action<int>, CancellationToken, Task> transfer,
        Action<double> live, SpeedState state, Action changed, CancellationToken ct)
    {
        long total = 0;
        var usedBefore = state.BytesUsed;
        var meter = new SpeedMeter();
        var points = new List<double>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        var workers = Enumerable.Range(0, Streams).Select(_ => Task.Run(async () =>
        {
            while (!token.IsCancellationRequested) await transfer(n => Interlocked.Add(ref total, n), token);
        })).ToList();

        state.Phase = phase;
        var clock = Stopwatch.StartNew();
        try
        {
            while (clock.Elapsed < PhaseLength)
            {
                await Task.Delay(200, ct);
                var bytes = Interlocked.Read(ref total);
                meter.Add(clock.Elapsed.TotalSeconds, bytes);
                points.Add(meter.LiveMbps);
                live(meter.LiveMbps);
                state.Points = [.. points];
                state.BytesUsed = usedBefore + bytes;
                changed();
                // Any stream failing (adapter gone, server refusing) would make the number wrong, so fail the test.
                if (workers.Find(w => w.IsCompleted) is { } failed) await failed;
            }
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(workers); }
            catch (Exception) { /* cancelled, or already reported above */ }
        }
        if (total == 0) throw new IOException("No data was transferred");
        return meter.AverageMbps;
    }

    private static async Task Download(HttpClient http, SpeedServer server, Action<int> add, CancellationToken ct)
    {
        using var response = await http.GetAsync(server.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        Check(response);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;) add(n);
    }

    private static async Task Upload(HttpClient http, SpeedServer server, Action<int> add, CancellationToken ct)
    {
        using var content = new CountingContent(add);
        using var response = await http.PostAsync(server.UploadUrl, content, ct);
        Check(response);
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RateLimitedException(DateTime.Now + RetryDelay(response.Headers.RetryAfter, DateTimeOffset.Now));
        response.EnsureSuccessStatusCode();
    }

    private sealed class CountingContent(Action<int> add) : HttpContent
    {
        private static readonly byte[] Block = new byte[50_000];
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            for (var sent = 0; sent < RequestBytes; sent += Block.Length)
            {
                await stream.WriteAsync(Block, ct);
                add(Block.Length);
            }
        }

        protected override bool TryComputeLength(out long length) { length = RequestBytes; return true; }
    }
}
