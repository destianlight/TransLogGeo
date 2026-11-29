using Microsoft.Extensions.Options;

namespace TransLog.Geo;

/// <summary>
/// Runs the import one batch at a time (pausing BatchPauseSeconds between batches) and,
/// when idle, checks the release for new data. Progress is in the database, so after a
/// restart (or Plesk stopping an idle site) it carries on where it was.
/// </summary>
public sealed class GeoWorker(Importer importer, IOptions<GeoOptions> options, ILogger<GeoWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.Value.WorkerEnabled) return;
        try { await Task.Delay(TimeSpan.FromSeconds(10), stop); }
        catch (OperationCanceledException) { return; }

        while (!stop.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(1);
            try
            {
                var step = await importer.StepAsync(stop);
                if (step == StepResult.Batch) wait = TimeSpan.FromSeconds(Math.Max(0, options.Value.BatchPauseSeconds));
                else if (step == StepResult.Moved) wait = TimeSpan.FromSeconds(1);
                else if (step == StepResult.Idle && await importer.CheckDueAsync(stop))
                {
                    var note = await importer.CheckAsync("schedule", stop);
                    log.LogInformation("Data check: {Note}", note);
                    wait = TimeSpan.FromSeconds(5);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                log.LogWarning(e, "Geo worker step failed");
            }

            try { await Task.Delay(wait, stop); }
            catch (OperationCanceledException) { return; }
        }
    }
}
