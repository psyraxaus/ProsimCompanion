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
var lvars = GsxProbeLvars.All;
var first = new double?[lvars.Count];
var last = new double?[lvars.Count];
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
        if (index < 0 || index >= lvars.Count)
        {
            return;
        }

        var value = ((Value)data.dwData[0]).Number;
        if (first[index] is null)
        {
            first[index] = value;
            last[index] = value;
            Log($"  {lvars[index].Name,-44} = {Format(value)}");
            return;
        }

        if (Math.Abs(last[index]!.Value - value) < 0.0005)
        {
            return;
        }

        Log($"  {lvars[index].Name,-44} {Format(last[index]!.Value)} -> {Format(value)}   <== CHANGED");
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
    for (var i = 0; i < lvars.Count; i++)
    {
        sim.AddToDataDefinition((Id)i, lvars[i].Name, "Number", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
        sim.RegisterDataDefineStruct<Value>((Id)i);
        sim.RequestDataOnSimObject((Id)i, (Id)i, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.SECOND, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
    }

    Log($"SimConnect: reading {lvars.Count} LVARs (an LVAR that does not exist reads 0). First block = the values now.");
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

JsonObject Values(double?[] values)
{
    var block = new JsonObject();
    for (var i = 0; i < lvars.Count; i++)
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
        ["first"] = Values(first),
        ["last"] = Values(last),
        ["changes"] = changes,
        ["notDelivered"] = new JsonArray([.. lvars.Where((_, i) => first[i] is null).Select(l => (JsonNode?)JsonValue.Create(l.Name))]),
    },
};

File.WriteAllText(jsonPath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

if (gsx["summary"] is JsonObject summary)
{
    Log("---- summary ----");
    Log($"documented entries missing from the snapshot: {List(summary["documentedButMissing"])}");
    Log($"entries not in the manual: {List(summary["notInTheManual"])}");
    Log($"startup.sid JSON type: {summary["sidJsonType"]}");
    Log($"settings fields: {summary["settingsFields"]} — {summary["settingsFieldsByType"]?.ToJsonString()}");
    Log($"patches by entry: {gsx["patchCounts"]?.ToJsonString()}");
}

Log($"LVARs: {first.Count(v => v is not null)} of {lvars.Count} delivered, {changes.Count} change(s).");
Log($"GsxProbe finished. Copy these two files: {logPath} and {jsonPath}");
return 0;

static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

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
