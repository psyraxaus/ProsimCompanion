namespace ProsimCompanion.Speech.Arbiter;

/// <summary>
/// What a spoken line is, for the rule "wait for ATC" (rc.21, DA). On the flight of
/// 2026-12-19 33 lines waited 136 s in all, 30 of them for other traffic: a checklist response
/// waited 4.3 s as a rule and 10.2 s at most, "Disregarded." 7.7 s. A reply to the pilot must
/// not wait for a call that is not for this aircraft; a line the First Officer starts on its
/// own can.
/// </summary>
public enum SpeechLineKind
{
    /// <summary>A line the First Officer (or the crew) says on its own: an advisory, the tech
    /// log, the debrief, the ATIS notice, a reminder. The default of a line with no known tag.</summary>
    OwnInitiative = 0,

    /// <summary>An answer to something the pilot just said or did: a checklist response,
    /// "Checked", "Disregarded", the answer to a crew call or a question, a command that is
    /// read back.</summary>
    Reply,

    /// <summary>A line that never waits for the radio: the flight-path and safety callouts,
    /// every Critical line, and the First Officer's own radio lines
    /// (<see cref="AtcTransmittingRule.ExemptTags"/>).</summary>
    SafetyCallout,
}

/// <summary>The kind of a request: what never waits first, then the kind the caller gave,
/// then the tag. One table for the tags of today, so no caller needs a new tag.</summary>
public static class SpeechLineKinds
{
    /// <summary>Tags of lines that answer the pilot (a census of the speech callers,
    /// 2026-12-20). Not here on purpose: <c>techlog</c>, <c>debrief</c>, <c>day</c> and the
    /// advisories (owner: the First Officer's own initiative), and <c>wind.limits</c>, which
    /// the advisory and the answer share.</summary>
    public static readonly IReadOnlyList<string> ReplyTags =
    [
        // The spoken checklist: the challenge the pilot asked for and the response.
        "checklist",
        // Crew calls and the pilot's own announcements, answered.
        "crewCall", "crew-call", "courtesy", "fo.announce",
        // Commands the First Officer carries out and reads back.
        "fo.baro", "fo.efis", "fo.chrono", "fo.readback", "fcu", "radio", "mcdu",
        "voice.command", "gsx.voice", "gsx.pushback.voice", "cabin.boarding.ack",
        // Questions, answered.
        "fo.answer", "fo.standby", "briefing.minima", "logbook", "company.repeat",
        "cabin.seatbelts.answer",
        // One-word acknowledgements and "did not catch that".
        "fo.disregard", "flow.acknowledged", "reject", "clarifier",
    ];

    /// <summary>Tag prefixes of replies: the lines of a running checklist
    /// (<c>checklist.cancelled</c>, <c>checklist.fuel-figure</c>).</summary>
    public static readonly IReadOnlyList<string> ReplyPrefixes = ["checklist.", "engineStart."];

    /// <summary>Tags that start with a reply prefix and are not replies: the notice of a
    /// checklist file that cannot be read is the First Officer's own.</summary>
    public static readonly IReadOnlyList<string> NotReplyTags = ["checklist.file-error"];

    /// <summary>The kind of <paramref name="request"/>.</summary>
    public static SpeechLineKind Of(SpeechRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AtcTransmittingRule.Holds(request))
        {
            return SpeechLineKind.SafetyCallout;
        }

        if (request.Kind is { } given)
        {
            return given;
        }

        var tag = request.Tag;
        if (string.IsNullOrEmpty(tag) || NotReplyTags.Contains(tag, StringComparer.Ordinal))
        {
            return SpeechLineKind.OwnInitiative;
        }

        if (ReplyTags.Contains(tag, StringComparer.Ordinal))
        {
            return SpeechLineKind.Reply;
        }

        foreach (var prefix in ReplyPrefixes)
        {
            if (tag.StartsWith(prefix, StringComparison.Ordinal))
            {
                return SpeechLineKind.Reply;
            }
        }

        return SpeechLineKind.OwnInitiative;
    }

    /// <summary>The name in the event log: <c>reply</c>, <c>safetyCallout</c>, <c>ownInitiative</c>.</summary>
    public static string EventName(SpeechLineKind kind) => kind switch
    {
        SpeechLineKind.Reply => "reply",
        SpeechLineKind.SafetyCallout => "safetyCallout",
        _ => "ownInitiative",
    };
}
