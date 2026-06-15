using System.Diagnostics;
using GeoJSON.Net.CoordinateReferenceSystem;
using GeoJSON.Net.Feature;
using GeoJSON.Net.Geometry;
using MaxRev.Gdal.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OSGeo.GDAL;
using OSGeo.OSR;

namespace DtmService;

public sealed class DtmGeoTiffService : IDtmGeoTiffService
{
    private readonly Dataset _dataset;
    private readonly Band _band;
    private readonly string _elevationPropertyName;
    private readonly string _statusPropertyName;
    private readonly ILogger<DtmGeoTiffService> _logger;
    private readonly SpatialReference _dtmSpatialReference;
    private readonly string? _dtmAuthorityCode;
    private readonly object _cacheLock = new();
    private readonly Dictionary<BlockKey, LinkedListNode<RasterBlock>> _cache = new();
    private readonly LinkedList<RasterBlock> _lru = new();
    private readonly Dictionary<BlockKey, Task<RasterBlock>> _inflightLoads = new();
    private readonly SemaphoreSlim _gdalReadLock = new(1, 1);
    private bool _disposed;
    private long _cachedBytes;

    public DtmGeoTiffService(
        DtmGeoTiffOptions options,
        ILogger<DtmGeoTiffService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _logger = logger ?? NullLogger<DtmGeoTiffService>.Instance;

        if (string.IsNullOrWhiteSpace(options.GeoTiffPath))
        {
            throw new DtmConfigurationException("GeoTIFF or VRT path is required.");
        }

        if (options.MemoryLimitBytes <= 0)
        {
            throw new DtmConfigurationException("Memory limit must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(options.ElevationPropertyName))
        {
            throw new DtmConfigurationException("Elevation property name is required.");
        }

        if (string.IsNullOrWhiteSpace(options.StatusPropertyName))
        {
            throw new DtmConfigurationException("Status property name is required.");
        }

        GdalBase.ConfigureAll();
        Gdal.AllRegister();

        _dataset = Gdal.Open(options.GeoTiffPath, Access.GA_ReadOnly)
            ?? throw new DtmConfigurationException($"Could not open GDAL raster dataset: {options.GeoTiffPath}");

        try
        {
            if (_dataset.RasterCount != 1)
            {
                throw new DtmConfigurationException($"Expected a single-band raster dataset, but found {_dataset.RasterCount} bands.");
            }

            _band = _dataset.GetRasterBand(1)
                ?? throw new DtmConfigurationException("Could not open raster band 1.");

            Metadata = ReadMetadata(_dataset, _band);
            _dtmSpatialReference = CreateSpatialReferenceFromWkt(Metadata.Projection);
            _dtmAuthorityCode = GetAuthorityCode(_dtmSpatialReference);

            var maxBlockBytes = (long)Metadata.BlockWidth * Metadata.BlockHeight * sizeof(double);
            if (maxBlockBytes > options.MemoryLimitBytes)
            {
                throw new DtmConfigurationException(
                    $"Memory limit ({options.MemoryLimitBytes} bytes) is smaller than one raster block ({maxBlockBytes} bytes).");
            }
        }
        catch (Exception ex)
        {
            _dataset.Dispose();
            _logger.LogError(ex, "Failed to initialize DTM raster dataset from {Path}", options.GeoTiffPath);
            throw;
        }

        MemoryLimitBytes = options.MemoryLimitBytes;
        _elevationPropertyName = options.ElevationPropertyName;
        _statusPropertyName = options.StatusPropertyName;

        _logger.LogInformation(
            "Opened DTM raster dataset {Path}: {Width}x{Height}, block {BlockWidth}x{BlockHeight}, data type {DataType}, projection authority {Authority}",
            options.GeoTiffPath,
            Metadata.RasterWidth,
            Metadata.RasterHeight,
            Metadata.BlockWidth,
            Metadata.BlockHeight,
            Metadata.DataType,
            _dtmAuthorityCode ?? "unknown");
    }

    public DtmGeoTiffMetadata Metadata { get; }

    public long MemoryLimitBytes { get; }

    public long CachedBytes
    {
        get
        {
            lock (_cacheLock)
            {
                return _cachedBytes;
            }
        }
    }

    public int CachedBlockCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _cache.Count;
            }
        }
    }

    public async Task<FeatureCollection> SampleAsync(
        FeatureCollection input,
        DtmSamplingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(input);

        options ??= new DtmSamplingOptions();
        var stopwatch = Stopwatch.StartNew();
        var features = input.Features ?? throw new DtmGeoJsonException("GeoJSON FeatureCollection must contain features.");
        var requestStats = new RequestStats();

        try
        {
            using var projection = CreateRequestProjection(input);
            var output = CloneFeatureCollectionHeader(input);
            var samples = new List<PointSample>(features.Count);

            _logger.LogInformation(
                "Sampling {PointCount} GeoJSON points using {InterpolationMethod}; input CRS {InputCrs}; DTM CRS {DtmCrs}",
                features.Count,
                options.InterpolationMethod,
                projection.InputAuthorityCode,
                _dtmAuthorityCode ?? "unknown");

            for (var i = 0; i < features.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var feature = features[i] ?? throw new DtmGeoJsonException($"Feature at index {i} must not be null.");
                var point = feature.Geometry as Point
                    ?? throw new DtmGeoJsonException($"Feature at index {i} must contain a Point geometry.");

                var transformed = projection.Transform(point.Coordinates.Longitude, point.Coordinates.Latitude);
                var properties = CloneProperties(feature.Properties);
                var outputFeature = new Feature(feature.Geometry, properties, feature.Id)
                {
                    BoundingBoxes = feature.BoundingBoxes,
                    CRS = feature.CRS
                };
                output.Features.Add(outputFeature);

                var pixelLine = WorldToPixelDouble(transformed.X, transformed.Y);
                if (!IsInsideRaster(pixelLine.Pixel, pixelLine.Line))
                {
                    SetSampleResult(properties, null, "outside_extent");
                    continue;
                }

                samples.Add(new PointSample(pixelLine.Pixel, pixelLine.Line, properties));
            }

            foreach (var sample in samples)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var result = options.InterpolationMethod switch
                {
                    InterpolationMethod.NearestNeighbor => await SampleNearestAsync(sample.Pixel, sample.Line, requestStats, cancellationToken).ConfigureAwait(false),
                    InterpolationMethod.Bilinear => await SampleBilinearAsync(sample.Pixel, sample.Line, requestStats, cancellationToken).ConfigureAwait(false),
                    _ => throw new DtmConfigurationException($"Unsupported interpolation method: {options.InterpolationMethod}")
                };

                SetSampleResult(sample.Properties, result.Elevation, result.Status);
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Sampled {PointCount} points in {ElapsedMs} ms. Cache hits: {CacheHits}; misses: {CacheMisses}; blocks read: {BlocksRead}; cached bytes: {CachedBytes}",
                features.Count,
                stopwatch.ElapsedMilliseconds,
                requestStats.CacheHits,
                requestStats.CacheMisses,
                requestStats.BlocksRead,
                CachedBytes);

            return output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            _logger.LogError(
                ex,
                "Failed to sample {PointCount} points after {ElapsedMs} ms using {InterpolationMethod}",
                features.Count,
                stopwatch.ElapsedMilliseconds,
                options.InterpolationMethod);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gdalReadLock.Dispose();
        _dtmSpatialReference.Dispose();
        _band.Dispose();
        _dataset.Dispose();
    }

    private static DtmGeoTiffMetadata ReadMetadata(Dataset dataset, Band band)
    {
        var geoTransform = new double[6];
        dataset.GetGeoTransform(geoTransform);

        var inverseGeoTransform = new double[6];
        if (Gdal.InvGeoTransform(geoTransform, inverseGeoTransform) == 0)
        {
            throw new DtmConfigurationException("Raster geotransform is not invertible.");
        }

        band.GetBlockSize(out var blockWidth, out var blockHeight);
        if (blockWidth <= 0 || blockHeight <= 0)
        {
            throw new DtmConfigurationException("Raster band returned an invalid block size.");
        }

        band.GetNoDataValue(out var noData, out var hasNoData);
        var projection = dataset.GetProjectionRef() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(projection))
        {
            throw new DtmConfigurationException("Raster dataset must expose a projection.");
        }

        var extent = CalculateExtent(dataset.RasterXSize, dataset.RasterYSize, geoTransform);

        return new DtmGeoTiffMetadata(
            dataset.RasterXSize,
            dataset.RasterYSize,
            blockWidth,
            blockHeight,
            band.DataType,
            hasNoData != 0,
            hasNoData != 0 ? noData : null,
            projection,
            geoTransform,
            inverseGeoTransform,
            extent);
    }

    private static RasterExtent CalculateExtent(int width, int height, IReadOnlyList<double> transform)
    {
        var corners = new[]
        {
            PixelToWorld(0, 0, transform),
            PixelToWorld(width, 0, transform),
            PixelToWorld(0, height, transform),
            PixelToWorld(width, height, transform)
        };

        return new RasterExtent(
            corners.Min(c => c.X),
            corners.Min(c => c.Y),
            corners.Max(c => c.X),
            corners.Max(c => c.Y));
    }

    private static (double X, double Y) PixelToWorld(double pixel, double line, IReadOnlyList<double> transform)
    {
        return (
            transform[0] + (pixel * transform[1]) + (line * transform[2]),
            transform[3] + (pixel * transform[4]) + (line * transform[5]));
    }

    private (double Pixel, double Line) WorldToPixelDouble(double x, double y)
    {
        var inverse = Metadata.InverseGeoTransform;
        return (
            inverse[0] + (inverse[1] * x) + (inverse[2] * y),
            inverse[3] + (inverse[4] * x) + (inverse[5] * y));
    }

    private bool IsInsideRaster(double pixel, double line)
    {
        return pixel >= 0 && line >= 0 && pixel < Metadata.RasterWidth && line < Metadata.RasterHeight;
    }

    private async Task<SampleResult> SampleNearestAsync(
        double pixel,
        double line,
        RequestStats stats,
        CancellationToken cancellationToken)
    {
        var nearestPixel = (int)Math.Floor(pixel);
        var nearestLine = (int)Math.Floor(line);
        var value = await GetPixelValueAsync(nearestPixel, nearestLine, stats, cancellationToken).ConfigureAwait(false);

        return IsNoData(value)
            ? new SampleResult(null, "nodata")
            : new SampleResult(value, "ok");
    }

    private async Task<SampleResult> SampleBilinearAsync(
        double pixel,
        double line,
        RequestStats stats,
        CancellationToken cancellationToken)
    {
        var x0 = (int)Math.Floor(pixel);
        var y0 = (int)Math.Floor(line);
        var x1 = x0 + 1;
        var y1 = y0 + 1;

        if (x0 < 0 || y0 < 0 || x1 >= Metadata.RasterWidth || y1 >= Metadata.RasterHeight)
        {
            return new SampleResult(null, "nodata");
        }

        var q11 = await GetPixelValueAsync(x0, y0, stats, cancellationToken).ConfigureAwait(false);
        var q21 = await GetPixelValueAsync(x1, y0, stats, cancellationToken).ConfigureAwait(false);
        var q12 = await GetPixelValueAsync(x0, y1, stats, cancellationToken).ConfigureAwait(false);
        var q22 = await GetPixelValueAsync(x1, y1, stats, cancellationToken).ConfigureAwait(false);

        if (IsNoData(q11) || IsNoData(q21) || IsNoData(q12) || IsNoData(q22))
        {
            return new SampleResult(null, "nodata");
        }

        var dx = pixel - x0;
        var dy = line - y0;
        var top = (q11 * (1 - dx)) + (q21 * dx);
        var bottom = (q12 * (1 - dx)) + (q22 * dx);
        return new SampleResult((top * (1 - dy)) + (bottom * dy), "ok");
    }

    private async Task<double> GetPixelValueAsync(
        int pixel,
        int line,
        RequestStats stats,
        CancellationToken cancellationToken)
    {
        if (pixel < 0 || line < 0 || pixel >= Metadata.RasterWidth || line >= Metadata.RasterHeight)
        {
            throw new DtmException($"Pixel ({pixel}, {line}) is outside raster bounds.");
        }

        var key = new BlockKey(pixel / Metadata.BlockWidth, line / Metadata.BlockHeight);
        var block = await GetOrLoadBlockAsync(key, stats, cancellationToken).ConfigureAwait(false);
        return block.GetValue(pixel, line);
    }

    private async Task<RasterBlock> GetOrLoadBlockAsync(
        BlockKey key,
        RequestStats stats,
        CancellationToken cancellationToken)
    {
        Task<RasterBlock> loadTask;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var existingNode))
            {
                _lru.Remove(existingNode);
                _lru.AddFirst(existingNode);
                stats.CacheHits++;
                return existingNode.Value;
            }

            if (!_inflightLoads.TryGetValue(key, out loadTask!))
            {
                stats.CacheMisses++;
                _logger.LogDebug("Cache miss for raster block {BlockX},{BlockY}", key.BlockX, key.BlockY);
                loadTask = LoadAndCacheBlockAsync(key, stats);
                _inflightLoads.Add(key, loadTask);
            }
            else
            {
                stats.CacheHits++;
            }
        }

        return await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterBlock> LoadAndCacheBlockAsync(BlockKey key, RequestStats stats)
    {
        try
        {
            var block = await ReadBlockAsync(key).ConfigureAwait(false);
            stats.BlocksRead++;

            lock (_cacheLock)
            {
                if (_cache.TryGetValue(key, out var existingNode))
                {
                    _lru.Remove(existingNode);
                    _lru.AddFirst(existingNode);
                    return existingNode.Value;
                }

                InsertBlock(block);
                return block;
            }
        }
        finally
        {
            lock (_cacheLock)
            {
                _inflightLoads.Remove(key);
            }
        }
    }

    private async Task<RasterBlock> ReadBlockAsync(BlockKey key)
    {
        var xOffset = key.BlockX * Metadata.BlockWidth;
        var yOffset = key.BlockY * Metadata.BlockHeight;
        var width = Math.Min(Metadata.BlockWidth, Metadata.RasterWidth - xOffset);
        var height = Math.Min(Metadata.BlockHeight, Metadata.RasterHeight - yOffset);
        var values = new double[width * height];

        await _gdalReadLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var error = _band.ReadRaster(xOffset, yOffset, width, height, values, width, height, 0, 0);
            if (error != CPLErr.CE_None)
            {
                throw new DtmException($"GDAL failed to read raster block ({key.BlockX}, {key.BlockY}): {error}");
            }
        }
        finally
        {
            _gdalReadLock.Release();
        }

        _logger.LogDebug(
            "Read raster block {BlockX},{BlockY} at offset {XOffset},{YOffset} size {Width}x{Height}",
            key.BlockX,
            key.BlockY,
            xOffset,
            yOffset,
            width,
            height);

        return new RasterBlock(key, xOffset, yOffset, width, height, values);
    }

    private void InsertBlock(RasterBlock block)
    {
        if (block.ByteSize > MemoryLimitBytes)
        {
            throw new DtmConfigurationException(
                $"Memory limit ({MemoryLimitBytes} bytes) is smaller than raster block ({block.ByteSize} bytes).");
        }

        while (_cachedBytes + block.ByteSize > MemoryLimitBytes)
        {
            var last = _lru.Last ?? throw new DtmConfigurationException("Unable to evict cache blocks.");
            _lru.RemoveLast();
            _cache.Remove(last.Value.Key);
            _cachedBytes -= last.Value.ByteSize;
            _logger.LogDebug("Evicted raster block {BlockX},{BlockY}", last.Value.Key.BlockX, last.Value.Key.BlockY);
        }

        var node = new LinkedListNode<RasterBlock>(block);
        _lru.AddFirst(node);
        _cache.Add(block.Key, node);
        _cachedBytes += block.ByteSize;
    }

    private RequestProjection CreateRequestProjection(FeatureCollection input)
    {
        var inputAuthorityCode = ReadInputAuthorityCode(input.CRS);
        if (_dtmAuthorityCode is not null && string.Equals(inputAuthorityCode, _dtmAuthorityCode, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Input CRS {InputCrs} matches DTM CRS; skipping reprojection", inputAuthorityCode);
            return RequestProjection.Identity(inputAuthorityCode);
        }

        var source = CreateSpatialReferenceFromEpsg(inputAuthorityCode);
        var transformation = Osr.CreateCoordinateTransformation(source, _dtmSpatialReference, null)
            ?? throw new DtmGeoJsonException($"Could not create coordinate transformation from EPSG:{inputAuthorityCode} to DTM projection.");

        _logger.LogInformation("Reprojecting input coordinates from EPSG:{InputCrs} to DTM CRS {DtmCrs}", inputAuthorityCode, _dtmAuthorityCode ?? "unknown");
        return RequestProjection.Transforming(inputAuthorityCode, source, transformation);
    }

    private static string ReadInputAuthorityCode(ICRSObject? crs)
    {
        if (crs is not NamedCRS namedCrs)
        {
            throw new DtmGeoJsonException("GeoJSON FeatureCollection must specify a NamedCRS like EPSG:4326.");
        }

        if (!namedCrs.Properties.TryGetValue("name", out var rawName) || rawName is null)
        {
            throw new DtmGeoJsonException("GeoJSON FeatureCollection CRS must contain properties.name like EPSG:4326.");
        }

        var name = Convert.ToString(rawName, System.Globalization.CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            throw new DtmGeoJsonException($"Unsupported GeoJSON CRS '{name}'. Expected EPSG:<code>.");
        }

        var code = name["EPSG:".Length..];
        if (!int.TryParse(code, out _))
        {
            throw new DtmGeoJsonException($"Unsupported GeoJSON CRS '{name}'. Expected numeric EPSG code.");
        }

        return code;
    }

    private static SpatialReference CreateSpatialReferenceFromWkt(string wkt)
    {
        var spatialReference = new SpatialReference(string.Empty);
        var mutableWkt = wkt;
        if (spatialReference.ImportFromWkt(ref mutableWkt) != 0)
        {
            spatialReference.Dispose();
            throw new DtmConfigurationException("Raster projection WKT could not be parsed.");
        }

        spatialReference.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        return spatialReference;
    }

    private static SpatialReference CreateSpatialReferenceFromEpsg(string authorityCode)
    {
        if (!int.TryParse(authorityCode, out var epsg))
        {
            throw new DtmGeoJsonException($"Invalid EPSG code: {authorityCode}");
        }

        var spatialReference = new SpatialReference(string.Empty);
        if (spatialReference.ImportFromEPSG(epsg) != 0)
        {
            spatialReference.Dispose();
            throw new DtmGeoJsonException($"Could not import EPSG:{authorityCode}.");
        }

        spatialReference.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        return spatialReference;
    }

    private static string? GetAuthorityCode(SpatialReference spatialReference)
    {
        return spatialReference.GetAuthorityCode(null) ?? spatialReference.GetAuthorityCode("PROJCS") ?? spatialReference.GetAuthorityCode("GEOGCS");
    }

    private bool IsNoData(double value)
    {
        if (!Metadata.HasNoData || Metadata.NoDataValue is not { } noData)
        {
            return false;
        }

        return double.IsNaN(noData)
            ? double.IsNaN(value)
            : Math.Abs(value - noData) <= 1e-12;
    }

    private void SetSampleResult(IDictionary<string, object> properties, double? elevation, string status)
    {
        properties[_elevationPropertyName] = elevation.HasValue ? elevation.Value : null!;
        properties[_statusPropertyName] = status;
    }

    private static FeatureCollection CloneFeatureCollectionHeader(FeatureCollection input)
    {
        return new FeatureCollection
        {
            BoundingBoxes = input.BoundingBoxes,
            CRS = input.CRS
        };
    }

    private static Dictionary<string, object> CloneProperties(IDictionary<string, object>? source)
    {
        return source is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(source);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DtmGeoTiffService));
        }
    }

    private sealed record PointSample(double Pixel, double Line, IDictionary<string, object> Properties);

    private sealed record SampleResult(double? Elevation, string Status);

    private sealed class RequestStats
    {
        public int CacheHits { get; set; }

        public int CacheMisses { get; set; }

        public int BlocksRead { get; set; }
    }

    private sealed class RequestProjection : IDisposable
    {
        private readonly SpatialReference? _source;
        private readonly CoordinateTransformation? _transformation;

        private RequestProjection(string inputAuthorityCode, SpatialReference? source, CoordinateTransformation? transformation)
        {
            InputAuthorityCode = inputAuthorityCode;
            _source = source;
            _transformation = transformation;
        }

        public string InputAuthorityCode { get; }

        public static RequestProjection Identity(string inputAuthorityCode)
        {
            return new RequestProjection(inputAuthorityCode, null, null);
        }

        public static RequestProjection Transforming(
            string inputAuthorityCode,
            SpatialReference source,
            CoordinateTransformation transformation)
        {
            return new RequestProjection(inputAuthorityCode, source, transformation);
        }

        public (double X, double Y) Transform(double x, double y)
        {
            if (_transformation is null)
            {
                return (x, y);
            }

            var transformed = new double[3];
            _transformation.TransformPoint(transformed, x, y, 0);
            return (transformed[0], transformed[1]);
        }

        public void Dispose()
        {
            _transformation?.Dispose();
            _source?.Dispose();
        }
    }

    private readonly record struct BlockKey(int BlockX, int BlockY);

    private sealed record RasterBlock(
        BlockKey Key,
        int XOffset,
        int YOffset,
        int Width,
        int Height,
        double[] Values)
    {
        public long ByteSize => (long)Values.Length * sizeof(double);

        public double GetValue(int pixel, int line)
        {
            var localX = pixel - XOffset;
            var localY = line - YOffset;
            if (localX < 0 || localY < 0 || localX >= Width || localY >= Height)
            {
                throw new DtmException($"Pixel ({pixel}, {line}) is outside cached block ({Key.BlockX}, {Key.BlockY}).");
            }

            return Values[(localY * Width) + localX];
        }
    }
}
