using System.Globalization;
using Microsoft.Extensions.Localization;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Boarding;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Weather;

namespace ProsimCompanion.Web.Components;

/// <summary>Which face the pop-out board shows (owner spec 2026-09-23).</summary>
public enum MonitorMode
{
    /// <summary>At the stand before the push: the gate monitor.</summary>
    Gate,

    /// <summary>Pushback through the landing roll: the flight monitor.</summary>
    Flight,

    /// <summary>Taxi-in and shutdown: the arrival monitor.</summary>
    Arrival,
}

/// <summary>
/// Pure presentation rules of the pop-out Flight Monitor board — the mode, the big state
/// word, the progress line and the ETA — kept out of the page so they are testable and so
/// the board and any future surface (Stream Deck, voice) agree on what the leg "is".
/// </summary>
public static class FlightMonitorPresentation
{
    /// <summary>What a door row of the board is.</summary>
    public enum DoorRowKind
    {
        /// <summary>1L, the boarding door.</summary>
        Boarding,

        /// <summary>The door the catering truck uses: 1R or 4R.</summary>
        Catering,

        CargoForward,
        CargoAft,
        CargoBulk,

        /// <summary>Another door that is open.</summary>
        Other,
    }

    /// <summary>One door row: the door's own label ("1L", "4R", "BULK"), what it is, and its state.</summary>
    public sealed record DoorRow(string Door, DoorRowKind Kind, bool Open, bool Known);

    /// <summary>
    /// The door rows of the board (2026-12-19). Until then the page showed 1L, 1R and two
    /// cargo doors whatever the aircraft did: on 2026-12-17 the catering was at 4R and the
    /// board showed 1R closed, and the bulk door was never on it. Now: 1L, the catering door
    /// (1R, or 4R with <paramref name="cateringAft"/>), the three cargo doors, then every
    /// other door that is open. Pure, for tests.
    /// </summary>
    /// <param name="doors">All doors as <c>DoorStateReader.Read()</c> gives them.</param>
    public static IReadOnlyList<DoorRow> DoorRows(IReadOnlyList<Core.Aircraft.DoorView> doors, bool cateringAft)
    {
        ArgumentNullException.ThrowIfNull(doors);
        var catering = cateringAft ? "4R" : "1R";
        (string Label, DoorRowKind Kind)[] always =
        [
            ("1L", DoorRowKind.Boarding), (catering, DoorRowKind.Catering),
            ("FWD CGO", DoorRowKind.CargoForward), ("AFT CGO", DoorRowKind.CargoAft), ("BULK", DoorRowKind.CargoBulk),
        ];
        var rows = new List<DoorRow>();
        foreach (var (label, kind) in always)
        {
            var door = doors.FirstOrDefault(d => string.Equals(d.Label, label, StringComparison.Ordinal));
            rows.Add(new DoorRow(label, kind, door?.Open == true, door?.Known == true));
        }

        rows.AddRange(doors
            .Where(d => d.Open && !always.Any(a => string.Equals(a.Label, d.Label, StringComparison.Ordinal)))
            .Select(d => new DoorRow(d.Label, DoorRowKind.Other, true, true)));
        return rows;
    }

    /// <summary>The GEAR lamp of the board, as the A320 gear indication (issue #243: the lamp
    /// was green with the gear up, in the climb and in the cruise).</summary>
    public enum GearLampState
    {
        /// <summary>No gear reading: the lamp is dark.</summary>
        Unknown,

        /// <summary>All legs up and locked: dark, as the indicator panel with no light on.</summary>
        UpLocked,

        /// <summary>A leg in transit or not locked: red, as the UNLK lights.</summary>
        InTransit,

        /// <summary>All legs down and locked: green, as the three triangles.</summary>
        DownLocked,
    }

    /// <summary>A leg at or above this is down and locked (lg-gear-not-downlocked.json).</summary>
    public const double GearDownLocked = 0.99;

