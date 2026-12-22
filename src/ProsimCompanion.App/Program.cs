using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ProsimCompanion.App.Configuration;
using ProsimCompanion.App.Hosting;
using ProsimCompanion.App.Logging;
using ProsimCompanion.Audio;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Logging;
using Serilog;

namespace ProsimCompanion.App;

/// <summary>
/// Composition root. One process, one DI container: an ASP.NET Core WebApplication owns the
/// container and hosted services; WPF runs on the STA main thread as a thin shell over it
/// (see docs/ARCHITECTURE.md).
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions SettingsReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [STAThread]
    public static int Main(string[] args)
    {
        // Single instance (roadmap Phase 7): a second launch activates the running window
        // and exits — two instances would fight over the web port and the SDK connection.
        using var singleInstance = SingleInstanceGuard.TryAcquire();
        if (singleInstance is null)
        {
            SingleInstanceGuard.SignalExistingInstance();
            return 0;
        }

        var logDirectory = UserDataPaths.Logs;

        var settingsPath = Path.Combine(AppContext.BaseDirectory, "config", "settings.json");
        // First, before any reader of the file: a settings file that is not valid JSON is moved
        // aside and the last good one (or no file = defaults) takes its place. The logger does
        // not exist yet: the result is written below, and shown as a banner when the host is up.
        var settingsRecovery = SettingsFileRecovery.RecoverIfMalformed(settingsPath);
        var settingsFile = new JsonSettingsFile(settingsPath);
        EnsureAccessToken(settingsFile);
        var migrationNotes = new List<string>(); // the logger does not exist yet: written below
        var previousVersion = SettingsMigrator.Migrate(settingsFile, migrationNotes);

        // The level switches and buffer exist before the logger so every line — including
        // startup — flows through them; settings changes retune the switches live.
        var levels = new LoggingLevels();
        levels.Apply(ReadLoggingOptions(settingsFile));
        var logBuffer = new LogBufferStore();
        // Warning+ mirror into the session JSONL: the sink exists from the first line, but
        // only starts recording once the host has built the event log (target set below).
        var sessionMirror = new SessionEventLogTarget();
        Log.Logger = BuildLogger(levels, logBuffer, logDirectory, sessionMirror);

        // Last-words logging (issue #46: a crash left zero trace). These cannot stop a native
        // fault, but any managed unhandled exception — including background threads and
        // finalized-task faults — writes a Fatal line (flushed) before the process dies.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Fatal(e.ExceptionObject as Exception,
                "Unhandled exception (terminating: {IsTerminating})", e.IsTerminating);
            Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Observed-and-logged: an unobserved task fault must never escalate to a crash.
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };

        using var wireTrace = new WireTraceService(levels, logDirectory);

        try
        {
            if (settingsRecovery is not null)
            {
                Log.Warning("{Problem:l}", settingsRecovery.Describe());
            }

            if (previousVersion < SettingsMigrator.CurrentVersion)
            {
                Log.Information(
                    "Settings migrated from version {From} to {To}",
                    previousVersion,
                    SettingsMigrator.CurrentVersion);
                foreach (var note in migrationNotes)
                {
                    Log.Information("Settings migration: {Note:l}", note);
                }
            }

            // One-shot upgrade of a settings file that still holds a plain API key / token
            // (pre-DPAPI build, or a hand-edited key). Before the host binds the file so the
            // plain value is never read by the configuration provider; every later write
            // protects itself inside JsonSettingsFile.Update.
            if (SecretProtector.EnsureProtected(settingsFile))
            {
                Log.Information("Settings secrets are now DPAPI-protected for the current Windows user");
            }

            // One-shot predecessor config import (Prosim2GSX AppConfig.json, Prosim2FO
            // settings.json) — marker-guarded, before the host binds the settings file.
            using (var importLoggerFactory = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger))
            {
                PredecessorConfigImporter.TryImportOnFirstRun(
                    settingsFile,
                    importLoggerFactory.CreateLogger("PredecessorImport"));

                // Mirror the shipped user-editable config (checklists, abnormals, commands,
                // phrases, ATC requests) into %LOCALAPPDATA%\ProsimCompanion\config with
                // keep-user-edits semantics (ADR-0007, issue #55). Must run before the host
                // builds — ChecklistService and friends read the user tree in their
                // constructors.
                var seedResult = UserConfigSeeder.Seed(
                    Path.Combine(AppContext.BaseDirectory, "config"),
                    UserConfigPaths.Root,
                    importLoggerFactory.CreateLogger("UserConfigSeeder"));
                Log.Information(
                    "User config at {Root}: {Seeded} seeded, {Updated} default(s) refreshed, {Kept} user-edited kept, {Current} current",
                    UserConfigPaths.Root, seedResult.Seeded, seedResult.Updated,
                    seedResult.KeptEdited, seedResult.Current);

                // How the voices say abbreviations (2026-11-14: "ECAM", not "E C A M") — the
                // pilot's pronunciations.json over the built-in table. After the seeding
                // (the file must exist) and before the host builds (the TTS prewarm keys its
                // cache on the spoken text).
                ProsimCompanion.Core.Speech.Phraseology.UsePronunciations(
                    ProsimCompanion.Core.Speech.PronunciationTable.LoadUserFile(
                        importLoggerFactory.CreateLogger("Pronunciations")));
            }

            var web = BuildWebHost(args, settingsPath, settingsFile, levels, logBuffer, wireTrace);

            // The version banner: CMTrace lines carry no properties, so this one line is how a
            // log file gets attributed to a build. It needs the session file name, which only
            // exists once the container has built the event log (resolving it here creates the
            // file a moment earlier than the bootstrap service would have — harmless).
            var build = web.Services.GetRequiredService<ProsimCompanion.Core.Diagnostics.IAppBuildInfo>();
            var eventLog = web.Services.GetRequiredService<ProsimCompanion.Core.EventLog.JsonlEventLog>();
            var sessionFile = Path.GetFileName(eventLog.Path);
            sessionMirror.Current = eventLog;
            Log.Information(
                ProsimCompanion.Core.EventLog.SessionHeader.BannerTemplate,
                build.Version, build.Commit ?? "no commit", build.Os, build.Runtime, sessionFile);

            // Self-document every registered option section in settings.json (missing keys
            // only; existing values are never touched). Runs after the host exists because the
            // section list IS the DI registry (campaign #84) — safe after binding, since a key
            // this writes is by definition one whose absence already bound to the same default.
            if (SettingsDefaultsWriter.EnsureDefaults(
                    settingsFile,
                    web.Services.GetRequiredService<ProsimCompanion.Core.Configuration.OptionSectionRegistry>()))
            {
                Log.Information("Settings file updated with newly available option defaults");
            }

            // The file is read, migrated, protected and complete: this is the copy that a later
            // start takes when the file is not valid JSON then.
            SettingsFileRecovery.KeepLastGood(settingsPath);
            if (settingsRecovery is not null)
            {
                web.Services.GetRequiredService<ProsimCompanion.Core.State.ConfigProblemStore>().Report(
                    ProsimCompanion.Core.State.ConfigAreas.Settings, "settings.json", settingsRecovery.Describe());
            }

            // Populate the named-command registry (web/API/StreamDeck seam). RegisterAll
            // resolves seams with GetService so an absent pillar's commands still exist and
            // answer "unavailable" — startup can never fail here.
            ProsimCompanion.Core.Commands.CommandsBootstrap.RegisterAll(
                web.Services.GetRequiredService<ProsimCompanion.Core.Commands.CommandRegistry>(),
                web.Services);

            // Retune log levels / wire trace whenever settings change (web UI or file edit).
            // Debounced (issue #76 item 3): the file watcher + options binder fire OnChange in
            // bursts (5 reloads in 16 s on the 2026-08-15 flight) — one settings save must
            // apply once. A 2 s quiet period, latest options win.
            var loggingMonitor = web.Services.GetRequiredService<IOptionsMonitor<LoggingOptions>>();
            var reloadGate = new object();
            LoggingOptions? pendingLoggingOptions = null;
            // Every settings save reloads the options object; only a save that moved a level,
            // an override, the wire trace or the mirror is worth a line (55 identical
            // "reloaded" lines on 2026-10-17 from screenshot runs alone).
            var lastAppliedLogging = loggingMonitor.CurrentValue;
            var wireTraceLog = web.Services.GetRequiredService<ProsimCompanion.Core.Logging.WireTraceStateLog>();
            var verboseStatus = web.Services.GetRequiredService<ProsimCompanion.Core.Logging.IVerboseLoggingStatus>();
            using var reloadDebounce = new System.Threading.Timer(_ =>
            {
                LoggingOptions? toApply;
                lock (reloadGate)
                {
                    toApply = pendingLoggingOptions;
                    pendingLoggingOptions = null;
                }
                if (toApply is null)
                {
                    return;
                }
                levels.Apply(toApply);
                if (ProsimCompanion.Core.Logging.VerboseLoggingPolicy.SameLevels(toApply, lastAppliedLogging))
                {
                    return;
                }
                var previousLogging = lastAppliedLogging;
                lastAppliedLogging = toApply;
                Log.Information(
                    "Logging levels reloaded (default {Default}, wire trace {WireTrace})",
                    toApply.DefaultLevel,
                    toApply.WireTrace);
                wireTraceLog.LogChange(previousLogging, toApply, verboseStatus.RevertAtUtc);
            });
            using var levelSubscription = loggingMonitor.OnChange(options =>
            {
                lock (reloadGate)
                {
                    pendingLoggingOptions = options;
                }
                reloadDebounce.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
            });

            web.Start();

            // After the start: the verbose-logging watchdog has read its clock by now, so the
            // line can say when a wire trace left on switches off.
            wireTraceLog.LogStartup(
                lastAppliedLogging,
                verboseStatus.RevertAtUtc,
                web.Services.GetRequiredService<IOptionsMonitor<DiagnosticsOptions>>().CurrentValue.IncludeWireTrace);

            var url = DisplayUrl(web.Services);
            Log.Information("Web UI available at {Url}", url);

            // Keep any deployed gsx_handler.py scripts pointed at our actual port (the
            // predecessor's GsxHandlerSync rule — a changed port silently kills the bridge).
            using (var syncLoggerFactory = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger))
            {
                GsxHandlerEndpoints.SyncHandlerPort(
                    web.Services.GetRequiredService<IOptionsMonitor<WebUiOptions>>().CurrentValue.Port,
                    syncLoggerFactory.CreateLogger("GsxHandlerSync"));
            }

            var app = new App(web.Services, url, singleInstance);
            app.InitializeComponent();
            var exitCode = app.Run();

            // Shutdown must TERMINATE (issue #32): StopAsync's timeout only signals a token —
            // one hosted service blocking in synchronous teardown (SDK disconnect, TTS, a
            // native VBVMR call) hung Main here forever, leaving a headless zombie that kept
            // the web port, the single-instance mutex and the VoiceMeeter client; the next
            // launch then couldn't start (or talked to the half-dead instance's UI). Audio
            // hands its targets back FIRST — hosted services stop in reverse order, so a
            // speech-side hang used to prevent the VoiceMeeter neutral-reset/logout from ever
            // running — then the host gets a bounded stop, and the process exits regardless.
            TryShutdownAudio(web.Services);
            try
            {
                if (!web.StopAsync(TimeSpan.FromSeconds(5)).Wait(TimeSpan.FromSeconds(10)))
                {
                    Log.Warning("Host shutdown exceeded 10 s — forcing process exit");
                }
            }
            catch (AggregateException ex)
            {
                Log.Warning(ex.GetBaseException(), "Host shutdown faulted — forcing process exit");
            }

            // ProSimSDK owns a foreground thread that cannot be joined; without an explicit exit
            // the process would linger after the UI closes (known from the predecessor apps).
            Log.CloseAndFlush();
            Environment.Exit(exitCode);
            return exitCode;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "ProsimCompanion terminated unexpectedly");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    /// <summary>Audio's clean hand-back (CoreAudio volumes restored / VoiceMeeter targets to
    /// 0 dB + VBVMR logout), bounded so a blocked native call cannot hang the exit; a second
    /// call from the hosted service's own StopAsync is a no-op (Shutdown is idempotent).</summary>
    private static void TryShutdownAudio(IServiceProvider services)
    {
        try
        {
            var shutdown = Task.Run(() => services.GetRequiredService<AudioControlService>().Shutdown());
            if (!shutdown.Wait(TimeSpan.FromSeconds(3)))
            {
                Log.Warning("Audio hand-back did not finish within 3 s — continuing shutdown");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Audio hand-back failed — continuing shutdown");
        }
    }

    private static Serilog.Core.Logger BuildLogger(
        LoggingLevels levels,
        LogBufferStore logBuffer,
        string logDirectory,
        SessionEventLogTarget sessionMirror)
    {
        var configuration = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(levels.DefaultLevel)
            .Enrich.WithThreadId()
            .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(
                new CmTraceTextFormatter(),
                Path.Combine(logDirectory, "ProsimCompanion-.log"),
                rollingInterval: RollingInterval.Day,
                // 20 MB per file, rolled (…_001.log) and 14 files kept: a Debug day can no
                // longer grow without bound (the 2026-10-11 flight day wrote 5.5 MB at Debug;
                // the cap is a safety net, not the expected size — 2026-10-17).
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 14)
            .WriteTo.Sink(new LogBufferSink(logBuffer))
            .WriteTo.Sink(new SessionEventLogSink(sessionMirror, () => levels.MirrorToSession));

        foreach (var (source, levelSwitch) in levels.SourceSwitches)
        {
            configuration.MinimumLevel.Override(source, levelSwitch);
        }

        return configuration.CreateLogger();
    }

    private static WebApplication BuildWebHost(
        string[] args,
        string settingsPath,
        JsonSettingsFile settingsFile,
        LoggingLevels levels,
        LogBufferStore logBuffer,
        WireTraceService wireTrace)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });

        // Stock JSON file source plus DPAPI decryption of the registered secret paths
        // (SecretProtector); reloadOnChange keeps the web UI's saves live as before.
        builder.Configuration.Sources.Add(new ProtectedJsonConfigurationSource
        {
            Path = settingsPath,
            Optional = true,
            ReloadOnChange = true,
        });

        // Every registration lives in ServiceComposition so the DI guard test
        // (tests/App/ServiceCompositionTests) builds the same container with ValidateOnBuild;
        // this method keeps the configuration source, Kestrel and the middleware pipeline only.
        builder.Services.AddProsimCompanionServices(
            builder.Configuration, settingsPath, levels, logBuffer, wireTrace);

        var webUi = builder.Configuration.GetSection(WebUiOptions.SectionName).Get<WebUiOptions>()
            ?? new WebUiOptions();
        // HTTP always; HTTPS beside it when asked for and the certificate is usable (ADR-0013).
        // The plan is pure and tested; a bad certificate is a banner, never a failed start.
        var listenerPlan = ProsimCompanion.Core.Hosting.WebListenerPlan.Build(
            webUi, ProsimCompanion.Core.Hosting.WebListenerPlan.LoadPfx, DateTimeOffset.UtcNow);
        if (listenerPlan.HttpsEnabled && !PortIsFree(listenerPlan.Host, listenerPlan.HttpsPort!.Value))
        {
            // Kestrel fails the WHOLE host when one endpoint cannot bind, so the HTTPS port is
            // probed first and dropped from the plan while HTTP carries on.
            listenerPlan.Certificate?.Dispose();
            listenerPlan = listenerPlan with
            {
                HttpsPort = null,
                Certificate = null,
                HttpsWarningOnly = false,
                HttpsProblem = $"HTTPS port {webUi.Https.Port} is already in use on this PC — HTTP only. Pick another port on Settings → Setup → Web Interface & Remote Access.",
            };
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (listenerPlan.Host == "0.0.0.0")
            {
                kestrel.ListenAnyIP(listenerPlan.HttpPort);
                if (listenerPlan.Certificate is { } lanCert)
                {
                    kestrel.ListenAnyIP(listenerPlan.HttpsPort!.Value, listen => listen.UseHttps(lanCert));
                }
            }
            else
            {
                kestrel.ListenLocalhost(listenerPlan.HttpPort);
                if (listenerPlan.Certificate is { } localCert)
                {
                    kestrel.ListenLocalhost(listenerPlan.HttpsPort!.Value, listen => listen.UseHttps(localCert));
                }
            }
        });

        var web = builder.Build();
        PublishListenerStatus(web.Services, listenerPlan);

        // LAN clients authenticate with the access token (QR onboarding); loopback always passes.
        web.UseMiddleware<LanTokenMiddleware>();

        // Who is calling the HTTP API, for the diagnostics REMOTE page (after the token check,
        // so a refused probe never counts as a client).
        web.UseMiddleware<ApiClientTrackingMiddleware>();

        // Serves wwwroot, including the blazor.web.js copied there at build (see csproj) — a
        // WinExe host has no static-web-assets pipeline to provide it.
        web.UseStaticFiles();

        web.UseAntiforgery();

        // HTTP command API + read-only status feed (both opt-in via the commandApi settings
        // section; 404 while disabled). The status feed is what the Stream Deck plugin polls.
        web.MapCommandApi();
        web.MapStatusApi();
        // Configured cockpit switches + camera views for the plugin's key settings (2026-10-24).
        web.MapControlsApi();

        // Read-only telemetry feed for the flight-verification workflow (issue #94):
        // session event logs + log tails, on by default, 404 while disabled.
        web.MapTelemetryApi();

        // Read-only airframe-damage snapshot (blown-tyre wear state); rides the telemetry gate.
        web.MapSimDamageApi();

        // Support bundle download (Logs page "Export diagnostics"); rides the telemetry gate.
        web.MapDiagnosticsApi();

        // The pilot logbook as a CSV download (Logbook page "Export CSV"); token-gated on LAN.
        web.MapLogbookApi();

        // The pilot's uploaded airline logos for the header and the Appearance page.
        web.MapThemeLogoApi();

        // Boot id for the client-side server-restart watchdog (issue #97).
        web.MapAppBoot();

        // In-sim GSX handler bridge (gsx_handler.py): event push + VDGS flight info. Always
        // on — the script targets loopback, which the token middleware exempts.
        web.MapGsxHandlerApi();

        web.MapRazorComponents<Web.App>().AddInteractiveServerRenderMode();
        return web;
    }

    private static string DisplayUrl(IServiceProvider services)
    {
        var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebUiOptions>>();
        return $"http://localhost:{options.Value.Port}";
    }

    /// <summary>A bind probe on the HTTPS port before Kestrel is configured (ADR-0013): one
    /// endpoint that cannot bind fails the whole host, and HTTP must survive a busy HTTPS port.</summary>
    private static bool PortIsFree(string host, int port)
    {
        try
        {
            var address = host == "0.0.0.0" ? System.Net.IPAddress.Any : System.Net.IPAddress.Loopback;
            using var probe = new System.Net.Sockets.TcpListener(address, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>Publishes what the host listens on (the QR, the WPF status line and the Setup
    /// page read it) and raises the config-problem banner when HTTPS was asked for and is off
    /// or degraded.</summary>
    private static void PublishListenerStatus(IServiceProvider services, ProsimCompanion.Core.Hosting.WebListenerPlan plan)
    {
        var lan = plan.Host == "0.0.0.0" ? MainWindow.FindLanAddress()?.ToString() : null;
        var hostName = lan ?? "localhost";
        var httpUrl = $"http://{hostName}:{plan.HttpPort}";
        var httpsUrl = plan.HttpsPort is { } httpsPort ? $"https://{hostName}:{httpsPort}" : null;
        services.GetRequiredService<ProsimCompanion.Core.State.WebListenerStatus>().Set(
            new ProsimCompanion.Core.State.WebListenerSnapshot(
                httpUrl, httpsUrl, services.GetRequiredService<IOptions<WebUiOptions>>().Value.Https.Enabled,
                plan.HttpsProblem, plan.HttpsWarningOnly));

        if (plan.HttpsProblem is { } problem)
        {
            Log.Warning("HTTPS listener: {Problem}", problem);
            services.GetRequiredService<ProsimCompanion.Core.State.ConfigProblemStore>().Report(
                ProsimCompanion.Core.State.ConfigAreas.WebHttps, "settings.json (webUi.https)", problem);
        }
        else if (httpsUrl is not null)
        {
            Log.Information("HTTPS listener up at {Url}", httpsUrl);
        }
    }

    private static LoggingOptions ReadLoggingOptions(JsonSettingsFile settingsFile)
    {
        try
        {
            var section = settingsFile.Read()[LoggingOptions.SectionName];
            return section?.Deserialize<LoggingOptions>(SettingsReadOptions) ?? new LoggingOptions();
        }
        catch (JsonException)
        {
            return new LoggingOptions();
        }
    }

    /// <summary>Generates the LAN access token on first start so enabling LAN access later never
    /// finds an empty token. A stored token that no longer decrypts (settings.json copied from
    /// another PC/user) is regenerated too — it was machine-generated, so there is nothing for
    /// the user to re-enter; the new token reaches the tablet via the QR code as usual.</summary>
    private static void EnsureAccessToken(JsonSettingsFile settingsFile)
    {
        var webUi = settingsFile.Read()[WebUiOptions.SectionName];
        var stored = (string?)webUi?["accessToken"];
        if (!string.IsNullOrEmpty(stored)
            && SecretProtector.TryUnprotect(stored, out var existing)
            && !string.IsNullOrEmpty(existing))
        {
            return;
        }

        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        settingsFile.Update(root =>
            JsonSettingsFile.GetOrCreateSection(root, WebUiOptions.SectionName)["accessToken"] = token);
    }
}
