using NetTopologySuite.Geometries;

namespace NwsAlertBot.Services;

/// <summary>
/// A configured zone/county as the SPC feeds see it, and the one rule for whether a risk area includes
/// it. Shape is null in "Center" mode, where only the center point is checked.
/// </summary>
internal record MonitoredLocation(string Code, double Lat, double Lon, string? Wfo, string? State, Geometry? Shape = null)
{
    /// <summary>Valid values of Spc.AreaMatch and SpcMcd.AreaMatch; the first is the default.</summary>
    internal static readonly string[] AreaMatchModes = { "Overlap", "Center" };

    internal static bool IsCenterMode(string? areaMatch) =>
        string.Equals(areaMatch?.Trim(), "Center", StringComparison.OrdinalIgnoreCase);

    /// <summary>Null if the zone has no usable polygon.</summary>
    internal static MonitoredLocation? Create(string code, NwsZoneService.ZoneInfo info, string? areaMatch)
    {
        if (PolygonGeometry.ComputeCentroid(info.Geometry) is not { } center) return null;
        var shape = IsCenterMode(areaMatch) ? null : PolygonGeometry.ParseArea(info.Geometry.GetRawText());
        return new MonitoredLocation(code, center.Lat, center.Lon, info.Cwa, info.State, shape);
    }

    internal bool IsIn(Geometry? area)
    {
        if (area == null) return false;
        try
        {
            if (Shape != null)
                // The interiors must meet, so an area that only shares the county line doesn't count.
                return area.EnvelopeInternal.Intersects(Shape.EnvelopeInternal) && area.Relate(Shape, "T********");
        }
        catch
        {
            // Geometry NTS can't compare: fall back to the center point rather than miss the area.
        }

        try { return area.Covers(area.Factory.CreatePoint(new Coordinate(Lon, Lat))); }
        catch { return false; }
    }
}