    /// <summary>A leg at or below this is up and locked.</summary>
    public const double GearUpLocked = 0.01;

    /// <summary>The lamp state from the three leg positions (0 = up to 1 = down; null = no
    /// reading for that leg). With no position at all, ProSim's one gear-down flag decides
    /// between down (green) and up (dark); with no reading of either the lamp is dark.</summary>
    public static GearLampState GearLamp(double? left, double? nose, double? right, bool? gearDownFlag)
    {
        var legs = new[] { left, nose, right }.Where(p => p is >= 0.0 and <= 1.0).Select(p => p!.Value).ToList();
        if (legs.Count == 0)
        {
            return gearDownFlag switch
            {
                true => GearLampState.DownLocked,
                false => GearLampState.UpLocked,
                null => GearLampState.Unknown,
            };
        }

        if (legs.Count == 3 && legs.All(p => p >= GearDownLocked))
        {
            return GearLampState.DownLocked;
        }

        if (legs.Count == 3 && legs.All(p => p <= GearUpLocked))
        {
            return GearLampState.UpLocked;
        }

        // A leg between the two ends, the legs at different ends, or a leg with no reading
        // beside one that has: not locked as one.
        return GearLampState.InTransit;
    }

    /// <summary>The lamp's tone class and its tooltip word.</summary>
    public static (string Tone, string Value) GearLampView(GearLampState state) => state switch
    {
        GearLampState.DownLocked => ("ok", "DOWN"),
        GearLampState.InTransit => ("danger", "IN TRANSIT"),
        GearLampState.UpLocked => ("neutral", "UP"),
        _ => ("neutral", "—"),
    };

    /// <summary>The pill at the end of the radios line: its class and text id, or null while
    /// COM1 or the assignment is unknown. A new assignment COM1 is not on yet is the neutral
    /// "new" pill for the grace time, then the red "warn" pill (issue #241).</summary>
    public static (string CssClass, string TextId)? RadiosState(Core.Radios.RadioSnapshot radio, DateTimeOffset nowUtc, TimeSpan grace)
    {
        ArgumentNullException.ThrowIfNull(radio);
        return radio.FrequencyState(nowUtc, grace) switch
        {
            Core.Radios.RadioFrequencyState.OnFrequency => ("ok", "monitor.radios.onFreq"),
            Core.Radios.RadioFrequencyState.NewFrequency => ("new", "monitor.radios.newFreq"),
            Core.Radios.RadioFrequencyState.WrongFrequency => ("warn", "monitor.radios.wrongFreq"),
            _ => null,
        };
    }

