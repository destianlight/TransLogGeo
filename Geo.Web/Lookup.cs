using System.Globalization;
using Microsoft.Extensions.Options;

namespace TransLog.Geo;

public sealed record AreaHit(int Level, string Name);

public sealed record RoadHit(string Name, string Ref, string Highway, double Metres);

public sealed record PlaceHit(string Name, string Kind, double Metres);

/// <summary>A point of interest (fuel station, toll plaza, tyre shop, repairer, truck stop) near a point.</summary>
public sealed record PoiHit(string Id, string Kind, string Name, string Brand, bool Diesel, double Lat, double Lon, int Metres);

/// <summary>The /nearby answer. Items are nearest first.</summary>
public sealed record NearbyResult(bool Found, string Kind, int RadiusMetres, IReadOnlyList<PoiHit> Items, string? DataDate, string Attribution);

/// <summary>The /reverse answer.</summary>
public sealed record ReverseResult(
    bool Found,
    string Address,
    string? Road,
    string? RoadType,
    int? RoadMetres,
    string? Place,
    double? PlaceKm,
    string? Municipality,
    string? District,
    string? Province,
    bool Approximate,
    IReadOnlyList<AreaHit> Areas,
    string? DataDate,
    string Attribution);

/// <summary>Turns the nearest road, place and the areas around a point into an address line.</summary>
public static class AddressRules
{
    /// <summary>"N1 (Ben Schoeman Highway)", "P277/1" or "Main Road".</summary>
    public static string RoadLabel(string name, string @ref) =>
        (name.Trim(), @ref.Trim()) switch
        {
            ("", "") => "",
            ("", var r) => r,
            (var n, "") => n,
            (var n, var r) when string.Equals(n, r, StringComparison.OrdinalIgnoreCase) => r,
            (var n, var r) => $"{r} ({n})",
        };

    /// <summary>"Thulamela Local Municipality" → "Thulamela".</summary>
    public static string Short(string municipality)
    {
        foreach (var end in new[] { " Local Municipality", " Metropolitan Municipality", " District Municipality", " Municipality" })
            if (municipality.EndsWith(end, StringComparison.OrdinalIgnoreCase))
                return municipality[..^end.Length].Trim();
        return municipality.Trim();
    }

