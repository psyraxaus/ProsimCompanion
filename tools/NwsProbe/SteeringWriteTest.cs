using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.FlightSimulator.SimConnect;

/// <summary>
/// The write test of NOSEWHEEL MAX STEERING ANGLE (2026-12-22, rc.22): in which unit does MSFS
/// take a write of this SimVar? On the flight of 2026-12-22 the app wrote 3.14159 through a
/// radians definition and MSFS had 3.14159 degrees after it.
///
/// Run on the sim PC, aircraft at the stand:  NwsProbe.exe steering-write-test
///
/// It refuses unless the aircraft is on the ground, the parking brake is set, the ground speed
/// is 0 and no tug is on the aircraft. It writes 1.0 and 0.5 through four definitions (radians
/// and degrees; each one time as a definition that also reads - the way of the app up to
/// rc.21 - and one time as a write-only definition - the way of the app from rc.22), reads
/// each result back in radians and in degrees, and prints one table. At the end, also after an
/// exception or Ctrl+C, it writes 180 degrees and reads that back.
/// It writes this one SimVar and no other. It writes no rudder, tiller or steering axis.
///
/// Result on the rig (2026-12-22, MSFS 2024 SU 12.2): MSFS stores the number of a write as
/// DEGREES, whatever the unit of the definition. 1.0 through a radians definition gave
/// 1.000 deg; 1.0 through a degrees definition gave 0.017 deg (SimConnect made 0.01745 rad of
/// it). A read is right. So "180 degrees" and "pi radians" both gave 3.142 deg, and the four
/// restore ways of the first version failed. The restore now sends the number 180 through a
/// radians definition first.
///
/// NwsProbe.exe steering-restore   does the restore only (aircraft on the ground, no tug).
/// </summary>
internal static class SteeringWriteTest
{
    private const string Angle = "NOSEWHEEL MAX STEERING ANGLE";
    private const double NormalDeg = 180.0;

    // Read streams (definition id = request id).
    private const uint ReadRad = 3000;
    private const uint ReadDeg = 3001;
    private const uint OnGround = 3002;
    private const uint ParkingBrake = 3003;
    private const uint GroundSpeed = 3004;
    private const uint PushbackState = 3005;
    private const uint PushbackAttached = 3006;
    private const uint TowConnection = 3007;
    private const uint GsxFrozen = 3008;

    // Write-only definitions: one field, no data request.
    private const uint WriteOnlyRad = 3100;
    private const uint WriteOnlyDeg = 3101;

    private static readonly (uint Id, string Name, string Unit)[] Reads =
    [
        (ReadRad, Angle, "radians"),
        (ReadDeg, Angle, "degrees"),
        (OnGround, "SIM ON GROUND", "Bool"),
        (ParkingBrake, "BRAKE PARKING POSITION", "Bool"),
        (GroundSpeed, "GROUND VELOCITY", "Knots"),
        (PushbackState, "PUSHBACK STATE", "Enum"),
        (PushbackAttached, "PUSHBACK ATTACHED", "Bool"),
        (TowConnection, "TOW CONNECTION", "Bool"),
        (GsxFrozen, "L:FSDT_VAR_Frozen", "Number"),
    ];

    /// <summary>The four ways to write, in the order of the table.</summary>
    private static readonly (string Label, uint Definition, string Unit)[] Paths =
    [
        ("radians, read definition (app <= rc.21)", ReadRad, "radians"),
        ("degrees, read definition", ReadDeg, "degrees"),
        ("radians, write-only definition", WriteOnlyRad, "radians"),
        ("degrees, write-only def. (app rc.22)", WriteOnlyDeg, "degrees"),
    ];

    private static readonly double[] Numbers = [1.0, 0.5];

