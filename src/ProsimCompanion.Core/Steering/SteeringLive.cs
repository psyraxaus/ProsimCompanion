using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Core.Steering;

/// <summary>The steering values at one moment. Null = not known (no link, no value yet).</summary>
/// <param name="Tiller">ProSim's tiller input, all sources together.</param>
/// <param name="Pedals">ProSim's rudder pedal input, all sources together.</param>
/// <param name="PedalDisconnect">The captain's pedal disconnect button is pushed.</param>
/// <param name="ProsimNosewheelDeg">The nose-wheel angle ProSim has, degrees.</param>
/// <param name="MsfsRudderPosition">MSFS RUDDER POSITION, -1 to +1.</param>
/// <param name="MsfsGearAngleDeg">MSFS GEAR CENTER STEER ANGLE, degrees.</param>
public sealed record SteeringLiveReading(
    double? Tiller,
    double? Pedals,
    bool? PedalDisconnect,
    double? ProsimNosewheelDeg,
    double? MsfsRudderPosition,
    double? MsfsGearAngleDeg,
    double? GroundSpeedKt);

/// <summary>One open look at the steering values. Dispose it to let the subscriptions go.</summary>
public interface ISteeringLiveView : IDisposable
{
    SteeringLiveReading Read();
}

/// <summary>The steering values for the live tile of the Steering page (rc.21, DF). Read only.</summary>
public interface ISteeringLiveFeed
{
    /// <summary>Subscribes for as long as the view lives (a page that is open).</summary>
    ISteeringLiveView Open();
}

/// <summary>
/// Reads seven values of ProSim and MSFS for the Steering page. It holds subscriptions only
/// while a page is open and it has no write: the class takes the two read interfaces and
/// calls Subscribe only.
/// </summary>
public sealed class SteeringLiveFeed : ISteeringLiveFeed
{
    private readonly IProsimDataRefs? _dataRefs;
    private readonly ISimVars? _simVars;

    public SteeringLiveFeed(IProsimDataRefs? dataRefs = null, ISimVars? simVars = null)
    {
        _dataRefs = dataRefs;
        _simVars = simVars;
    }

    public ISteeringLiveView Open() => new View(_dataRefs, _simVars);

    private sealed class View : ISteeringLiveView
    {
        private readonly IDataRefSubscription<double>? _tiller;
        private readonly IDataRefSubscription<double>? _pedals;
        private readonly IDataRefSubscription<int>? _disconnect;
        private readonly IDataRefSubscription<double>? _nosewheel;
        private readonly IDataRefSubscription<double>? _rudder;
        private readonly IDataRefSubscription<double>? _gear;
        private readonly IDataRefSubscription<double>? _speed;

        public View(IProsimDataRefs? dataRefs, ISimVars? simVars)
        {
            if (dataRefs is not null)
            {
                _tiller = dataRefs.Subscribe(ProsimDataRefNames.FcInputTillerTotal);
                _pedals = dataRefs.Subscribe(ProsimDataRefNames.FcInputRudderTotal);
                _disconnect = dataRefs.Subscribe(ProsimDataRefNames.FcCaptTillerPedalDisconnect);
                _nosewheel = dataRefs.Subscribe(ProsimDataRefNames.FcNosewheel);
            }

            if (simVars is not null)
            {
                _rudder = simVars.Subscribe(ProsimDataRefNames.SimVars.RudderPosition);
                _gear = simVars.Subscribe(ProsimDataRefNames.SimVars.GearCenterSteerAngle);
                _speed = simVars.Subscribe(ProsimDataRefNames.SimVars.GroundVelocity);
            }
        }

        public SteeringLiveReading Read() => new(
            Known(_tiller),
            Known(_pedals),
            _disconnect is { IsStale: false, RawValue: not null } ? _disconnect.Value != 0 : null,
            Known(_nosewheel),
            Known(_rudder),
            Known(_gear),
            Known(_speed));

        public void Dispose()
        {
            _tiller?.Dispose();
            _pedals?.Dispose();
            _disconnect?.Dispose();
            _nosewheel?.Dispose();
            _rudder?.Dispose();
            _gear?.Dispose();
            _speed?.Dispose();
        }

        private static double? Known(IDataRefSubscription<double>? subscription)
            => subscription is { IsStale: false, RawValue: not null } && double.IsFinite(subscription.Value) ? subscription.Value : null;
    }
}
