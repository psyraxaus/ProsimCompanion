namespace ProsimCompanion.Core.Configuration;

/// <summary>One switchable callout: enabled flag + spoken text.</summary>
public class CalloutSetting
{
    public CalloutSetting()
    {
    }

    public CalloutSetting(string text, bool enabled = true)
    {
        Text = text;
        Enabled = enabled;
    }

    public bool Enabled { get; set; } = true;
    public string Text { get; set; } = "";
}

/// <summary>A callout triggered at an IAS threshold.</summary>
public sealed class SpeedCalloutSetting : CalloutSetting
{
    public SpeedCalloutSetting()
    {
    }

    public SpeedCalloutSetting(string text, int speedKt, bool enabled = true)
        : base(text, enabled)
    {
        SpeedKt = speedKt;
    }

    public int SpeedKt { get; set; }
}

/// <summary>A callout triggered descending through a radio altitude.</summary>
public sealed class RadioCalloutSetting : CalloutSetting
{
    public RadioCalloutSetting()
    {
    }

    public RadioCalloutSetting(string text, int raFt, bool enabled = true)
        : base(text, enabled)
    {
        RaFt = raFt;
    }

    public int RaFt { get; set; }
}

/// <summary>Which crossing direction an altitude callout fires in.</summary>
public enum AltitudeCalloutDirection
{
    Both,
    Climb,
    Descent,
}

/// <summary>A barometric-altitude crossing callout ("ten thousand").</summary>
public sealed class AltitudeCallout
{
    public bool Enabled { get; set; } = true;
    public int AtFt { get; set; }
    public string Text { get; set; } = "";
    public AltitudeCalloutDirection Direction { get; set; } = AltitudeCalloutDirection.Both;
}

/// <summary>"One thousand to go" against the FCU-selected altitude.</summary>
public sealed class OneThousandToGoSetting
{
    public bool Enabled { get; set; } = true;
    public string Text { get; set; } = "one thousand to go";
    public int WithinFt { get; set; } = 1000;
}

/// <summary>Max IAS per flap handle position (handle scale: 0=Up 1=F1 2=F1+F 3=F2 4=F3 5=F4).</summary>
public sealed class FlapPlacard
{
    public int FlapHandle { get; set; }
    public int MaxKt { get; set; }
}

/// <summary>Overspeed advisory texts and pacing.</summary>
public sealed class PlacardAdvisoryOptions
{
    [OptionField(FieldKind.Bool, "speechSettings.common.enabled", Advanced = true)]
    public bool Enabled { get; set; } = true;
    [OptionField(FieldKind.Number, "speechSettings.callouts.advisories.warnWithin", Suffix = "kt", Min = "0", Max = "50", DependsOn = "Enabled", Advanced = true)]
    public int WarnWithinKt { get; set; } = 5;
    [OptionField(FieldKind.Number, "speechSettings.callouts.advisories.cooldown", Suffix = "s", Min = "0", Max = "600", DependsOn = "Enabled", Advanced = true)]
    public int CooldownSeconds { get; set; } = 15;
    [OptionField(FieldKind.Text, "speechSettings.callouts.advisories.approaching", DependsOn = "Enabled", Advanced = true)]
    public string ApproachingText { get; set; } = "speed, approaching flap limit";
    [OptionField(FieldKind.Text, "speechSettings.callouts.advisories.exceeded", DependsOn = "Enabled", Advanced = true)]
    public string ExceededText { get; set; } = "speed, flap limit";
    [OptionField(FieldKind.Text, "speechSettings.callouts.advisories.gearExceeded", DependsOn = "Enabled", Advanced = true)]
    public string GearExceededText { get; set; } = "speed, gear limit";
}

/// <summary>One flow-monitor advisory: enabled + wording + priority (no thresholds here —
/// shared thresholds live on <see cref="FlowMonitorOptions"/>/<see cref="SopWeatherOptions"/>).</summary>
public sealed class FlowCheckSetting
{
    public FlowCheckSetting()
    {
    }

