using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Day;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Day;
using Xunit;

namespace ProsimCompanion.Core.Tests.Day;

/// <summary>The set-up warning service: the flags for the banner, the one spoken line, the
/// duty day offer and its answer (2026-12-19).</summary>
public sealed class SetupWarningServiceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 0, 29, 30, TimeSpan.Zero);

    private readonly FakeDataRefs _dataRefs = new();
    private readonly ConnectionStatusStore _connections = new();
    private readonly OfpStore _ofp = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly DayStatusStore _day = new();
    private readonly ProsimOptions _options = new() { WarnMissingSetup = true };
    private readonly SetupWarningStore _store = new();
    private readonly StartDutyOfferStore _offer;
    private readonly FakeArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly FmsPlanWatcher _fms;
    private readonly SetupWarningService _service;
    private int _dayStarts;

    public SetupWarningServiceTests()
    {
        _offer = new StartDutyOfferStore(_signals);
        _fms = new FmsPlanWatcher(_dataRefs, NullLogger<FmsPlanWatcher>.Instance);
        _connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        _service = new SetupWarningService(
            _dataRefs, _connections, _fms, _ofp, _signals, _day, OptionsSupport.Monitor(_options), _store, _offer,
            new Starter(this),
            _arbiter, _eventLog, NullLogger<SetupWarningService>.Instance);
    }

    private sealed class Starter(SetupWarningServiceTests owner) : IDutyDayStarter
    {
        public bool StartFromOffer()
        {
            owner._dayStarts++;
            return true;
        }
    }

    public void Dispose()
    {
        _service.Dispose();
        _fms.Dispose();
        _offer.Dispose();
    }

    private void TickTwice()
    {
        _service.ProcessTick(T0);
        _service.ProcessTick(T0.AddSeconds(25));
    }

    private async Task<List<System.Text.Json.JsonElement>> EventsAsync()
    {
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == SetupWarningService.EventName)
            .Select(e => e.GetProperty("payload"))];
    }

    [Fact]
    public async Task NoPilotId_WithAnMcduPlanAndNoOfp_FlagsAndSpeaksOnce_AsOn20261215()
    {
        _dataRefs.Values[ProsimDataRefNames.EfbSimbriefId.Name] = "0";
        _dataRefs.Values[ProsimDataRefNames.FmsOrigin.Name] = "EFRO";
        _dataRefs.Values[ProsimDataRefNames.FmsDestination.Name] = "EFHK";

        TickTwice();
        _service.ProcessTick(T0.AddSeconds(90));

        Assert.True(_store.Snapshot().NoSimbriefPilotId);
        var request = Assert.Single(_arbiter.Requests);
        Assert.Equal(SetupWarningService.NoPilotIdLine, request.Text);
        Assert.Equal(SetupWarningService.NoPilotIdTag, request.Tag);
        var events = await EventsAsync();
        Assert.Contains(events, e => e.GetProperty("kind").GetString() == "noSimbriefPilotId" && e.TryGetProperty("spoken", out var s) && s.GetBoolean());
    }

    [Fact]
    public void PilotIdSet_NoFlag_NoSpeech()
    {
        _dataRefs.Values[ProsimDataRefNames.EfbSimbriefId.Name] = "123456";
        _dataRefs.Values[ProsimDataRefNames.FmsOrigin.Name] = "EFRO";
        _dataRefs.Values[ProsimDataRefNames.FmsDestination.Name] = "EFHK";

        TickTwice();

        Assert.False(_store.Snapshot().Any);
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public async Task OfpLoadedWithNoDutyDay_FlagsAndOffersOnce_AndYesStartsTheDay_AsOn20261218()
    {
        _dataRefs.Values[ProsimDataRefNames.EfbSimbriefId.Name] = "123456";
        _ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "ESSA", FetchedAtUtc = T0 });

        TickTwice();
        _service.ProcessTick(T0.AddSeconds(90));

        Assert.True(_store.Snapshot().NoDutyDay);
        Assert.Equal(StartDutyPhrases.Prompt, _offer.Asking.Question!.Prompt);

        Assert.True(_offer.Accept("web"));

        Assert.Equal(1, _dayStarts);
        var events = await EventsAsync();
        Assert.Single(events, e => e.GetProperty("kind").GetString() == "noDutyDay" && e.TryGetProperty("offered", out var o) && o.GetBoolean());
        Assert.Contains(events, e => e.TryGetProperty("dayStarted", out var d) && d.GetBoolean() && e.GetProperty("source").GetString() == "web");
    }

    [Fact]
    public void ADeclinedOffer_StartsNoDay()
    {
        _dataRefs.Values[ProsimDataRefNames.EfbSimbriefId.Name] = "123456";
        _ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "ESSA", FetchedAtUtc = T0 });
        TickTwice();

        Assert.True(_offer.Decline("voice", "captain said 'not now'"));

        Assert.Equal(0, _dayStarts);
        Assert.True(_store.Snapshot().NoDutyDay);
    }

    [Fact]
    public void OptionOff_NoFlag_NoSpeech_NoOffer()
    {
        _options.WarnMissingSetup = false;
        _dataRefs.Values[ProsimDataRefNames.FmsOrigin.Name] = "EFRO";
        _dataRefs.Values[ProsimDataRefNames.FmsDestination.Name] = "EFHK";
        _ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "ESSA", FetchedAtUtc = T0 });

        TickTwice();

        Assert.False(_store.Snapshot().Any);
        Assert.Empty(_arbiter.Requests);
        Assert.Null(_offer.Asking.Question);
    }
}
