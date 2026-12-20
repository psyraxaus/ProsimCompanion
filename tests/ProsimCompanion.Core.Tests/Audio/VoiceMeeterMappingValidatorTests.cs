using ProsimCompanion.Audio.Backends.VoiceMeeter;
using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Audio;

public sealed class VoiceMeeterMappingValidatorTests
{
    private static (AcpSide, IReadOnlyList<VoiceMeeterTargetMapping>) Set(
        AcpSide acp, params VoiceMeeterTargetMapping[] mappings) => (acp, mappings);

    [Fact]
    public void EmptyAndSingleMappings_AreValid()
    {
        Assert.Null(VoiceMeeterMappingValidator.Validate([]));
        Assert.Null(VoiceMeeterMappingValidator.Validate(
        [
            Set(AcpSide.Captain, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 0, isBus: false)),
        ]));
    }

    [Fact]
    public void DuplicateChannelWithinOneAcp_IsRejected()
    {
        var reason = VoiceMeeterMappingValidator.Validate(
        [
            Set(AcpSide.Captain,
                new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 0, isBus: false),
                new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 1, isBus: false)),
        ]);

        Assert.NotNull(reason);
        Assert.Contains("Vhf1", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SameTargetDrivenByTwoAcps_IsRejected()
    {
        var reason = VoiceMeeterMappingValidator.Validate(
        [
            Set(AcpSide.Captain, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 2, isBus: false)),
            Set(AcpSide.FirstOfficer, new VoiceMeeterTargetMapping(AudioChannel.Intercom, 2, isBus: false)),
        ]);

        Assert.NotNull(reason);
        Assert.Contains("Strip 3", reason, StringComparison.Ordinal); // UI-facing 1-based index
    }

    [Fact]
    public void SameIndexAsStripAndBus_AreDifferentTargets()
    {
        Assert.Null(VoiceMeeterMappingValidator.Validate(
        [
            Set(AcpSide.Captain, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 0, isBus: false)),
            Set(AcpSide.FirstOfficer, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 0, isBus: true)),
        ]));
    }

    [Fact]
    public void SameChannelOnDifferentAcpsWithDifferentTargets_IsLegal()
    {
        Assert.Null(VoiceMeeterMappingValidator.Validate(
        [
            Set(AcpSide.Captain, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 0, isBus: false)),
            Set(AcpSide.FirstOfficer, new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 4, isBus: false)),
        ]));
    }
}

/// <summary>rc.21, DM: the Audio page writes the tidy ACP names ("captain") to settings.json
/// only together with an edit of a mapping, so a name that a person typed ("Captain") and a
/// name that is no ACP ("bogus") can stay in the file. The runtime reads them as the page
/// does: no regard to the case, and a name that is no ACP is ignored (the service writes one
/// warning for each bind).</summary>
public sealed class VoiceMeeterMappingNamesRc21Tests
{
    private static AudioOptions HandEdited() => new()
    {
        VoiceMeeterMappings =
        {
            ["Captain"] = [new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 2, isBus: false)],
            ["FIRSTOFFICER"] = [new VoiceMeeterTargetMapping(AudioChannel.Vhf2, 3, isBus: false)],
            ["bogus"] = [new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 7, isBus: true)],
        },
    };

    [Theory]
    [InlineData("captain")]
    [InlineData("Captain")]
    [InlineData("CAPTAIN")]
    public void TheRuntime_ReadsAnAcpName_WithNoRegardToItsCase(string name)
    {
        var options = new AudioOptions { VoiceMeeterMappings = { [name] = [new VoiceMeeterTargetMapping(AudioChannel.Vhf1, 2, isBus: false)] } };

        var mapping = Assert.Single(VoiceMeeterMappingValidator.MappingsFor(options, AcpSide.Captain));

        Assert.Equal(2, mapping.StripIndex);
        Assert.Empty(VoiceMeeterMappingValidator.MappingsFor(options, AcpSide.FirstOfficer));
        Assert.Empty(VoiceMeeterMappingValidator.UnknownNames(options));
    }

    [Fact]
    public void AHandEditedFile_BindsTheSameMappings_AsTheTidyNamesOfThePage()
    {
        var typed = HandEdited();
        var tidy = HandEdited();
        ProsimCompanion.Web.Settings.AudioPageRules.NormalizeVoiceMeeterAcpNames(tidy);

        foreach (var acp in Enum.GetValues<AcpSide>())
        {
            Assert.Equal(
                VoiceMeeterMappingValidator.MappingsFor(tidy, acp).Select(m => (m.Channel, m.StripIndex, m.IsBus)),
                VoiceMeeterMappingValidator.MappingsFor(typed, acp).Select(m => (m.Channel, m.StripIndex, m.IsBus)));
        }

        Assert.Equal(3, Assert.Single(VoiceMeeterMappingValidator.MappingsFor(typed, AcpSide.FirstOfficer)).StripIndex);
    }

    [Fact]
    public void ANameThatIsNoAcp_IsIgnored_AndIsNamedForTheLogLine()
    {
        var options = HandEdited();

        Assert.Equal(["bogus"], VoiceMeeterMappingValidator.UnknownNames(options));
        // Its bus 7 is in no set that the binder gets.
        Assert.DoesNotContain(
            Enum.GetValues<AcpSide>().SelectMany(acp => VoiceMeeterMappingValidator.MappingsFor(options, acp)),
            mapping => mapping.StripIndex == 7);
    }

    [Fact]
    public void NoMappings_GiveAnEmptyList_AndNoUnknownName()
    {
        var options = new AudioOptions();

        Assert.Empty(VoiceMeeterMappingValidator.MappingsFor(options, AcpSide.Observer));
        Assert.Empty(VoiceMeeterMappingValidator.UnknownNames(options));
    }
}
