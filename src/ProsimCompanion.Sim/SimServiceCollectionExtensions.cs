using Microsoft.Extensions.DependencyInjection;
using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Sim;

public static class SimServiceCollectionExtensions
{
    /// <summary>
    /// Registers MSFS connectivity: the SimVar read model (<see cref="ISimVars"/>) and the
    /// SimConnect session lifecycle. LVAR transport is a Phase 2 work item
    /// (docs/integrations/gsx.md §5).
    /// </summary>
    public static IServiceCollection AddSimServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<SimVarService>();
        services.AddSingleton<ISimVars>(provider => provider.GetRequiredService<SimVarService>());
        // Diagnostics SIM page (ADR-0016): the SimConnect source box and simvar bus figures.
        services.AddSingleton<Core.Diagnostics.Ecam.IDiagnosticsCollector, Diagnostics.SimConnectDiagnosticsCollector>();
        services.AddSingleton<SimSessionSignals>();
        // Airport parkings from the simulator's facility data (Option B, 2026-10-04): the
        // scenery tier of Core's parking catalogue — identity, position, radius, jetway for
        // every stand, default (streamed) airports included. SimConnectService feeds it.
        services.AddSingleton<Facilities.AirportFacilityService>();
        services.AddSingleton<Core.Airports.Parking.IAirportParkingSource>(
            provider => provider.GetRequiredService<Facilities.AirportFacilityService>());
        // The taxi network of an airport from the same facility data (2026-12-13): runways,
        // taxi points, paths and names for Core's taxi catalogue. Nothing is requested until a
        // feature that needs the network is switched on.
        services.AddSingleton<Facilities.TaxiFacilityService>();
        services.AddSingleton<Core.Airports.Taxi.ITaxiNetworkSource>(
            provider => provider.GetRequiredService<Facilities.TaxiFacilityService>());
        services.AddHostedService<SimConnectService>();
        // Display & FOV page (2026-10-28): the best-effort camera nudge after a cameras.cfg
        // rewrite. Lazy — subscribes its two camera SimVars on the first Apply, never at startup.
        services.AddSingleton<Core.Display.IFovSimNudge, FovSimNudge>();
        // Session detection (camera state + Sim/Pause_EX1 events): publishes SimSessionStore,
        // the gate that keeps GSX ground prep from firing while MSFS is on the main menu.
        services.AddHostedService<SimSessionService>();
        // vJoy input relay (2026-10-24): lazy — loads vJoyInterface.dll on the first press or
        // the Setup page's Check, never at startup.
        services.AddSingleton<Input.VJoyInputRelay>();
        services.AddSingleton<Core.State.IInputRelay>(provider => provider.GetRequiredService<Input.VJoyInputRelay>());

        return services;
    }
}
