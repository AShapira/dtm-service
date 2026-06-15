using System.Text.Json;
using System.Text.Json.Nodes;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;

namespace DtmService.Tests;

public sealed class DtmGeoTiffServiceTests : IDisposable
{
    private const double NoData = -9999;
    private readonly string _tempDirectory;
    private readonly string _geoTiffPath;

    public DtmGeoTiffServiceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "dtm-service-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
        _geoTiffPath = Path.Combine(_tempDirectory, "fixture.tif");
        CreateFixture(_geoTiffPath);
    }

    [Fact]
    public void ConstructorReadsMetadataAndLeavesCacheEmpty()
    {
        using var service = CreateService(memoryLimitBytes: 4096);

        Assert.Equal(32, service.Metadata.RasterWidth);
        Assert.Equal(32, service.Metadata.RasterHeight);
        Assert.Equal(16, service.Metadata.BlockWidth);
        Assert.Equal(16, service.Metadata.BlockHeight);
        Assert.Equal(DataType.GDT_Float64, service.Metadata.DataType);
        Assert.True(service.Metadata.HasNoData);
        Assert.Equal(NoData, service.Metadata.NoDataValue);
        Assert.Equal(0, service.CachedBlockCount);
        Assert.Equal(0, service.CachedBytes);
    }

    [Fact]
    public async Task SamplesNearestPixelAndPreservesFeatureShape()
    {
        using var service = CreateService(memoryLimitBytes: 4096);
        var input = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "id": "a",
              "properties": { "name": "first" },
              "geometry": { "type": "Point", "coordinates": [102.2, 196.8, 10] }
            },
            {
              "type": "Feature",
              "id": "b",
              "properties": { "name": "second" },
              "geometry": { "type": "Point", "coordinates": [117.9, 184.1] }
            }
          ]
        }
        """;

        var output = await service.SampleGeoJsonAsync(input);
        var root = ParseObject(output);
        var features = root["features"]!.AsArray();

        Assert.Equal("a", features[0]!["id"]!.GetValue<string>());
        Assert.Equal("first", features[0]!["properties"]!["name"]!.GetValue<string>());
        Assert.Equal(302, features[0]!["properties"]!["elevation"]!.GetValue<double>());
        Assert.Equal("ok", features[0]!["properties"]!["dtmStatus"]!.GetValue<string>());
        Assert.Equal(3, features[0]!["geometry"]!["coordinates"]!.AsArray().Count);

        Assert.Equal("b", features[1]!["id"]!.GetValue<string>());
        Assert.Equal(1517, features[1]!["properties"]!["elevation"]!.GetValue<double>());
        Assert.Equal("ok", features[1]!["properties"]!["dtmStatus"]!.GetValue<string>());
    }

    [Fact]
    public async Task MarksOutsideExtentAndNoDataAsNullElevation()
    {
        using var service = CreateService(memoryLimitBytes: 4096);
        var input = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [200, 200] }
            },
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [105.5, 193.5] }
            }
          ]
        }
        """;

        var output = await service.SampleGeoJsonAsync(input);
        var features = ParseObject(output)["features"]!.AsArray();

        Assert.Null(features[0]!["properties"]!["elevation"]);
        Assert.Equal("outside_extent", features[0]!["properties"]!["dtmStatus"]!.GetValue<string>());
        Assert.Null(features[1]!["properties"]!["elevation"]);
        Assert.Equal("nodata", features[1]!["properties"]!["dtmStatus"]!.GetValue<string>());
    }

    [Fact]
    public async Task EvictsLeastRecentlyUsedBlocksToRespectMemoryLimit()
    {
        using var service = CreateService(memoryLimitBytes: 2048);
        var input = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [101, 199] }
            },
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [117, 199] }
            }
          ]
        }
        """;

        var output = await service.SampleGeoJsonAsync(input);
        var features = ParseObject(output)["features"]!.AsArray();

        Assert.Equal(101, features[0]!["properties"]!["elevation"]!.GetValue<double>());
        Assert.Equal(117, features[1]!["properties"]!["elevation"]!.GetValue<double>());
        Assert.Equal(1, service.CachedBlockCount);
        Assert.Equal(2048, service.CachedBytes);
    }

    [Fact]
    public void ConstructorRejectsMemoryLimitSmallerThanOneBlock()
    {
        var exception = Assert.Throws<DtmConfigurationException>(() => CreateService(memoryLimitBytes: 2047));

        Assert.Contains("smaller than one raster block", exception.Message);
    }

    [Fact]
    public async Task RepeatedPointsInOneBlockReuseCachedBlock()
    {
        using var service = CreateService(memoryLimitBytes: 4096);
        var input = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [101.1, 198.9] }
            },
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [102.1, 197.9] }
            }
          ]
        }
        """;

        await service.SampleGeoJsonAsync(input);

        Assert.Equal(1, service.CachedBlockCount);
        Assert.Equal(2048, service.CachedBytes);
    }

    [Fact]
    public async Task ConcurrentRequestsReturnDeterministicResults()
    {
        using var service = CreateService(memoryLimitBytes: 4096);
        var input = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [101.1, 198.9] }
            },
            {
              "type": "Feature",
              "properties": {},
              "geometry": { "type": "Point", "coordinates": [117.1, 198.9] }
            }
          ]
        }
        """;

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => service.SampleGeoJsonAsync(input))
            .ToArray();

        var outputs = await Task.WhenAll(tasks);

        Assert.All(outputs, output => Assert.Equal(outputs[0], output));
        Assert.True(service.CachedBytes <= service.MemoryLimitBytes);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"type":"Point","coordinates":[1,2]}""")]
    [InlineData("""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[1,2],[3,4]]}}]}""")]
    [InlineData("""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{},"geometry":{"type":"Point","coordinates":["x",2]}}]}""")]
    public async Task InvalidGeoJsonFailsClearly(string input)
    {
        using var service = CreateService(memoryLimitBytes: 4096);

        await Assert.ThrowsAsync<DtmGeoJsonException>(() => service.SampleGeoJsonAsync(input));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
        catch
        {
            // Best effort cleanup for files still held by a failed GDAL test.
        }
    }

    private DtmGeoTiffService CreateService(long memoryLimitBytes)
    {
        return new DtmGeoTiffService(new DtmGeoTiffOptions
        {
            GeoTiffPath = _geoTiffPath,
            MemoryLimitBytes = memoryLimitBytes
        });
    }

    private static void CreateFixture(string path)
    {
        GdalBase.ConfigureAll();
        Gdal.AllRegister();

        var driver = Gdal.GetDriverByName("GTiff")
            ?? throw new InvalidOperationException("GTiff driver is not available.");

        var options = new[] { "TILED=YES", "BLOCKXSIZE=16", "BLOCKYSIZE=16" };
        using var dataset = driver.Create(path, 32, 32, 1, DataType.GDT_Float64, options)
            ?? throw new InvalidOperationException("Could not create test GeoTIFF.");

        dataset.SetGeoTransform(new[] { 100d, 1d, 0d, 200d, 0d, -1d });

        var values = new double[32 * 32];
        for (var line = 0; line < 32; line++)
        {
            for (var pixel = 0; pixel < 32; pixel++)
            {
                values[(line * 32) + pixel] = (line * 100) + pixel;
            }
        }

        values[(6 * 32) + 5] = NoData;

        var band = dataset.GetRasterBand(1);
        band.SetNoDataValue(NoData);
        var error = band.WriteRaster(0, 0, 32, 32, values, 32, 32, 0, 0);
        if (error != CPLErr.CE_None)
        {
            throw new InvalidOperationException($"Could not write test GeoTIFF: {error}");
        }

        band.FlushCache();
        dataset.FlushCache();
    }

    private static JsonObject ParseObject(string json)
    {
        return JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException("Expected JSON object.");
    }
}
