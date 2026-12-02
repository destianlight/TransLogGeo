using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace TransLog.Geo;

public enum StepResult
{
    /// <summary>No import is running.</summary>
    Idle,
    /// <summary>One batch of rows was loaded: pause before the next.</summary>
    Batch,
    /// <summary>A stage finished (download, index, swap or end of a file).</summary>
    Moved,
    /// <summary>The step failed; it is tried again (up to 5 times).</summary>
    Failed,
}

public sealed record ImportJob(
    int Id, string Status, string Stage, int RowsDone, int Skipped, int Attempts,
    DateTime? DataDate, string? Region, int? RoadsTotal, int? PlacesTotal, int? AreasTotal,
    string Reason, DateTime CreatedAt, DateTime UpdatedAt, DateTime? FinishedAt, string? Error, int? PoisTotal = null);

public sealed record GeoState(
    DateTime? DataDate, string? Region, int Roads, int Places, int Areas,
    DateTime? ImportedAt, DateTime? LastCheckAt, string? LastCheckNote, DateTime? LastDispatchAt, int Pois = 0);

public sealed record JobView(
    int Id, string Status, string Stage, int RowsDone, int? StageTotal, int Skipped, int Attempts,
    string Reason, DateTime CreatedAt, DateTime UpdatedAt, DateTime? FinishedAt, string? Error);

public sealed record StatusView(
    bool Ok, string? DataDate, string? Region, int Roads, int Places, int Areas,
    DateTime? ImportedAt, DateTime? LastCheckAt, string? LastCheckNote, DateTime? LastDispatchAt,
    JobView? Job, string Attribution, int Pois = 0);

