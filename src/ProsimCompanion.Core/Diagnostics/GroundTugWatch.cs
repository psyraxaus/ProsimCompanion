using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Flight;

namespace ProsimCompanion.Core.Diagnostics;

/// <summary>
/// "Is a GSX tug on the aircraft?" for the steering writes of the app (rc.21, DD and DE): no
/// write of theirs is issued while a pushback or a tow is active. Three readings, one that
/// says "yes" is enough: ProSim's <c>groundservice.pushback</c> (not idle: ProSim has the
/// nose wheel steering disconnected), GSX's <c>L:FSDT_VAR_Frozen</c> (the aircraft is held by
/// the tug) and <c>L:FSDT_GSX_BYPASS_PIN</c> (the pin is in). Read only. A reading that is
/// not there says nothing; with none at all the answer is "no" and the callers' own
/// disconnect rules apply.
/// </summary>
public sealed class GroundTugWatch : IDisposable
{
    // The same L:vars as GsxLvarNames.Frozen and GsxLvarNames.BypassPin. Core does not reference
    // the Gsx project; these two are read here and never written.
    private static readonly SimVarRef<double> Frozen = new("L:FSDT_VAR_Frozen", "number", DataRefTier.Normal, 0.0);
    private static readonly SimVarRef<double> BypassPin = new("L:FSDT_GSX_BYPASS_PIN", "number", DataRefTier.Normal, 0.0);

    private readonly ISimVars? _simVars;
    private readonly IFlightDataSource? _flightData;
    private readonly object _gate = new();
    private IDataRefSubscription<double>? _frozen;
    private IDataRefSubscription<double>? _pin;
    private bool _failed;

    public GroundTugWatch(ISimVars? simVars = null, IFlightDataSource? flightData = null)
    {
        _simVars = simVars;
        _flightData = flightData;
    }

    /// <summary>True while a pushback or a tow is active, as far as the app can read.</summary>
    public bool Active
    {
        get
        {
            var data = _flightData?.Sample();
            if (data is { IsValid: true, PushbackActive: true })
            {
                return true;
            }

            Subscribe();
            return Reads(_frozen) || Reads(_pin);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _frozen?.Dispose();
            _pin?.Dispose();
            _frozen = null;
            _pin = null;
        }
    }

    private static bool Reads(IDataRefSubscription<double>? subscription)
        => subscription is { IsStale: false, RawValue: not null } && subscription.Value >= 0.5;

    private void Subscribe()
    {
        lock (_gate)
        {
            if (_simVars is null || _frozen is not null || _failed)
            {
                return;
            }

            try
            {
                _frozen = _simVars.Subscribe(Frozen);
                _pin = _simVars.Subscribe(BypassPin);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
            {
                _failed = true;
            }
        }
    }
}
