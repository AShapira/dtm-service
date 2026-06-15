# DtmService

.NET 6 class library for sampling DTM elevations from a single-band GDAL raster dataset. GeoTIFF and VRT inputs are supported through MaxRev.Gdal.

The library opens the raster and reads metadata at service construction time. Pixel data is loaded lazily by internal GDAL block only when requested GeoJSON points need it.

## Packages

The reusable library references:

```xml
<PackageReference Include="GeoJSON.Net" Version="1.4.1" />
<PackageReference Include="MaxRev.Gdal.Core" Version="3.12.1.470" />
<PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="6.0.4" />
```

Host applications must also reference one MaxRev.Gdal runtime package for their deployment target, for example:

```xml
<PackageReference Include="MaxRev.Gdal.WindowsRuntime.Minimal" Version="3.12.1.470" />
```

## Library Usage

```csharp
using DtmService;
using GeoJSON.Net.CoordinateReferenceSystem;
using GeoJSON.Net.Feature;
using GeoJSON.Net.Geometry;
using Microsoft.Extensions.Logging.Abstractions;

var input = new FeatureCollection
{
    CRS = new NamedCRS("EPSG:4326")
};

input.Features.Add(new Feature(
    new Point(new Position(latitude: 31.78, longitude: 35.22)),
    new Dictionary<string, object>(),
    id: "p1"));

using var service = new DtmGeoTiffService(new DtmGeoTiffOptions
{
    GeoTiffPath = "dtm.tif", // .tif, .tiff, or .vrt
    MemoryLimitBytes = 256L * 1024 * 1024
}, NullLogger<DtmGeoTiffService>.Instance);

var output = await service.SampleAsync(input, new DtmSamplingOptions
{
    InterpolationMethod = InterpolationMethod.Bilinear
});
```

Input must be a GeoJSON.Net `FeatureCollection` containing only `Point` geometries. The input collection must explicitly set `CRS` to a `NamedCRS` such as `EPSG:4326`.

Output preserves the input CRS and point coordinates, then adds:

- `elevation`: sampled DTM value, or `null`
- `dtmStatus`: `ok`, `outside_extent`, or `nodata`

If the input CRS differs from the raster CRS, coordinates are reprojected internally with GDAL/OSR for sampling. Output remains in the input CRS.

## Sampling

`InterpolationMethod.NearestNeighbor` is the default and samples the containing pixel.

`InterpolationMethod.Bilinear` samples the four neighboring pixels and returns `nodata` if any required neighbor is outside the raster or NoData.

## Cache And Thread Safety

The cache stores internal GDAL blocks as `double[]` arrays. The configured `MemoryLimitBytes` is enforced by deterministic least-recently-used eviction.

`DtmGeoTiffService` is safe to share across concurrent callers:

- metadata is immutable after construction
- cache state is protected by a lock
- duplicate concurrent misses for the same block share one in-flight load
- GDAL `ReadRaster` calls are serialized with a semaphore

The service logs raster open details, sampling timing, cache hit/miss counts, block reads, and failures through `ILogger<DtmGeoTiffService>`.

## Console Demo

Run with a GeoTIFF:

```powershell
dotnet run --project samples/DtmService.ConsoleDemo -- `
  --dtm data/dtm.tif `
  --input data/points.geojson `
  --output data/sampled.geojson
```

Run with bilinear interpolation:

```powershell
dotnet run --project samples/DtmService.ConsoleDemo -- `
  --dtm data/dtm.tif `
  --input data/points.geojson `
  --output data/sampled-bilinear.geojson `
  --interpolation bilinear
```

Run against a VRT:

```powershell
dotnet run --project samples/DtmService.ConsoleDemo -- `
  --dtm data/dtm.vrt `
  --input data/points.geojson `
  --output data/sampled-vrt.geojson
```

Run multithreaded calls against one shared service instance:

```powershell
dotnet run --project samples/DtmService.ConsoleDemo -- `
  --dtm data/dtm.tif `
  --input data/points.geojson `
  --output data/sampled.geojson `
  --threads 8
```

Demo options:

- `--dtm <path>`: GeoTIFF or VRT path
- `--input <geojson>`: GeoJSON FeatureCollection with `crs.properties.name` like `EPSG:4326`
- `--output <geojson>`: output path
- `--memory-mb <number>`: cache limit, default `256`
- `--interpolation nearest|bilinear`: default `nearest`
- `--threads <number>`: concurrent calls against one service, default `1`

## Tests

Run:

```powershell
dotnet test DtmService.sln
```

The tests create temporary GeoTIFF and VRT fixtures with GDAL and verify typed GeoJSON.Net sampling, CRS validation and reprojection, nearest and bilinear interpolation, NoData/outside extent handling, LRU eviction, logging, and concurrent requests.
