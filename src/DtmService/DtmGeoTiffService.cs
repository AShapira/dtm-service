using System.Text.Json;
using System.Text.Json.Nodes;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;

namespace DtmService;

public sealed class DtmGeoTiffService : IDtmGeoTiffService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly Dataset _dataset;
    private readonly Band _band;
    private readonly string _elevationPropertyName;
    private readonly string _statusPropertyName;
    private readonly object _cacheLock = new();
    private readonly Dictionary<BlockKey, LinkedListNode<RasterBlock>> _cache = new();
    private readonly LinkedList<RasterBlock> _lru = new();
    private readonly Dictionary<BlockKey, Task<RasterBlock>> _inflightLoads = new();
    private readonly SemaphoreSlim _gdalReadLock = new(1, 1);
    private bool _disposed;
    private long _cachedBytes;

    public DtmGeoTiffService(DtmGeoTiffOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.GeoTiffPath))
        {
            throw new DtmConfigurationException("GeoTIFF path is required.");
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
            ?? throw new DtmConfigurationException($"Could not open GeoTIFF: {options.GeoTiffPath}");

        try
        {
            if (_dataset.RasterCount != 1)
            {
                throw new DtmConfigurationException($"Expected a single-band GeoTIFF, but found {_dataset.RasterCount} bands.");
            }

            _band = _dataset.GetRasterBand(1)
                ?? throw new DtmConfigurationException("Could not open raster band 1.");

            Metadata = ReadMetadata(_dataset, _band);

            var maxBlockBytes = (long)Metadata.BlockWidth * Metadata.BlockHeight * sizeof(double);
            if (maxBlockBytes > options.MemoryLimitBytes)
            {
                throw new DtmConfigurationException(
                    $"Memory limit ({options.MemoryLimitBytes} bytes) is smaller than one raster block ({maxBlockBytes} bytes).");
            }
        }
        catch
        {
            _dataset.Dispose();
            throw;
        }

        MemoryLimitBytes = options.MemoryLimitBytes;
        _elevationPropertyName = options.ElevationPropertyName;
        _statusPropertyName = options.StatusPropertyName;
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

    public async Task<string> SampleGeoJsonAsync(string featureCollectionGeoJson, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(featureCollectionGeoJson))
        {
            throw new DtmGeoJsonException("GeoJSON input is required.");
        }

        JsonNode root;
        try
        {
            root = JsonNode.Parse(featureCollectionGeoJson)
                ?? throw new DtmGeoJsonException("GeoJSON input is empty.");
        }
        catch (JsonException ex)
        {
            throw new DtmGeoJsonException("GeoJSON input is malformed.", ex);
        }

        if (root is not JsonObject rootObject)
        {
            throw new DtmGeoJsonException("GeoJSON input must be a FeatureCollection object.");
        }

        if (!StringEquals(rootObject["type"], "FeatureCollection"))
        {
            throw new DtmGeoJsonException("GeoJSON input type must be FeatureCollection.");
        }

        if (rootObject["features"] is not JsonArray features)
        {
            throw new DtmGeoJsonException("GeoJSON FeatureCollection must contain a features array.");
        }

        var samplesByBlock = new Dictionary<BlockKey, List<PointSample>>();

        for (var i = 0; i < features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (features[i] is not JsonObject feature)
            {
                throw new DtmGeoJsonException($"Feature at index {i} must be an object.");
            }

            if (!StringEquals(feature["type"], "Feature"))
            {
                throw new DtmGeoJsonException($"Feature at index {i} must have type Feature.");
            }

            if (feature["geometry"] is not JsonObject geometry)
            {
                throw new DtmGeoJsonException($"Feature at index {i} must contain a Point geometry.");
            }

            if (!StringEquals(geometry["type"], "Point"))
            {
                throw new DtmGeoJsonException($"Feature at index {i} must contain a Point geometry.");
            }

            if (geometry["coordinates"] is not JsonArray coordinates || coordinates.Count < 2)
            {
                throw new DtmGeoJsonException($"Feature at index {i} Point coordinates must contain x and y.");
            }

            var x = ReadCoordinate(coordinates[0], i, "x");
            var y = ReadCoordinate(coordinates[1], i, "y");
            var properties = EnsurePropertiesObject(feature);
            var (pixel, line) = WorldToPixel(x, y);

            if (pixel < 0 || line < 0 || pixel >= Metadata.RasterWidth || line >= Metadata.RasterHeight)
            {
                SetSampleResult(properties, null, "outside_extent");
                continue;
            }

            var key = new BlockKey(pixel / Metadata.BlockWidth, line / Metadata.BlockHeight);
            if (!samplesByBlock.TryGetValue(key, out var samples))
            {
                samples = new List<PointSample>();
                samplesByBlock.Add(key, samples);
            }

            samples.Add(new PointSample(pixel, line, properties));
        }

        foreach (var (key, samples) in samplesByBlock)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var block = await GetOrLoadBlockAsync(key, cancellationToken).ConfigureAwait(false);
            foreach (var sample in samples)
            {
                var value = block.GetValue(sample.Pixel, sample.Line);
                if (IsNoData(value))
                {
                    SetSampleResult(sample.Properties, null, "nodata");
                }
                else
                {
                    SetSampleResult(sample.Properties, value, "ok");
                }
            }
        }

        return root.ToJsonString(JsonOptions);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gdalReadLock.Dispose();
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
            throw new DtmConfigurationException("GeoTIFF geotransform is not invertible.");
        }

        band.GetBlockSize(out var blockWidth, out var blockHeight);
        if (blockWidth <= 0 || blockHeight <= 0)
        {
            throw new DtmConfigurationException("GeoTIFF raster band returned an invalid block size.");
        }

        band.GetNoDataValue(out var noData, out var hasNoData);
        var extent = CalculateExtent(dataset.RasterXSize, dataset.RasterYSize, geoTransform);

        return new DtmGeoTiffMetadata(
            dataset.RasterXSize,
            dataset.RasterYSize,
            blockWidth,
            blockHeight,
            band.DataType,
            hasNoData != 0,
            hasNoData != 0 ? noData : null,
            dataset.GetProjectionRef() ?? string.Empty,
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

    private (int Pixel, int Line) WorldToPixel(double x, double y)
    {
        var inverse = Metadata.InverseGeoTransform;
        var pixel = inverse[0] + (inverse[1] * x) + (inverse[2] * y);
        var line = inverse[3] + (inverse[4] * x) + (inverse[5] * y);

        return ((int)Math.Floor(pixel), (int)Math.Floor(line));
    }

    private async Task<RasterBlock> GetOrLoadBlockAsync(BlockKey key, CancellationToken cancellationToken)
    {
        Task<RasterBlock> loadTask;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var existingNode))
            {
                _lru.Remove(existingNode);
                _lru.AddFirst(existingNode);
                return existingNode.Value;
            }

            if (!_inflightLoads.TryGetValue(key, out loadTask!))
            {
                loadTask = LoadAndCacheBlockAsync(key);
                _inflightLoads.Add(key, loadTask);
            }
        }

        return await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterBlock> LoadAndCacheBlockAsync(BlockKey key)
    {
        try
        {
            var block = await ReadBlockAsync(key).ConfigureAwait(false);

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
        }

        var node = new LinkedListNode<RasterBlock>(block);
        _lru.AddFirst(node);
        _cache.Add(block.Key, node);
        _cachedBytes += block.ByteSize;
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

    private void SetSampleResult(JsonObject properties, double? elevation, string status)
    {
        properties[_elevationPropertyName] = elevation.HasValue ? JsonValue.Create(elevation.Value) : null;
        properties[_statusPropertyName] = status;
    }

    private static JsonObject EnsurePropertiesObject(JsonObject feature)
    {
        if (feature["properties"] is JsonObject properties)
        {
            return properties;
        }

        if (feature["properties"] is not null)
        {
            throw new DtmGeoJsonException("Feature properties must be an object or null.");
        }

        properties = new JsonObject();
        feature["properties"] = properties;
        return properties;
    }

    private static bool StringEquals(JsonNode? node, string expected)
    {
        return node is JsonValue value
            && value.TryGetValue<string>(out var actual)
            && string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private static double ReadCoordinate(JsonNode? node, int featureIndex, string axis)
    {
        if (node is JsonValue value && value.TryGetValue<double>(out var coordinate))
        {
            return coordinate;
        }

        throw new DtmGeoJsonException($"Feature at index {featureIndex} Point {axis} coordinate must be numeric.");
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DtmGeoTiffService));
        }
    }

    private sealed record PointSample(int Pixel, int Line, JsonObject Properties);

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
