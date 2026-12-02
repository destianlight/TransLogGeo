using System.Net;
using System.Text.Json;
using TransLog.Geo;

namespace TransLog.Geo.Tests;

internal static class J
{
    public static async Task<JsonElement> Read(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    public static string? Str(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public class AddressRuleTests
{
    [Theory]
    [InlineData("", "P277/1", "P277/1")]
    [InlineData("Main Road", "", "Main Road")]
    [InlineData("Ben Schoeman Highway", "N1", "N1 (Ben Schoeman Highway)")]
    [InlineData("N1", "N1", "N1")]
    [InlineData("", "", "")]
    public void Road_label(string name, string @ref, string expected) => Assert.Equal(expected, AddressRules.RoadLabel(name, @ref));

    [Theory]
    [InlineData("Thulamela Local Municipality", "Thulamela")]
    [InlineData("City of Tshwane Metropolitan Municipality", "City of Tshwane")]
    [InlineData("Vhembe District Municipality", "Vhembe")]
    [InlineData("Limpopo", "Limpopo")]
    public void Short_names(string name, string expected) => Assert.Equal(expected, AddressRules.Short(name));

    [Fact]
    public void Municipality_is_level_7_or_8_but_never_a_ward()
    {
        var (m, d, p) = AddressRules.Areas([new(4, "Limpopo"), new(6, "Vhembe District Municipality"), new(8, "Thulamela Ward 5"), new(8, "Thulamela Local Municipality")]);
        Assert.Equal("Thulamela Local Municipality", m);
        Assert.Equal("Vhembe District Municipality", d);
        Assert.Equal("Limpopo", p);
    }

    [Fact]
    public void A_metro_is_its_own_municipality()
    {
        var (m, _, _) = AddressRules.Areas([new(4, "Gauteng"), new(6, "City of Tshwane Metropolitan Municipality")]);
        Assert.Equal("City of Tshwane Metropolitan Municipality", m);
    }

    [Fact]
    public void Line_skips_empty_parts_and_repeats()
    {
        Assert.Equal("P277/1, near Vondwe, Thulamela, Limpopo", AddressRules.Line("P277/1", "Vondwe", "Thulamela Local Municipality", "Vhembe District Municipality", "Limpopo"));
        Assert.Equal("near Thulamela, Limpopo", AddressRules.Line(null, "Thulamela", "Thulamela Local Municipality", null, "Limpopo"));
        Assert.Equal("Vhembe, Limpopo", AddressRules.Line(null, null, null, "Vhembe District Municipality", "Limpopo"));
        Assert.Equal("", AddressRules.Line(null, null, null, null, null));
    }

    [Theory]
    [InlineData("-22.8947", 90, true)]
    [InlineData("30.530412", 180, true)]
    [InlineData("95", 90, false)]
    [InlineData("abc", 90, false)]
    [InlineData("", 90, false)]
    [InlineData("NaN", 90, false)]
    [InlineData("-22,8947", 90, false)]
    public void Coordinates(string text, double limit, bool ok) => Assert.Equal(ok, Coord.TryParse(text, limit, out _));

    [Fact]
    public void Csv_reads_quotes_and_commas()
    {
        var r = new CsvReader(new StringReader("a,b\r\n1,\"x, \"\"y\"\"\"\r\n2,\r\n"));
        Assert.Equal(new[] { "a", "b" }, r.Read()!);
        Assert.Equal(new[] { "1", "x, \"y\"" }, r.Read()!);
        Assert.Equal(new[] { "2", "" }, r.Read()!);
        Assert.Null(r.Read());
    }
}

public class ApiTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Reverse_needs_the_key_and_good_coordinates()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Api(null).GetAsync("/reverse?lat=-22.8947&lon=30.5304")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Api("wrong-key").GetAsync("/reverse?lat=-22.8947&lon=30.5304")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/reverse?lat=abc&lon=30.5304")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/reverse?lat=95&lon=30.5304")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/reverse?lon=30.5304")).StatusCode);

        // Nothing imported yet.
        var none = await app.Api().GetAsync("/reverse?lat=-22.8947&lon=30.5304");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, none.StatusCode);
    }

    [Fact]
    public async Task Status_and_import_page()
    {
        var status = await app.CreateClient().GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var s = await J.Read(status);
        Assert.True(s.GetProperty("ok").GetBoolean());
        Assert.Contains("OpenStreetMap", s.Str("attribution"));

        var page = await app.CreateClient().GetStringAsync("/import");
        Assert.Contains("Admin key", page);

        var c = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsync("/import/check", null)).StatusCode);
        c.DefaultRequestHeaders.Add("X-Admin-Key", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsync("/import/check", null)).StatusCode);

        var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", TestApp.AdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/import/nonsense", null)).StatusCode);
        var check = await admin.PostAsync("/import/check", null);
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Contains("Could not read the release", (await J.Read(check)).Str("note"));
    }
}

