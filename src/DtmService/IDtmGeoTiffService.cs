namespace DtmService;

public interface IDtmGeoTiffService : IDisposable
{
    DtmGeoTiffMetadata Metadata { get; }

    long MemoryLimitBytes { get; }

    long CachedBytes { get; }

    int CachedBlockCount { get; }

    Task<string> SampleGeoJsonAsync(string featureCollectionGeoJson, CancellationToken cancellationToken = default);
}
