# TransLog Geo

Address lookup for TransLog: coordinates in, address out. Data © OpenStreetMap contributors (ODbL 1.0).

## Calls

`GET /reverse?lat=-22.894700&lon=30.530412` with header `X-Api-Key: <GEO_API_KEY>`

```json
{
  "found": true,
  "address": "P277/1, near Vondwe, Thulamela, Limpopo",
  "road": "P277/1", "roadType": "tertiary", "roadMetres": 78,
  "place": "Vondwe", "placeKm": 1.5,
  "municipality": "Thulamela Local Municipality",
  "district": "Vhembe District Municipality",
  "province": "Limpopo",
  "approximate": false,
  "areas": [{ "level": 4, "name": "Limpopo" }],
  "dataDate": "2026-11-27",
  "attribution": "© OpenStreetMap contributors"
}
```

- 401: no or wrong key. 400: bad lat or lon. 503: no data imported yet (or no key set on the server).
- `approximate` is true when there is no road within 100 m.
- `found` is false (and `address` empty) outside the data.

`GET /status` (public): data date, row counts, last check, the latest import.

`GET /import`: page with the admin key box and the buttons Check for new data, Import now, Ask GitHub for new data, Cancel import.

## How the data stays fresh

1. **Build places data** (GitHub Actions) downloads South Africa from Geofabrik, keeps named roads, places and boundaries, and publishes `info.json`, `roads.csv.gz`, `places.csv.gz` and `areas.csv.gz` to the release `places-data`.
2. Geo reads `info.json` once a day. When its data date is newer than the data in use, Geo imports it.
3. When the data is older than 90 days, Geo starts Build places data itself (needs `GEO_GITHUB_TOKEN`), then checks every 15 minutes for 3 hours. Without the token, run the workflow by hand.

The import runs 1 000 rows, then waits 10 seconds (`Geo:BatchRows`, `Geo:BatchPauseSeconds`; areas 10 at a time). Each batch and its progress are saved in one transaction (`ImportJob`), so a restart carries on where it was. Lookups use the old tables until the new ones are complete; then they are swapped in one step.

## Settings

All under `Geo` in `appsettings.json`; secrets come from `appsettings.Production.json`, written by Deploy from the repository secrets (see `github-setup/deploy.yml`).
