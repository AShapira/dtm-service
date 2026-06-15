using DtmService;
using GeoJSON.Net.Feature;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

var arguments = Arguments.Parse(args);
if (!arguments.IsValid)
{
    Arguments.PrintUsage();
    return 2;
}

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder
        .SetMinimumLevel(LogLevel.Information)
        .AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
});

var logger = loggerFactory.CreateLogger<DtmGeoTiffService>();
var input = ReadFeatureCollection(arguments.InputPath);
var samplingOptions = new DtmSamplingOptions
{
    InterpolationMethod = arguments.InterpolationMethod
};

using var service = new DtmGeoTiffService(new DtmGeoTiffOptions
{
    GeoTiffPath = arguments.DtmPath,
    MemoryLimitBytes = arguments.MemoryMegabytes * 1024L * 1024L
}, logger);

FeatureCollection output;
if (arguments.Threads <= 1)
{
    output = await service.SampleAsync(input, samplingOptions);
}
else
{
    Console.WriteLine($"Running {arguments.Threads} concurrent calls against one shared DtmGeoTiffService instance.");
    var tasks = Enumerable.Range(0, arguments.Threads)
        .Select(_ => service.SampleAsync(input, samplingOptions))
        .ToArray();
    var outputs = await Task.WhenAll(tasks);
    output = outputs[0];
}

WriteFeatureCollection(arguments.OutputPath, output);
Console.WriteLine($"Wrote sampled GeoJSON to {arguments.OutputPath}");
Console.WriteLine($"Cached blocks: {service.CachedBlockCount}; cached bytes: {service.CachedBytes}");
return 0;

static FeatureCollection ReadFeatureCollection(string path)
{
    using var reader = File.OpenText(path);
    using var jsonReader = new JsonTextReader(reader);
    var serializer = JsonSerializer.CreateDefault();
    return serializer.Deserialize<FeatureCollection>(jsonReader)
        ?? throw new InvalidOperationException($"Input file did not contain a GeoJSON FeatureCollection: {path}");
}

static void WriteFeatureCollection(string path, FeatureCollection featureCollection)
{
    var directory = Path.GetDirectoryName(Path.GetFullPath(path));
    if (!string.IsNullOrEmpty(directory))
    {
        Directory.CreateDirectory(directory);
    }

    using var writer = File.CreateText(path);
    using var jsonWriter = new JsonTextWriter(writer)
    {
        Formatting = Formatting.Indented
    };

    var serializer = JsonSerializer.CreateDefault();
    serializer.Serialize(jsonWriter, featureCollection);
}

internal sealed class Arguments
{
    private Arguments()
    {
    }

    public string DtmPath { get; private init; } = string.Empty;

    public string InputPath { get; private init; } = string.Empty;

    public string OutputPath { get; private init; } = string.Empty;

    public long MemoryMegabytes { get; private init; } = 256;

    public InterpolationMethod InterpolationMethod { get; private init; } = InterpolationMethod.NearestNeighbor;

    public int Threads { get; private init; } = 1;

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(DtmPath)
        && !string.IsNullOrWhiteSpace(InputPath)
        && !string.IsNullOrWhiteSpace(OutputPath)
        && MemoryMegabytes > 0
        && Threads > 0;

    public static Arguments Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                continue;
            }

            values[key[2..]] = args[++i];
        }

        return new Arguments
        {
            DtmPath = values.GetValueOrDefault("dtm", string.Empty),
            InputPath = values.GetValueOrDefault("input", string.Empty),
            OutputPath = values.GetValueOrDefault("output", string.Empty),
            MemoryMegabytes = TryReadLong(values, "memory-mb", 256),
            InterpolationMethod = ParseInterpolation(values.GetValueOrDefault("interpolation", "nearest")),
            Threads = (int)TryReadLong(values, "threads", 1)
        };
    }

    public static void PrintUsage()
    {
        Console.WriteLine("DTM GeoJSON sampling demo");
        Console.WriteLine();
        Console.WriteLine("Required:");
        Console.WriteLine("  --dtm <path>             GeoTIFF or VRT DTM path");
        Console.WriteLine("  --input <geojson>        Input GeoJSON FeatureCollection with CRS EPSG:<code>");
        Console.WriteLine("  --output <geojson>       Output GeoJSON path");
        Console.WriteLine();
        Console.WriteLine("Optional:");
        Console.WriteLine("  --memory-mb <number>     Cache limit in MB, default 256");
        Console.WriteLine("  --interpolation <mode>   nearest or bilinear, default nearest");
        Console.WriteLine("  --threads <number>       Concurrent calls against one shared service, default 1");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  dotnet run --project samples/DtmService.ConsoleDemo -- --dtm data/dtm.tif --input points.geojson --output sampled.geojson");
        Console.WriteLine("  dotnet run --project samples/DtmService.ConsoleDemo -- --dtm data/dtm.vrt --input points.geojson --output sampled.geojson --interpolation bilinear");
        Console.WriteLine("  dotnet run --project samples/DtmService.ConsoleDemo -- --dtm data/dtm.tif --input points.geojson --output sampled.geojson --threads 8");
    }

    private static long TryReadLong(IReadOnlyDictionary<string, string> values, string key, long defaultValue)
    {
        return values.TryGetValue(key, out var value) && long.TryParse(value, out var parsed)
            ? parsed
            : defaultValue;
    }

    private static InterpolationMethod ParseInterpolation(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "nearest" => InterpolationMethod.NearestNeighbor,
            "nearestneighbor" => InterpolationMethod.NearestNeighbor,
            "bilinear" => InterpolationMethod.Bilinear,
            _ => throw new ArgumentException($"Unsupported interpolation mode: {value}")
        };
    }
}
