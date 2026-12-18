using Microsoft.AspNetCore.Components;
using ProsimCompanion.Web.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Boarding;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Gate;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Theming;
using ProsimCompanion.Core.Weather;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>
/// Renders the real Flight Monitor page to HTML in flight mode (issue #145). The route strip
/// is inline SVG written in Razor, and a Razor mistake only shows at render time — #142 was
/// exactly that, a page that compiled and threw on every render. This holds the strip to
/// "renders, with the aircraft where the progress store says it is".
/// </summary>
public sealed class MonitorRouteStripRenderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly string _logoDirectory = Path.Combine(Path.GetTempPath(), $"monitor-logos-{Guid.NewGuid():N}");
    private readonly FlightProgressStore _progress = new();

    private readonly GsxOptions _gsxOptions = new();
    private readonly Dictionary<string, object?> _doorValues = new(StringComparer.Ordinal);
    private bool _prosimConnected;

    private async Task<string> RenderAsync(FlightPhase phase)
    {
        var data = new FlightDataSnapshot
        {
            IsValid = true,
            IsReady = true,
            GroundSpeedKt = 450,
            AltitudeFt = 36000,
            FmsCruiseAltFt = 36000,
            Position = new GeoPoint(0, 13),
            TrackTrueDeg = 120,
        };
        var flight = new Mock<IFlightPhaseSource>();
        flight.SetupGet(f => f.CurrentPhase).Returns(phase);
        flight.SetupGet(f => f.IsLive).Returns(true);
        flight.Setup(f => f.Snapshot()).Returns(new FlightStateView(phase, data, true, true));

        var clock = new Mock<ISimClock>();
        clock.SetupGet(c => c.UtcNowOrReal).Returns(Now);

        var ofp = new OfpStore();
        ofp.Set(new OfpData
        {
            Callsign = "KLM1023",
            OriginIcao = "AAAA",
            DestinationIcao = "BBBB",
            EstimatedEnroute = TimeSpan.FromMinutes(120),
        });

        var times = new FlightTimesStore();
        times.Update(_ => new FlightTimesSnapshot(Now.AddMinutes(-60), Now.AddMinutes(-45), null, null));

        var dataRefs = new FakeDataRefs();
        foreach (var (name, value) in _doorValues)
        {
            dataRefs.Values[name] = value;
        }

        var connections = new ConnectionStatusStore();
        if (_prosimConnected)
        {
            connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        }

        var services = new ServiceCollection();
        services.AddSingleton(new ProsimCompanion.Core.Aircraft.DoorStateReader(dataRefs));
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<GsxOptions>>(new FixedOptionsMonitor<GsxOptions>(_gsxOptions));
        services.AddSingleton(flight.Object);
        services.AddSingleton(Mock.Of<IGsxDepartureControl>());
        services.AddSingleton(new GsxDiagnosticsStore());
        services.AddSingleton(new GateStatusStore());
        services.AddSingleton(new LegBoundaryStore());
        services.AddSingleton(new HeroWeatherStore());
        var radios = new ProsimCompanion.Core.Radios.RadioStore();
        radios.Update(_ => _radio);
        services.AddSingleton(radios);
        services.AddSingleton(times);
        services.AddSingleton(_progress);
        services.AddSingleton(ofp);
        services.AddSingleton(connections);
        services.AddSingleton(new ArrivalGateCoordinator(
            flight.Object, ofp, null, null, NullLogger<ArrivalGateCoordinator>.Instance));
        services.AddSingleton(new AirlineLogoStore(_logoDirectory));
        services.AddSingleton<IProsimDataRefs>(dataRefs);
        services.AddSingleton(Speech.SpeechTestSupport.WebUiMonitor(new ProsimCompanion.Core.Configuration.WebUiOptions()));
        services.AddSingleton(clock.Object);
        services.AddSingleton(new DisplayUnitService(dataRefs, new FixedOptionsMonitor<WebUiOptions>(new WebUiOptions())));
        services.AddSingleton(Mock.Of<IJSRuntime>());
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddTestLocalizer();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ProsimCompanion.Web.Pages.Monitor>(ParameterView.Empty);
            // Decoded: the renderer writes "·" and "—" as character references.
            return System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
        });
    }

    // ---- issue #243: the GEAR lamp follows the A320 indication ----

    private void Gear(double left, double nose, double right)
    {
        _prosimConnected = true;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.GearLeftPosition.Name] = left;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.GearNosePosition.Name] = nose;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.GearRightPosition.Name] = right;
    }

    private static string GearLampOf(string html)
        => System.Text.RegularExpressions.Regex.Match(html, @">Gear</span>\s*<span class=""(mon-lamp[^""]*)"" title=""([^""]*)""").Value;

    [Fact]
    public async Task GearLamp_UpAndLocked_InTheCruise_IsDark()
    {
        // 2026-11-15, FL380: the lamp was green.
        Gear(0, 0, 0);

        var lamp = GearLampOf(await RenderAsync(FlightPhase.Cruise));

        Assert.Contains("class=\"mon-lamp neutral\" title=\"UP\"", lamp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GearLamp_InTransit_IsRed()
    {
        Gear(0.4, 0.55, 0.4);

        var html = await RenderAsync(FlightPhase.Approach);

        Assert.Contains("class=\"mon-lamp danger\" title=\"IN TRANSIT\"", GearLampOf(html), StringComparison.Ordinal);
        Assert.Contains("class=\"label-caps danger\">Gear<", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GearLamp_DownAndLocked_IsGreen()
    {
        Gear(1, 1, 1);

        var html = await RenderAsync(FlightPhase.Approach);

        Assert.Contains("class=\"mon-lamp ok\" title=\"DOWN\"", GearLampOf(html), StringComparison.Ordinal);
        Assert.Contains("class=\"label-caps ok\">Gear<", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GearLamp_WithNoProSim_IsDark()
    {
        var lamp = GearLampOf(await RenderAsync(FlightPhase.Cruise));

        Assert.Contains("class=\"mon-lamp neutral\"", lamp, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0, 0.0, 0.0, "UpLocked")]
    [InlineData(0.005, 0.0, 0.01, "UpLocked")]
    [InlineData(1.0, 1.0, 1.0, "DownLocked")]
    [InlineData(0.99, 1.0, 0.995, "DownLocked")]
    [InlineData(0.5, 0.5, 0.5, "InTransit")]
    [InlineData(0.02, 0.0, 0.0, "InTransit")]      // one leg just off the uplock
    [InlineData(1.0, 0.98, 1.0, "InTransit")]      // the nose leg not locked down
    [InlineData(1.0, 0.0, 1.0, "InTransit")]       // the legs at different ends
    public void GearLamp_FromTheThreeLegs(double left, double nose, double right, string expected)
        => Assert.Equal(expected, FlightMonitorPresentation.GearLamp(left, nose, right, gearDownFlag: null).ToString());

    [Fact]
    public void GearLamp_WithoutLegPositions_UsesTheGearDownFlag_AndWithNothingIsUnknown()
    {
        Assert.Equal(FlightMonitorPresentation.GearLampState.DownLocked, FlightMonitorPresentation.GearLamp(null, null, null, true));
        Assert.Equal(FlightMonitorPresentation.GearLampState.UpLocked, FlightMonitorPresentation.GearLamp(null, null, null, false));
        Assert.Equal(FlightMonitorPresentation.GearLampState.Unknown, FlightMonitorPresentation.GearLamp(null, null, null, null));
        Assert.Equal(FlightMonitorPresentation.GearLampState.Unknown, FlightMonitorPresentation.GearLamp(-1, -1, -1, null)); // the fallback value is no reading
        // One leg with no reading beside two that are down: not locked as one.
        Assert.Equal(FlightMonitorPresentation.GearLampState.InTransit, FlightMonitorPresentation.GearLamp(1, null, 1, true));

        Assert.Equal(("ok", "DOWN"), FlightMonitorPresentation.GearLampView(FlightMonitorPresentation.GearLampState.DownLocked));
        Assert.Equal(("danger", "IN TRANSIT"), FlightMonitorPresentation.GearLampView(FlightMonitorPresentation.GearLampState.InTransit));
        Assert.Equal(("neutral", "UP"), FlightMonitorPresentation.GearLampView(FlightMonitorPresentation.GearLampState.UpLocked));
        Assert.Equal("neutral", FlightMonitorPresentation.GearLampView(FlightMonitorPresentation.GearLampState.Unknown).Tone);
    }

    // ---- issue #241: the radios line after a hand-off ----

    private ProsimCompanion.Core.Radios.RadioSnapshot _radio = ProsimCompanion.Core.Radios.RadioSnapshot.Empty;

    private static ProsimCompanion.Core.Radios.RadioSnapshot HandedOff(int com1Khz, TimeSpan ago)
        => ProsimCompanion.Core.Radios.RadioSnapshot.Empty with
        {
            Com1ActiveKhz = com1Khz,
            Com1Live = true,
            SayIntentionsOn = true,
            Assigned = new ProsimCompanion.Core.Radios.RadioAssignment(
                "Vienna Radar", 118_560, ProsimCompanion.Core.Radios.RadioAssignmentSource.Handoff, DateTimeOffset.UtcNow - ago),
        };

    [Fact]
    public async Task RadiosLine_RightAfterAHandOff_ShowsTheNeutralNewFrequencyPill_NotTheRedOne()
    {
        _radio = HandedOff(119_800, TimeSpan.FromSeconds(5));

        var html = await RenderAsync(FlightPhase.Climb);

        Assert.Contains("class=\"mon-radios-state new\">NEW FREQ<", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mon-radios-state warn", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RadiosLine_AfterTheGraceTime_IsRed_AndOnTheFrequencyIsGreen()
    {
        _radio = HandedOff(119_800, TimeSpan.FromMinutes(4));
        Assert.Contains("class=\"mon-radios-state warn\">WRONG FREQ<", await RenderAsync(FlightPhase.Climb), StringComparison.Ordinal);

        _radio = HandedOff(118_560, TimeSpan.FromSeconds(5));
        Assert.Contains("class=\"mon-radios-state ok\">ON FREQ<", await RenderAsync(FlightPhase.Climb), StringComparison.Ordinal);
    }

    // ---- the doors card (2026-12-19) ----

    [Fact]
    public async Task GateMode_ShowsTheCateringDoor4R_TheBulkDoor_AndAnotherOpenDoor()
    {
        // 2026-12-17: the catering was at 4R and the board showed "1R CLOSED"; the bulk door
        // was not on the board at all.
        _gsxOptions.CateringDoor = GsxOptions.CateringDoorAft;
        _prosimConnected = true;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.Door4R.Name] = true;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.DoorCargoBulk.Name] = true;
        _doorValues[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.Door2L.Name] = true;

        var html = await RenderAsync(FlightPhase.Preflight);

        Assert.Contains("4R · Catering OPEN", html, StringComparison.Ordinal);
        Assert.Contains("Cargo bulk OPEN", html, StringComparison.Ordinal);
        Assert.Contains("2L OPEN", html, StringComparison.Ordinal);
        Assert.Contains("1L CLOSED", html, StringComparison.Ordinal);
        Assert.DoesNotContain("1R", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GateMode_WithTheForwardCateringDoor_Shows1R_AndNoOtherDoorWhileAllAreClosed()
    {
        _prosimConnected = true;

        var html = await RenderAsync(FlightPhase.Preflight);

        Assert.Contains("1R · Catering CLOSED", html, StringComparison.Ordinal);
        Assert.Contains("Cargo bulk CLOSED", html, StringComparison.Ordinal);
        Assert.DoesNotContain("4R", html, StringComparison.Ordinal);
        Assert.DoesNotContain("2L", html, StringComparison.Ordinal);
    }

    private void PublishPositionProgress()
    {
        var core = new FlightProgressCore();
        var origin = new AirportLocation("AAAA", new GeoPoint(0, 10), 0, "test");
        var destination = new AirportLocation("BBBB", new GeoPoint(0, 20), 1000, "test");
        var data = new FlightDataSnapshot
        {
            IsValid = true,
            GroundSpeedKt = 450,
            AltitudeFt = 36000,
            Position = new GeoPoint(0, 13),
            TrackTrueDeg = 120,
        };
        var (snapshot, _) = core.Evaluate(
            new FlightProgressInputs(
                FlightPhase.Cruise, true, data,
                new FlightTimesSnapshot(Now.AddMinutes(-60), Now.AddMinutes(-45), null, null),
                new OfpData { EstimatedEnroute = TimeSpan.FromMinutes(120) }, null, origin, destination, null),
            Now, 10);
        _progress.Update(_ => snapshot);
    }

    [Fact]
    public async Task FlightMode_WithAPosition_RendersTheStripTheMarkerAndTheDirectDistance()
    {
        PublishPositionProgress();

        var html = await RenderAsync(FlightPhase.Cruise);

        Assert.Contains("class=\"mon-strip\"", html, StringComparison.Ordinal);
        Assert.Contains("viewBox=\"0 0 1200 72\"", html, StringComparison.Ordinal);
        // 3° of 10° along the leg: x = 40 + 0.3 × 1120 = 376, on the line. Tracking 120 on a
        // 090 route no longer turns it — the plane points at the destination (owner, 2026-10-04).
        Assert.Contains("translate(376 36) rotate(0)", html, StringComparison.Ordinal);
        Assert.Contains("mon-strip-plane", html, StringComparison.Ordinal);          // the top-down outline marker (2026-10-03)
        Assert.Contains("rotate(90) translate(-50 -50)", html, StringComparison.Ordinal);   // the single-outline plane, nose-right
        Assert.Contains("<split-flap", html, StringComparison.Ordinal);               // the Solari clock on the board
        Assert.Contains("mon-strip-tod", html, StringComparison.Ordinal);
        Assert.Contains("T/D EST", html, StringComparison.Ordinal);
        Assert.Contains("TO GO 420 NM DIRECT", html, StringComparison.Ordinal);
        Assert.Contains("Great-circle direct · from position", html, StringComparison.Ordinal);
        Assert.Contains("ETA 10:56Z GS", html, StringComparison.Ordinal);
        // Flight mode shows the strip INSTEAD of the bar.
        Assert.DoesNotContain("mon-bar-fill", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlightMode_WithoutAPosition_FallsBackToTheTimeBasedMarker()
    {
        // The store has never ticked: the board computes the time fraction itself
        // (60 of 120 minutes) and says so.
        var html = await RenderAsync(FlightPhase.Cruise);

        Assert.Contains("class=\"mon-strip\"", html, StringComparison.Ordinal);
        Assert.Contains("translate(600 36) rotate(0)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mon-strip-tod", html, StringComparison.Ordinal);
        Assert.Contains("TO GO — DIRECT", html, StringComparison.Ordinal);
        Assert.Contains("ETA 11:15Z", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ETA 11:15Z GS", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GateMode_KeepsTheBar_AndShowsNoStrip()
    {
        var html = await RenderAsync(FlightPhase.Preflight);

        Assert.Contains("mon-bar-fill", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mon-strip", html, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_logoDirectory))
        {
            Directory.Delete(_logoDirectory, recursive: true);
        }
    }
}