/// <summary>
/// Imports the places-data release in small batches and keeps track of where it is
/// (ImportJob row). Lookups use the old tables until the new ones are swapped in.
/// Stages: download → roads → places → pois (fuel, toll, tyres, repair, truck stops) → areas → index → swap → done.
/// </summary>
public sealed class Importer(
    Db db, Schema schema, IServiceProvider services, IOptions<GeoOptions> options,
    TimeProvider time, ILogger<Importer> log)
{
    public const int MaxAttempts = 5;
    public const string Attribution = "© OpenStreetMap contributors";

    private readonly SemaphoreSlim _step = new(1, 1);
    private CsvCursor? _cursor;

    private GeoOptions O => options.Value;
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private IPlacesSource Source => services.GetRequiredService<IPlacesSource>();
    private IWorkflowDispatcher Dispatcher => services.GetRequiredService<IWorkflowDispatcher>();

    // ---------- tables ----------

    private const string DropNewSql = """
        IF OBJECT_ID(N'dbo.GeoRoad_New') IS NOT NULL DROP TABLE dbo.GeoRoad_New;
        IF OBJECT_ID(N'dbo.GeoPlace_New') IS NOT NULL DROP TABLE dbo.GeoPlace_New;
        IF OBJECT_ID(N'dbo.GeoPoi_New') IS NOT NULL DROP TABLE dbo.GeoPoi_New;
        IF OBJECT_ID(N'dbo.GeoArea_New') IS NOT NULL DROP TABLE dbo.GeoArea_New;
        """;

    // Primary keys are not named: SQL Server gives each one a unique name, so _New and the live tables never clash.
    private const string CreateNewSql = DropNewSql + """
        CREATE TABLE dbo.GeoRoad_New(
            Id int IDENTITY NOT NULL PRIMARY KEY,
            OsmId bigint NOT NULL,
            Highway varchar(30) NOT NULL,
            Name nvarchar(300) NOT NULL,
            Ref nvarchar(100) NOT NULL,
            Shape geography NOT NULL);
        CREATE TABLE dbo.GeoPlace_New(
            Id int IDENTITY NOT NULL PRIMARY KEY,
            OsmId bigint NOT NULL,
            Kind varchar(30) NOT NULL,
            Name nvarchar(300) NOT NULL,
            Shape geography NOT NULL);
        CREATE TABLE dbo.GeoPoi_New(
            Id int IDENTITY NOT NULL PRIMARY KEY,
            OsmId varchar(30) NOT NULL,
            Kind varchar(30) NOT NULL,
            Name nvarchar(300) NOT NULL,
            Brand nvarchar(100) NOT NULL,
            Diesel bit NOT NULL,
            Shape geography NOT NULL);
        CREATE TABLE dbo.GeoArea_New(
            Id int IDENTITY NOT NULL PRIMARY KEY,
            OsmId varchar(30) NOT NULL,
            Level tinyint NOT NULL,
            Name nvarchar(300) NOT NULL,
            Shape geography NOT NULL);
        """;

    private const string SwapSql = """
        SET XACT_ABORT ON;
        BEGIN TRAN;
        IF OBJECT_ID(N'dbo.GeoRoad_Old') IS NOT NULL DROP TABLE dbo.GeoRoad_Old;
        IF OBJECT_ID(N'dbo.GeoPlace_Old') IS NOT NULL DROP TABLE dbo.GeoPlace_Old;
        IF OBJECT_ID(N'dbo.GeoPoi_Old') IS NOT NULL DROP TABLE dbo.GeoPoi_Old;
        IF OBJECT_ID(N'dbo.GeoArea_Old') IS NOT NULL DROP TABLE dbo.GeoArea_Old;
        IF OBJECT_ID(N'dbo.GeoRoad') IS NOT NULL EXEC sp_rename N'dbo.GeoRoad', N'GeoRoad_Old';
        IF OBJECT_ID(N'dbo.GeoPlace') IS NOT NULL EXEC sp_rename N'dbo.GeoPlace', N'GeoPlace_Old';
        IF OBJECT_ID(N'dbo.GeoPoi') IS NOT NULL EXEC sp_rename N'dbo.GeoPoi', N'GeoPoi_Old';
        IF OBJECT_ID(N'dbo.GeoArea') IS NOT NULL EXEC sp_rename N'dbo.GeoArea', N'GeoArea_Old';
        EXEC sp_rename N'dbo.GeoRoad_New', N'GeoRoad';
        EXEC sp_rename N'dbo.GeoPlace_New', N'GeoPlace';
        EXEC sp_rename N'dbo.GeoPoi_New', N'GeoPoi';
        EXEC sp_rename N'dbo.GeoArea_New', N'GeoArea';
        UPDATE dbo.GeoState SET DataDate = @date, Region = @region, Roads = @roads, Places = @places, Areas = @areas, Pois = @pois, ImportedAt = @now WHERE Id = 1;
        UPDATE dbo.ImportJob SET Status = 'Done', Stage = 'done', FinishedAt = @now, UpdatedAt = @now, Error = NULL WHERE Id = @id;
        COMMIT;
        """;

    private const string DropOldSql = """
        IF OBJECT_ID(N'dbo.GeoRoad_Old') IS NOT NULL DROP TABLE dbo.GeoRoad_Old;
        IF OBJECT_ID(N'dbo.GeoPlace_Old') IS NOT NULL DROP TABLE dbo.GeoPlace_Old;
        IF OBJECT_ID(N'dbo.GeoPoi_Old') IS NOT NULL DROP TABLE dbo.GeoPoi_Old;
        IF OBJECT_ID(N'dbo.GeoArea_Old') IS NOT NULL DROP TABLE dbo.GeoArea_Old;
        """;

    /// <summary>One CSV file: a raw temp table filled by SqlBulkCopy, then turned into geography in SQL.</summary>
    private sealed record Loader(
        string File, string Next, string RawSql, string InsertSql, string RowSql,
        Func<DataTable> NewTable, Func<CsvCursor, Func<string[], object?[]?>> Mapper);

    private static DataTable Table(params (string Name, Type Type)[] cols)
    {
        var t = new DataTable();
        foreach (var (name, type) in cols) t.Columns.Add(name, type);
        return t;
    }

    private static readonly Dictionary<string, Loader> Loaders = new()
    {
        ["roads"] = new Loader(
            "roads.csv.gz", "places",
            "CREATE TABLE #raw(OsmId bigint NOT NULL, Highway varchar(30) NOT NULL, Name nvarchar(300) NOT NULL, Ref nvarchar(100) NOT NULL, Wkt nvarchar(max) NOT NULL);",
            "INSERT dbo.GeoRoad_New(OsmId, Highway, Name, Ref, Shape) SELECT OsmId, Highway, Name, Ref, geography::STGeomFromText(Wkt, 4326).MakeValid() FROM #raw;",
            "INSERT dbo.GeoRoad_New(OsmId, Highway, Name, Ref, Shape) VALUES (@p0, @p1, @p2, @p3, geography::STGeomFromText(@p4, 4326).MakeValid());",
            () => Table(("OsmId", typeof(long)), ("Highway", typeof(string)), ("Name", typeof(string)), ("Ref", typeof(string)), ("Wkt", typeof(string))),
            cur =>
            {
                int id = cur.Col("osm_id"), hw = cur.Col("highway"), name = cur.Col("name"), rf = cur.Col("ref"), wkt = cur.Col("wkt");
                return row =>
                {
                    var w = CsvCursor.Field(row, wkt);
                    if (w.Length == 0) return null;
                    return [long.Parse(CsvCursor.Field(row, id)), CsvCursor.Cut(CsvCursor.Field(row, hw), 30),
                        CsvCursor.Cut(CsvCursor.Field(row, name), 300), CsvCursor.Cut(CsvCursor.Field(row, rf), 100), w];
                };
            }),
        ["places"] = new Loader(
            "places.csv.gz", "pois",
            "CREATE TABLE #raw(OsmId bigint NOT NULL, Kind varchar(30) NOT NULL, Name nvarchar(300) NOT NULL, Lon float NOT NULL, Lat float NOT NULL);",
            "INSERT dbo.GeoPlace_New(OsmId, Kind, Name, Shape) SELECT OsmId, Kind, Name, geography::Point(Lat, Lon, 4326) FROM #raw;",
            "INSERT dbo.GeoPlace_New(OsmId, Kind, Name, Shape) VALUES (@p0, @p1, @p2, geography::Point(@p4, @p3, 4326));",
            () => Table(("OsmId", typeof(long)), ("Kind", typeof(string)), ("Name", typeof(string)), ("Lon", typeof(double)), ("Lat", typeof(double))),
            cur =>
            {
                int id = cur.Col("osm_id"), kind = cur.Col("place"), name = cur.Col("name"), lon = cur.Col("lon"), lat = cur.Col("lat");
                return row =>
                {
                    double x = CsvCursor.Num(CsvCursor.Field(row, lon)), y = CsvCursor.Num(CsvCursor.Field(row, lat));
                    if (Math.Abs(y) > 90 || Math.Abs(x) > 180) return null;
                    return [long.Parse(CsvCursor.Field(row, id)), CsvCursor.Cut(CsvCursor.Field(row, kind), 30),
                        CsvCursor.Cut(CsvCursor.Field(row, name), 300), x, y];
                };
            }),
        ["pois"] = new Loader(
            "pois.csv.gz", "areas",
            "CREATE TABLE #raw(OsmId varchar(30) NOT NULL, Kind varchar(30) NOT NULL, Name nvarchar(300) NOT NULL, Brand nvarchar(100) NOT NULL, Diesel bit NOT NULL, Lon float NOT NULL, Lat float NOT NULL);",
            "INSERT dbo.GeoPoi_New(OsmId, Kind, Name, Brand, Diesel, Shape) SELECT OsmId, Kind, Name, Brand, Diesel, geography::Point(Lat, Lon, 4326) FROM #raw;",
            "INSERT dbo.GeoPoi_New(OsmId, Kind, Name, Brand, Diesel, Shape) VALUES (@p0, @p1, @p2, @p3, @p4, geography::Point(@p6, @p5, 4326));",
            () => Table(("OsmId", typeof(string)), ("Kind", typeof(string)), ("Name", typeof(string)), ("Brand", typeof(string)),
                ("Diesel", typeof(bool)), ("Lon", typeof(double)), ("Lat", typeof(double))),
            cur =>
            {
                int id = cur.Col("osm_id"), kind = cur.Col("kind"), name = cur.Col("name"), brand = cur.Col("brand"),
                    diesel = cur.Col("diesel"), lon = cur.Col("lon"), lat = cur.Col("lat");
                return row =>
                {
                    double x = CsvCursor.Num(CsvCursor.Field(row, lon)), y = CsvCursor.Num(CsvCursor.Field(row, lat));
                    if (Math.Abs(y) > 90 || Math.Abs(x) > 180) return null;
                    var n = CsvCursor.Field(row, name);
                    if (n.Length == 0) return null;
                    return [CsvCursor.Cut(CsvCursor.Field(row, id), 30), CsvCursor.Cut(CsvCursor.Field(row, kind), 30),
                        CsvCursor.Cut(n, 300), CsvCursor.Cut(CsvCursor.Field(row, brand), 100),
                        CsvCursor.Field(row, diesel) == "yes", x, y];
                };
            }),
        ["areas"] = new Loader(
            "areas.csv.gz", "index",
            "CREATE TABLE #raw(OsmId varchar(30) NOT NULL, Level tinyint NOT NULL, Name nvarchar(300) NOT NULL, Wkt nvarchar(max) NOT NULL);",
            // A ring drawn the "wrong" way round would mean the whole earth minus the area: turn it round.
            """
            INSERT dbo.GeoArea_New(OsmId, Level, Name, Shape)
            SELECT r.OsmId, r.Level, r.Name, CASE WHEN s.Shape.EnvelopeAngle() > 90 THEN s.Shape.ReorientObject() ELSE s.Shape END
            FROM #raw r CROSS APPLY (SELECT geography::STGeomFromText(r.Wkt, 4326).MakeValid() AS Shape) s;
            """,
            """
            INSERT dbo.GeoArea_New(OsmId, Level, Name, Shape)
            SELECT @p0, @p1, @p2, CASE WHEN s.Shape.EnvelopeAngle() > 90 THEN s.Shape.ReorientObject() ELSE s.Shape END
            FROM (SELECT geography::STGeomFromText(@p3, 4326).MakeValid() AS Shape) s;
            """,
            () => Table(("OsmId", typeof(string)), ("Level", typeof(byte)), ("Name", typeof(string)), ("Wkt", typeof(string))),
            cur =>
            {
                int id = cur.Col("osm_id"), lvl = cur.Col("admin_level"), name = cur.Col("name"), wkt = cur.Col("wkt");
                return row =>
                {
                    var w = CsvCursor.Field(row, wkt);
                    if (w.Length == 0) return null;
                    return [CsvCursor.Cut(CsvCursor.Field(row, id), 30), byte.Parse(CsvCursor.Field(row, lvl)),
                        CsvCursor.Cut(CsvCursor.Field(row, name), 300), w];
                };
            }),
    };

    // ---------- reading state ----------

    private const string JobCols = "Id, Status, Stage, RowsDone, Skipped, Attempts, DataDate, Region, RoadsTotal, PlacesTotal, AreasTotal, Reason, CreatedAt, UpdatedAt, FinishedAt, Error, PoisTotal";

    private static DateTime? D(SqlDataReader r, int i) => r.IsDBNull(i) ? null : DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);
    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static int? N(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    public static string Day(DateTime d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async Task<GeoState> GetStateAsync(CancellationToken ct)
    {
        await schema.EnsureAsync(ct);
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = Db.Command(conn, null,
            "SELECT DataDate, Region, Roads, Places, Areas, ImportedAt, LastCheckAt, LastCheckNote, LastDispatchAt, Pois FROM dbo.GeoState WHERE Id = 1;");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new GeoState(null, null, 0, 0, 0, null, null, null, null);
        return new GeoState(D(r, 0), S(r, 1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), D(r, 5), D(r, 6), S(r, 7), D(r, 8), r.GetInt32(9));
    }

    public async Task<ImportJob?> GetJobAsync(bool runningOnly, CancellationToken ct)
    {
        await schema.EnsureAsync(ct);
        await using var conn = await db.OpenAsync(ct);
        var where = runningOnly ? "WHERE Status = 'Running'" : "";
        await using var cmd = Db.Command(conn, null, $"SELECT TOP (1) {JobCols} FROM dbo.ImportJob {where} ORDER BY Id DESC;");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new ImportJob(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5),
            D(r, 6), S(r, 7), N(r, 8), N(r, 9), N(r, 10), r.GetString(11), D(r, 12)!.Value, D(r, 13)!.Value, D(r, 14), S(r, 15), N(r, 16));
    }

    public async Task<StatusView> StatusAsync(CancellationToken ct)
    {
        var s = await GetStateAsync(ct);
        var j = await GetJobAsync(false, ct);
        JobView? job = j is null ? null : new JobView(j.Id, j.Status, j.Stage, j.RowsDone,
            j.Stage switch { "roads" => j.RoadsTotal, "places" => j.PlacesTotal, "pois" => j.PoisTotal, "areas" => j.AreasTotal, _ => null },
            j.Skipped, j.Attempts, j.Reason, j.CreatedAt, j.UpdatedAt, j.FinishedAt, j.Error);
        return new StatusView(true, s.DataDate is { } d ? Day(d) : null, s.Region, s.Roads, s.Places, s.Areas,
            s.ImportedAt, s.LastCheckAt, s.LastCheckNote, s.LastDispatchAt, job, Attribution, s.Pois);
    }

    // ---------- starting, checking, cancelling ----------

    /// <summary>Starts an import unless one is running.</summary>
    public async Task<string> StartAsync(string reason, CancellationToken ct, PlacesInfo? info = null)
    {
        await schema.EnsureAsync(ct);
        const string sql = """
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @newId int = 0;
            IF NOT EXISTS (SELECT 1 FROM dbo.ImportJob WITH (UPDLOCK, HOLDLOCK) WHERE Status = 'Running')
            BEGIN
                INSERT dbo.ImportJob(Status, Stage, Reason, DataDate, Region, CreatedAt, UpdatedAt)
                VALUES ('Running', 'download', @reason, @date, @region, @now, @now);
                SET @newId = CAST(SCOPE_IDENTITY() AS int);
            END
            COMMIT;
            SELECT @newId;
            """;
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = Db.Command(conn, null, sql, 120,
            ("@reason", CsvCursor.Cut(reason, 100)), ("@date", info?.DataDateUtc), ("@region", info?.Region), ("@now", Now));
        var id = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        return id == 0 ? "An import is already running." : $"Import #{id} started.";
    }

    public async Task<string> CancelAsync(CancellationToken ct)
    {
        await _step.WaitAsync(ct);
        try
        {
            var job = await GetJobAsync(true, ct);
            if (job is null) return "No import is running.";
            await db.ExecAsync("UPDATE dbo.ImportJob SET Status = 'Cancelled', FinishedAt = @now, UpdatedAt = @now WHERE Id = @id AND Status = 'Running';",
                ct, 120, ("@now", Now), ("@id", job.Id));
            await CleanUpAsync(job.Id, ct);
            return $"Import #{job.Id} cancelled. The current data stays in use.";
        }
        finally { _step.Release(); }
    }

    /// <summary>
    /// Reads info.json of the release: starts an import when it is newer than the data in use.
    /// When the data is older than RefreshDays, asks GitHub to build new data (at most once a day).
    /// </summary>
    public async Task<string> CheckAsync(string reason, CancellationToken ct)
    {
        var state = await GetStateAsync(ct);
        string note = "";
        bool started = false;
        PlacesInfo? info = null;
        try { info = await Source.GetInfoAsync(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { note = "Could not read the release: " + e.Message; }

        if (info is null) { /* note says why */ }
        else if (await GetJobAsync(true, ct) is { } running) note = $"Import #{running.Id} is busy.";
        else if (state.DataDate is null || info.DataDateUtc > state.DataDate.Value.AddMinutes(1)
                 || (info.Pois > 0 && state.Pois == 0)) // points of interest are new in the release: load them even when the OSM date is the same
        {
            note = $"{await StartAsync(reason, ct, info)} New data of {Day(info.DataDateUtc)}.";
            started = true;
        }
        else note = $"Up to date (data of {Day(state.DataDate.Value)}).";

        var newest = info?.DataDateUtc ?? state.DataDate;
        bool old = newest is null || Now - newest.Value > TimeSpan.FromDays(O.RefreshDays);
        bool askedToday = state.LastDispatchAt is { } last && Now - last < TimeSpan.FromDays(1);
        var dispatchedAt = state.LastDispatchAt;
        if (!started && old && !askedToday)
        {
            if (Dispatcher.Configured)
            {
                try
                {
                    await Dispatcher.DispatchAsync(ct);
                    dispatchedAt = Now;
                    note += " Asked GitHub to build new data.";
                }
                catch (Exception e) when (!ct.IsCancellationRequested) { note += " GitHub: " + e.Message; }
            }
            else note += $" The data is older than {O.RefreshDays} days: run Build places data on GitHub (no GitHub token set).";
        }

        await db.ExecAsync("UPDATE dbo.GeoState SET LastCheckAt = @now, LastCheckNote = @note, LastDispatchAt = @asked WHERE Id = 1;",
            ct, 120, ("@now", Now), ("@note", CsvCursor.Cut(note, 400)), ("@asked", dispatchedAt));
        return note;
    }

    /// <summary>The /import page's "Ask GitHub" button.</summary>
    public async Task<string> DispatchNowAsync(CancellationToken ct)
    {
        await schema.EnsureAsync(ct);
        if (!Dispatcher.Configured) return "No GitHub token is set (secret GEO_GITHUB_TOKEN).";
        await Dispatcher.DispatchAsync(ct);
        await db.ExecAsync("UPDATE dbo.GeoState SET LastDispatchAt = @now WHERE Id = 1;", ct, 120, ("@now", Now));
        return "Asked GitHub to build new data. Geo checks again every 15 minutes for the next 3 hours.";
    }

    /// <summary>True when the worker should run CheckAsync (every CheckHours, or every 15 minutes after asking GitHub).</summary>
    public async Task<bool> CheckDueAsync(CancellationToken ct)
    {
        var s = await GetStateAsync(ct);
        if (s.LastCheckAt is null) return true;
        var every = s.LastDispatchAt is { } asked && Now - asked < TimeSpan.FromHours(3)
            ? TimeSpan.FromMinutes(15)
            : TimeSpan.FromHours(Math.Max(1, O.CheckHours));
        return Now - s.LastCheckAt.Value >= every;
    }

    // ---------- the work ----------

    /// <summary>Does one piece of the running import. The worker calls this in a loop.</summary>
    public async Task<StepResult> StepAsync(CancellationToken ct)
    {
        await schema.EnsureAsync(ct);
        await _step.WaitAsync(ct);
        try
        {
            var job = await GetJobAsync(true, ct);
            if (job is null)
            {
                DropCursor();
                return StepResult.Idle;
            }
            try
            {
                return job.Stage switch
                {
                    "download" => await DownloadAsync(job, ct),
                    "pois" when (job.PoisTotal ?? 0) == 0 => await SkipStageAsync(job, "areas", ct), // an older release has no fuel stations
                    "roads" or "places" or "pois" or "areas" => await LoadBatchAsync(job, Loaders[job.Stage], ct),
                    "index" => await IndexAsync(job, ct),
                    "swap" => await SwapAsync(job, ct),
                    _ => throw new InvalidOperationException($"Unknown stage '{job.Stage}'."),
                };
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                DropCursor();
                log.LogWarning(e, "Import #{Id} failed at {Stage}", job.Id, job.Stage);
                await FailAsync(job, e.Message, CancellationToken.None);
                return StepResult.Failed;
            }
        }
        finally { _step.Release(); }
    }

    private string JobDir(int id) => Path.Combine(O.FilesRoot, $"job{id}");

    private async Task<StepResult> DownloadAsync(ImportJob job, CancellationToken ct)
    {
        var dir = JobDir(job.Id);
        Directory.CreateDirectory(dir);
        var infoPath = Path.Combine(dir, "info.json");
        if (!File.Exists(infoPath)) await Source.DownloadAsync("info.json", infoPath, ct);
        var info = PlacesInfo.Parse(await File.ReadAllTextAsync(infoPath, ct));
        // pois.csv.gz only exists in releases built after fuel stations were added.
        var files = info.Pois > 0 ? PlacesInfo.DataFiles.Append(PlacesInfo.PoisFile) : PlacesInfo.DataFiles;
        foreach (var file in files)
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) await Source.DownloadAsync(file, path, ct);
        }
        await db.ExecAsync(CreateNewSql, ct);
        await db.ExecAsync("""
            UPDATE dbo.ImportJob SET Stage = 'roads', RowsDone = 0, Attempts = 0, Error = NULL,
                DataDate = @date, Region = @region, RoadsTotal = @roads, PlacesTotal = @places, AreasTotal = @areas, PoisTotal = @pois, UpdatedAt = @now
            WHERE Id = @id AND Status = 'Running';
            """, ct, 120, ("@date", info.DataDateUtc), ("@region", info.Region), ("@roads", info.Roads),
            ("@places", info.Places), ("@areas", info.Areas), ("@pois", info.Pois), ("@now", Now), ("@id", job.Id));
        return StepResult.Moved;
    }

    private async Task<StepResult> SkipStageAsync(ImportJob job, string next, CancellationToken ct)
    {
        await db.ExecAsync("UPDATE dbo.ImportJob SET Stage = @next, RowsDone = 0, Attempts = 0, Error = NULL, UpdatedAt = @now WHERE Id = @id AND Status = 'Running';",
            ct, 120, ("@next", next), ("@now", Now), ("@id", job.Id));
        return StepResult.Moved;
    }

    private async Task<StepResult> LoadBatchAsync(ImportJob job, Loader loader, CancellationToken ct)
    {
        if (_cursor is null || _cursor.JobId != job.Id || _cursor.Stage != job.Stage || _cursor.Position != job.RowsDone)
        {
            DropCursor();
            _cursor = CsvCursor.Open(job.Id, job.Stage, Path.Combine(JobDir(job.Id), loader.File), job.RowsDone);
        }
        var cursor = _cursor;
        var size = Math.Max(1, job.Stage == "areas" ? O.AreaBatchRows : O.BatchRows);
        var rows = cursor.ReadBatch(size);

        if (rows.Count == 0)
        {
            DropCursor();
            await db.ExecAsync("UPDATE dbo.ImportJob SET Stage = @next, RowsDone = 0, Attempts = 0, Error = NULL, UpdatedAt = @now WHERE Id = @id AND Status = 'Running';",
                ct, 120, ("@next", loader.Next), ("@now", Now), ("@id", job.Id));
            return StepResult.Moved;
        }

        var map = loader.Mapper(cursor);
        var values = new List<object?[]>(rows.Count);
        int skipped = 0;
        foreach (var row in rows)
        {
            object?[]? v;
            try { v = map(row); }
            catch (Exception e) when (e is FormatException or OverflowException) { v = null; }
            if (v is null) skipped++;
            else values.Add(v);
        }

        int done = job.RowsDone + rows.Count;
        bool saved;
        try
        {
            saved = await InsertSetAsync(job.Id, loader, values, done, skipped, ct);
        }
        catch (SqlException e) when (!ct.IsCancellationRequested)
        {
            // One bad shape fails the whole set: load this batch row by row and skip the bad ones.
            log.LogInformation("Import #{Id} {Stage} batch at {Row}: {Message}; loading row by row", job.Id, job.Stage, job.RowsDone, e.Message);
            saved = await InsertRowsAsync(job.Id, loader, values, done, skipped, ct);
        }

        if (!saved)
        {
            DropCursor(); // cancelled meanwhile
            return StepResult.Idle;
        }
        cursor.Advance(rows.Count);
        return StepResult.Batch;
    }

    private const string ProgressSql =
        "UPDATE dbo.ImportJob SET RowsDone = @done, Skipped = Skipped + @skipped, Attempts = 0, Error = NULL, UpdatedAt = @now WHERE Id = @id AND Status = 'Running';";

    /// <summary>Rows and progress are saved in one transaction, so a restart never loads a batch twice.</summary>
    private async Task<bool> InsertSetAsync(int jobId, Loader loader, List<object?[]> values, int done, int skipped, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        if (values.Count > 0)
        {
            await using (var create = Db.Command(conn, tx, loader.RawSql))
                await create.ExecuteNonQueryAsync(ct);
            using var table = loader.NewTable();
            foreach (var v in values) table.Rows.Add(v);
            using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#raw", BulkCopyTimeout = 300 })
                await bulk.WriteToServerAsync(table, ct);
            await using (var insert = Db.Command(conn, tx, loader.InsertSql, 300))
                await insert.ExecuteNonQueryAsync(ct);
        }
        await using var progress = Db.Command(conn, tx, ProgressSql, 120,
            ("@done", done), ("@skipped", skipped), ("@now", Now), ("@id", jobId));
        if (await progress.ExecuteNonQueryAsync(ct) == 0)
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<bool> InsertRowsAsync(int jobId, Loader loader, List<object?[]> values, int done, int skipped, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        foreach (var v in values)
        {
            var args = v.Select((x, i) => ($"@p{i}", x)).ToArray();
            try
            {
                await using var insert = Db.Command(conn, tx, loader.RowSql, 120, args);
                await insert.ExecuteNonQueryAsync(ct);
            }
            catch (SqlException e) when (!ct.IsCancellationRequested)
            {
                skipped++;
                log.LogInformation("Import #{Id}: skipped a row ({First}): {Message}", jobId, v[0], e.Message);
                await using var state = Db.Command(conn, tx, "SELECT XACT_STATE();");
                if (Convert.ToInt32(await state.ExecuteScalarAsync(ct)) != 1) throw;
            }
        }
        await using var progress = Db.Command(conn, tx, ProgressSql, 120,
            ("@done", done), ("@skipped", skipped), ("@now", Now), ("@id", jobId));
        if (await progress.ExecuteNonQueryAsync(ct) == 0)
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<StepResult> IndexAsync(ImportJob job, CancellationToken ct)
    {
        foreach (var t in new[] { "GeoRoad_New", "GeoPlace_New", "GeoPoi_New", "GeoArea_New" })
            await db.ExecAsync($"""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.{t}') AND name = N'SX_Shape')
                    CREATE SPATIAL INDEX SX_Shape ON dbo.{t}(Shape) USING GEOGRAPHY_AUTO_GRID;
                """, ct, 3600);
        await db.ExecAsync("UPDATE dbo.ImportJob SET Stage = 'swap', Attempts = 0, Error = NULL, UpdatedAt = @now WHERE Id = @id AND Status = 'Running';",
            ct, 120, ("@now", Now), ("@id", job.Id));
        return StepResult.Moved;
    }

    private async Task<StepResult> SwapAsync(ImportJob job, CancellationToken ct)
    {
        int roads, places, pois, areas;
        await using (var conn = await db.OpenAsync(ct))
        await using (var count = Db.Command(conn, null,
            "SELECT (SELECT COUNT(*) FROM dbo.GeoRoad_New), (SELECT COUNT(*) FROM dbo.GeoPlace_New), (SELECT COUNT(*) FROM dbo.GeoPoi_New), (SELECT COUNT(*) FROM dbo.GeoArea_New);", 600))
        await using (var r = await count.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            (roads, places, pois, areas) = (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
        }

        await db.ExecAsync(SwapSql, ct, 600, ("@date", job.DataDate), ("@region", job.Region), ("@roads", roads),
            ("@places", places), ("@pois", pois), ("@areas", areas), ("@now", Now), ("@id", job.Id));
        log.LogInformation("Import #{Id} done: {Roads} roads, {Places} places, {Pois} points of interest, {Areas} areas", job.Id, roads, places, pois, areas);

        try { await db.ExecAsync(DropOldSql, ct, 600); }
        catch (SqlException e) { log.LogWarning(e, "Could not drop the old tables (next import drops them)"); }
        DeleteDir(job.Id);
        return StepResult.Moved;
    }

    private async Task FailAsync(ImportJob job, string error, CancellationToken ct)
    {
        int attempts = job.Attempts + 1;
        bool final = attempts >= MaxAttempts;
        await db.ExecAsync($"""
            UPDATE dbo.ImportJob SET Attempts = @attempts, Error = @error, UpdatedAt = @now
                {(final ? ", Status = 'Failed', FinishedAt = @now" : "")}
            WHERE Id = @id AND Status = 'Running';
            """, ct, 120, ("@attempts", attempts), ("@error", CsvCursor.Cut(error, 2000)), ("@now", Now), ("@id", job.Id));
        if (final) await CleanUpAsync(job.Id, ct);
    }

    private async Task CleanUpAsync(int jobId, CancellationToken ct)
    {
        DropCursor();
        try { await db.ExecAsync(DropNewSql, ct, 600); }
        catch (SqlException e) { log.LogWarning(e, "Could not drop the _New tables"); }
        DeleteDir(jobId);
    }

    private void DeleteDir(int jobId)
    {
        DropCursor();
        try
        {
            var dir = JobDir(jobId);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException e) { log.LogWarning(e, "Could not delete the import folder"); }
        catch (UnauthorizedAccessException e) { log.LogWarning(e, "Could not delete the import folder"); }
    }

    private void DropCursor()
    {
        _cursor?.Dispose();
        _cursor = null;
    }
}
