using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.FlightSimulator.SimConnect;
using ProsimCompanion.GsxProbe;

// GSX probe (2026-12-08) — see the csproj comment. READ-ONLY: over the Remote API it sends
// "subscribe" and (with --state-get) "state.get", nothing else; over SimConnect it only asks
// for LVAR values — this file defines no data to set and maps no event. Everything is written
// to the console, to gsxprobe.log and, at the end, to gsxprobe.json beside the exe, so both
// files can be copied from the sim PC afterwards.

var seconds = 60;
var stateGet = false;
int? portOverride = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s is >= 5 and <= 3600:
            seconds = s;
            i++;
            break;
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535:
            portOverride = p;
            i++;
            break;
        case "--state-get":
            stateGet = true;
            break;
        default:
            Console.WriteLine("GsxProbe [--seconds N] [--state-get] [--port N]");
            Console.WriteLine("  Read-only capture of GSX: the Remote API state as shapes, and GSX's LVARs.");
            Console.WriteLine("  --seconds N   how long to listen for patches (5-3600, default 60)");
            Console.WriteLine("  --state-get   ask GSX for one more full snapshot at the end and compare it");
            Console.WriteLine("  --port N      use this port instead of the one in GSX's settings file");
            return args[i] is "--help" or "-h" or "/?" ? 0 : 2;
    }
}

var logPath = Path.Combine(AppContext.BaseDirectory, "gsxprobe.log");
var jsonPath = Path.Combine(AppContext.BaseDirectory, "gsxprobe.json");
var logGate = new object();
void Log(string text)
{
    var line = $"{DateTime.Now:HH:mm:ss.fff} {text}";
    lock (logGate)
    {
        Console.WriteLine(line);
        try
        {
            File.AppendAllText(logPath, line + Environment.NewLine);
        }
        catch (IOException)
        {
            // the console still has it
        }
    }
}

var started = DateTimeOffset.UtcNow;
var port = portOverride ?? GsxProbeWire.LocatePort();
Log($"GsxProbe started — read-only. Sends only: {string.Join(", ", GsxProbeWire.AllowedSends)}. Listening {seconds} s on port {port}{(stateGet ? ", then one state.get" : "")}.");