    /// <summary>
    /// South Africa: level 4 province, level 6 district or metro, local municipality at level 7 or 8
    /// (not a ward); a metro is its own municipality.
    /// </summary>
    public static (string? Municipality, string? District, string? Province) Areas(IReadOnlyList<AreaHit> areas)
    {
        string? province = areas.FirstOrDefault(a => a.Level == 4)?.Name;
        string? district = areas.FirstOrDefault(a => a.Level == 6)?.Name;
        string? municipality = areas
            .Where(a => a.Level is 7 or 8)
            .Where(a => !a.Name.Contains("Ward", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name.Contains("Municipality", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(a => a.Level)
            .FirstOrDefault()?.Name;
        if (municipality is null && district is not null && district.Contains("Metropolitan", StringComparison.OrdinalIgnoreCase))
            municipality = district;
        return (municipality, district, province);
    }

    /// <summary>"P277/1, near Vondwe, Thulamela, Limpopo".</summary>
    public static string Line(string? road, string? place, string? municipality, string? district, string? province)
    {
        var parts = new List<string>();
        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            if (parts.Any(p => p.EndsWith(s, StringComparison.OrdinalIgnoreCase))) return;
            parts.Add(s);
        }
        Add(road);
        if (!string.IsNullOrWhiteSpace(place)) Add("near " + place);
        Add(municipality is null ? (district is null ? null : Short(district)) : Short(municipality));
        Add(province);
        return string.Join(", ", parts);
    }

    public static ReverseResult Build(RoadHit? road, PlaceHit? place, IReadOnlyList<AreaHit> areas, int approximateMetres, string? dataDate)
    {
        var (municipality, district, province) = Areas(areas);
        var roadLabel = road is null ? null : RoadLabel(road.Name, road.Ref);
        if (roadLabel == "") roadLabel = null;
        var line = Line(roadLabel, place?.Name, municipality, district, province);
        bool found = line.Length > 0;
        return new ReverseResult(
            found,
            line,
            roadLabel,
            road?.Highway,
            road is null ? null : (int)Math.Round(road.Metres),
            place?.Name,
            place is null ? null : Math.Round(place.Metres / 1000, 1),
            municipality,
            district,
            province,
            road is null || road.Metres > approximateMetres,
            areas,
            dataDate,
            Importer.Attribution);
    }
}

/// <summary>Reads the nearest road, the nearest place and the areas that hold the point.</summary>
public sealed class Lookup(Db db, Importer importer, IOptions<GeoOptions> options)
{
    private const string Sql = """
        DECLARE @p geography = geography::Point(@lat, @lon, 4326);
        SELECT TOP (1) Name, Ref, Highway, Shape.STDistance(@p) AS Metres
        FROM dbo.GeoRoad WHERE Shape.STDistance(@p) <= @maxRoad ORDER BY Shape.STDistance(@p);
        SELECT TOP (1) Name, Kind, Shape.STDistance(@p) AS Metres
        FROM dbo.GeoPlace WHERE Shape.STDistance(@p) <= @maxPlace ORDER BY Shape.STDistance(@p);
        SELECT Level, Name FROM dbo.GeoArea WHERE Shape.STIntersects(@p) = 1 ORDER BY Level, Name;
        """;

    /// <summary>Null when no data has been imported yet.</summary>
    public async Task<ReverseResult?> ReverseAsync(double lat, double lon, CancellationToken ct)
    {
        var state = await importer.GetStateAsync(ct);
        if (state.DataDate is null) return null;
        var o = options.Value;

        await using var conn = await db.OpenAsync(ct);
        await using var cmd = Db.Command(conn, null, Sql, 30,
            ("@lat", lat), ("@lon", lon), ("@maxRoad", (double)o.MaxRoadMetres), ("@maxPlace", (double)o.MaxPlaceMetres));
        await using var r = await cmd.ExecuteReaderAsync(ct);

        RoadHit? road = null;
        if (await r.ReadAsync(ct)) road = new RoadHit(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3));
        await r.NextResultAsync(ct);
        PlaceHit? place = null;
        if (await r.ReadAsync(ct)) place = new PlaceHit(r.GetString(0), r.GetString(1), r.GetDouble(2));
        await r.NextResultAsync(ct);
        var areas = new List<AreaHit>();
        while (await r.ReadAsync(ct)) areas.Add(new AreaHit(r.GetByte(0), r.GetString(1)));

        return AddressRules.Build(road, place, areas, o.ApproximateMetres, Importer.Day(state.DataDate.Value));
    }

    /// <summary>Point kinds that can be asked for in /nearby.</summary>
    public static readonly string[] Kinds = ["fuel", "toll", "tyres", "repair", "truck_stop"];

    private const string NearbySql = """
        DECLARE @p geography = geography::Point(@lat, @lon, 4326);
        SELECT TOP (@limit) OsmId, Kind, Name, Brand, Diesel, Shape.Lat, Shape.Long, Shape.STDistance(@p) AS Metres
        FROM dbo.GeoPoi WHERE Kind = @kind AND Shape.STDistance(@p) <= @radius ORDER BY Shape.STDistance(@p);
        """;

    /// <summary>The nearest points of one kind within the radius. Null when no point data has been imported yet.</summary>
    public async Task<NearbyResult?> NearbyAsync(double lat, double lon, string kind, int radiusMetres, int limit, CancellationToken ct)
    {
        var state = await importer.GetStateAsync(ct);
        if (state.DataDate is null || state.Pois == 0) return null;

        await using var conn = await db.OpenAsync(ct);
        await using var cmd = Db.Command(conn, null, NearbySql, 30,
            ("@lat", lat), ("@lon", lon), ("@kind", kind), ("@radius", (double)radiusMetres), ("@limit", limit));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var items = new List<PoiHit>();
        while (await r.ReadAsync(ct))
            items.Add(new PoiHit(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4),
                Math.Round(r.GetDouble(5), 6), Math.Round(r.GetDouble(6), 6), (int)Math.Round(r.GetDouble(7))));
        return new NearbyResult(items.Count > 0, kind, radiusMetres, items, Importer.Day(state.DataDate.Value), Importer.Attribution);
    }
}

public static class Coord
{
    public static bool TryParse(string? text, double limit, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        return double.IsFinite(value) && Math.Abs(value) <= limit;
    }
}
