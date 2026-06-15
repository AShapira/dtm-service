using OSGeo.GDAL;

namespace DtmService;

public sealed record DtmGeoTiffMetadata(
    int RasterWidth,
    int RasterHeight,
    int BlockWidth,
    int BlockHeight,
    DataType DataType,
    bool HasNoData,
    double? NoDataValue,
    string Projection,
    double[] GeoTransform,
    double[] InverseGeoTransform,
    RasterExtent Extent);

public sealed record RasterExtent(double MinX, double MinY, double MaxX, double MaxY);
