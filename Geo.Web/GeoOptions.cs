namespace TransLog.Geo;

/// <summary>Settings under "Geo" in appsettings. Keys and the token come from appsettings.Production.json (written by Deploy).</summary>
public sealed class GeoOptions
{
    /// <summary>The key TransLog sends in the X-Api-Key header. Empty = /reverse answers 503.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>The key for the /import page (X-Admin-Key). Empty = the page's buttons answer 503.</summary>
    public string AdminKey { get; set; } = "";

    /// <summary>Where info.json and the three CSV files are downloaded from (the places-data release).</summary>
    public string DataUrl { get; set; } = "https://github.com/destianlight/TransLog.Geo/releases/download/places-data/";

    /// <summary>Folder for downloaded files during an import. Empty = App_Data/import in the app folder.</summary>
    public string FilesRoot { get; set; } = "";

    /// <summary>Rows per batch for roads and places.</summary>
    public int BatchRows { get; set; } = 1000;

    /// <summary>Rows per batch for areas (big polygons).</summary>
    public int AreaBatchRows { get; set; } = 10;

    /// <summary>Pause after each batch.</summary>
    public int BatchPauseSeconds { get; set; } = 10;

    /// <summary>How often the release is checked for new data.</summary>
    public int CheckHours { get; set; } = 24;

    /// <summary>When the data is older than this, Geo asks GitHub to build new data (needs GitHubToken).</summary>
    public int RefreshDays { get; set; } = 90;

    /// <summary>False in tests: no background worker.</summary>
    public bool WorkerEnabled { get; set; } = true;

    /// <summary>Optional fine-grained token (this repository only, Actions: read and write).</summary>
    public string GitHubToken { get; set; } = "";
    public string GitHubRepo { get; set; } = "destianlight/TransLog.Geo";
    public string GitHubWorkflow { get; set; } = "places-data.yml";
    public string GitHubRef { get; set; } = "main";

    /// <summary>Nearest road searched within this distance.</summary>
    public int MaxRoadMetres { get; set; } = 1000;

    /// <summary>Nearest place searched within this distance.</summary>
    public int MaxPlaceMetres { get; set; } = 10000;

    /// <summary>A nearest road further than this (or none) makes the address approximate.</summary>
    public int ApproximateMetres { get; set; } = 100;
}
