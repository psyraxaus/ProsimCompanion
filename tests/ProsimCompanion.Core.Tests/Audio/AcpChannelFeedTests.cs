using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Audio;
using ProsimCompanion.Audio.Acp;
using ProsimCompanion.Audio.Backends.VoiceMeeter;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Audio;

/// <summary>
/// The loudspeaker dial on the shared ACP feed (2026-10-05): no latch — the dial fully down is
/// its mute — its own power rule, and no observer dial. The ACP knob/latch path is covered
/// through the same fake so a regression in the shared plumbing shows here too.
/// </summary>
public sealed class AcpChannelFeedTests : IDisposable
{
    private const string CaptLoudspeaker = "system.analog.A_MIP_LOUDSPEAKER_CAPT";
    private const string AcEss = "system.gates.B_ELEC_BUS_POWER_AC_ESS";
    private const string AudioSwitching = "system.switches.S_AUDIO_SWITCHING";

    private readonly PushDataRefs _prosim = new();
    private readonly RecordingSink _sink = new();
    private readonly AcpChannelFeed _feed;

    private readonly FakeAudioOptions _options = new();

    public AcpChannelFeedTests()
    {
        _feed = new AcpChannelFeed(_prosim, _options, NullLogger<AcpChannelFeed>.Instance);
    }

    public void Dispose() => _feed.Dispose();

