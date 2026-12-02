using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using TransLog.Geo;

namespace TransLog.Geo.Tests;

/// <summary>
/// Starts the real app against a throw-away SQL Server database (the Test workflow provides SQL Server).
/// The release, GitHub and the clock are fakes; the background worker is off, tests call StepAsync.
/// </summary>
public sealed class TestApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string ApiKey = "test-api-key-0123456789";
    public const string AdminKey = "test-admin-key-0123456789";

    private readonly string _database = "Geo_Test_" + Guid.NewGuid().ToString("N")[..8];

    public string FilesRoot { get; } = Path.Combine(Path.GetTempPath(), "geo-files-" + Guid.NewGuid().ToString("N")[..8]);
    public FakeSource Source { get; } = new();
    public FakeDispatcher Dispatcher { get; } = new();
    public FakeTime Time { get; } = new();

    private static string SqlServer => Environment.GetEnvironmentVariable("TEST_SQL_SERVER") ?? "localhost,1433";
    private static string SqlPassword => Environment.GetEnvironmentVariable("TEST_SQL_PASSWORD") ?? "Test-Passw0rd!";
    private static string Cs(string db) =>
        $"Server={SqlServer};Database={db};User Id=sa;Password={SqlPassword};TrustServerCertificate=True;Encrypt=False";

    public string ConnectionString => Cs(_database);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", ConnectionString);
        builder.UseSetting("Geo:ApiKey", ApiKey);
        builder.UseSetting("Geo:AdminKey", AdminKey);
        builder.UseSetting("Geo:WorkerEnabled", "false");
        builder.UseSetting("Geo:BatchRows", "2");
        builder.UseSetting("Geo:AreaBatchRows", "2");
        builder.UseSetting("Geo:BatchPauseSeconds", "0");
        builder.UseSetting("Geo:FilesRoot", FilesRoot);
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IPlacesSource>(Source);
            s.AddSingleton<IWorkflowDispatcher>(Dispatcher);
            s.AddSingleton<TimeProvider>(Time);
        });
    }

    public async Task InitializeAsync()
    {
        await using (var conn = new SqlConnection(Cs("master")))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"CREATE DATABASE [{_database}];", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        _ = Server; // starts the app
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        SqlConnection.ClearAllPools();
        try
        {
            await using var conn = new SqlConnection(Cs("master"));
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException) { }
        try { Directory.Delete(FilesRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public Importer Importer => Services.GetRequiredService<Importer>();

    /// <summary>A second Importer, as after a restart of the site (no open file, nothing in memory).</summary>
    public Importer FreshImporter() => ActivatorUtilities.CreateInstance<Importer>(Services);

    /// <summary>Steps until no import is running.</summary>
    public async Task RunAllAsync(Importer? importer = null)
    {
        importer ??= Importer;
        for (int i = 0; i < 500; i++)
            if (await importer.StepAsync(CancellationToken.None) == StepResult.Idle) return;
        throw new InvalidOperationException("The import did not finish.");
    }

    public HttpClient Api(string? key = ApiKey)
    {
        var c = CreateClient();
        if (key is not null) c.DefaultRequestHeaders.Add("X-Api-Key", key);
        return c;
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value; // SQL NULL (for example OBJECT_ID of a missing table) is null
    }
}

public sealed class FakeTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class FakeDispatcher : IWorkflowDispatcher
{
    public bool Configured { get; set; }
    public int Calls { get; private set; }

    public Task DispatchAsync(CancellationToken ct)
    {
        Calls++;
        return Task.CompletedTask;
    }
}

/// <summary>The places-data release in memory.</summary>
public sealed class FakeSource : IPlacesSource
{
    public string? Info { get; set; }
    public Dictionary<string, byte[]> Files { get; } = new();
    public int Downloads { get; private set; }

    public Task<PlacesInfo> GetInfoAsync(CancellationToken ct) =>
        Info is null ? throw new HttpRequestException("info.json: HTTP 404") : Task.FromResult(PlacesInfo.Parse(Info));

    public async Task DownloadAsync(string file, string path, CancellationToken ct)
    {
        Downloads++;
        var bytes = file == "info.json"
            ? Encoding.UTF8.GetBytes(Info ?? throw new HttpRequestException("info.json: HTTP 404"))
            : Files.TryGetValue(file, out var b) ? b : throw new HttpRequestException($"{file}: HTTP 404");
        await File.WriteAllBytesAsync(path, bytes, ct);
    }

    public void Set(string dataDate, string roads, string places, string areas, string? pois = null)
    {
        Info = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["region"] = "africa/south-africa",
            ["data_date"] = dataDate,
            ["counts"] = new Dictionary<string, int> { ["roads"] = Count(roads), ["places"] = Count(places), ["areas"] = Count(areas), ["pois"] = pois is null ? 0 : Count(pois) },
        });
        if (pois is null) Files.Remove("pois.csv.gz"); else Files["pois.csv.gz"] = Gz(pois);
        Files["roads.csv.gz"] = Gz(roads);
        Files["places.csv.gz"] = Gz(places);
        Files["areas.csv.gz"] = Gz(areas);
    }

    private static int Count(string csv) => csv.Trim().Split('\n').Length - 1;

    public static byte[] Gz(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest))
        {
            var bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
            gz.Write(bytes);
        }
        return ms.ToArray();
    }
}

