namespace DtmService;

public class DtmException : Exception
{
    public DtmException(string message)
        : base(message)
    {
    }

    public DtmException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class DtmConfigurationException : DtmException
{
    public DtmConfigurationException(string message)
        : base(message)
    {
    }
}

public sealed class DtmGeoJsonException : DtmException
{
    public DtmGeoJsonException(string message)
        : base(message)
    {
    }

    public DtmGeoJsonException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
