namespace DtmService;

using GeoJSON.Net.Feature;

public interface IDtmGeoTiffService : IDisposable
{
    DtmGeoTiffMetadata Metadata { get; }

    long MemoryLimitBytes { get; }

    long CachedBytes { get; }

    int CachedBlockCount { get; }

    Task<FeatureCollection> SampleAsync(
        FeatureCollection input,
        DtmSamplingOptions? options = null,
        CancellationToken cancellationToken = default);
}