    /// <summary>The row's name in the page's language: "1L", "4R · Catering", "Cargo bulk".</summary>
    public static string DoorRowLabel(IStringLocalizer text, DoorRow row)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(row);
        return row.Kind switch
        {
            DoorRowKind.Catering => $"{row.Door} · {text["monitor.services.catering"].Value}",
            DoorRowKind.CargoForward => text["monitor.door.cargoFwd"].Value,
            DoorRowKind.CargoAft => text["monitor.door.cargoAft"].Value,
            DoorRowKind.CargoBulk => text["monitor.door.cargoBulk"].Value,
            _ => row.Door,
        };
    }

    /// <summary>Design size of the board; the browser scales it as one piece to the window.</summary>
    public const int StageWidth = 1920;

    public const int StageHeight = 1080;

    public static MonitorMode Mode(FlightPhase phase) => phase switch
    {
        FlightPhase.TaxiIn or FlightPhase.Shutdown => MonitorMode.Arrival,
        FlightPhase.PushbackAndStart or FlightPhase.TaxiOut or FlightPhase.TakeoffRoll
            or FlightPhase.InitialClimb or FlightPhase.Climb or FlightPhase.Cruise
            or FlightPhase.Descent or FlightPhase.Approach or FlightPhase.LandingRollout => MonitorMode.Flight,
        _ => MonitorMode.Gate,
    };

    /// <summary>The board's face name in the page's language (ADR-0014): a static class
    /// cannot inject the localizer, so the page hands its own in.</summary>
    public static string ModeLabel(IStringLocalizer text, MonitorMode mode)
    {
        ArgumentNullException.ThrowIfNull(text);
        return mode switch
        {
            MonitorMode.Flight => text["monitor.mode.flight"].Value,
            MonitorMode.Arrival => text["monitor.mode.arrival"].Value,
            _ => text["monitor.mode.gate"].Value,
        };
    }

    /// <summary>The big word. Gate mode reads the gate monitor; flight mode reads the
    /// phase; arrival mode reads the deboarding, then the leg boundary (ADR-0019 §2, #210):
    /// TURNAROUND once the cabin is empty, AWAITING PLAN once the FMS is cleared — the same
    /// words as the Flight Status pill. The gate and arrival words come from the language
    /// pack; the flight word is the phase code exactly as the Flight Status card and the
    /// change log (#110) spell it, never translated.</summary>
    public static string StateWord(
        IStringLocalizer text, MonitorMode mode, GateState gate, FlightPhase phase, bool deboardingActive, bool arrivalComplete,
        LegBoundaryState leg = LegBoundaryState.None)
    {
        ArgumentNullException.ThrowIfNull(text);
        return mode switch
        {
            MonitorMode.Gate => gate switch
            {
                GateState.Open => text["monitor.state.gateOpen"].Value,
                GateState.Boarding => text["monitor.state.boarding"].Value,
                GateState.FinalCall => text["monitor.state.finalCall"].Value,
                _ => text["monitor.state.gateClosed"].Value,
            },
            MonitorMode.Flight => FlightStatusPresentation.PhaseDisplay(phase),
            _ => phase == FlightPhase.TaxiIn ? text["monitor.state.taxiIn"].Value
                : leg == LegBoundaryState.AwaitingPlan ? text["monitor.state.awaitingPlan"].Value
                : leg == LegBoundaryState.Turnaround ? text["monitor.state.turnaround"].Value
                : arrivalComplete ? text["monitor.state.arrived"].Value
                : deboardingActive ? text["monitor.state.deboarding"].Value
                : text["monitor.state.onBlocks"].Value,
        };
    }

    /// <summary>CSS tone of the state word: matches the gate strip's five tones on the
    /// ground, cyan in the air, green once the arrival is complete.</summary>
    public static string StateTone(MonitorMode mode, GateState gate, bool arrivalComplete) => mode switch
    {
        MonitorMode.Gate => gate switch
        {
            GateState.Open => "open",
            GateState.Boarding => "boarding",
            GateState.FinalCall => "final-call",
            GateState.ClosedAfterBoarding => "closed-after",
            _ => "closed",
        },
        MonitorMode.Flight => "boarding",
        _ => arrivalComplete ? "closed-after" : "boarding",
    };

    /// <summary>The TIME-BASED progress share (off-blocks against the OFP enroute time) —
    /// since issue #145 the fallback behind the position-based fraction on
    /// <see cref="FlightProgressStore"/>. The rule itself lives in
    /// <see cref="FlightProgressCore.TimeFraction"/>; this forwards so the board's direct
    /// render (before the store's first tick) and the store can never disagree.</summary>
    public static double? FlightProgress(FlightTimesSnapshot times, TimeSpan? estimatedEnroute, DateTimeOffset nowUtc)
        => FlightProgressCore.TimeFraction(times, estimatedEnroute, nowUtc);

    /// <summary>The TIME-BASED estimated on-blocks (see <see cref="FlightProgressCore.TimeEta"/>):
    /// the fallback behind the ground-speed ETA.</summary>
    public static DateTimeOffset? Eta(FlightTimesSnapshot times, OfpData? ofp, DateTimeOffset? stdUtc)
        => FlightProgressCore.TimeEta(times, ofp, stdUtc);

    /// <summary>"312 NM" / "—". Whole miles: the figure is a direct distance, and a decimal
    /// would claim a precision the route does not have.</summary>
    public static string Distance(double? nm)
        => nm is { } value && double.IsFinite(value)
            ? Math.Round(value).ToString("N0", CultureInfo.InvariantCulture) + " NM"
            : "—";

    /// <summary>"14 MIN" / "NOW" / "—" for the minutes-to-top-of-descent figure.</summary>
    public static string MinutesToTod(double? minutes)
        => minutes switch
        {
            null => "—",
            < 0.5 => "NOW",
            { } value => Math.Round(value).ToString("F0", CultureInfo.InvariantCulture) + " MIN",
        };

    /// <summary>The tag after an ETA: where the figure came from.</summary>
    public static string BasisTag(ProgressBasis basis) => basis switch
    {
        ProgressBasis.Position => "GS",
        ProgressBasis.Time => "PLAN",
        _ => "",
    };

    /// <summary>The one-line honesty label under the route strip and on Flight Status.</summary>
    public static string ProgressCaption(IStringLocalizer text, FlightProgressSnapshot progress)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(progress);
        return progress.FractionBasis switch
        {
            ProgressBasis.Position => text["monitor.progress.position"].Value,
            ProgressBasis.Time => progress.Position is null
                ? text["monitor.progress.timeNoPosition"].Value
                : text["monitor.progress.timeNoAirport"].Value,
            _ => text["monitor.progress.none"].Value,
        };
    }

    /// <summary>Lays the leg out on the board's route strip (issue #145): the origin →
    /// destination great circle drawn as a straight line, the aircraft at its along-track
    /// position ON the line, pointing at the destination. Without a position the marker
    /// rides the line at the time-based fraction; with no figure at all it is absent.</summary>
    public static RouteStripView RouteStrip(FlightProgressSnapshot progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        const double left = RouteStripView.OriginX;
        const double right = RouteStripView.DestinationX;
        const double span = right - left;

        if (progress is { RouteDistanceNm: > 0, AlongTrackNm: { } along } located
            && located.Origin is { } origin && located.Destination is { } destination)
        {
            var route = located.RouteDistanceNm!.Value;
            var scale = span / route;
            var x = Math.Clamp(left + (along * scale), RouteStripView.Edge, RouteStripView.Width - RouteStripView.Edge);
            // Owner decision 2026-10-05: the plane rides the line. The cross-track offset was
            // drawn on the route's scale, so an airway route a few miles off the great circle
            // put the marker a few px below the line — it read as a misdrawn marker, not as
            // "off the direct route". The cross-track figure stays in the progress snapshot.
            const double y = RouteStripView.LineY;
            // Owner decision 2026-10-04: the plane always points along the strip towards the
            // destination — never turned by the live track. At the gate the aircraft sits on
            // whatever heading the stand has (145° in the photo) and the marker pointed away
            // from the route; in flight the track rarely differs enough to read. The track is
            // still in the view model for anything that wants it later.
            const double rotation = 0.0;

            double? tod = located.DescentDistanceNm is { } descent && descent < route
                ? left + ((route - descent) * scale)
                : null;
            return new RouteStripView(x, y, rotation, Math.Clamp(x, left, right), tod);
        }

        if (progress.Fraction is { } fraction)
        {
            var x = left + (Math.Clamp(fraction, 0, 1) * span);
            return new RouteStripView(x, RouteStripView.LineY, 0, x, null);
        }

        return new RouteStripView(null, null, 0, null, null);
    }

    /// <summary>"2h 15m" / "48m" / "—".</summary>
    public static string Duration(TimeSpan? span)
    {
        if (span is not { } value || value < TimeSpan.Zero)
        {
            return "—";
        }

        var minutes = (int)Math.Round(value.TotalMinutes);
        return minutes >= 60 ? $"{minutes / 60}h {minutes % 60:00}m" : $"{minutes}m";
    }

    /// <summary>"13:00Z" / "—".</summary>
    public static string Clock(DateTimeOffset? utc)
        => utc is { } value ? value.ToString("HH:mm", CultureInfo.InvariantCulture) + "Z" : "—";

    /// <summary>The deboarding share, 0–1, for the arrival bar; 0 when unknown.</summary>
    public static double DeboardingProgress(int? paxDeboarded, int? paxTarget)
        => paxTarget is > 0 && paxDeboarded is { } off ? Math.Clamp((double)off / paxTarget.Value, 0, 1) : 0;
}

