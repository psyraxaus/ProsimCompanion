using ProsimCompanion.Gsx.Protocol;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>GSX manual audit 2026-12-08, finding GSX-A16: <c>unknown_verb</c> / <c>bad_args</c>
/// on a verb this client sends is reported once per verb per GSX session.</summary>
public sealed class GsxProtocolRefusalLatchTests
{
    private readonly GsxProtocolRefusalLatch _latch = new();

    [Theory]
    [InlineData("unknown_verb", true)]
    [InlineData("bad_args", true)]
    [InlineData("not_found", false)]
    [InlineData("disabled", false)]
    [InlineData("gsx_not_running", false)]
    [InlineData("not_available", false)]
    [InlineData("timeout", false)]
    [InlineData("ok", false)]
    [InlineData(null, false)]
    public void OnlyUnknownVerbAndBadArgs_AreProtocolRefusals(string? code, bool expected)
    {
        Assert.Equal(expected, GsxProtocolRefusalLatch.IsProtocolRefusal(code));
        Assert.Equal(expected, _latch.ShouldWarn("menu.pick", code));
    }

    [Fact]
    public void WarnsOncePerVerbAndCode_UntilANewSession()
    {
        Assert.True(_latch.ShouldWarn("command.run", "unknown_verb"));
        Assert.False(_latch.ShouldWarn("command.run", "unknown_verb"));

        Assert.True(_latch.ShouldWarn("command.run", "bad_args"));   // another code
        Assert.True(_latch.ShouldWarn("menu.search", "unknown_verb")); // another verb
        Assert.False(_latch.ShouldWarn("menu.search", "unknown_verb"));

        _latch.Reset(); // a new hello

        Assert.True(_latch.ShouldWarn("command.run", "unknown_verb"));
    }
}