public class ImportTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Import_lookup_reimport()
    {
        TestData.Load(app.Source);
        var note = await app.Importer.CheckAsync("test", CancellationToken.None);
        Assert.Contains("started", note);
        Assert.Contains("2026-11-27", note);
        await app.RunAllAsync();

        // One bad road shape skipped, the rest loaded (batches of 2).
        var status = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Equal("2026-11-27", status.DataDate);
        Assert.Equal(4, status.Roads);
        Assert.Equal(3, status.Places);
        Assert.Equal(6, status.Areas);
        Assert.Equal("Done", status.Job!.Status);
        Assert.Equal(1, status.Job.Skipped);
        Assert.Null(await app.ScalarAsync("SELECT OBJECT_ID(N'dbo.GeoRoad_New')"));
        Assert.False(Directory.Exists(Path.Combine(app.FilesRoot, "job" + status.Job.Id)));

        // The Vondwe point from the phone.
        var r = await J.Read(await app.Api().GetAsync("/reverse?lat=-22.894700&lon=30.530412"));
        Assert.True(r.GetProperty("found").GetBoolean());
        Assert.Equal("P277/1, near Vondwe, Thulamela, Limpopo", r.Str("address"));
        Assert.Equal("P277/1", r.Str("road"));
        Assert.True(r.GetProperty("roadMetres").GetInt32() < 100);
        Assert.False(r.GetProperty("approximate").GetBoolean());
        Assert.Equal("Thulamela Local Municipality", r.Str("municipality"));
        Assert.Equal("Vhembe District Municipality", r.Str("district"));
        Assert.Equal("Limpopo", r.Str("province")); // drawn clockwise, turned round by the import
        Assert.Equal("2026-11-27", r.Str("dataDate"));
        Assert.Contains("OpenStreetMap", r.Str("attribution"));

        // A road with a name and a ref, in a metro.
        var n1 = await J.Read(await app.Api().GetAsync("/reverse?lat=-25.795&lon=28.205"));
        Assert.Equal("N1 (Ben Schoeman Highway), near Pretoria, City of Tshwane, Gauteng", n1.Str("address"));

        // Quotes and commas in a name survive the CSV.
        var r523 = await J.Read(await app.Api().GetAsync("/reverse?lat=-23.1001&lon=30.405"));
        Assert.Equal("R523 (Name, with \"quotes\")", r523.Str("road"));

        // No road nearby: only the province, approximate.
        var veld = await J.Read(await app.Api().GetAsync("/reverse?lat=-24.5&lon=31.5"));
        Assert.Equal("Limpopo", veld.Str("address"));
        Assert.True(veld.GetProperty("approximate").GetBoolean());

        // Outside the data.
        var sea = await J.Read(await app.Api().GetAsync("/reverse?lat=-35&lon=20"));
        Assert.False(sea.GetProperty("found").GetBoolean());
        Assert.Equal("", sea.Str("address"));

        // Same release again: nothing to do.
        Assert.Contains("Up to date", await app.Importer.CheckAsync("test", CancellationToken.None));

        // A newer release replaces the data; lookups keep working.
        app.Source.Set("2026-12-28T10:00:00Z", TestData.Roads.Replace("101,residential,Main Road,,\"LINESTRING(30.60 -22.95, 30.61 -22.95)\"\r\n", "").Replace("101,residential,Main Road,,\"LINESTRING(30.60 -22.95, 30.61 -22.95)\"\n", ""), TestData.Places, TestData.Areas);
        Assert.Contains("started", await app.Importer.CheckAsync("test", CancellationToken.None));
        await app.Importer.StepAsync(CancellationToken.None); // download
        await app.Importer.StepAsync(CancellationToken.None); // first batch
        var during = await J.Read(await app.Api().GetAsync("/reverse?lat=-22.894700&lon=30.530412"));
        Assert.Equal("2026-11-27", during.Str("dataDate"));
        await app.RunAllAsync();

        var after = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Equal("2026-12-28", after.DataDate);
        Assert.Equal(3, after.Roads);
        Assert.Null(await app.ScalarAsync("SELECT OBJECT_ID(N'dbo.GeoRoad_Old')"));
        var again = await J.Read(await app.Api().GetAsync("/reverse?lat=-22.894700&lon=30.530412"));
        Assert.Equal("P277/1, near Vondwe, Thulamela, Limpopo", again.Str("address"));
        Assert.Equal("2026-12-28", again.Str("dataDate"));
    }
}

