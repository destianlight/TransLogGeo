using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TransLog.Geo;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<GeoOptions>(builder.Configuration.GetSection("Geo"));
builder.Services.PostConfigure<GeoOptions>(o =>
{
    if (string.IsNullOrWhiteSpace(o.FilesRoot))
        o.FilesRoot = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "import");
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<Schema>();
builder.Services.AddSingleton<Importer>();
builder.Services.AddSingleton<Lookup>();
builder.Services.AddHttpClient<IPlacesSource, HttpPlacesSource>(c =>
{
    c.Timeout = TimeSpan.FromMinutes(10);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("TransLog.Geo/1.0");
});
builder.Services.AddHttpClient<IWorkflowDispatcher, GitHubDispatcher>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("TransLog.Geo/1.0");
});
builder.Services.AddHostedService<WarmUp>();
builder.Services.AddHostedService<GeoWorker>();

var app = builder.Build();

app.MapGet("/", () => Results.Text(
    "TransLog Geo: address lookup for TransLog.\nData © OpenStreetMap contributors, ODbL 1.0.\n",
    "text/plain; charset=utf-8"));

// Public: no secrets, used by Deploy's check and the import page.
app.MapGet("/status", async (HttpRequest request, Importer importer, IOptions<GeoOptions> options, CancellationToken ct) =>
{
    try
    {
        return Results.Json(await importer.StatusAsync(ct));
    }
    catch (Exception e) when (!ct.IsCancellationRequested)
    {
        // The real message only goes to someone with the admin key (header, or ?key= when opened in a browser).
        var given = request.Headers["X-Admin-Key"].ToString();
        if (given.Length == 0) given = request.Query["key"].ToString();
        var admin = Keys.Match(given, options.Value.AdminKey);
        return Results.Json(new
        {
            ok = false,
            error = admin
                ? $"{e.GetType().Name}: {e.Message}"
                : "The database could not be read. Open /import, type the admin key, and the message shows there.",
        }, statusCode: 503);
    }
});

// GET /reverse?lat=-22.8947&lon=30.5304 with header X-Api-Key.
app.MapGet("/reverse", async (HttpRequest request, Lookup lookup, IOptions<GeoOptions> options, CancellationToken ct) =>
{
    var key = options.Value.ApiKey;
    if (string.IsNullOrWhiteSpace(key))
        return Results.Json(new { error = "The API key is not set on the server." }, statusCode: 503);
    if (!Keys.Match(request.Headers["X-Api-Key"].ToString(), key))
        return Results.Json(new { error = "Missing or wrong API key." }, statusCode: 401);
    if (!Coord.TryParse(request.Query["lat"].ToString(), 90, out var lat) || !Coord.TryParse(request.Query["lon"].ToString(), 180, out var lon))
        return Results.Json(new { error = "Give lat and lon in decimal degrees, for example lat=-22.8947&lon=30.5304." }, statusCode: 400);

    var result = await lookup.ReverseAsync(lat, lon, ct);
    return result is null
        ? Results.Json(new { error = "No places data has been imported yet." }, statusCode: 503)
        : Results.Json(result);
});

