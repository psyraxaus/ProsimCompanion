using Microsoft.Extensions.DependencyInjection;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Commands.Handlers;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Commands;

/// <summary>
/// Single entry point for registering every command handler bundle — called once from the
/// composition root after the container is built. Adding a bundle means adding one line here,
/// so the composition root never grows per-feature command knowledge.
/// <para>
/// Seams are resolved with <c>GetService</c> (not <c>GetRequiredService</c>) on purpose:
/// every pillar is optional (degrade-not-fail), and a missing seam must not fail startup.
/// The bundles still register their commands so the API shape is identical regardless of which
/// pillars are running — an absent seam simply answers <see cref="CommandOutcome.Unavailable"/>.
/// </para>
/// </summary>
public static class CommandsBootstrap
{
    public static void RegisterAll(CommandRegistry registry, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);

        GsxCommandHandlers.Register(
            registry,
            services.GetService<IGsxDepartureControl>(),
            services.GetService<IGsxGateControl>(),
            services.GetService<IGsxSimbriefReloadControl>(),
            services.GetService<GsxServiceSkipControl>());
        GsxServiceCommandHandlers.Register(registry, services.GetService<IGsxServiceControl>());
        DeiceCommandHandlers.Register(registry, services.GetService<DeiceRequestStore>());
        ChecklistCommandHandlers.Register(registry, services.GetService<ChecklistService>());
        LoadsheetCommandHandlers.Register(
            registry,
            services.GetService<ILoadsheetControl>(),
            services.GetService<IFmsInitSync>());
        OfpCommandHandlers.Register(registry, services.GetService<ISimbriefImporter>());
        // The diversion workflow (issue #184): the Speech pillar implements the seam.
        FlightCommandHandlers.Register(registry, services.GetService<IDiversionControl>());
        EfbCommandHandlers.Register(registry, services.GetService<IEfbResetControl>());
        MinimaCommandHandlers.Register(registry, services.GetService<ArrivalMinimaStore>(), services.GetService<IArrivalRunwayElevation>());
        SpeechCommandHandlers.Register(
            registry,
            services.GetService<ISpeechControl>(),
            services.GetService<IVoiceListeningControl>(),
            services.GetService<IVoiceResetControl>());
        // vJoy input relay (2026-10-24): the Sim pillar implements the seam; the view rows come
        // from the inputRelay section.
        InputCommandHandlers.Register(
            registry,
            services.GetService<IInputRelay>(),
            services.GetService<Microsoft.Extensions.Options.IOptionsMonitor<Configuration.InputRelayOptions>>(),
            services.GetService<ViewPressProbe>());
        // Cockpit switches (2026-10-24): the ProSim pillar implements the seam.
        CockpitCommandHandlers.Register(registry, services.GetService<ICockpitSwitchControl>());
        // Scenario mode (issue #197, ADR-0018): the Speech pillar implements the one serialised
        // failure-write path; ids are catalogue ids, never failure names.
        ScenarioCommandHandlers.Register(registry, services.GetService<IScenarioControl>());
        // Discard an abandoned duty day (issue #239): the Speech pillar owns the day.
        DayCommandHandlers.Register(registry, services.GetService<Day.IDayControl>());
        // The FO's MCDU check (2026-11-15): the Speech pillar implements the seam.
        McduCommandHandlers.Register(registry, services.GetService<IBoxCheckControl>());
    }
}
