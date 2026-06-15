namespace DtmService;

public sealed record DtmGeoTiffOptions
{
    public string GeoTiffPath { get; init; } = string.Empty;

    public long MemoryLimitBytes { get; init; }

    public string ElevationPropertyName { get; init; } = "elevation";

    public string StatusPropertyName { get; init; } = "dtmStatus";
}
