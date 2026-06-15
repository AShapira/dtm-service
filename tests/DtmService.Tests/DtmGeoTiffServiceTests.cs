using GeoJSON.Net.CoordinateReferenceSystem;
using GeoJSON.Net.Feature;
using GeoJSON.Net.Geometry;
using MaxRev.Gdal.Core;
using Microsoft.Extensions.Logging;
using OSGeo.GDAL;
using OSGeo.OSR;

namespace DtmService.Tests;

public sealed class DtmGeoTiffServiceTests : IDisposable
{
    private const double NoData = -9999;
    private readonly string _tempDirectory;
    private readonly string _geoTiffPath;
    private readonly string _webMercatorGeoTiffPath;
    private readonly string _vrtPath;

    public DtmGeoTiffServiceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "dtm-service-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
        _geoTiffPath = Path.Combine(_tempDirectory, "fixture-4326.tif");
        _webMercatorGeoTiffPath = Path.Combine(_tempDirectory, "fixture-3857.tif");
        _vrtPath = Path.Combine(_tempDirectory, "fixture.vrt");

        CreateFixture(_geoTiffPath, epsg: 4326, new[] { 100d, 1d, 0d, 200d, 0d, -1d });
        CreateFixture(_webMercatorGeoTiffPath, epsg: 3857, new[] { -100d, 10d, 0d, 100d, 0d, -10d });
        CreateVrt(_geoTiffPath, _vrtPath);
    }

    [Fact]
    public void ConstructorReadsGeoTiffMetadataAndLeavesCacheEmpty()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);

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
    public void ConstructorAcceptsVrtMetadata()
    {
        using var service = CreateService(_vrtPath, memoryLimitBytes: 16384);

        Assert.Equal(32, service.Metadata.RasterWidth);
        Assert.Equal(32, service.Metadata.RasterHeight);
        Assert.True(service.Metadata.HasNoData);
        Assert.Contains("WGS 84", service.Metadata.Projection);
    }

    [Fact]
    public async Task SamplesNearestByDefaultAndPreservesFeatureShapeAndCrs()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(
            new Feature(new Point(new Position(196.8, 102.2, 10)), new Dictionary<string, object> { ["name"] = "first" }, "a"),
            new Feature(new Point(new Position(184.1, 117.9)), new Dictionary<string, object> { ["name"] = "second" }, "b"));

        var output = await service.SampleAsync(input);

        Assert.Same(input.CRS, output.CRS);
        Assert.Equal("a", output.Features[0].Id);
        Assert.Equal("first", output.Features[0].Properties["name"]);
        Assert.Equal(302d, output.Features[0].Properties["elevation"]);
        Assert.Equal("ok", output.Features[0].Properties["dtmStatus"]);
        Assert.Equal(10, ((Point)output.Features[0].Geometry).Coordinates.Altitude);

        Assert.Equal("b", output.Features[1].Id);
        Assert.Equal(1517d, output.Features[1].Properties["elevation"]);
        Assert.Equal("ok", output.Features[1].Properties["dtmStatus"]);
    }

    [Fact]
    public async Task MarksOutsideExtentAndNoDataAsNullElevation()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(
            PointFeature(200, 200),
            PointFeature(105.5, 193.5));

        var output = await service.SampleAsync(input);

        Assert.Null(output.Features[0].Properties["elevation"]);
        Assert.Equal("outside_extent", output.Features[0].Properties["dtmStatus"]);
        Assert.Null(output.Features[1].Properties["elevation"]);
        Assert.Equal("nodata", output.Features[1].Properties["dtmStatus"]);
    }

    [Fact]
    public async Task BilinearInterpolationReturnsWeightedValue()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(PointFeature(102.25, 196.5));

        var output = await service.SampleAsync(input, new DtmSamplingOptions
        {
            InterpolationMethod = InterpolationMethod.Bilinear
        });

        Assert.Equal(352.25d, (double)output.Features[0].Properties["elevation"], precision: 8);
        Assert.Equal("ok", output.Features[0].Properties["dtmStatus"]);
    }

    [Fact]
    public async Task BilinearInterpolationReturnsNoDataWhenNeighborIsNoData()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(PointFeature(105.25, 193.25));

        var output = await service.SampleAsync(input, new DtmSamplingOptions
        {
            InterpolationMethod = InterpolationMethod.Bilinear
        });

        Assert.Null(output.Features[0].Properties["elevation"]);
        Assert.Equal("nodata", output.Features[0].Properties["dtmStatus"]);
    }

    [Fact]
    public async Task ReprojectsInputCoordinatesForSamplingAndKeepsOutputInInputProjection()
    {
        using var service = CreateService(_webMercatorGeoTiffPath, memoryLimitBytes: 4096);
        var lonLat = Transform(3857, 4326, x: -75, y: 55);
        var input = CreateFeatureCollection(PointFeature(lonLat.X, lonLat.Y));

        var output = await service.SampleAsync(input);

        Assert.Equal(402d, output.Features[0].Properties["elevation"]);
        Assert.Equal("ok", output.Features[0].Properties["dtmStatus"]);
        Assert.Same(input.CRS, output.CRS);
        var point = (Point)output.Features[0].Geometry;
        Assert.Equal(lonLat.X, point.Coordinates.Longitude, precision: 12);
        Assert.Equal(lonLat.Y, point.Coordinates.Latitude, precision: 12);
    }

    [Fact]
    public async Task EvictsLeastRecentlyUsedBlocksToRespectMemoryLimit()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 2048);
        var input = CreateFeatureCollection(
            PointFeature(101, 199),
            PointFeature(117, 199));

        var output = await service.SampleAsync(input);

        Assert.Equal(101d, output.Features[0].Properties["elevation"]);
        Assert.Equal(117d, output.Features[1].Properties["elevation"]);
        Assert.Equal(1, service.CachedBlockCount);
        Assert.Equal(2048, service.CachedBytes);
    }

    [Fact]
    public void ConstructorRejectsMemoryLimitSmallerThanOneBlock()
    {
        var exception = Assert.Throws<DtmConfigurationException>(() => CreateService(_geoTiffPath, memoryLimitBytes: 2047));

        Assert.Contains("smaller than one raster block", exception.Message);
    }

    [Fact]
    public async Task ConcurrentRequestsReturnDeterministicResults()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(
            PointFeature(101.1, 198.9),
            PointFeature(117.1, 198.9));

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => service.SampleAsync(input))
            .ToArray();

        var outputs = await Task.WhenAll(tasks);
        var firstElevation = outputs[0].Features[0].Properties["elevation"];

        Assert.All(outputs, output => Assert.Equal(firstElevation, output.Features[0].Properties["elevation"]));
        Assert.True(service.CachedBytes <= service.MemoryLimitBytes);
    }

    [Fact]
    public async Task MissingCrsFailsClearly()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(PointFeature(101, 199));
        input.CRS = null;

        var exception = await Assert.ThrowsAsync<DtmGeoJsonException>(() => service.SampleAsync(input));

        Assert.Contains("NamedCRS", exception.Message);
    }

    [Fact]
    public async Task UnsupportedCrsFailsClearly()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(PointFeature(101, 199));
        input.CRS = new NamedCRS("CRS84");

        var exception = await Assert.ThrowsAsync<DtmGeoJsonException>(() => service.SampleAsync(input));

        Assert.Contains("Expected EPSG", exception.Message);
    }

    [Fact]
    public async Task NonPointFeatureFailsClearly()
    {
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096);
        var input = CreateFeatureCollection(new Feature(
            new LineString(new[] { new Position(199, 101), new Position(198, 102) }),
            new Dictionary<string, object>()));

        await Assert.ThrowsAsync<DtmGeoJsonException>(() => service.SampleAsync(input));
    }

    [Fact]
    public async Task LogsPerformanceAndErrors()
    {
        var logger = new ListLogger<DtmGeoTiffService>();
        using var service = CreateService(_geoTiffPath, memoryLimitBytes: 4096, logger);
        var input = CreateFeatureCollection(PointFeature(101, 199));

        await service.SampleAsync(input);
        input.CRS = null;
        await Assert.ThrowsAsync<DtmGeoJsonException>(() => service.SampleAsync(input));

        Assert.Contains(logger.Messages, message => message.Contains("Sampled 1 points"));
        Assert.Contains(logger.Messages, message => message.Contains("Failed to sample 1 points"));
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

    private DtmGeoTiffService CreateService(
        string path,
        long memoryLimitBytes,
        ILogger<DtmGeoTiffService>? logger = null)
    {
        return new DtmGeoTiffService(new DtmGeoTiffOptions
        {
            GeoTiffPath = path,
            MemoryLimitBytes = memoryLimitBytes
        }, logger);
    }

    private static FeatureCollection CreateFeatureCollection(params Feature[] features)
    {
        var collection = new FeatureCollection
        {
            CRS = new NamedCRS("EPSG:4326")
        };

        foreach (var feature in features)
        {
            collection.Features.Add(feature);
        }

        return collection;
    }

    private static Feature PointFeature(double longitude, double latitude)
    {
        return new Feature(new Point(new Position(latitude, longitude)), new Dictionary<string, object>());
    }

    private static void CreateFixture(string path, int epsg, double[] geoTransform)
    {
        GdalBase.ConfigureAll();
        Gdal.AllRegister();

        var driver = Gdal.GetDriverByName("GTiff")
            ?? throw new InvalidOperationException("GTiff driver is not available.");

        var options = new[] { "TILED=YES", "BLOCKXSIZE=16", "BLOCKYSIZE=16" };
        using var dataset = driver.Create(path, 32, 32, 1, DataType.GDT_Float64, options)
            ?? throw new InvalidOperationException("Could not create test GeoTIFF.");

        dataset.SetGeoTransform(geoTransform);
        dataset.SetProjection(CreateWkt(epsg));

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

    private static void CreateVrt(string sourcePath, string vrtPath)
    {
        using var source = Gdal.Open(sourcePath, Access.GA_ReadOnly)
            ?? throw new InvalidOperationException("Could not open source GeoTIFF for VRT creation.");
        var driver = Gdal.GetDriverByName("VRT")
            ?? throw new InvalidOperationException("VRT driver is not available.");
        using var vrt = driver.CreateCopy(vrtPath, source, 0, Array.Empty<string>(), null, null)
            ?? throw new InvalidOperationException("Could not create VRT fixture.");
        vrt.FlushCache();
    }

    private static string CreateWkt(int epsg)
    {
        using var spatialReference = new SpatialReference(string.Empty);
        if (spatialReference.ImportFromEPSG(epsg) != 0)
        {
            throw new InvalidOperationException($"Could not import EPSG:{epsg}.");
        }

        spatialReference.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        spatialReference.ExportToWkt(out var wkt, Array.Empty<string>());
        return wkt;
    }

    private static (double X, double Y) Transform(int sourceEpsg, int targetEpsg, double x, double y)
    {
        using var source = new SpatialReference(string.Empty);
        using var target = new SpatialReference(string.Empty);
        source.ImportFromEPSG(sourceEpsg);
        target.ImportFromEPSG(targetEpsg);
        source.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        target.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        using var transform = Osr.CreateCoordinateTransformation(source, target, null);
        var transformed = new double[3];
        transform.TransformPoint(transformed, x, y, 0);
        return (transformed[0], transformed[1]);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state)
        {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