/// <summary>Geometry of the board's route strip in its own SVG user units (the viewBox is
/// <see cref="Width"/> × <see cref="Height"/>). Null marker = nothing to place.</summary>
/// <param name="MarkerX">Aircraft marker centre.</param>
/// <param name="MarkerY">Aircraft marker centre; always <see cref="LineY"/> (on the route).</param>
/// <param name="MarkerRotationDeg">Clockwise turn of the marker; 0 = along the route.</param>
/// <param name="FlownX">Right end of the "flown" part of the line.</param>
/// <param name="TodX">The estimated top-of-descent tick, when there is one.</param>
public sealed record RouteStripView(double? MarkerX, double? MarkerY, double MarkerRotationDeg, double? FlownX, double? TodX)
{
    public const double Width = 1200;
    public const double Height = 72;
    public const double LineY = 36;
    public const double OriginX = 40;
    public const double DestinationX = 1160;

    /// <summary>Closest the marker centre may come to the strip's border.</summary>
    public const double Edge = 12;

    /// <summary>Invariant "123.4" for an SVG attribute — a comma decimal breaks the markup.</summary>
    public static string Px(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}

/// <summary>The weather-card figure texts, shared by the Flight Status hero and the board so
/// the two never format the same METAR differently.</summary>
public static class WeatherCardFormat
{
    public static string Wind(WxFacts facts) => facts switch
    {
        { WindSpeedKt: null } => "WIND —",
        { WindSpeedKt: 0 } => "CALM",
        { WindDirDeg: null } => $"VRB/{facts.WindSpeedKt:00} KT",
        _ => $"{facts.WindDirDeg:000}°/{facts.WindSpeedKt:00} KT",
    };

