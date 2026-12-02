using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TransLog.Geo;

/// <summary>info.json of the places-data release.</summary>
public sealed record PlacesInfo(DateTime DataDateUtc, string Region, int Roads, int Places, int Areas, int Pois = 0)
{
    public static readonly string[] DataFiles = ["roads.csv.gz", "places.csv.gz", "areas.csv.gz"];

    /// <summary>Points of interest; only in releases built after fuel stations were added, so it is downloaded when Pois &gt; 0.</summary>
    public const string PoisFile = "pois.csv.gz";

    public static PlacesInfo Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Text(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int Count(string name) =>
            root.TryGetProperty("counts", out var c) && c.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

        var date = Text("data_date");
        if (string.IsNullOrWhiteSpace(date)) date = Text("built_at");
        if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            throw new InvalidDataException("info.json has no data_date.");
        return new PlacesInfo(when.UtcDateTime, Text("region"), Count("roads"), Count("places"), Count("areas"), Count("pois"));
    }
}

/// <summary>Where the import gets its files (the GitHub release; a fake in tests).</summary>
public interface IPlacesSource
{
    Task<PlacesInfo> GetInfoAsync(CancellationToken ct);

    /// <summary>Downloads one file (info.json or a .csv.gz) to the given path.</summary>
    Task DownloadAsync(string file, string path, CancellationToken ct);
}

public sealed class HttpPlacesSource(HttpClient http, IOptions<GeoOptions> options) : IPlacesSource
{
    private Uri Url(string file) => new(new Uri(options.Value.DataUrl.TrimEnd('/') + "/"), file);

    public async Task<PlacesInfo> GetInfoAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(Url("info.json"), ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"info.json: HTTP {(int)response.StatusCode} (has Build places data published a release yet?)");
        return PlacesInfo.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    public async Task DownloadAsync(string file, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(Url(file), HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{file}: HTTP {(int)response.StatusCode}");
        var part = path + ".part";
        await using (var target = File.Create(part))
            await response.Content.CopyToAsync(target, ct);
        File.Move(part, path, overwrite: true);
    }
}

/// <summary>Starts the Build places data workflow on GitHub (a fake in tests).</summary>
public interface IWorkflowDispatcher
{
    bool Configured { get; }
    Task DispatchAsync(CancellationToken ct);
}

public sealed class GitHubDispatcher(HttpClient http, IOptions<GeoOptions> options) : IWorkflowDispatcher
{
    public bool Configured => !string.IsNullOrWhiteSpace(options.Value.GitHubToken);

    public async Task DispatchAsync(CancellationToken ct)
    {
        var o = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.github.com/repos/{o.GitHubRepo}/actions/workflows/{o.GitHubWorkflow}/dispatches");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.GitHubToken);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Content = JsonContent.Create(new Dictionary<string, string> { ["ref"] = o.GitHubRef });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"GitHub answered HTTP {(int)response.StatusCode}: {CsvCursor.Cut(body, 200)}");
        }
    }
}
