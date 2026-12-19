using ProsimCompanion.Core.Configuration;
using Xunit;

namespace ProsimCompanion.Core.Tests.Configuration;

/// <summary>#178: the agent list. The single agent of older files is moved into it by
/// settings version 5 (<see cref="RetiredFieldsMigrationTests"/>).</summary>
public sealed class MixerOptionsTests
{
    [Fact]
    public void FindAgent_EmptyName_IsTheFirstAgent_SoPre178RowsKeepWorking()
    {
        var options = new MixerOptions { Agents = [new MixerAgentOptions { Name = "PC1" }, new MixerAgentOptions { Name = "PC2" }] };

        Assert.Same(options.Agents[0], options.FindAgent(""));
        Assert.Same(options.Agents[0], options.FindAgent(null));
        Assert.Same(options.Agents[0], options.FindAgent("  "));
    }

    [Fact]
    public void FindAgent_MatchesTrimmedAndCaseInsensitively_AndReturnsNullForAStranger()
    {
        var options = new MixerOptions { Agents = [new MixerAgentOptions { Name = "PC1" }, new MixerAgentOptions { Name = "PC2" }] };

        Assert.Same(options.Agents[1], options.FindAgent(" pc2 "));
        Assert.Null(options.FindAgent("PC3"));
    }

    [Fact]
    public void FindAgent_NoAgent_IsNull()
    {
        Assert.Null(new MixerOptions().FindAgent(""));
        Assert.Null(new MixerOptions().FindAgent("PC1"));
    }

    [Fact]
    public void Mapping_DefaultsToTheFirstAgent()
    {
        Assert.Equal("", new MixerMapping().Agent);
    }
}
