using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace TransLog.Geo;

/// <summary>
/// Runs once when the site starts, in the background (it never holds up start-up): creates the state tables,
/// opens the first database connection and answers two real lookups, so the JIT, the connection pool, the query
/// plan and the spatial index pages are ready before TransLog's first request arrives.
/// Off in tests (the worker switch is off there too).
/// </summary>
public sealed class WarmUp(Lookup lookup, IOptions<GeoOptions> options, ILogger<WarmUp> log) : BackgroundService
{
    // A city (many roads, small distances) and a remote spot (few roads, the wide place search).
    private static readonly (double Lat, double Lon)[] Points = { (-26.2041, 28.0473), (-24.9930, 31.5890) };

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.Value.WorkerEnabled) return;
        try
        {
            await Task.Yield();
            var watch = Stopwatch.StartNew();
            foreach (var (lat, lon) in Points)
            {
                // Null = no data imported yet; the state tables are still created and the connection opened.
                if (await lookup.ReverseAsync(lat, lon, stop) is null) break;
            }
            log.LogInformation("Warm-up done in {Ms} ms", watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            log.LogWarning(e, "Warm-up failed; the first request will do the same work instead");
        }
    }
}
