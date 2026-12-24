using System.Globalization;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO.Converters;

namespace NwsAlertBot.Services;

/// <summary>Shared GeoJSON geometry parsing/serialization and geometric queries (NetTopologySuite-backed), used by the SPC/WPC data-source services and MapService.</summary>
internal static class PolygonGeometry
{
    internal static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new GeoJsonConverterFactory());
        return options;
    }

    internal static (double Lat, double Lon)? ComputeCentroid(JsonElement geometry)
    {
        var geom = Parse(geometry.GetRawText());
        if (geom is not (Polygon or MultiPolygon)) return null;

        try
        {
            // For a MultiPolygon, centroid the largest sub-polygon by area rather than the whole
            // collection — the overall centroid can land in a gap between disjoint pieces or get
            // skewed by small islands.
            var target = geom is MultiPolygon multi
                ? Enumerable.Range(0, multi.NumGeometries).Select(multi.GetGeometryN).MaxBy(g => g.Area)!
                : geom;

            var centroid = target.Centroid;
            return centroid.IsEmpty ? null : (centroid.Y, centroid.X);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Point-in-polygon test against a GeoJSON Polygon/MultiPolygon geometry (honors holes).</summary>
    internal static bool PointInGeometry(JsonElement geometry, double lon, double lat)
    {
        var geom = Parse(geometry.GetRawText());
        if (geom is not (Polygon or MultiPolygon)) return false;

        try
        {
            var point = geom.Factory.CreatePoint(new Coordinate(lon, lat));
            return geom.Covers(point);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parses a raw GeoJSON geometry string (e.g. from <c>JsonElement.GetRawText()</c>) into an NTS geometry, or null if it isn't parseable.</summary>
    internal static Geometry? Parse(string geometryJson)
    {
        try
        {
            return JsonSerializer.Deserialize<Geometry>(geometryJson, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a GeoJSON Polygon/MultiPolygon for overlap tests, or null for anything else (SPC's empty
    /// "no risk" feature is a GeometryCollection).
    /// </summary>
    internal static Geometry? ParseArea(string geometryJson) =>
        Parse(geometryJson) is { } g and (Polygon or MultiPolygon) ? Repair(g) : null;

    /// <summary>Fixes self-crossing outlines, which overlap tests would otherwise reject. Returns the input if it can't be fixed.</summary>
    internal static Geometry Repair(Geometry geometry)
    {
        try { return geometry.IsValid ? geometry : GeometryFixer.Fix(geometry); }
        catch { return geometry; }
    }

    internal static string ToGeoJson(Geometry geometry) => JsonSerializer.Serialize(geometry, JsonOptions);

    /// <summary>KML coordinates: whitespace-separated "lon,lat[,alt]" tuples; returns a closed ring, or null if there are too few valid points.</summary>
    internal static LinearRing? ParseRing(string? coordinates, GeometryFactory factory)
    {
        if (string.IsNullOrWhiteSpace(coordinates)) return null;

        var coords = new List<Coordinate>();
        foreach (var tuple in coordinates.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = tuple.Split(',');
            if (parts.Length < 2) continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)) continue;
            coords.Add(new Coordinate(lon, lat));
        }

        if (coords.Count < 3) return null;
        if (!coords[0].Equals2D(coords[^1])) coords.Add(coords[0].Copy());
        if (coords.Count < 4) return null;

        try { return factory.CreateLinearRing(coords.ToArray()); }
        catch { return null; }
    }
}