    [Fact]
    public void PowerGateOff_EmitsWhileThePanelIsUnpowered_AndReemitsWhenFlippedLive()
    {
        // No AC ESS pushed → the captain's panel is unpowered under the default gate.
        _feed.Bind([(AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);
        _prosim.Push(CaptLoudspeaker, 512);
        Assert.Empty(_sink.Volumes);
        Assert.False(_feed.IsPowered(AcpSide.Captain));

        // Owner option 2026-10-10: gate off → the value already held goes out at once …
        _options.Set(new AudioOptions { RequireAcpPower = false });
        Assert.Single(_sink.Volumes);
        Assert.Equal(0.5f, _sink.Volumes[^1].Normalized, precision: 3);
        Assert.True(_feed.IsPowered(AcpSide.Captain));

        // … and later knob moves follow with no power at all.
        _prosim.Push(CaptLoudspeaker, 1024);
        Assert.Equal(1f, _sink.Volumes[^1].Normalized, precision: 3);

        // Gate back on: unpowered again, so a move is held.
        _options.Set(new AudioOptions { RequireAcpPower = true });
        var before = _sink.Volumes.Count;
        _prosim.Push(CaptLoudspeaker, 256);
        Assert.Equal(before, _sink.Volumes.Count);
    }

    private sealed class FakeAudioOptions : Microsoft.Extensions.Options.IOptionsMonitor<AudioOptions>
    {
        private readonly List<Action<AudioOptions, string?>> _listeners = [];

        public AudioOptions CurrentValue { get; private set; } = new();

        public AudioOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<AudioOptions, string?> listener)
        {
            _listeners.Add(listener);
            return null;
        }

        public void Set(AudioOptions options)
        {
            CurrentValue = options;
            foreach (var listener in _listeners.ToArray())
            {
                listener(options, null);
            }
        }
    }

    [Fact]
    public void LoudspeakerDial_EmitsVolume_AndSubscribesNoLatch()
    {
        _prosim.Push(AcEss, true);
        _feed.Bind([(AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);

        _prosim.Push(CaptLoudspeaker, 512);

        Assert.Equal(0.5f, _sink.Volumes[^1].Normalized, precision: 3);
        Assert.DoesNotContain(_prosim.Subscribed, name => name.Contains("REC_LATCH", StringComparison.Ordinal));
    }

    [Fact]
    public void LoudspeakerDial_FullyDown_Mutes_AndUnmutesOnceRaised()
    {
        _prosim.Push(AcEss, true);
        _prosim.Push(CaptLoudspeaker, 600);
        _feed.Bind([(AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);
        Assert.Equal([false], _sink.Mutes.Select(m => m.Muted)); // seeded on bind

        _prosim.Push(CaptLoudspeaker, 0);
        _prosim.Push(CaptLoudspeaker, 4);   // pot noise inside the zero band — no second write
        _prosim.Push(CaptLoudspeaker, 300);
        _prosim.Push(CaptLoudspeaker, 1020); // the owner's dial tops out here

        Assert.Equal([false, true, false], _sink.Mutes.Select(m => m.Muted));
        Assert.All(_sink.Mutes, m => Assert.Equal(AudioChannel.Loudspeaker, m.Channel));
    }

    [Fact]
    public void LoudspeakerDial_NeverSeen_EmitsNothing()
    {
        _prosim.Push(AcEss, true);

        _feed.Bind([(AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);

        // A spurious zero at startup would mute the speakers before the dial was ever read.
        Assert.Empty(_sink.Volumes);
        Assert.Empty(_sink.Mutes);
    }

    [Fact]
    public void LoudspeakerDial_IgnoresTheAudioSwitchingSwap_ButNotABusLoss()
    {
        _prosim.Push(AcEss, true);
        _prosim.Push(AudioSwitching, 0); // CAPT 3: the captain's ACP is out of the loop
        _prosim.Push(CaptLoudspeaker, 512);
        _feed.Bind(
            [(AcpSide.Captain, AudioChannel.Loudspeaker), (AcpSide.Captain, AudioChannel.Vhf1)], _sink);
        _prosim.Push("system.analog.A_ASP_VHF_1_VOLUME", 512);

        Assert.Contains(_sink.Volumes, v => v.Channel == AudioChannel.Loudspeaker);
        Assert.DoesNotContain(_sink.Volumes, v => v.Channel == AudioChannel.Vhf1);

        _sink.Volumes.Clear();
        _prosim.Push(AcEss, false);
        _prosim.Push(CaptLoudspeaker, 900);

        Assert.Empty(_sink.Volumes); // unpowered: the target holds
    }

    [Fact]
    public void LoudspeakerDial_PowerRestore_ReEmitsVolumeAndMute()
    {
        _prosim.Push(CaptLoudspeaker, 0);
        _feed.Bind([(AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);
        Assert.Empty(_sink.Mutes);

        _prosim.Push(AcEss, true);

        Assert.Single(_sink.Volumes);
        Assert.Equal([true], _sink.Mutes.Select(m => m.Muted));
    }

    [Fact]
    public void ObserverLoudspeaker_IsSkipped_NotThrown()
    {
        _prosim.Push(AcEss, true);

        _feed.Bind(
            [(AcpSide.Observer, AudioChannel.Loudspeaker), (AcpSide.Captain, AudioChannel.Loudspeaker)], _sink);

        Assert.Single(_prosim.Subscribed, name => name.Contains("LOUDSPEAKER", StringComparison.Ordinal));
    }

    [Fact]
    public void AcpKnob_StillReadsItsRecLatch()
    {
        _prosim.Push(AcEss, true);
        _prosim.Push("system.analog.A_ASP_VHF_1_VOLUME", 1024);
        _feed.Bind([(AcpSide.Captain, AudioChannel.Vhf1)], _sink);

        _prosim.Push("system.switches.S_ASP_VHF_1_REC_LATCH", 0);
        _prosim.Push("system.analog.A_ASP_VHF_1_VOLUME", 0); // a knob at zero is NOT a mute

        Assert.Equal([true], _sink.Mutes.Select(m => m.Muted));
    }

    // ---- rc.21, DB: "can the pilot hear VHF1?" - read only, apart from the backend's bindings ----

    private const string CaptVhf1Volume = "system.analog.A_ASP_VHF_1_VOLUME";
    private const string CaptVhf1Latch = "system.switches.S_ASP_VHF_1_REC_LATCH";

    [Fact]
    public void Read_GivesKnobAndLatch_WithNoBinding_NoPower_AndNothingSentToTheSink()
    {
        // Nothing is bound and the panel has no power: the reading is what ProSim has.
        Assert.Equal(new AcpChannelReading(null, null), _feed.Read(AcpSide.Captain, AudioChannel.Vhf1));

        _prosim.Push(CaptVhf1Volume, 700);
        _prosim.Push(CaptVhf1Latch, 0);
        Assert.Equal(new AcpChannelReading(700, false), _feed.Read(AcpSide.Captain, AudioChannel.Vhf1));

        _prosim.Push(CaptVhf1Latch, 1);
        Assert.Equal(new AcpChannelReading(700, true), _feed.Read(AcpSide.Captain, AudioChannel.Vhf1));
        Assert.Empty(_sink.Volumes);
        Assert.Empty(_sink.Mutes);
    }

    [Fact]
    public void Read_SubscribesOneTime_AndUnbindKeepsIt()
    {
        _ = _feed.Read(AcpSide.Captain, AudioChannel.Vhf1);
        _ = _feed.Read(AcpSide.Captain, AudioChannel.Vhf1);
        _feed.Bind([(AcpSide.Captain, AudioChannel.Vhf1)], _sink);
        _feed.Unbind();

        // One watch subscription for each dataref stays after the backend let go of its own.
        Assert.Single(_prosim.Subscribed, name => name == CaptVhf1Volume);
        Assert.Single(_prosim.Subscribed, name => name == CaptVhf1Latch);

        _feed.Dispose();
        Assert.DoesNotContain(_prosim.Subscribed, name => name is CaptVhf1Volume or CaptVhf1Latch);
    }

    [Theory]
    [InlineData(AcpSide.Captain, 1, AcpSide.Captain)]
    [InlineData(AcpSide.Captain, 0, AcpSide.Observer)]      // CAPT 3
    [InlineData(AcpSide.Captain, 2, AcpSide.Captain)]
    [InlineData(AcpSide.FirstOfficer, 2, AcpSide.Observer)] // F/O 3
    [InlineData(AcpSide.FirstOfficer, 0, AcpSide.FirstOfficer)]
    public void PanelInUse_FollowsTheAudioSwitchingSelector(AcpSide seat, int selector, AcpSide expected)
    {
        _prosim.Push(AudioSwitching, selector);

        Assert.Equal(expected, _feed.PanelInUse(seat));
    }

    private AtcAudibilityService Audibility(string seat = "left", AudioStatusStore? status = null, Func<DateTimeOffset>? clock = null)
    {
        var tick = DateTimeOffset.UnixEpoch;
        return new AtcAudibilityService(
            _feed,
            new VoiceMeeterRemote(NullLogger<VoiceMeeterRemote>.Instance), // never logged in: it reads nothing
            status ?? new AudioStatusStore(),
            OptionsSupport.Monitor(new SpeechOptions { PilotSeat = seat }),
            clock ?? (() => tick = tick.AddSeconds(1)));                   // each read is a new one
    }

    private static AudioStatusStore VoiceMeeterStatus(AudioBackend backend, params VoiceMeeterBindingView[] bindings)
    {
        var store = new AudioStatusStore();
        store.Update(s => s with { Enabled = true, ActiveBackend = backend, VoiceMeeterBindings = bindings });
        return store;
    }

    [Fact]
    public void Audible_Acp_LatchOff_OrVolumeAtZero_IsNotAudible_AndNothingKnownIsAudible()
    {
        var audible = Audibility();

        // No value from ProSim yet: not known, so a line waits as before.
        Assert.Equal(new AtcAudibility(true, AtcAudibility.Unknown), audible.Read(AtcAudibleSource.Acp));

        _prosim.Push(CaptVhf1Latch, 1);
        _prosim.Push(CaptVhf1Volume, 600);
        Assert.Equal(new AtcAudibility(true, AtcAudibility.Heard), audible.Read(AtcAudibleSource.Acp));

        _prosim.Push(CaptVhf1Latch, 0);
        Assert.Equal(new AtcAudibility(false, AtcAudibility.AcpLatch), audible.Read(AtcAudibleSource.Acp));

        _prosim.Push(CaptVhf1Latch, 1);
        _prosim.Push(CaptVhf1Volume, 0);
        Assert.Equal(new AtcAudibility(false, AtcAudibility.AcpVolume), audible.Read(AtcAudibleSource.Acp));

        _prosim.Push(CaptVhf1Volume, 300);
        Assert.True(audible.Read(AtcAudibleSource.Acp).Audible);
    }

    [Fact]
    public void Audible_Acp_ReadsThePanelOfThePilotsSeat_AndAcp3WhenSwapped()
    {
        // The captain's VHF1 is off; the pilot flies from the right seat.
        _prosim.Push(CaptVhf1Latch, 0);
        _prosim.Push("system.switches.S_ASP2_VHF_1_REC_LATCH", 1);
        Assert.True(Audibility("right").Read(AtcAudibleSource.Acp).Audible);
        Assert.False(Audibility("left").Read(AtcAudibleSource.Acp).Audible);

        // CAPT 3: the captain's headset is on ACP3, where VHF1 is received.
        _prosim.Push(AudioSwitching, 0);
        _prosim.Push("system.switches.S_ASP3_VHF_1_REC_LATCH", 1);
        Assert.Equal(new AtcAudibility(true, AtcAudibility.Heard), Audibility("left").Read(AtcAudibleSource.Acp));
    }

    [Fact]
    public void Audible_VoiceMeeter_UsesTheMuteOfTheVhf1Mapping_OnlyWithThatBackend()
    {
        var muted = new VoiceMeeterBindingView(AcpSide.Captain, AudioChannel.Vhf1, 3, IsBus: false, GainDb: null, Muted: true);
        var other = new VoiceMeeterBindingView(AcpSide.Captain, AudioChannel.Vhf2, 4, IsBus: false, GainDb: null, Muted: true);

        Assert.Equal(
            new AtcAudibility(false, AtcAudibility.VoiceMeeterMute),
            Audibility(status: VoiceMeeterStatus(AudioBackend.VoiceMeeter, muted)).Read(AtcAudibleSource.VoiceMeeter));
        Assert.Equal(
            new AtcAudibility(true, AtcAudibility.Heard),
            Audibility(status: VoiceMeeterStatus(AudioBackend.VoiceMeeter, muted with { Muted = false })).Read(AtcAudibleSource.VoiceMeeter));

        // Another backend, a mapping that does not name VHF1, the other pilot's panel: no answer.
        Assert.Equal(AtcAudibility.Unknown, Audibility(status: VoiceMeeterStatus(AudioBackend.CoreAudio, muted)).Read(AtcAudibleSource.VoiceMeeter).Basis);
        Assert.Equal(AtcAudibility.Unknown, Audibility(status: VoiceMeeterStatus(AudioBackend.VoiceMeeter, other)).Read(AtcAudibleSource.VoiceMeeter).Basis);
        Assert.Equal(AtcAudibility.Unknown, Audibility("right", VoiceMeeterStatus(AudioBackend.VoiceMeeter, muted)).Read(AtcAudibleSource.VoiceMeeter).Basis);
    }

    [Fact]
    public void Audible_EachSourceAnswersOnlyForItself_AndBothTakesTheFirstThatSaysNo()
    {
        var status = VoiceMeeterStatus(
            AudioBackend.VoiceMeeter,
            new VoiceMeeterBindingView(AcpSide.Captain, AudioChannel.Vhf1, 3, IsBus: true, GainDb: null, Muted: true));
        _prosim.Push(CaptVhf1Latch, 1);
        _prosim.Push(CaptVhf1Volume, 600);

        Assert.True(Audibility(status: status).Read(AtcAudibleSource.Acp).Audible);
        Assert.False(Audibility(status: status).Read(AtcAudibleSource.VoiceMeeter).Audible);
        Assert.Equal(AtcAudibility.VoiceMeeterMute, Audibility(status: status).Read(AtcAudibleSource.Both).Basis);

        _prosim.Push(CaptVhf1Latch, 0);
        Assert.Equal(AtcAudibility.AcpLatch, Audibility(status: status).Read(AtcAudibleSource.Both).Basis);
        Assert.Equal(AtcAudibility.AcpLatch, Audibility().Read(AtcAudibleSource.Both).Basis);
    }

    [Fact]
    public void Audible_OneAnswerServesTheLooksOfAQuarterSecond()
    {
        var now = DateTimeOffset.UnixEpoch;
        var audible = Audibility(clock: () => now);
        _prosim.Push(CaptVhf1Latch, 1);
        Assert.True(audible.Read(AtcAudibleSource.Acp).Audible);

        _prosim.Push(CaptVhf1Latch, 0);
        now = now.AddMilliseconds(200);
        Assert.True(audible.Read(AtcAudibleSource.Acp).Audible);       // the answer of 200 ms ago
        Assert.False(audible.Read(AtcAudibleSource.Both).Audible);     // another question: read again

        now = now.AddMilliseconds(300);
        Assert.False(audible.Read(AtcAudibleSource.Acp).Audible);
    }

    private sealed class RecordingSink : IAcpVolumeSink
    {
        public List<(AcpSide Acp, AudioChannel Channel, float Normalized)> Volumes { get; } = [];

        public List<(AcpSide Acp, AudioChannel Channel, bool Muted)> Mutes { get; } = [];

        public void OnVolume(AcpSide acp, AudioChannel channel, float normalized) =>
            Volumes.Add((acp, channel, normalized));

        public void OnMute(AcpSide acp, AudioChannel channel, bool muted) =>
            Mutes.Add((acp, channel, muted));
    }

    /// <summary>Dataref fake that pushes: <see cref="Push"/> stores the value and raises
    /// ValueChanged on every live subscription of that name, like the SDK dispatcher.</summary>
    private sealed class PushDataRefs : IProsimDataRefs
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
        private readonly List<Sub> _subs = [];

        public IEnumerable<string> Subscribed => _subs.Where(s => !s.Disposed).Select(s => s.Name);

        public void Push(string name, object? value)
        {
            _values[name] = value;
            foreach (var sub in _subs.Where(s => !s.Disposed && s.Name == name).ToList())
            {
                sub.Raise();
            }
        }

        public IDataRefSubscription SubscribeDynamic(string name, DataRefTier tier)
        {
            var sub = new Sub(this, name);
            _subs.Add(sub);
            return sub;
        }

        public Task WriteAsync(string name, object? value, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The audio feed never writes to the aircraft.");

        public Task PressMomentaryAsync(string name, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The audio feed never writes to the aircraft.");

        private sealed class Sub(PushDataRefs owner, string name) : IDataRefSubscription
        {
            public string Name => name;

            public bool Disposed { get; private set; }

            public object? RawValue => owner._values.GetValueOrDefault(name);

            public bool IsStale => false;

            public DateTimeOffset? LastUpdatedUtc => null;

            public event EventHandler? ValueChanged;

            public void Raise() => ValueChanged?.Invoke(this, EventArgs.Empty);

            public T GetValue<T>(T fallback)
            {
                var raw = RawValue;
                return raw is null
                    ? fallback
                    : (T)Convert.ChangeType(raw, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
            }

            public void Dispose() => Disposed = true;
        }
    }
}
