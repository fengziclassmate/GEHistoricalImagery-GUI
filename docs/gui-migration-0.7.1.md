# GUI migration to upstream 0.7.1

## Scope

- Branch: `migration/upstream-0.7.1`.
- Upstream baseline: `b3310db2b1bbf6c91cf7560815c836847768644b` (0.7.1).
- Imports the local WPF GUI and its SHP/date-query workflow onto upstream .NET 10,
  GDAL/OGR geometry, provider libraries, pooled tile images and raster output.
- This is an independent Windows x64 build. It does not overwrite or merge into
  the existing GUI/main checkout. The source snapshot is taken from the exact
  upstream commit above; the migration commit is parented to this fork's remote
  `main` so it can be pushed without importing upstream's large binary history.

## Architecture

```text
Before (local GUI beside separate CLI implementation)
  WPF GUI -> DownloadService -> legacy geometry / tile implementation
  CLI     -> DownloadCommand -> its own provider / save / retry implementation

After
  WPF GUI ----+
              +-> DownloadService -> upstream providers -> EarthImage / GDAL
  CLI adapter-+         |
                        +-> bounded work, cancellation, masks, output protection
  WPF GUI -> AvailabilityService -> provider metadata -> region date cache
  GUI/CLI -> RegionFileLoader -> GDAL/OGR, WGS84, holes and multipolygons
  Provider libraries -> CachedHttpClient -> shared connections + atomic disk cache
```

The download module owns date matching, tile fallback, clipping and saving. The
GUI/CLI own presentation and argument parsing. Native regions/datasets have
explicit ownership; in-flight results are drained and disposed before closing
their region. HTTP requests and cache-lock waits share the operation's cancellation
token. Cancellation never releases a cache lock while its owner is still writing.

## Preserved And Improved

- SHP/ZIP/KML/KMZ import; SHP updates coordinate bounds and retains polygon holes.
- Multiple SHP features have a default combined region plus individual choices.
- SHP needs its original `.shx`, `.dbf` and a readable coordinate system
  (normally `.prj`). Missing CRS is an error, not an assumption of WGS84.
- Projected coordinates are transformed using traditional longitude/latitude
  axis order. Invalid polygons and unsupported latitudes are rejected.
- Date query, multiselect, exact-date download, full-width horizontally scrollable
  log, larger date input, existing icon and clear-region control.
- Four date-match modes follow upstream: Exact, Closest, ClosestBefore,
  ClosestAfter. Selecting a queried date switches to Exact.
- Changing region/provider/zoom/date mode clears the visible date selection and
  dates copied from those query results. Manually entered dates remain editable.
- Downloads and queries run off the UI thread. Closing during a job first cancels
  and waits for native resources; settings cannot change during a running job.
- A small AOI wholly within one tile is still clipped. Missing tiles remain masked.
- Existing output files are never silently overwritten; failed/cancelled output is
  removed. The CLI and GUI now use the same download implementation.

## What Dates Mean

- TM dates come from Google Earth TimeMachine tile metadata.
- Wayback capture dates are source acquisition dates reported for tile centers.
  They are not inferred from the layer publication date.
- Wayback layer dates identify published mosaics. Different parts of one mosaic
  may have different capture dates.
- Coverage counts are tile counts, not a guarantee that every pixel was acquired
  on the selected day. Mixed-source tiles are an upstream data limitation.
- Missing capture dates, malformed responses and failed metadata requests are
  reported as errors rather than fabricated dates or successful empty results.
- The fallback log explicitly records substituted dates when a non-exact matching
  mode is used. Exact matching does not mean cloud-free or physically uniform data.

## Cache

- Default root: `%LOCALAPPDATA%\GEHistoricalImagery`.
- HTTP data: `http-cache`; completed date results: `availability-cache`.
- Date key: schema version + provider + zoom + Wayback date mode + region WKT.
  Identical geometry can reuse results even if its file name changes.
- Date results expire after 30 days. Geometry encoded differently may miss the
  cache despite being spatially equivalent; no unsafe coordinate rounding is used.
- Refresh skips cached HTTP metadata reads and writes successful responses back,
  so subsequent downloads use refreshed metadata. It does not erase imagery files.
- Successful empty results replace earlier results. Failed/cancelled queries do
  not replace a completed date-list cache. Writes use temporary files + atomic move.
- Schema v3 separates this build's results from earlier date-query semantics.
- Cache is optional. Normal repeated requests with the same key share one cached
  response; HTTP connections are reused across jobs.

## Build And Verify

Requires Windows x64 and a .NET 10 SDK to build. The published GUI includes the
runtime and does not require a separately installed .NET runtime.

```powershell
dotnet restore GEHistoricalImagery.slnx --disable-parallel
dotnet build GEHistoricalImagery.slnx --no-restore -m:1
dotnet test GEHistoricalImagery.slnx --no-restore -m:1
dotnet run --project tools/GuiSmoke/GuiSmoke.csproj -- artifacts/smoke
# Optional small real Wayback download, requires network:
dotnet run --project tools/GuiSmoke/GuiSmoke.csproj -- artifacts/smoke --online
./tools/Publish-Gui.ps1 -OutputDirectory ./artifacts/publish/gui-0.7.1
```

Regression tests cover coordinate order, reprojection, polygon holes, combined
features, ZIP traversal, cache isolation/expiry/corruption/refresh, HTTP errors and
cancellation, bounded result disposal, clipping and output protection. Native WPF
smoke checks coordinate/date selection, invalidation and layout at 1260x900 and
1120x860; captures are written under `artifacts/smoke`.

## Verification Record (2026-08-31)

- Solution tests: 168 passed, 0 failed, 0 skipped (77 application, 52 Google Earth,
  39 common geometry tests).
- Windows x64 self-contained GUI publish and startup/input-idle check passed.
- Native WPF smoke: both window sizes passed; SHP bounds, same-bounds feature
  changes, date selection, date-mode/provider invalidation and manual-date editing
  passed.
- Live Wayback metadata: Ningbo AOI 121.696-121.6963 E, 29.974-29.9743 N, z18.
  Selected layer 2025-04-24; tile-center capture date 2020-02-18; one intersecting
  metadata feature. These are distinct date meanings, not a date substitution.
- Live raster: 1/1 tile, 56x65 pixels, three bands, nonblank pixels and valid affine
  georeferencing.
- Two rounds of independent code review informed the error/cancellation and
  date-provenance fixes.

## Limits

- Windows WPF GUI only; no web/mobile UI.
- The online smoke uses a tiny Wayback layer AOI and verifies its GeoTIFF. It is
  not a large-area, all-dates or all-providers certification.
- Google Earth network availability, large-region memory/disk pressure, uncommon
  projections and all high-DPI/multi-monitor layouts still need field validation.
- This branch retains upstream CLI availability/dump/info commands. The GUI's
  persistent region date cache is not applied to those CLI command outputs.
- The initial query still depends on provider latency and region/zoom size.
  Caching speeds repeated queries; it cannot remove the cost of unseen metadata.
- No push, main-branch merge or replacement of the existing GUI is part of this
  migration.