/// <summary>Small data around Vondwe (Limpopo) and the N1 in Pretoria.</summary>
public static class TestData
{
    public const string Roads = """"
        osm_id,highway,name,ref,wkt
        100,tertiary,,P277/1,"LINESTRING(30.52 -22.895, 30.54 -22.8945)"
        101,residential,Main Road,,"LINESTRING(30.60 -22.95, 30.61 -22.95)"
        102,primary,Broken,,"LINESTRING(30.5)"
        103,motorway,Ben Schoeman Highway,N1,"LINESTRING(28.20 -25.80, 28.21 -25.79)"
        104,secondary,"Name, with ""quotes""",R523,"LINESTRING(30.40 -23.10, 30.41 -23.10)"
        """";

    public const string Places = """
        osm_id,place,name,lon,lat
        3,suburb,Vondwe,30.53,-22.88
        4,town,Thohoyandou,30.48,-22.95
        5,city,Pretoria,28.19,-25.75
        """;

    // Limpopo is drawn clockwise on purpose: the import must turn it round.
    public const string Areas = """
        osm_id,admin_level,name,wkt
        r1,4,Limpopo,"MULTIPOLYGON(((29 -21, 32 -21, 32 -25, 29 -25, 29 -21)))"
        r2,6,Vhembe District Municipality,"MULTIPOLYGON(((30 -22.5, 30 -23.2, 31 -23.2, 31 -22.5, 30 -22.5)))"
        r3,7,Thulamela Local Municipality,"MULTIPOLYGON(((30.3 -22.7, 30.3 -23.1, 30.8 -23.1, 30.8 -22.7, 30.3 -22.7)))"
        r4,8,Thulamela Ward 5,"MULTIPOLYGON(((30.5 -22.85, 30.5 -22.95, 30.6 -22.95, 30.6 -22.85, 30.5 -22.85)))"
        r5,4,Gauteng,"MULTIPOLYGON(((27.5 -25, 27.5 -26.5, 29 -26.5, 29 -25, 27.5 -25)))"
        r6,6,City of Tshwane Metropolitan Municipality,"MULTIPOLYGON(((28 -25.5, 28 -26, 28.5 -26, 28.5 -25.5, 28 -25.5)))"
        """;

    // Two fuel stations near Vondwe (one with diesel, one without) and one in Pretoria, plus a toll plaza, a tyre shop and a truck stop near Vondwe.
    public const string Pois = """
        osm_id,kind,name,brand,diesel,lon,lat
        n10,fuel,Engen Vondwe,Engen,yes,30.531,-22.894
        w11,fuel,Shell,Shell,,30.545,-22.890
        n12,fuel,Sasol Pretoria,Sasol,yes,28.19,-25.75
        n20,toll,Vondwe Toll Plaza,,,30.560,-22.900
        n21,tyres,Vondwe Tyres,Tiger Wheel & Tyre,,30.525,-22.897
        w22,truck_stop,Vondwe Truck Stop,,,30.570,-22.880
        """;

    public static void Load(FakeSource source, string date = "2026-11-27T21:21:21Z") => source.Set(date, Roads, Places, Areas, Pois);
}