public class ResumeTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task A_restart_carries_on_without_loading_rows_twice()
    {
        TestData.Load(app.Source);
        Assert.Contains("started", await app.Importer.StartAsync("test", CancellationToken.None));
        Assert.Contains("already running", await app.Importer.StartAsync("test", CancellationToken.None));

        Assert.Equal(StepResult.Moved, await app.Importer.StepAsync(CancellationToken.None)); // download
        Assert.Equal(StepResult.Batch, await app.Importer.StepAsync(CancellationToken.None)); // roads 1-2
        var job = await app.Importer.GetJobAsync(true, CancellationToken.None);
        Assert.Equal("roads", job!.Stage);
        Assert.Equal(2, job.RowsDone);
        Assert.Equal(2, Convert.ToInt32(await app.ScalarAsync("SELECT COUNT(*) FROM dbo.GeoRoad_New")));

        // "Restart": a new Importer with nothing in memory.
        var downloads = app.Source.Downloads;
        await app.RunAllAsync(app.FreshImporter());
        Assert.Equal(downloads, app.Source.Downloads); // files were already on disk

        var status = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Equal(4, status.Roads);
        Assert.Equal(3, status.Places);
        Assert.Equal(6, status.Areas);
    }
}

public class CancelAndFailTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Cancel_keeps_the_old_data_and_a_broken_release_fails_after_5_tries()
    {
        TestData.Load(app.Source);
        await app.Importer.StartAsync("test", CancellationToken.None);
        await app.Importer.StepAsync(CancellationToken.None);
        await app.Importer.StepAsync(CancellationToken.None);
        Assert.Contains("cancelled", await app.Importer.CancelAsync(CancellationToken.None));
        Assert.Equal(StepResult.Idle, await app.Importer.StepAsync(CancellationToken.None));
        Assert.Null(await app.ScalarAsync("SELECT OBJECT_ID(N'dbo.GeoRoad_New')"));
        var s = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Null(s.DataDate);
        Assert.Equal("Cancelled", s.Job!.Status);
        Assert.Contains("No import", await app.Importer.CancelAsync(CancellationToken.None));

        // A release without its roads file.
        app.Source.Files.Remove("roads.csv.gz");
        await app.Importer.StartAsync("test", CancellationToken.None);
        for (int i = 1; i < Importer.MaxAttempts; i++)
            Assert.Equal(StepResult.Failed, await app.Importer.StepAsync(CancellationToken.None));
        Assert.Equal("Running", (await app.Importer.GetJobAsync(false, CancellationToken.None))!.Status);
        Assert.Equal(StepResult.Failed, await app.Importer.StepAsync(CancellationToken.None));
        var failed = await app.Importer.GetJobAsync(false, CancellationToken.None);
        Assert.Equal("Failed", failed!.Status);
        Assert.Contains("roads.csv.gz", failed.Error);
        Assert.Equal(StepResult.Idle, await app.Importer.StepAsync(CancellationToken.None));
    }
}

