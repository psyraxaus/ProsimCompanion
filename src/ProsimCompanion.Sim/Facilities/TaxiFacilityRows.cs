using System.Runtime.InteropServices;

namespace ProsimCompanion.Sim.Facilities;

/// <summary>One taxi facility definition: its name for logs and events, and its fields.</summary>
public sealed record TaxiFacilityList(string Name, string[] Fields);

/// <summary>
/// The facility definitions of the taxi network (2026-12-13) - ONE DEFINITION PER LIST, as
/// the data spike's probe had them (tools/TaxiProbe on spike/taxi-data, MSFS 2024 SunRise
/// 12.2, 2026-12-12): a field name the running simulator refuses then costs one list, not the
/// airport. Only fields the probe used, and that are on both the MSFS 2020 and the MSFS 2024
/// "SimConnect_AddToFacilityDefinition" page. Every definition opens with the AIRPORT header
/// of <see cref="FacilityDefinition"/>, field for field, because the managed wrapper maps one
/// struct per facility data type and <see cref="FacilityAirportRow"/> is that struct.
/// </summary>
public static class TaxiFacilityDefinitions
{
    public const int Runways = 0;
    public const int RunwaysPlain = 1;
    public const int TaxiPoints = 2;
    public const int TaxiPaths = 3;
    public const int TaxiNames = 4;

    private static readonly string[] AirportHeader = ["LATITUDE", "LONGITUDE", "ALTITUDE", "N_TAXI_PARKINGS", "N_JETWAYS"];

    private static readonly string[] RunwayFields =
    [
        "LATITUDE", "LONGITUDE", "ALTITUDE", "HEADING", "LENGTH", "WIDTH", "SURFACE",
        "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR", "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR",
    ];

    private static readonly string[] PavementFields = ["LENGTH", "WIDTH", "ENABLE"];

    /// <summary>The lists, in the order they are asked. "runwaysPlain" is "runways" without
    /// the displaced-threshold children: asked only when the simulator refused the nesting.</summary>
    public static readonly IReadOnlyList<TaxiFacilityList> Lists =
    [
        List("runways", ["OPEN RUNWAY", .. RunwayFields,
            "OPEN PRIMARY_THRESHOLD", .. PavementFields, "CLOSE PRIMARY_THRESHOLD",
            "OPEN SECONDARY_THRESHOLD", .. PavementFields, "CLOSE SECONDARY_THRESHOLD",
            "CLOSE RUNWAY"]),
        List("runwaysPlain", ["OPEN RUNWAY", .. RunwayFields, "CLOSE RUNWAY"]),
        List("taxiPoints", ["OPEN TAXI_POINT", "TYPE", "ORIENTATION", "BIAS_X", "BIAS_Z", "CLOSE TAXI_POINT"]),
        List("taxiPaths", ["OPEN TAXI_PATH", "TYPE", "WIDTH", "WEIGHT", "RUNWAY_NUMBER", "RUNWAY_DESIGNATOR", "START", "END", "NAME_INDEX", "CLOSE TAXI_PATH"]),
        List("taxiNames", ["OPEN TAXI_NAME", "NAME", "CLOSE TAXI_NAME"]),
    ];

    private static TaxiFacilityList List(string name, string[] body)
        => new(name, ["OPEN AIRPORT", .. AirportHeader, .. body, "CLOSE AIRPORT"]);
}

// Field ORDER and TYPES of the rows below must match the definition strings above exactly:
// SimConnect marshals the bytes straight into these structs (the rule of FacilityRows.cs).

/// <summary>RUNWAY row: LATITUDE / LONGITUDE are the centre, HEADING degrees true, LENGTH and
/// WIDTH metres (LENGTH includes the displaced thresholds).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FacilityRunwayRow
{
    public double Latitude;
    public double Longitude;
    public double AltitudeM;
    public float HeadingDeg;
    public float LengthM;
    public float WidthM;
    public int Surface;
    public int PrimaryNumber;
    public int PrimaryDesignator;
    public int SecondaryNumber;
    public int SecondaryDesignator;
}

/// <summary>PRIMARY_THRESHOLD / SECONDARY_THRESHOLD row (a PAVEMENT child of the runway that
/// came before it, primary first): LENGTH is the displaced threshold in metres.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FacilityPavementRow
{
    public float LengthM;
    public float WidthM;
    public int Enable;
}

/// <summary>TAXI_POINT row: TYPE 1 normal, 5 hold short (no draw).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FacilityTaxiPointRow
{
    public int Type;
    public int Orientation;
    public float BiasX;
    public float BiasZ;
}

/// <summary>TAXI_PATH row: TYPE 1 taxi, 2 runway, 3 parking, 4 path, 5 closed, 6 vehicle,
/// 7 road, 8 painted line.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FacilityTaxiPathRow
{
    public int Type;
    public float WidthM;
    public uint WeightLbs;
    public int RunwayNumber;
    public int RunwayDesignator;
    public int Start;
    public int End;
    public uint NameIndex;
}

/// <summary>TAXI_NAME row (STRING32).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Ansi)]
public struct FacilityTaxiNameRow
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string Name;
}
