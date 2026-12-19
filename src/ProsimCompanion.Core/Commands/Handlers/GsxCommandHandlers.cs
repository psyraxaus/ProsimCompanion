using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Commands.Handlers;

/// <summary>Request DTO for <c>gsx.requestGate</c>. Nullable so a missing field is
/// distinguishable from an empty string and reported as a validation error.</summary>
public sealed record GsxRequestGateRequest
{
    /// <summary>Gate/stand designator as GSX shows it, e.g. "B12".</summary>
    public string? Gate { get; init; }
}

/// <summary>Request DTO for <c>gsx.skipService</c> (rc.20, CD).</summary>
public sealed record GsxSkipServiceRequest
{
    /// <summary>The service as the departure board names it, e.g. "Catering".</summary>
    public string? Service { get; init; }
}

/// <summary>
/// <c>gsx.*</c> command handlers over the existing web-UI control seams. The seams are nullable
/// because the GSX pillar is optional (degrade-not-fail): with the pillar absent the commands
/// stay registered — the API shape is stable — and answer <see cref="CommandOutcome.Unavailable"/>.
/// </summary>
public static class GsxCommandHandlers
{
    public static void Register(
        CommandRegistry registry,
        IGsxDepartureControl? departureControl,
        IGsxGateControl? gateControl,
        IGsxSimbriefReloadControl? simbriefReload = null,
        GsxServiceSkipControl? skipControl = null)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register<GsxSkipServiceRequest, CommandResult>(
            "gsx.skipService",
            (request, _) => Task.FromResult(SkipService(skipControl, request)));

        registry.Register<EmptyCommandRequest, CommandResult>(
            "gsx.reloadSimbrief",
            (_, cancellationToken) => ReloadSimbriefAsync(simbriefReload, cancellationToken));

        registry.Register<EmptyCommandRequest, CommandResult>(
            "gsx.startDepartureServices",
            (_, _) => Task.FromResult(StartDepartureServices(departureControl)));

        registry.Register<EmptyCommandRequest, CommandResult>(
            "gsx.forceNextService",
            (_, _) => Task.FromResult(ForceNextService(departureControl)));

        registry.Register<GsxRequestGateRequest, CommandResult>(
            "gsx.requestGate",
            (request, _) => Task.FromResult(RequestGate(gateControl, request)));

        registry.Register<EmptyCommandRequest, CommandResult>(
            "gsx.cancelGate",
            (_, _) => Task.FromResult(CancelGate(gateControl)));
    }

    /// <summary><c>gsx.skipService</c>: the sequencer counts the service as settled; nothing
    /// is sent to GSX.</summary>
    private static CommandResult SkipService(GsxServiceSkipControl? control, GsxSkipServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (control is null)
        {
            return CommandResult.Unavailable("GSX automation is not running.");
        }

        if (string.IsNullOrWhiteSpace(request.Service))
        {
            throw new CommandValidationException("service is required, e.g. { \"service\": \"Catering\" }.");
        }

        var outcome = control.Skip(request.Service, CommandRegistry.CurrentSource ?? "command");
        return outcome.Status switch
        {
            GsxServiceSkipStatus.Skipped => CommandResult.Ok(outcome.Message),
            GsxServiceSkipStatus.AlreadySkipped => CommandResult.AlreadySatisfied(outcome.Message),
            _ => CommandResult.PreconditionFailed(outcome.Message),
        };
    }

    private static CommandResult StartDepartureServices(IGsxDepartureControl? control)
    {
        if (control is null)
        {
            return CommandResult.Unavailable("GSX automation is not running.");
        }

        if (control.Started)
        {
            return CommandResult.AlreadySatisfied("The departure service sequence is already started.");
        }

        // The invoking surface rides the registry's async-local (voice / hail / api /
        // streamdeck); a direct registry call with no source is "command".
        control.Start(CommandRegistry.CurrentSource ?? "command");
        return CommandResult.Ok("Departure service sequence started.");
    }

    private static CommandResult ForceNextService(IGsxDepartureControl? control)
    {
        if (control is null)
        {
            return CommandResult.Unavailable("GSX automation is not running.");
        }

        if (!control.Started)
        {
            return CommandResult.PreconditionFailed(
                "The departure service sequence has not been started — start it first.");
        }

        if (control.Complete)
        {
            return CommandResult.AlreadySatisfied("All departure services are already complete.");
        }

        control.ForceNext();
        return CommandResult.Ok(
            "Next departure service forced — its activation rule is bypassed on the next evaluation.");
    }

    private static CommandResult RequestGate(IGsxGateControl? control, GsxRequestGateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (control is null)
        {
            return CommandResult.Unavailable("GSX gate selection is not running.");
        }

        if (string.IsNullOrWhiteSpace(request.Gate))
        {
            throw new CommandValidationException("gate is required, e.g. { \"gate\": \"B12\" }.");
        }

        var gate = request.Gate.Trim();
        control.RequestGate(gate);
        return CommandResult.Ok($"Arrival gate request for '{gate}' armed.");
    }

    /// <summary><c>gsx.reloadSimbrief</c>: GSX re-reads the SimBrief plan for its VDGS. The
    /// control itself decides whether now is a safe moment (at the gate, GSX Ready) and
    /// reports a not-performed outcome as a precondition failure with the reason.</summary>
    private static async Task<CommandResult> ReloadSimbriefAsync(
        IGsxSimbriefReloadControl? control,
        CancellationToken cancellationToken)
    {
        if (control is null)
        {
            return CommandResult.Unavailable("The GSX pillar is not running.");
        }

        var outcome = await control.ReloadAsync("command", cancellationToken).ConfigureAwait(false);
        return outcome.Status switch
        {
            GsxSimbriefReloadStatus.Reloaded => CommandResult.Ok(outcome.Detail),
            GsxSimbriefReloadStatus.SentUnconfirmed => CommandResult.Ok(outcome.Detail),
            _ => CommandResult.PreconditionFailed(outcome.Detail),
        };
    }

    private static CommandResult CancelGate(IGsxGateControl? control)
    {
        if (control is null)
        {
            return CommandResult.Unavailable("GSX gate selection is not running.");
        }

        control.Cancel();
        return CommandResult.Ok("Arrival gate request cancelled.");
    }
}