public class GitHubTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Old_or_missing_data_asks_GitHub_at_most_once_a_day()
    {
        // No release yet, no token.
        var note = await app.Importer.CheckAsync("test", CancellationToken.None);
        Assert.Contains("Could not read the release", note);
        Assert.Contains("no GitHub token", note);
        Assert.Equal(0, app.Dispatcher.Calls);

        // With a token: asks once, not again the same day.
        app.Dispatcher.Configured = true;
        app.Time.Now = app.Time.Now.AddHours(1);
        Assert.Contains("Asked GitHub", await app.Importer.CheckAsync("test", CancellationToken.None));
        Assert.Equal(1, app.Dispatcher.Calls);
        await app.Importer.CheckAsync("test", CancellationToken.None);
        Assert.Equal(1, app.Dispatcher.Calls);

        // After asking, the worker checks every 15 minutes.
        Assert.False(await app.Importer.CheckDueAsync(CancellationToken.None));
        app.Time.Now = app.Time.Now.AddMinutes(16);
        Assert.True(await app.Importer.CheckDueAsync(CancellationToken.None));

        // The release arrives: imported, and fresh data does not ask GitHub.
        TestData.Load(app.Source, "2026-12-01T06:00:00Z");
        Assert.Contains("started", await app.Importer.CheckAsync("test", CancellationToken.None));
        await app.RunAllAsync();
        app.Time.Now = app.Time.Now.AddDays(2);
        Assert.Contains("Up to date", await app.Importer.CheckAsync("test", CancellationToken.None));
        Assert.Equal(1, app.Dispatcher.Calls);

        // Normal checks are once a day.
        Assert.False(await app.Importer.CheckDueAsync(CancellationToken.None));
        app.Time.Now = app.Time.Now.AddHours(25);
        Assert.True(await app.Importer.CheckDueAsync(CancellationToken.None));

        // 3 months later the same release is old: ask GitHub again.
        app.Time.Now = new DateTimeOffset(2027, 3, 15, 8, 0, 0, TimeSpan.Zero);
        var old = await app.Importer.CheckAsync("test", CancellationToken.None);
        Assert.Contains("Up to date", old);
        Assert.Contains("Asked GitHub", old);
        Assert.Equal(2, app.Dispatcher.Calls);

        // The button on the import page.
        Assert.Contains("Asked GitHub", await app.Importer.DispatchNowAsync(CancellationToken.None));
        Assert.Equal(3, app.Dispatcher.Calls);
    }
}

public class TryPointTests(TestApp app) : IClassFixture<TestApp>
{
    private HttpClient Admin(string key = TestApp.AdminKey)
    {
        var c = app.CreateClient();
        c.DefaultRequestHeaders.Add("X-Admin-Key", key);
        return c;
    }

    [Fact]
    public async Task Try_a_point_needs_the_admin_key_and_gives_the_address()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().PostAsync("/import/try?lat=-22.8947&lon=30.5304", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Admin("wrong").PostAsync("/import/try?lat=-22.8947&lon=30.5304", null)).StatusCode);
        // The API key is not the admin key.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Admin(TestApp.ApiKey).PostAsync("/import/try?lat=-22.8947&lon=30.5304", null)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await Admin().PostAsync("/import/try?lat=abc&lon=30.5", null)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Admin().PostAsync("/import/try?lat=-22.8947&lon=30.5304", null)).StatusCode);

        TestData.Load(app.Source);
        await app.Importer.StartAsync("test", CancellationToken.None);
        await app.RunAllAsync();

        var ok = await Admin().PostAsync("/import/try?lat=-22.894700&lon=30.530412", null);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var j = await J.Read(ok);
        Assert.Equal("P277/1, near Vondwe, Thulamela, Limpopo", j.Str("note"));
        Assert.Equal("Thulamela Local Municipality", j.GetProperty("result").Str("municipality"));

        var none = await J.Read(await Admin().PostAsync("/import/try?lat=-35&lon=20", null));
        Assert.Contains("Nothing found", none.Str("note"));
    }
}