// ---- LVARs over SimConnect: asked once a second, first value / every change / last value kept.
// GSX's LVARs (unit Number) and, after them, the aircraft's own position (issue #44: is the
// aircraft where GSX's gate is?). One list, one read-only loop.
(string Name, string Unit)[] lvars =
[
    .. GsxProbeLvars.All.Select(l => (l.Name, "Number")),
    .. GsxProbeLvars.Aircraft,
];
var lvarCount = GsxProbeLvars.All.Count;
var first = new double?[lvars.Length];
var last = new double?[lvars.Length];
var changes = new JsonArray();
using var signal = new AutoResetEvent(false);
SimConnect? sim = null;
var simQuit = false;
try
{
    sim = new SimConnect("GsxProbe", IntPtr.Zero, 0, signal, 0);
    sim.OnRecvOpen += (_, open) => Log($"SimConnect: connected to {open.szApplicationName} {open.dwApplicationVersionMajor}.{open.dwApplicationVersionMinor}");
    sim.OnRecvQuit += (_, _) =>
    {
        Log("SimConnect: the simulator quit");
        simQuit = true;
    };
    sim.OnRecvException += (_, ex) => Log($"SimConnect exception {(SIMCONNECT_EXCEPTION)ex.dwException} (send {ex.dwSendID}, index {ex.dwIndex})");
    sim.OnRecvSimobjectData += (_, data) =>
    {
        var index = (int)data.dwRequestID;
        if (index < 0 || index >= lvars.Length)
        {
            return;
        }

        var value = ((Value)data.dwData[0]).Number;
        if (first[index] is null)
        {
            first[index] = value;
            last[index] = value;
            Log($"  {lvars[index].Name,-44} = {Format(value, index)}");
            return;
        }

        // A change worth a line: any step of an LVAR; for the aircraft about 1 m of position
        // (0.00001°), half a degree of heading, half a knot.
        var step = index < lvarCount ? 0.0005 : lvars[index].Name.StartsWith("PLANE LATITUDE", StringComparison.Ordinal) || lvars[index].Name.StartsWith("PLANE LONGITUDE", StringComparison.Ordinal) ? 0.00001 : 0.5;
        if (Math.Abs(last[index]!.Value - value) < step)
        {
            return;
        }

        Log($"  {lvars[index].Name,-44} {Format(last[index]!.Value, index)} -> {Format(value, index)}   <== CHANGED");
        changes.Add(new JsonObject
        {
            ["atUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["lvar"] = lvars[index].Name,
            ["from"] = last[index]!.Value,
            ["to"] = value,
        });
        last[index] = value;
    };

    // One definition and one request per LVAR: a name the sim refuses fails alone. Requests
    // only — no data is ever set and no event is ever sent by this tool.
    for (var i = 0; i < lvars.Length; i++)
    {
        sim.AddToDataDefinition((Id)i, lvars[i].Name, lvars[i].Unit, SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
        sim.RegisterDataDefineStruct<Value>((Id)i);
        sim.RequestDataOnSimObject((Id)i, (Id)i, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.SECOND, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
    }

    Log($"SimConnect: reading {lvarCount} LVARs (an LVAR that does not exist reads 0) and the aircraft position. First block = the values now.");
}
catch (COMException ex)
{
    Log($"MSFS is not running or SimConnect refused the connection ({ex.Message}) — no LVARs; the Remote API capture goes on.");
    sim = null;
}

// ---- The Remote API session runs beside the SimConnect pump.
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
var session = new GsxProbeSession(Log);
var capture = Task.Run(() => session.RunAsync(new Uri($"ws://127.0.0.1:{port}"), TimeSpan.FromSeconds(seconds), stateGet, cancel.Token));

void Pump(int milliseconds)
{
    if (sim is null || simQuit)
    {
        Thread.Sleep(milliseconds);
        return;
    }

    if (signal.WaitOne(milliseconds))
    {
        try
        {
            sim.ReceiveMessage();
        }
        catch (COMException ex)
        {
            Log($"SimConnect receive failed: {ex.Message}");
            simQuit = true;
        }
    }
}

// Without GSX the session returns at once: the LVARs still get the time that was asked for.
var listenUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
while (!cancel.IsCancellationRequested && (!capture.IsCompleted || (sim is not null && !simQuit && DateTimeOffset.UtcNow < listenUntil)))
{
    Pump(100);
}

// One more second of LVAR frames, so "last" is the value at the end.
var settle = DateTimeOffset.UtcNow.AddSeconds(1.5);
while (sim is not null && !simQuit && DateTimeOffset.UtcNow < settle)
{
    Pump(100);
}

JsonObject gsx;
try
{
    gsx = await capture;
}
catch (Exception ex)
{
    Log($"the Remote API capture failed: {ex.Message}");
    gsx = new JsonObject { ["connected"] = false, ["error"] = ex.GetType().Name };
}

sim?.Dispose();

JsonObject Values(double?[] values, int from, int to)
{
    var block = new JsonObject();
    for (var i = from; i < to; i++)
    {
        if (values[i] is { } value)
        {
            block[lvars[i].Name] = value;
        }
    }

    return block;
}

var document = new JsonObject
{
    ["tool"] = "GsxProbe",
    ["readOnly"] = true,
    ["sends"] = new JsonArray([.. GsxProbeWire.AllowedSends.Select(s => (JsonNode?)JsonValue.Create(s))]),
    ["startedUtc"] = started.ToString("O", CultureInfo.InvariantCulture),
    ["endedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
    ["seconds"] = seconds,
    ["port"] = port,
    ["gsx"] = gsx,
    ["lvars"] = new JsonObject
    {
        ["simConnect"] = sim is not null,
        ["note"] = "read once a second; an LVAR GSX never wrote reads 0; nothing is ever written",
        ["first"] = Values(first, 0, lvarCount),
        ["last"] = Values(last, 0, lvarCount),
        ["changes"] = changes,
        ["notDelivered"] = new JsonArray([.. lvars.Where((_, i) => first[i] is null).Select(l => (JsonNode?)JsonValue.Create(l.Name))]),
    },
    // The aircraft's own position (degrees, degrees true, knots) — read, never set.
    ["aircraft"] = new JsonObject
    {
        ["first"] = Values(first, lvarCount, lvars.Length),
        ["last"] = Values(last, lvarCount, lvars.Length),
    },
};

// Where the aircraft is against GSX's gate (GSX recognises a stand within 25 m by default,
// manual p.50): into the summary and one log line.
if (gsx["summary"] is JsonObject position)
{
    var line = GsxProbeGeo.AddPosition(position, gsx["handlerData"], last[lvarCount], last[lvarCount + 1], last[lvarCount + 2]);
    Log(line ?? "distance to GSX gate: not known (no aircraft position, or GSX sent no gate lat / lon)");
}

File.WriteAllText(jsonPath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

if (gsx["summary"] is JsonObject summary)
{
    Log("---- summary ----");
    Log($"documented entries missing from the snapshot: {List(summary["documentedButMissing"])}");
    Log($"entries not in the manual: {List(summary["notInTheManual"])}");
    Log($"startup.sid JSON type: {summary["sidJsonType"]}");
    Log($"settings fields: {summary["settingsFields"]} — {summary["settingsFieldsByType"]?.ToJsonString()}");
    Log($"patches by entry: {gsx["patchCounts"]?.ToJsonString()}");
    Log($"parking recognised: {summary["parkingRecognised"]}; position menu shown: {summary["positionMenuShown"]}");
}

Log($"LVARs and aircraft position: {first.Count(v => v is not null)} of {lvars.Length} delivered, {changes.Count} change(s).");
Log($"GsxProbe finished. Copy these two files: {logPath} and {jsonPath}");
return 0;

// LVARs to three decimals; the aircraft's position needs seven (about a centimetre).
static string Format(double value, int index) => value.ToString(index < GsxProbeLvars.All.Count ? "0.###" : "0.#######", CultureInfo.InvariantCulture);

static string List(JsonNode? node)
    => node is JsonArray { Count: > 0 } array ? string.Join(", ", array.Select(n => n?.ToString())) : "none";

internal enum Id : uint
{
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct Value
{
    public double Number;
}
