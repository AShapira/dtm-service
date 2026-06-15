# DtmService

.NET 6 class library for sampling DTM elevations from a tiled, single-band GeoTIFF.

The library uses MaxRev.Gdal to open the GeoTIFF and read metadata at service construction time. Raster pixel data is loaded lazily by internal GDAL block only when a GeoJSON point request needs it.

## Usage

Reference the reusable library:

```xml
<PackageReference Include="MaxRev.Gdal.Core" Version="3.13.1.534" />
```

Host applications must also reference one runtime package for their deployment target, for example:

```xml
<PackageReference Include="MaxRev.Gdal.WindowsRuntime.Minimal" Version="3.13.1.534" />
```

Sample:

```csharp
using DtmService;

using var service = new DtmGeoTiffService(new DtmGeoTiffOptions
{
    GeoTiffPath = "dtm.tif",
    MemoryLimitBytes = 256L * 1024 * 1024
});

var outputGeoJson = await service.SampleGeoJsonAsync(inputGeoJson, cancellationToken);
```

Input must be a GeoJSON `FeatureCollection` containing `Point` geometries. Output preserves the input features and adds:

- `elevation`: sampled DTM value, or `null`
- `dtmStatus`: `ok`, `outside_extent`, or `nodata`

Coordinates are assumed to already be in the same projection as the DTM. No reprojection is performed.

## Cache Behavior

The cache stores internal GDAL blocks as `double[]` arrays. The configured `MemoryLimitBytes` is enforced by deterministic least-recently-used eviction.

If the memory limit is smaller than one full internal GeoTIFF block, service construction fails with `DtmConfigurationException`.

## Thread Safety

`DtmGeoTiffService` is safe to share across concurrent callers:

- metadata is immutable after construction
- cache state is protected by a lock
- duplicate concurrent misses for the same block share one in-flight load
- GDAL `ReadRaster` calls are serialized with a semaphore

The implementation serializes reads because normal GDAL dataset and raster band instances are stateful and should not be used concurrently from multiple threads through the same instance.

Higher-throughput alternatives for later versions:

- thread-local GDAL dataset handles, trading more native handles and GDAL cache usage for parallel reads
- GDAL 3.10+ read-only thread-safe raster datasets through `GDAL_OF_THREAD_SAFE`, if the selected MaxRev/GDAL binding exposes the needed API surface reliably

References:

- [GDAL multi-threading](https://gdal.org/en/stable/user/multithreading.html)
- [GDAL RFC 101 raster dataset thread safety](https://gdal.org/en/stable/development/rfc/rfc101_raster_dataset_threadsafety.html)
- [MaxRev gdal.netcore](https://github.com/MaxRev-Dev/gdal.netcore)

## Tests

Run:

```powershell
dotnet test DtmService.sln
```

The tests create a temporary tiled GeoTIFF fixture with GDAL and verify metadata-only startup, nearest-pixel sampling, NoData/outside extent handling, LRU eviction, and concurrent requests.