public class FuelNearbyTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Nearby_needs_key_and_data_then_finds_stations_nearest_first()
    {
        // No data yet.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Api().GetAsync("/nearby?lat=-22.8947&lon=30.5304")).StatusCode);

        TestData.Load(app.Source);
        await app.Importer.CheckAsync("test", CancellationToken.None);
        await app.RunAllAsync();

        var status = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Equal(6, status.Pois);

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Api(null).GetAsync("/nearby?lat=-22.8947&lon=30.5304")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/nearby?lat=abc&lon=30.5")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/nearby?lat=-22.8&lon=30.5&kind=bank")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Api().GetAsync("/nearby?lat=-22.8&lon=30.5&radius=999999")).StatusCode);

        var r = await J.Read(await app.Api().GetAsync("/nearby?lat=-22.894700&lon=30.530412&radius=5000"));
        Assert.True(r.GetProperty("found").GetBoolean());
        var items = r.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength()); // Pretoria is far outside 5 km
        Assert.Equal("Engen Vondwe", items[0].Str("name"));
        Assert.Equal("Engen", items[0].Str("brand"));
        Assert.True(items[0].GetProperty("diesel").GetBoolean());
        Assert.Equal("Shell", items[1].Str("name"));
        Assert.False(items[1].GetProperty("diesel").GetBoolean());
        Assert.True(items[0].GetProperty("metres").GetInt32() < items[1].GetProperty("metres").GetInt32());
        Assert.Equal("2026-11-27", r.Str("dataDate"));

        // limit and a small radius.
        var one = await J.Read(await app.Api().GetAsync("/nearby?lat=-22.894700&lon=30.530412&radius=5000&limit=1"));
        Assert.Equal(1, one.GetProperty("items").GetArrayLength());
        // Other kinds are asked for by name.
        foreach (var (kind, name) in new[] { ("toll", "Vondwe Toll Plaza"), ("tyres", "Vondwe Tyres"), ("truck_stop", "Vondwe Truck Stop") })
        {
            var k = await J.Read(await app.Api().GetAsync($"/nearby?lat=-22.894700&lon=30.530412&radius=10000&kind={kind}"));
            Assert.Equal(1, k.GetProperty("items").GetArrayLength());
            Assert.Equal(name, k.GetProperty("items")[0].Str("name"));
            Assert.Equal(kind, k.GetProperty("items")[0].Str("kind"));
        }
        var none = await J.Read(await app.Api().GetAsync("/nearby?lat=-22.0&lon=29.0&radius=1000"));
        Assert.False(none.GetProperty("found").GetBoolean());
    }

}

public class FuelUpgradeTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task Old_release_without_fuel_stations_still_imports_then_pois_arrive_later()
    {
        app.Source.Set("2026-11-27T21:21:21Z", TestData.Roads, TestData.Places, TestData.Areas); // no pois file
        await app.Importer.CheckAsync("test", CancellationToken.None);
        await app.RunAllAsync();
        var s = await app.Importer.StatusAsync(CancellationToken.None);
        Assert.Equal("Done", s.Job!.Status);
        Assert.Equal(0, s.Pois);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Api().GetAsync("/nearby?lat=-22.8947&lon=30.5304")).StatusCode);

        // Same OSM date, but the release now has fuel stations: they are still loaded.
        app.Source.Set("2026-11-27T21:21:21Z", TestData.Roads, TestData.Places, TestData.Areas, TestData.Pois);
        var note = await app.Importer.CheckAsync("test", CancellationToken.None);
        Assert.Contains("started", note);
        await app.RunAllAsync();
        Assert.Equal(6, (await app.Importer.StatusAsync(CancellationToken.None)).Pois);
    }
}