// GET /nearby?lat=-22.8947&lon=30.5304&kind=fuel&radius=2000&limit=5 with header X-Api-Key. kind: fuel, toll, tyres, repair, truck_stop.
app.MapGet("/nearby", async (HttpRequest request, Lookup lookup, IOptions<GeoOptions> options, CancellationToken ct) =>
{
    var key = options.Value.ApiKey;
    if (string.IsNullOrWhiteSpace(key))
        return Results.Json(new { error = "The API key is not set on the server." }, statusCode: 503);
    if (!Keys.Match(request.Headers["X-Api-Key"].ToString(), key))
        return Results.Json(new { error = "Missing or wrong API key." }, statusCode: 401);
    if (!Coord.TryParse(request.Query["lat"].ToString(), 90, out var lat) || !Coord.TryParse(request.Query["lon"].ToString(), 180, out var lon))
        return Results.Json(new { error = "Give lat and lon in decimal degrees, for example lat=-22.8947&lon=30.5304." }, statusCode: 400);

    var kind = request.Query["kind"].ToString().Trim().ToLowerInvariant();
    if (kind.Length == 0) kind = "fuel";
    if (!Lookup.Kinds.Contains(kind))
        return Results.Json(new { error = $"kind must be one of: {string.Join(", ", Lookup.Kinds)}." }, statusCode: 400);
    // radius in metres (default 2000, at most 50000); limit (default 5, at most 20).
    int radius = 2000, limit = 5;
    if (request.Query["radius"].Count > 0 && (!int.TryParse(request.Query["radius"].ToString(), out radius) || radius < 1 || radius > 50000))
        return Results.Json(new { error = "radius is in metres, 1 to 50000." }, statusCode: 400);
    if (request.Query["limit"].Count > 0 && (!int.TryParse(request.Query["limit"].ToString(), out limit) || limit < 1 || limit > 20))
        return Results.Json(new { error = "limit is 1 to 20." }, statusCode: 400);

    var result = await lookup.NearbyAsync(lat, lon, kind, radius, limit, ct);
    return result is null
        ? Results.Json(new { error = "No points-of-interest data has been imported yet." }, statusCode: 503)
        : Results.Json(result);
});

app.MapGet("/import", () => Results.Content(ImportPage.Html, "text/html; charset=utf-8"));

// The import page's buttons: check, start, github, cancel. Header X-Admin-Key.
app.MapPost("/import/{what}", async (string what, HttpRequest request, Importer importer, Lookup lookup, IOptions<GeoOptions> options, CancellationToken ct) =>
{
    var key = options.Value.AdminKey;
    if (string.IsNullOrWhiteSpace(key))
        return Results.Json(new { ok = false, note = "The admin key is not set on the server." }, statusCode: 503);
    if (!Keys.Match(request.Headers["X-Admin-Key"].ToString(), key))
        return Results.Json(new { ok = false, note = "Wrong admin key." }, statusCode: 401);

    try
    {
        // "Try a point" on the import page: the same lookup as /reverse, opened with the admin key.
        if (what == "try")
        {
            if (!Coord.TryParse(request.Query["lat"].ToString(), 90, out var lat) || !Coord.TryParse(request.Query["lon"].ToString(), 180, out var lon))
                return Results.Json(new { ok = false, note = "Give the point as lat,lon, for example -22.894700,30.530412." }, statusCode: 400);
            var found = await lookup.ReverseAsync(lat, lon, ct);
            if (found is null)
                return Results.Json(new { ok = false, note = "No places data has been imported yet." }, statusCode: 503);
            return Results.Json(new
            {
                ok = true,
                note = found.Found ? found.Address : "Nothing found here (outside the data).",
                result = found,
            });
        }

        string? note = what switch
        {
            "check" => await importer.CheckAsync("manual check", ct),
            "start" => await importer.StartAsync("manual", ct),
            "github" => await importer.DispatchNowAsync(ct),
            "cancel" => await importer.CancelAsync(ct),
            _ => null,
        };
        return note is null ? Results.NotFound() : Results.Json(new { ok = true, note });
    }
    catch (HttpRequestException e)
    {
        return Results.Json(new { ok = false, note = e.Message }, statusCode: 502);
    }
    catch (Exception e) when (!ct.IsCancellationRequested)
    {
        // Only reached with the admin key, so the real message is fine to show.
        return Results.Json(new { ok = false, note = $"{e.GetType().Name}: {e.Message}" }, statusCode: 500);
    }
});

app.Run();

/// <summary>Compares keys in constant time.</summary>
public static class Keys
{
    public static bool Match(string? given, string expected)
    {
        if (string.IsNullOrEmpty(given) || string.IsNullOrEmpty(expected)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));
    }
}

public partial class Program { }
