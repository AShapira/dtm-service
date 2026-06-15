namespace DtmService;

public sealed record DtmSamplingOptions
{
    public InterpolationMethod InterpolationMethod { get; init; } = InterpolationMethod.NearestNeighbor;
}

public enum InterpolationMethod
{
    NearestNeighbor = 0,
    Bilinear = 1
}