    /// <summary>The exit code: 0 good, 1 no MSFS, 2 refused, 3 Ctrl+C, 4 stopped, 5 the restore was not read back.</summary>
    public static int Run(Action<string> log, bool restoreOnly = false)
    {
        var code = RunCore(log, restoreOnly, out var restoreFailed);
        return restoreFailed && code == 0 ? 5 : code;
    }

    private static int RunCore(Action<string> log, bool restoreOnly, out bool restoreFailed)
    {
        restoreFailed = false;
        var values = new Dictionary<uint, double>();
        var stamps = new Dictionary<uint, long>();
        var simExceptions = 0;
        var simQuit = false;
        var cancelled = false;
        using var signal = new AutoResetEvent(false);

        SimConnect sim;
        try
        {
            sim = new SimConnect("NwsProbe steering write test", IntPtr.Zero, 0, signal, 0);
        }
        catch (COMException ex)
        {
            log($"MSFS is not running or SimConnect refused the connection: {ex.Message}");
            return 1;
        }

        // Ctrl+C does not end the program at once: the restore must run first.
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancelled = true;
        };
        Console.CancelKeyPress += onCancel;

        sim.OnRecvOpen += (_, open) => log($"connected to {open.szApplicationName} {open.dwApplicationVersionMajor}.{open.dwApplicationVersionMinor} build {open.dwApplicationBuildMajor}.{open.dwApplicationBuildMinor}");
        sim.OnRecvQuit += (_, _) => simQuit = true;
        sim.OnRecvException += (_, ex) =>
        {
            simExceptions++;
            log($"  SimConnect exception {(SIMCONNECT_EXCEPTION)ex.dwException} (send {ex.dwSendID}, index {ex.dwIndex})");
        };
        sim.OnRecvSimobjectData += (_, data) =>
        {
            values[data.dwRequestID] = ((Value)data.dwData[0]).Number;
            stamps[data.dwRequestID] = Environment.TickCount64;
        };

        // Waits and handles SimConnect messages for this long. Throws when the pilot pushed
        // Ctrl+C or MSFS quit (not in the restore: that one must go on).
        void Pump(int milliseconds, bool mustGoOn = false)
        {
            var until = Environment.TickCount64 + milliseconds;
            while (Environment.TickCount64 < until)
            {
                if (signal.WaitOne(20))
                {
                    sim.ReceiveMessage();
                }

                if (simQuit)
                {
                    throw new InvalidOperationException("MSFS quit");
                }

                if (cancelled && !mustGoOn)
                {
                    throw new OperationCanceledException("Ctrl+C");
                }
            }
        }

        // The two readings of the angle, both newer than the moment given.
        (double Rad, double Deg)? ReadBoth(long newerThan, int waitMs, bool mustGoOn = false)
        {
            var until = Environment.TickCount64 + waitMs;
            while (Environment.TickCount64 < until)
            {
                Pump(40, mustGoOn);
                if (stamps.TryGetValue(ReadRad, out var radAt) && radAt > newerThan
                    && stamps.TryGetValue(ReadDeg, out var degAt) && degAt > newerThan)
                {
                    return (values[ReadRad], values[ReadDeg]);
                }
            }

            return null;
        }

        void Write(uint definition, double number)
            => sim.SetDataOnSimObject(
                (Id)definition, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_DATA_SET_FLAG.DEFAULT, new Value { Number = number });

        // Null = the aircraft is at the stand and nothing holds it; else why not. The restore
        // alone does not need the parking brake and the stop: it gives the steering back.
        string? WhyNotSafe(bool stand = true)
        {
            foreach (var read in Reads)
            {
                if (!values.ContainsKey(read.Id))
                {
                    return $"MSFS did not send {read.Name}";
                }
            }

            return values[OnGround] < 0.5 ? "the aircraft is not on the ground"
                : stand && values[ParkingBrake] < 0.5 ? "the parking brake is not set"
                : stand && Math.Abs(values[GroundSpeed]) > 0.1 ? $"the ground speed is {F(values[GroundSpeed], "0.0")} kt, not 0"
                : values[PushbackAttached] > 0.5 ? "a tug is attached (PUSHBACK ATTACHED)"
                : Math.Abs(values[PushbackState] - 3) > 0.5 ? $"a pushback is active (PUSHBACK STATE {F(values[PushbackState], "0")}, 3 = none)"
                : values[TowConnection] > 0.5 ? "a tow is connected (TOW CONNECTION)"
                : values[GsxFrozen] > 0.5 ? "GSX holds the aircraft (L:FSDT_VAR_Frozen = 1)"
                : null;
        }

