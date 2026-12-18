using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Day;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Localization;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>The set-up warnings banner on Flight Status and the GSX Status board (2026-12-19).</summary>
public sealed class SetupWarningsBannerRenderTests
{
    private static async Task<string> RenderAsync(SetupWarningsSnapshot warnings, bool withDayControl = true)
    {
        var store = new SetupWarningStore();
        store.Update(_ => warnings);
        var services = new ServiceCollection();
        services.AddSingleton(store);
        if (withDayControl)
        {
            services.AddSingleton(Mock.Of<IDayControl>());
        }

        services.AddTestLocalizer();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<SetupWarningsBanner>(ParameterView.Empty);
            return System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
        });
    }

    [Fact]
    public async Task NoWarning_RendersNothing()
        => Assert.DoesNotContain("warn-banner", await RenderAsync(SetupWarningsSnapshot.None), StringComparison.Ordinal);

    [Fact]
    public async Task NoPilotId_ShowsTheWarning_WithNoDutyDayButton()
    {
        var html = await RenderAsync(new SetupWarningsSnapshot(NoSimbriefPilotId: true, NoDutyDay: false));

        Assert.Contains("No SimBrief pilot ID in ProSim.", html, StringComparison.Ordinal);
        Assert.Contains("Set the ID in the ProSim EFB.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Start duty day", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoDutyDay_ShowsTheWarning_AndTheStartButton()
    {
        var html = await RenderAsync(new SetupWarningsSnapshot(NoSimbriefPilotId: false, NoDutyDay: true));

        Assert.Contains("No duty day is open.", html, StringComparison.Ordinal);
        Assert.Contains("Start duty day", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SimBrief", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoDutyDay_WithNoDayFeature_ShowsNoButton()
        => Assert.DoesNotContain(
            "Start duty day",
            await RenderAsync(new SetupWarningsSnapshot(false, true), withDayControl: false),
            StringComparison.Ordinal);
}