    public FlowCheckSetting(string text, string priority, bool enabled = true)
    {
        Text = text;
        Priority = priority;
        Enabled = enabled;
    }

    public bool Enabled { get; set; } = true;
    public string Text { get; set; } = "";

    /// <summary>SpeechPriority name: low / normal / high / critical (unparseable → high).</summary>
    public string Priority { get; set; } = "high";
}

/// <summary>Silent-flow anomaly advisories. Each is individually toggleable with its own
/// wording + priority (predecessor defaults; the opt-in extras ship disabled).</summary>
public sealed class FlowMonitorOptions
{
    [OptionField(FieldKind.Bool, "flightDeck.flow.enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Minimum seconds between repeats of the same advisory (never nags).</summary>
    [OptionField(FieldKind.Number, "flightDeck.flow.rateLimit", Suffix = "s", Min = "0", Max = "3600", Step = "5", DependsOn = "Enabled")]
    public double RateLimitSeconds { get; set; } = 60;

    public FlowCheckSetting LandingLightsAboveCeiling { get; set; } = new("landing lights still on", "low");
    public FlowCheckSetting LandingLightsBelowCeiling { get; set; } = new("landing lights", "low", enabled: false);
    public FlowCheckSetting FlapsNotRetracted { get; set; } = new("flaps still extended", "high");
    public FlowCheckSetting GearStillDown { get; set; } = new("gear still down", "high");
    public FlowCheckSetting ParkingBrakeWithThrust { get; set; } = new("parking brake still set", "high");
    public FlowCheckSetting SeatbeltSignsOff { get; set; } = new("seatbelt signs off", "low", enabled: false);

    // Opt-in extras (disabled by default).
    public FlowCheckSetting BeaconOffEngineRunning { get; set; } = new("beacon", "high", enabled: false);
    public FlowCheckSetting SpoilersNotArmed { get; set; } = new("spoilers not armed", "high", enabled: false);
    public FlowCheckSetting TransponderNotSet { get; set; } = new("transponder", "high", enabled: false);

    /// <summary>AGL (ft) above which flaps should be retracted after takeoff.</summary>
    [OptionField(FieldKind.Number, "flightDeck.flow.flapsClean", Suffix = "ft AGL", Min = "0", Max = "20000", Step = "100", DependsOn = "FlapsNotRetracted.Enabled")]
    public double FlapsCleanAboveAglFt { get; set; } = 3000;

    /// <summary>AGL (ft) above which the gear should be up in the climb.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.gear.upBy", Suffix = "ft AGL", Min = "0", Max = "10000", Step = "50", DependsOn = "GearStillDown.Enabled")]
    public double GearUpAboveAglFt { get; set; } = 1000;
}

/// <summary>The FO's altimeter reminders (issue #198, owner request 2026-11-01): "Transition
/// altitude. Standard, please." climbing through the departure transition altitude still on QNH,
/// "Transition level. QNH one zero one three, please." descending through the destination
/// transition level still on STD. Figures come from the Navigraph DFD per airport — no
/// database, no reminder. Bound as <c>sop.transition</c>.</summary>
public sealed class TransitionReminderOptions
{
    /// <summary>Off by default (unverified live).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.callouts.transition.enabled")]
    public bool Enabled { get; set; }

    /// <summary>Seconds the condition must hold before the FO speaks — the pilot normally
    /// sets the altimeter first; a reminder that beats them is a nag.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.transition.delay", Suffix = "s", Min = "0", Max = "300", Step = "5", DependsOn = "Enabled")]
    public int DelaySeconds { get; set; } = 30;
}

/// <summary>Weather-awareness advisories (icing, anti-ice hygiene, ISA deviation). Named
/// "Sop…" to leave the plain <c>WeatherOptions</c> name to the weather-source section — the
/// bound JSON is unaffected (the <c>sop.weather</c> key comes from the property name).</summary>
public sealed class SopWeatherOptions
{
    [OptionField(FieldKind.Bool, "flightDeck.weather.enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>In icing conditions with engine anti-ice off.</summary>
    public FlowCheckSetting IcingConditions { get; set; } = new("Icing conditions. Consider engine anti-ice.", "high");

    /// <summary>The icing advisory once more before takeoff (rc.16, 2026-12-12; off by
    /// default). With the icing advisory still open - icing conditions, both engine anti-ice
    /// switches off, and the captain has not declined it - the FO says "Icing conditions,
    /// engine anti-ice is off." once at the line-up (ATC's line-up or takeoff clearance, or
    /// the start of the line-up checklist). And an "Anti Ice" checklist line answered in
    /// icing conditions with both switches off gets "Engine anti-ice is off." in place of
    /// its confirm callout. The advisory's own rule is unchanged.</summary>
    [OptionField(FieldKind.Bool, "speechSettings.callouts.monitoring.icingBeforeTakeoff")]
    public bool IcingBeforeTakeoff { get; set; }

    /// <summary>Anti-ice left on well clear of icing (fuel/perf penalty).</summary>
    public FlowCheckSetting AntiIceLeftOn { get; set; } = new("Anti-ice is still on, and we're clear of icing.", "low");

    /// <summary>Top-of-climb ISA-deviation note — its Text is IGNORED (built dynamically with
    /// the value); only Enabled/Priority are read.</summary>
    public FlowCheckSetting IsaDeviation { get; set; } = new("", "low");

    /// <summary>TAT (°C) at or below which icing is possible (with visible moisture).</summary>
    [OptionField(FieldKind.Number, "flightDeck.weather.icingTat", Suffix = "°C", Min = "-20", Max = "30", Step = "1", DependsOn = "Enabled")]
    public double IcingTatMaxC { get; set; } = 10;

    /// <summary>SAT (°C) below which there is no icing advisory in flight (rc.19,
    /// 2026-12-15). Airbus: engine anti-ice in icing conditions, except in climb and cruise
    /// when the SAT is below -40 °C. On 2026-12-14 the advisory came at FL369 with a SAT of
    /// about -66 °C. On the ground this value is not used. SAT is ProSim's
    /// <c>aircraft.temperature.oat</c>.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.monitoring.icingSatMin", Suffix = "°C", Min = "-80", Max = "0", Step = "1", Advanced = true)]
    public double IcingSatMinC { get; set; } = -40;

    /// <summary>Seconds the icing conditions must hold before the advisory is raised (rc.19:
    /// on 2026-12-14 at FL300 it resolved and came back five times in 30 s at a cloud edge).</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.monitoring.icingRaise", Suffix = "s", Min = "0", Max = "120", Step = "1", Advanced = true)]
    public double IcingRaiseSeconds { get; set; } = 10;

    /// <summary>Seconds the icing conditions must be gone before the advisory is resolved.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.monitoring.icingResolve", Suffix = "s", Min = "0", Max = "300", Step = "5", Advanced = true)]
    public double IcingResolveSeconds { get; set; } = 30;

    /// <summary>Require visible moisture (in cloud, or visibility below the threshold).</summary>
    [OptionField(FieldKind.Bool, "flightDeck.weather.moisture", DependsOn = "Enabled")]
    public bool RequireVisibleMoisture { get; set; } = true;

    /// <summary>Visibility (m) at or below which counts as visible moisture (fog/mist).</summary>
    [OptionField(FieldKind.Number, "flightDeck.weather.moistureVis", Suffix = "m", Min = "0", Max = "10000", Step = "100", DependsOn = "Enabled; RequireVisibleMoisture")]
    public double MoistureVisibilityM { get; set; } = 1500;

    /// <summary>TAT (°C) above which anti-ice on is clearly outside the icing envelope.</summary>
    [OptionField(FieldKind.Number, "flightDeck.weather.antiIceClear", Suffix = "°C", Min = "0", Max = "40", Step = "1", DependsOn = "Enabled")]
    public double AntiIceClearC { get; set; } = 15;

    /// <summary>Seconds the anti-ice-left-on condition must hold before advising (avoids
    /// brief warm layers).</summary>
    [OptionField(FieldKind.Number, "flightDeck.weather.antiIceDwell", Suffix = "s", Min = "0", Max = "1800", Step = "10", DependsOn = "Enabled")]
    public double AntiIceDwellSeconds { get; set; } = 120;

    /// <summary>|ISA deviation| (°C) at or above which the top-of-climb note is made.</summary>
    [OptionField(FieldKind.Number, "flightDeck.weather.isaThreshold", Suffix = "°C", Min = "0", Max = "40", Step = "1", DependsOn = "Enabled")]
    public double IsaDeviationThresholdC { get; set; } = 10;
}

/// <summary>Stabilized-approach announcement config.</summary>
public sealed class StabilizedOptions
{
    [OptionField(FieldKind.Bool, "speechSettings.callouts.gates.stable")]
    public bool Enabled { get; set; } = true;
    [OptionField(FieldKind.Text, "speechSettings.callouts.gates.stableCall", DependsOn = "Enabled", Advanced = true)]
    public string StableText { get; set; } = "stabilized";
    [OptionField(FieldKind.Text, "speechSettings.callouts.gates.unstableCall", DependsOn = "Enabled", Advanced = true)]
    public string UnstableText { get; set; } = "unstable, go around";
    [OptionField(FieldKind.Bool, "speechSettings.callouts.gates.thrust", DependsOn = "Enabled", Advanced = true)]
    public bool RequireThrustStabilized { get; set; }
    [OptionField(FieldKind.Number, "speechSettings.callouts.gates.minN1", Suffix = "%", Min = "0", Max = "100", Step = "1", DependsOn = "Enabled; RequireThrustStabilized", Advanced = true)]
    public double MinStabilizedN1 { get; set; } = 40;
}

/// <summary>One stabilized-approach gate, evaluated descending through its radio altitude.</summary>
public sealed class ApproachGate
{
    [OptionField(FieldKind.Bool, "speechSettings.callouts.gates.inUse")]
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    [OptionField(FieldKind.Number, "speechSettings.callouts.gates.height", Suffix = "ft AGL", Min = "0", Max = "5000", Step = "50", DependsOn = "Enabled")]
    public int AglFt { get; set; }
    [OptionField(FieldKind.Number, "speechSettings.callouts.gates.sink", Suffix = "fpm", Min = "0", Max = "3000", Step = "50", DependsOn = "Enabled")]
    public int MaxSinkRateFpm { get; set; } = 1000;

    /// <summary>Allowed IAS band around VLS (there is no VAPP dataref — VLS + band is the
    /// predecessor-proven reference).</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.gates.belowVls", Suffix = "kt", Min = "0", Max = "50", Step = "1", DependsOn = "Enabled")]
    public int SpeedBandBelowVls { get; set; } = 5;
    [OptionField(FieldKind.Number, "speechSettings.callouts.gates.aboveVls", Suffix = "kt", Min = "0", Max = "50", Step = "1", DependsOn = "Enabled")]
    public int SpeedBandAboveVls { get; set; } = 20;

    [OptionField(FieldKind.Bool, "speechSettings.callouts.gates.gearDown", DependsOn = "Enabled")]
    public bool RequireGearDown { get; set; } = true;
    [OptionField(FieldKind.Select, "speechSettings.callouts.gates.minFlap", Choices = "flapLever", DependsOn = "Enabled")]
    public int RequireFlapHandleAtLeast { get; set; } = 3;

    /// <summary>Also announce when the gate passes (only the 1000 gate by default).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.callouts.gates.announce", DependsOn = "Enabled")]
    public bool AnnounceStabilized { get; set; }
}

/// <summary>
/// SOP callouts + stabilized-approach configuration (the flight-deck behavior of the voice FO).
/// Defaults are Prosim2FO's shipped profile verbatim. Everything here is ADVISORY — it only
/// ever speaks, never commands or blocks. In Prosim2FO this lived in hot-reloadable
/// sop/*.json profiles; it moves there if/when ProsimCompanion grows SOP profiles.
/// </summary>
public sealed class SopOptions : IOptionSection
{
    public static string SectionName => "sop";

    /// <summary>Master switch for SOP callouts (hot-toggles; checked every tick).</summary>
    [OptionField(FieldKind.Bool, "speechSettings.callouts.enabled")]
    public bool CalloutsEnabled { get; set; } = true;

    /// <summary>Callout sampling cadence (floored to 50 ms; read once at start).</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.pollInterval", Suffix = "ms", Min = "50", Step = "10", Advanced = true)]
    public int CalloutPollIntervalMs { get; set; } = 100;

    // ---- Takeoff ----
    public CalloutSetting ThrustSet { get; set; } = new("thrust set");
    public SpeedCalloutSetting HundredKnots { get; set; } = new("one hundred", 100);
    public CalloutSetting V1 { get; set; } = new("V one");
    public CalloutSetting Rotate { get; set; } = new("rotate");
    public CalloutSetting V2 { get; set; } = new("V two", enabled: false);
    public CalloutSetting PositiveClimb { get; set; } = new("positive climb");

    // ---- Climb/cruise/descent ----
    public static IReadOnlyList<AltitudeCallout> DefaultAltitudeCallouts =>
    [
        new() { Enabled = true, AtFt = 10_000, Text = "ten thousand", Direction = AltitudeCalloutDirection.Both },
        // Transition altitude has no dataref — a fixed-altitude entry the user opts into.
        new() { Enabled = false, AtFt = 18_000, Text = "transition altitude", Direction = AltitudeCalloutDirection.Climb },
    ];

    public List<AltitudeCallout> AltitudeCallouts { get; set; } = [.. DefaultAltitudeCallouts];
    public OneThousandToGoSetting OneThousandToGo { get; set; } = new();

    /// <summary>Altimeter reminders at the transition altitude/level (issue #198).</summary>
    public TransitionReminderOptions Transition { get; set; } = new();

    // ---- Approach ----
    public RadioCalloutSetting OneThousand { get; set; } = new("one thousand", 1000);
    public RadioCalloutSetting FiveHundred { get; set; } = new("five hundred", 500);
    public CalloutSetting HundredAbove { get; set; } = new("one hundred above");
    public CalloutSetting Minimums { get; set; } = new("minimums");

    // ---- Rollout ----
    public CalloutSetting Spoilers { get; set; } = new("spoilers");
    public CalloutSetting ReverseGreen { get; set; } = new("reverse green");
    public SpeedCalloutSetting DecelSpeed { get; set; } = new("seventy knots", 70);

    // ---- Placards ----

    /// <summary>A320 VFE per flap HANDLE step (ProSim <c>aircraft.flap.positionHandle</c>:
    /// 0 = UP, 1 = CONF 1, 2 = CONF 1+F, 3 = CONF 2, 4 = CONF 3, 5 = FULL). Owner's A322
    /// figures, 2026-09-20: 230 / 215 / 200 / 185 / 177. Before that date steps 2–4 carried
    /// the next configuration's speed (1+F read as 200, CONF 2 as 185, CONF 3 as 177) — the
    /// table had been keyed as if the handle had five steps.</summary>
    public static IReadOnlyList<FlapPlacard> DefaultFlapPlacards =>
    [
        new() { FlapHandle = 1, MaxKt = 230 },
        new() { FlapHandle = 2, MaxKt = 215 },
        new() { FlapHandle = 3, MaxKt = 200 },
        new() { FlapHandle = 4, MaxKt = 185 },
        new() { FlapHandle = 5, MaxKt = 177 },
    ];

    public List<FlapPlacard> FlapPlacards { get; set; } = [.. DefaultFlapPlacards];

    /// <summary>The pilot-facing name of a handle step (the placard table is keyed by
    /// step, and "2" alone would read as CONF 2).</summary>
    public static string FlapHandleLabel(int handle) => handle switch
    {
        0 => "UP",
        1 => "1",
        2 => "1+F",
        3 => "2",
        4 => "3",
        5 => "FULL",
        _ => handle.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>VLE — gear-extended speed limit (kt); 0 disables the advisory. The A322's
    /// M0.67 side is not modelled: gear down above 20,000 ft is not a case the FO meets.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.gear.vle", Suffix = "kt", Min = "0", Max = "400")]
    public int GearMaxKt { get; set; } = 280;

    /// <summary>VLO extension — the limit for MOVING the gear down (kt). The "gear down"
    /// call is refused above it; 0 disables the check.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.gear.vloDown", Suffix = "kt", Min = "0", Max = "400")]
    public int GearExtendMaxKt { get; set; } = 250;

    /// <summary>VLO retraction — the limit for MOVING the gear up (kt). The "gear up" call
    /// is refused above it; 0 disables the check.</summary>
    [OptionField(FieldKind.Number, "speechSettings.callouts.gear.vloUp", Suffix = "kt", Min = "0", Max = "400")]
    public int GearRetractMaxKt { get; set; } = 220;

    public PlacardAdvisoryOptions PlacardAdvisory { get; set; } = new();

    // ---- Flow monitor + weather advisories ----
    public FlowMonitorOptions FlowMonitor { get; set; } = new();
    public SopWeatherOptions Weather { get; set; } = new();

    // ---- Stabilized approach ----
    public StabilizedOptions Stabilized { get; set; } = new();

    /// <summary>In-flight FO monitoring (issue #148): fuel check, takeoff gross-error check,
    /// destination weather watch, standalone read-backs. All off by default.</summary>
    public InFlightMonitoringOptions Monitoring { get; set; } = new();

    public static IReadOnlyList<ApproachGate> DefaultApproachGates =>
    [
        new()
        {
            Name = "1000", AglFt = 1000, MaxSinkRateFpm = 1000, SpeedBandBelowVls = 5,
            SpeedBandAboveVls = 20, RequireGearDown = true, RequireFlapHandleAtLeast = 3,
            AnnounceStabilized = true,
        },
        new()
        {
            Name = "500", AglFt = 500, MaxSinkRateFpm = 1000, SpeedBandBelowVls = 5,
            SpeedBandAboveVls = 15, RequireGearDown = true, RequireFlapHandleAtLeast = 4,
            AnnounceStabilized = false,
        },
    ];

    /// <summary>Evaluated highest-first; entries with AglFt &lt;= 0 are ignored.</summary>
    public List<ApproachGate> ApproachGates { get; set; } = [.. DefaultApproachGates];

    /// <summary>
    /// Keeps the gate names usable as keys after an edit on the Approach Gates card: the
    /// stabilized-approach monitor latches each fired gate BY NAME, so two gates with one name
    /// would silence the second, and a "1000" gate moved to 1500 ft would log under the old
    /// height. A blank or all-digit name follows the height; a hand-written name
    /// ("1000 IMC" in settings.json) is kept. Duplicates get a "-2", "-3" … suffix.
    /// </summary>
    public static void SyncApproachGateNames(IList<ApproachGate> gates)
    {
        ArgumentNullException.ThrowIfNull(gates);
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gate in gates)
        {
            var name = (gate.Name ?? "").Trim();
            if (name.Length == 0 || name.All(char.IsAsciiDigit))
            {
                name = gate.AglFt.ToString(invariant);
            }

            var unique = name;
            for (var n = 2; !seen.Add(unique); n++)
            {
                unique = $"{name}-{n.ToString(invariant)}";
            }

            gate.Name = unique;
        }
    }
}