        var wrote = false;
        var rows = new List<string>();
        try
        {
            foreach (var read in Reads)
            {
                sim.AddToDataDefinition((Id)read.Id, read.Name, read.Unit, SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
                sim.RegisterDataDefineStruct<Value>((Id)read.Id);
                sim.RequestDataOnSimObject(
                    (Id)read.Id, (Id)read.Id, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.SIM_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
            }

            sim.AddToDataDefinition((Id)WriteOnlyRad, Angle, "radians", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sim.RegisterDataDefineStruct<Value>((Id)WriteOnlyRad);
            sim.AddToDataDefinition((Id)WriteOnlyDeg, Angle, "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sim.RegisterDataDefineStruct<Value>((Id)WriteOnlyDeg);

            log(restoreOnly
                ? "Steering restore. It writes 180 degrees to NOSEWHEEL MAX STEERING ANGLE and reads it back. It writes nothing else."
                : "Steering write test. It writes NOSEWHEEL MAX STEERING ANGLE only. Ctrl+C stops it; 180 degrees goes back at the end in each case.");
            Pump(2500);

            if (WhyNotSafe(stand: !restoreOnly) is { } refused)
            {
                log($"REFUSED, nothing was written: {refused}.");
                log(restoreOnly
                    ? "Needed: on the ground, no tug, no GSX pushback."
                    : "Needed: on the ground, parking brake set, ground speed 0, no tug, no GSX pushback.");
                return 2;
            }

            var startRad = values[ReadRad];
            var startDeg = values[ReadDeg];
            log($"At the start MSFS has {F(startRad, "0.00000")} rad = {F(startDeg, "0.000")} deg.");
            if (restoreOnly)
            {
                wrote = true; // the restore of the finally block is the whole job
                return 0;
            }

            if (Math.Abs(startDeg - NormalDeg) > 0.1)
            {
                log($"NOTE: that is not {F(NormalDeg, "0")} deg. The test goes on, and {F(NormalDeg, "0")} deg is written at the end.");
            }

            var step = 0;
            foreach (var path in Paths)
            {
                foreach (var number in Numbers)
                {
                    step++;
                    if (WhyNotSafe() is { } stopped)
                    {
                        throw new InvalidOperationException($"stopped before write {step}: {stopped}");
                    }

                    var before = (Rad: values[ReadRad], Deg: values[ReadDeg]);
                    var exceptionsBefore = simExceptions;
                    Pump(60);
                    var at = Environment.TickCount64;
                    wrote = true;
                    Write(path.Definition, number);
                    Pump(700); // MSFS takes the write and sends new frames
                    var after = ReadBoth(at + 500, 1500);
                    var verdict = after is null ? "NO DATA"
                        : Verdict(number, before.Rad, after.Value.Rad, after.Value.Deg);
                    if (simExceptions > exceptionsBefore)
                    {
                        verdict += " (SimConnect exception)";
                    }

                    rows.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{step,2}  {F(number, "0.0"),4}  {path.Label,-40} {F(before.Rad, "0.00000"),9} {F(before.Deg, "0.000"),8}  {(after is null ? "-" : F(after.Value.Rad, "0.00000")),9} {(after is null ? "-" : F(after.Value.Deg, "0.000")),8}  {verdict}"));
                    log($"  write {step}/8 done: {verdict}");
                }
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            log("Stopped by Ctrl+C.");
            return 3;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            log($"The test stopped: {ex.Message}");
            return 4;
        }
        finally
        {
            // The restore: always when a write went out, each way with its read-back. First
            // the way that works on the rig and that the app uses from EA2: the number 180
            // through a radians definition (MSFS stores the raw number as degrees). The four
            // ways after these are for an MSFS that obeys the unit; on the rig they give
            // 3.142 deg.
            var restored = !wrote;
            var how = "nothing was written";
            if (wrote && !simQuit)
            {
                (string Label, uint Definition, double Number)[] ways =
                [
                    ("the number 180, radians read definition (app EA2)", ReadRad, NormalDeg),
                    ("the number 180, radians write-only definition", WriteOnlyRad, NormalDeg),
                    ("180 degrees, write-only definition", WriteOnlyDeg, NormalDeg),
                    ("180 degrees, read definition", ReadDeg, NormalDeg),
                    ("pi radians, write-only definition", WriteOnlyRad, Math.PI),
                    ("pi radians, read definition", ReadRad, Math.PI),
                ];
                foreach (var way in ways)
                {
                    try
                    {
                        var at = Environment.TickCount64;
                        Write(way.Definition, way.Number);
                        Pump(700, mustGoOn: true);
                        var back = ReadBoth(at + 500, 1500, mustGoOn: true);
                        how = back is null
                            ? $"{way.Label}: no read-back"
                            : $"{way.Label}: read back {F(back.Value.Rad, "0.00000")} rad = {F(back.Value.Deg, "0.000")} deg";
                        if (back is { } value && Math.Abs(value.Deg - NormalDeg) <= 0.06 && Math.Abs(value.Rad - Math.PI) <= 0.001)
                        {
                            restored = true;
                            break;
                        }

                        log($"  restore not good yet ({how}); the next way is tried");
                    }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException)
                    {
                        how = $"{way.Label}: {ex.Message}";
                        if (simQuit)
                        {
                            break;
                        }
                    }
                }
            }

            log("");
            if (!restoreOnly)
            {
                log("RESULT  NOSEWHEEL MAX STEERING ANGLE write test");
                log(" #   num  written as                                before rad      deg   after rad      deg  MSFS took the number as");
                foreach (var row in rows)
                {
                    log(row);
                }

                if (rows.Count < Paths.Length * Numbers.Length)
                {
                    log($"(only {rows.Count} of {Paths.Length * Numbers.Length} writes were done)");
                }
            }

            restoreFailed = wrote && !restored;

            log(restored
                ? $"RESTORE OK   {how}"
                : $"RESTORE NOT CONFIRMED   {how}");
            if (!restored)
            {
                log("!!! The MSFS nose-wheel angle limit can be wrong now. Steering on the ground can be weak.");
                log("!!! Load the flight again in MSFS (or restart the flight) before you taxi.");
            }

            Console.CancelKeyPress -= onCancel;
            try
            {
                sim.Dispose();
            }
            catch (COMException)
            {
                // MSFS has gone
            }

            log(restoreOnly ? "Steering restore ended." : "Steering write test ended.");
        }
    }

    /// <summary>What MSFS made of the number, from the radians read-back.</summary>
    private static string Verdict(double number, double beforeRad, double afterRad, double afterDeg)
    {
        var unitsAgree = Math.Abs(afterRad * 180.0 / Math.PI - afterDeg) <= 0.06;
        var verdict = Math.Abs(afterRad - number) <= 0.001 ? "RADIANS"
            : Math.Abs(afterRad - number * Math.PI / 180.0) <= 0.0005 ? "DEGREES"
            : Math.Abs(afterRad - beforeRad) <= 0.0001 ? "NO CHANGE"
            : "OTHER";
        return unitsAgree ? verdict : verdict + " (the two read units do not agree)";
    }

    private static string F(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}