    public static string Visibility(WxFacts facts) => facts.VisibilityMeters switch
    {
        null => "VIS —",
        >= 10000 => "10 KM+",
        >= 1000 => string.Create(CultureInfo.InvariantCulture, $"{facts.VisibilityMeters.Value / 1000.0:0.#} KM"),
        _ => $"{facts.VisibilityMeters} M",
    };

    public static string Ceiling(WxFacts facts)
        => facts.CeilingFt is { } ceiling ? string.Create(CultureInfo.InvariantCulture, $"CEILING {ceiling:N0} FT") : "NO CEILING";

    public static string Temperature(WxFacts facts)
        => facts.TemperatureC is { } temp ? string.Create(CultureInfo.InvariantCulture, $"{temp:+0;-0;0}°C") : "TEMP —";

    public static string Qnh(WxFacts facts)
        => facts.QnhHpa is { } qnh ? string.Create(CultureInfo.InvariantCulture, $"Q{qnh:0}") : "QNH —";

    public static string SkyIcon(SkyCondition sky) => sky switch
    {
        SkyCondition.Clear => "sun",
        SkyCondition.FewClouds => "cloud-sun",
        SkyCondition.Overcast => "cloud",
        SkyCondition.Rain => "cloud-rain",
        SkyCondition.Drizzle => "cloud-drizzle",
        SkyCondition.Snow => "cloud-snow",
        SkyCondition.Fog => "cloud-fog",
        SkyCondition.Thunderstorm => "cloud-lightning",
        SkyCondition.Windy => "wind",
        _ => "help-circle",
    };
}
