using ProsimCompanion.Core.Geo;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Speech;
using ProsimCompanion.Speech.Llm;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Questions;

/// <summary>
/// The pure half of the FO questions (issue #149): what counts as a question, the prompts,
/// and the fixed lines. The service around it owns the clock, the model and the arbiter.
/// </summary>
public static class FoQuestionCore
{
    /// <summary>Spoken when the facts do not cover the question (the model is told to say exactly this).</summary>
    public const string DontHaveThat = "I don't have that.";

    private static readonly char[] QuoteChars = ['"', '\'', '“', '”'];

    /// <summary>True when the sentence IS the fixed <see cref="DontHaveThat"/> line: trimmed,
    /// without surrounding quotes, letter case ignored, with or without the final full stop.
    /// A longer sentence that only starts with the words ("I don't have that figure, but …")
    /// is not the line. The model is told to say the line "and nothing more"; this is how the
    /// answer path holds it to that.</summary>
    public static bool IsDontHaveThat(string sentence)
    {
        var text = FixedLineBody(sentence);
        if (text.EndsWith('.'))
        {
            text = FixedLineBody(text[..^1]);
        }

        return IsBodyOf(text, DontHaveThat);
    }

    /// <summary>True when the sentence IS the fixed <see cref="LetMeCheck"/> line, by the rules
    /// of <see cref="IsDontHaveThat"/> — and any run of final full stops and exclamation marks
    /// is accepted ("Let me check!", "Let me check..."), as the hand-over comparison always
    /// did. "Let me check the weather for you." is not the line.</summary>
    public static bool IsLetMeCheck(string sentence)
        => IsBodyOf(FixedLineBody(FixedLineBody(sentence).TrimEnd('.', '!')), LetMeCheck);

    /// <summary>A model sentence without what a fixed line may be wrapped in: outer blank space
    /// and quotes, and the typographic apostrophe as the plain one (models write both).
    /// Empty for a blank sentence.</summary>
    private static string FixedLineBody(string? sentence)
        => string.IsNullOrWhiteSpace(sentence)
            ? ""
            : sentence.Replace('’', '\'').Replace('‘', '\'').Trim().Trim(QuoteChars).Trim();

    private static bool IsBodyOf(string body, string fixedLine)
        => string.Equals(body, fixedLine.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Spoken when the model's answer could not be verified, or did not arrive in time.</summary>
    public const string NoVerifiedAnswer = "I don't have a verified answer for that.";

    /// <summary>Spoken when the time budget passes its first marker with nothing said yet.</summary>
    public const string StandBy = "Stand by.";

    /// <summary>Spoken when the LLM is known-unhealthy (the same advisory the idle miss gives).</summary>
    public const string LlmOffline = IdleMissPolicy.LlmOfflineAdvisory;

    /// <summary>True when the utterance starts with one of the lead-ins (after normalization)
    /// and has at least <see cref="FoQuestionOptions.MinimumWords"/> words. "What's the fuel"
    /// is three words — not a question by the default rule, by design: short utterances are
    /// the exact phrases other features own, misheard.</summary>
    public static bool IsQuestion(string utterance, FoQuestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(utterance))
        {
            return false;
        }

        var normalized = CommandMatcher.Normalize(utterance);

        // "Where are we?" is three words and starts with no lead-in, yet it is unmistakably a
        // place question (issue #153): the place phrases stand on their own.
        if (options.WhereAreWe && IsPlaceQuestion(normalized))
        {
            return true;
        }

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < Math.Max(1, options.MinimumWords))
        {
            return false;
        }

        if (StartsWithLeadIn(normalized, options))
        {
            return true;
        }

        // Small talk (issue #152): no lead-in needed — "who is better, Chelsea or Arsenal".
        // But it must still be SHAPED like a question (issue #176, 2026-10-10: "No questions.
        // Thank you for the briefing." and "I don't know, it did." went to the model): a
        // question word up front, or the recognizer's own question mark at the end. The known
        // phrases still win: the router asks here only after every feature, drill and
        // checklist start declined.
        return options.SmallTalk && HasQuestionShape(utterance, words);
    }

    private static bool StartsWithLeadIn(string normalized, FoQuestionOptions options)
    {
        foreach (var leadIn in options.LeadInList())
        {
            var lead = CommandMatcher.Normalize(leadIn ?? "");
            if (lead.Length == 0)
            {
                continue;
            }

            if (normalized.Equals(lead, StringComparison.Ordinal)
                || normalized.StartsWith(lead + " ", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The words that open a question when no lead-in does.</summary>
    private static readonly HashSet<string> QuestionWords = new(StringComparer.Ordinal)
    {
        "what", "how", "where", "when", "why", "which", "who", "whose", "whom",
        "can", "could", "is", "are", "do", "does", "did", "any", "would", "should",
    };

    /// <summary>Filler the pilot may put before the question word ("so, what…", "okay, how…").</summary>
    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "so", "and", "but", "well", "hey", "ok", "okay", "um", "uh", "oh", "right", "now", "hmm", "captain", "then",
    };

    /// <summary>A question shape (issue #176): a question word as the first word (or right
    /// after one filler word), or the ASR's trailing "?". Exposed for tests.</summary>
    public static bool HasQuestionShape(string utterance, IReadOnlyList<string> normalizedWords)
    {
        ArgumentNullException.ThrowIfNull(normalizedWords);
        if ((utterance ?? "").TrimEnd().EndsWith('?'))
        {
            return true;
        }

        if (normalizedWords.Count == 0)
        {
            return false;
        }

        if (QuestionWords.Contains(normalizedWords[0]))
        {
            return true;
        }

        return normalizedWords.Count > 1 && Fillers.Contains(normalizedWords[0]) && QuestionWords.Contains(normalizedWords[1]);
    }

    /// <summary>The fixed one-word acknowledgement (with <c>acknowledgeSmallTalk</c> on).</summary>
    public const string AckWord = "Roger.";

    /// <summary>Every word a plain acknowledgement is made of; a sentence built only of these
    /// (and short enough) is an acknowledgement, not a question.</summary>
    private static readonly HashSet<string> AckWords = new(StringComparer.Ordinal)
    {
        "no", "none", "nothing", "questions", "question", "further", "more", "else",
        "thank", "thanks", "thankyou", "you", "very", "much", "for", "the", "that", "this", "briefing", "brief", "update", "info",
        "copied", "copy", "roger", "wilco", "ok", "okay", "understood", "noted", "got", "it", "cheers", "ta",
        "great", "good", "fine", "alright", "all", "right", "lovely", "brilliant", "excellent", "perfect", "nice", "cool", "super",
        "yes", "yep", "yeah", "sure", "affirm", "affirmative", "will", "do", "appreciated", "appreciate", "a", "lot",
        "s", "i", "m", "happy", "with", "clear", "crystal",
    };

    /// <summary>True for "no questions, thank you for the briefing", "copied", "roger that",
    /// "okay thanks" — words only from the acknowledgement vocabulary, at most eight of them,
    /// and no question shape. "I don't know, it did." is NOT one (it is simply not a question).</summary>
    public static bool IsAcknowledgement(string utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance) || utterance.TrimEnd().EndsWith('?'))
        {
            return false;
        }

        var words = CommandMatcher.Normalize(utterance).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 8 && words.All(AckWords.Contains) && !HasQuestionShape(utterance, words);
    }

    /// <summary>The question with a leading "question" lead-in word removed ("question, what is
    /// our fuel" → "what is our fuel") — the model need not see the wake word.</summary>
    public static string StripWakeWord(string utterance)
    {
        var text = (utterance ?? "").Trim();
        foreach (var wake in new[] { "question,", "question:", "question" })
        {
            if (text.StartsWith(wake, StringComparison.OrdinalIgnoreCase) && text.Length > wake.Length && text[wake.Length] == ' ')
            {
                return text[(wake.Length + 1)..].TrimStart();
            }
        }

        return text;
    }

    /// <summary>Spoken by the chat path when the model realises the question is about the
    /// flight after all; the service then re-runs it on the strict path.</summary>
    public const string LetMeCheck = "Let me check.";

    /// <summary>Appended to every prompt that lets the model use general knowledge: on the owner's
    /// server (Qwen 4, 2026-12-05) it turned most invented niche names/dates into an honest "not sure".
    /// Not used on grounded paths, where the fixed refusal lines already cover a missing fact.</summary>
    public const string HedgeInstruction =
        "If you are not certain of a specific name, date or number, say you're not sure rather than guess. ";

    /// <summary>The rule of every prompt that hands the model a SOURCE text (the place answer
    /// and the cruise region facts with a Wikipedia summary). The earlier one-clause rule
    /// ("Use ONLY the SOURCE text for facts;") let the model add to the source: on the owner's
    /// server (Qwen 4, real summaries, 2026-12-05) it invented a name origin for the Gulf of
    /// Lion, an attribution for the Bay of Biscay and rankings for France and the North Sea.
    /// With this wording 0 of 24 answers added one. Followed by the caller's own "nothing
    /// interesting" sentence and <see cref="NumbersAsWordsInstruction"/>.</summary>
    public const string SourceOnlyInstruction =
        "Use ONLY the SOURCE text for facts: every name, number, date and claim you say must be stated in the "
        + "SOURCE. Do not add explanations, comparisons, rankings, name origins or anything about what we can see. ";

    /// <summary>For the sourced prompts: the model wrote "570,000" and "9 million" from a
    /// summary (2026-12-05); the curated facts are all words, which is what the TTS reads best.</summary>
    public const string NumbersAsWordsInstruction = "Say numbers as words. ";

    /// <summary>Phrases that make a question about the place below (issue #153). Checked
    /// before the flight words — "where are we" contains "are we", a flight word — and
    /// matched inside the normalized text, so "what are we flying over right now" and
    /// "flying over anything interesting" both count.</summary>
    private static readonly string[] PlacePhrases =
    [
        "flying over", "fly over", "flying above", "over right now", "below us", "beneath us", "under us", "underneath us",
        "down there", "down below", "where are we", "where we are", "whereabouts are we", "where exactly are we",
        "what country", "which country", "what city", "which city", "what town", "which town", "that city", "that town",
        "what sea", "which sea", "what ocean", "what lake", "what island", "which island", "what mountains", "those mountains",
        "that mountain", "what river", "that river", "what desert", "out the window", "out of the window", "out my window",
        "out your window", "what place", "nearest city", "nearest town", "closest city",
        "closest town", "big city", "any cities", "anything interesting",
    ];

    /// <summary>Phrases that point, but name no place (2026-12-12). Until then they were place
    /// phrases like the others, and ANY utterance with one was a place question: "Traffic on
    /// the left.", "Gate is on the right.", "Turning to the left.", "Marshaller on the right
    /// side." and "What's that?" (about a noise or a warning) would have got a 20 s place
    /// answer. They count only with a place cue - see <see cref="HasPlaceCue"/> - or beside a
    /// phrase of <see cref="PlacePhrases"/> ("what city is that on the left").</summary>
    private static readonly string[] DirectionPhrases =
    [
        "on the left", "on the right", "to the left", "to the right", "off the left", "off the right",
        "left side", "right side", "what is that", "what s that",
    ];

    private static readonly string[] QuestionCues = ["what", "which", "where", "is that"];

    private static readonly string[] PlaceNouns =
    [
        "city", "cities", "town", "towns", "village", "country", "river", "lake", "sea", "ocean", "island", "islands",
        "mountain", "mountains", "coast", "coastline", "that down there",
    ];

    private static readonly string[] PlaceVerbs = ["see", "view"];

    // The cue for a direction phrase: a question word AND a place noun or a place verb ("which
    // river is that to the right", "what do you see on the left"). "Can you see" is a question
    // too, but its own "see" is not the place word - it needs a noun ("can you see the coast on
    // the left side"; not "can you see the marshaller on the right").
    private static bool HasPlaceCue(string padded)
    {
        var noun = ContainsAny(padded, PlaceNouns);
        if (ContainsAny(padded, QuestionCues))
        {
            return noun || ContainsAny(padded, PlaceVerbs);
        }

        return noun && padded.Contains(" can you see ", StringComparison.Ordinal);
    }

    private static bool ContainsAny(string padded, string[] phrases)
    {
        foreach (var phrase in phrases)
        {
            if (padded.Contains(" " + phrase + " ", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the (normalized) question is about the place below.</summary>
    public static bool IsPlaceQuestion(string normalizedQuestion)
    {
        if (string.IsNullOrWhiteSpace(normalizedQuestion))
        {
            return false;
        }

        // A lookout call is not a question (EFHK 2026-12-11: "Clear left side." in the taxi
        // got "We're at Helsinki Vantaa ..." - "left side" is a place phrase).
        if (Recognition.CrewCallCore.IsLookoutCall(normalizedQuestion))
        {
            return false;
        }

        var text = " " + normalizedQuestion.Trim() + " ";
        return ContainsAny(text, PlacePhrases)
            || (ContainsAny(text, DirectionPhrases) && HasPlaceCue(text));
    }

    /// <summary>The place path's instructions: the position is already spoken (the deterministic
    /// line from the atlas); the model adds one or two facts about the named places — from the
    /// SOURCE text when there is one, else from general knowledge — and nothing about the flight.</summary>
    public static string PlaceSystemPrompt(string personaFragment, bool hasSource)
        => (personaFragment ?? "")
            + "You are the First Officer of an Airbus A320. The Captain asked what we are flying over. You have "
            + "ALREADY told the Captain where we are (the WE ARE line below) — do not repeat it and do not give "
            + "any distance, direction, position or coordinate. Add one or two short spoken sentences with "
            + "something interesting about the PLACES named: history, a landmark, what the place is known for. "
            + (hasSource
                ? SourceOnlyInstruction + "If it has nothing interesting, say one sentence about the place from the source. " + NumbersAsWordsInstruction
                : "Use general knowledge; prefer well-known facts over precise figures. " + HedgeInstruction)
            + "Friendly, in character, plain English for text-to-speech: no markdown, no lists, no emoji. "
            + "Never say anything about this flight's fuel, weights, speeds, altitudes, times, weather or route, "
            + "and never tell the Captain to do anything."
            // The same fence as the region facts (2026-12-10: a landmark of the region was
            // "here"). The no-source variant only: with a SOURCE the text is the fence.
            + (hasSource ? "" : Immersion.RegionFactCore.NoFalseHereInstruction);

    public static string PlaceUserPrompt(string spokenPosition, string placeNames, string? source, string question)
        => "WE ARE: " + spokenPosition
            + "\nPLACES: " + placeNames
            + (string.IsNullOrWhiteSpace(source) ? "" : "\nSOURCE: " + source)
            + "\n\nCAPTAIN ASKED: " + question + "\n\nAdd the facts now.";

    /// <summary>Words that mark a question as being about THIS flight (issue #152). A
    /// question with any of them takes the strict, fact-sheet-only path whatever the small-talk
    /// switch says; one without them is conversation. Local and instant — no model round trip
    /// to sort the question.</summary>
    private static readonly string[] FlightWords =
    [
        "fuel", "fob", "kilo", "tonne", "weight", "zfw", "tow", "gross", "payload", "cargo", "passenger", "pax",
        "altitude", "flight level", "level", "climb", "descent", "descend", "top of", "tod", "cruise",
        "speed", "knot", "mach", "heading", "track", "distance", "mile", "nautical", "eta", "arrival", "arrive",
        "land", "touchdown", "takeoff", "take off", "departure", "depart", "block", "flight time", "how long",
        "runway", "gate", "stand", "taxi", "pushback", "push back", "boarding", "board", "door",
        "weather", "metar", "atis", "wind", "visibility", "ceiling", "cloud", "temperature", "qnh", "altimeter",
        "minimum", "minima", "decision", "approach", "loadsheet", "load sheet", "ofp", "flight plan", "route",
        "destination", "alternate", "origin", "callsign", "flight number", "tech log", "defect", "mel",
        "engine", "apu", "gear", "flap", "fms", "mcdu", "fcu", "gsx", "prosim", "phase", "time now", "zulu", "utc",
        "we have", "do we", "are we", "our ",
    ];

    /// <summary>True when the question is about this flight (strict path); false = small talk.
    /// Only meaningful with the small-talk switch on — without it every question is strict.</summary>
    public static bool IsFlightQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return true;
        }

        var text = " " + CommandMatcher.Normalize(question) + " ";
        foreach (var word in FlightWords)
        {
            // Three-letter tokens (fob, eta, pax, apu…) and the trailing-space ones ("our ")
            // match whole words only; longer ones match inside words ("land" → "landing").
            var needle = word.Trim();
            var whole = word.EndsWith(' ') || needle.Length <= 3;
            // "land" only at the start of a word ("land", "landing", "landed"): inside a word
            // it is the name of a country ("Finland", "Poland" - rc.21, a question about the
            // destination country took the strict path).
            if (needle == "land")
            {
                if (text.Contains(" land", StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (whole ? text.Contains(" " + needle + " ", StringComparison.Ordinal) : text.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Words that, together with a figure, make a small-talk sentence look like flight
    /// data — such a sentence is refused on the chat path (the guard).</summary>
    private static readonly string[] FlightDataWords =
    [
        "fuel", "tonne", "kilo", "feet", "knot", "flight level", "heading", "runway", "qnh", "altitude",
        "passenger", "zulu", "eta", "descent", "weight", "nautical", "mile",
    ];

    /// <summary>The chat path's per-sentence guard: a sentence about this flight with a figure
    /// in it is refused — the strict path is the only place figures about the flight come from.</summary>
    public static bool ChatSentenceAllowed(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence))
        {
            return true;
        }

        var digits = Llm.SpokenNumberText.ToDigits(sentence);
        if (!digits.Any(char.IsAsciiDigit))
        {
            return true;
        }

        var text = " " + CommandMatcher.Normalize(sentence) + " ";
        return !FlightDataWords.Any(w => text.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>The chat path's instructions: in character, light, general knowledge allowed,
    /// nothing about this flight — and a fixed escape line when the model finds the question
    /// is about the flight after all.</summary>
    public static string ChatSystemPrompt(string personaFragment)
        => (personaFragment ?? "")
            + "You are the First Officer of an Airbus A320, making conversation with the Captain on the "
            + "flight deck. The Captain asked something that is NOT about this flight: small talk, trivia, "
            + "a fun fact, a joke, an opinion. Answer in one or two short spoken sentences — friendly, a "
            + "little dry humour is fine, stay in character. You may use general knowledge. "
            + HedgeInstruction
            + "Plain English for text-to-speech: no markdown, no lists, no emoji. Never say anything about this flight's "
            + "fuel, weights, speeds, altitudes, times, weather, route or passengers, and never tell the "
            + "Captain to do anything. If the question turns out to be about this flight or the aircraft "
            + $"state, reply with exactly: \"{LetMeCheck}\" and nothing more."
            + Immersion.RegionFactCore.NoFalseHereInstruction;

    public static string ChatUserPrompt(string question) => "CAPTAIN SAYS: " + question + "\n\nReply now.";

    /// <summary>A place of this flight that a small-talk question names (flight of 2026-12-19:
    /// "Do you know any interesting facts about" the destination city - the chat path let the
    /// model answer from memory, and it told an invented story about the railway station).</summary>
    /// <param name="Name">The atlas name, as the Captain says it.</param>
    /// <param name="Title">The encyclopaedia title to ask for.</param>
    /// <param name="CountryName">The country of a town (for the disambiguation), else null.</param>
    /// <param name="Kind">How specific the place is; a town is before an area, an area before a country.</param>
    public sealed record ChatPlace(string Name, string Title, string? CountryName, ChatPlaceKind Kind = ChatPlaceKind.Town);

    /// <summary>The kinds of place of the atlas, the most specific first.</summary>
    public enum ChatPlaceKind
    {
        Town = 0,
        Area = 1,
        Country = 2,
    }

    /// <summary>The names the atlas has at one point of the flight: the big city, the nearest
    /// town, the region, the sea and the country. Pure.</summary>
    public static IReadOnlyList<ChatPlace> ChatPlaces(PlaceFix fix)
    {
        ArgumentNullException.ThrowIfNull(fix);
        var places = new List<ChatPlace>();
        var country = fix.Country?.Name?.Trim();
        foreach (var town in new[] { fix.Reference, fix.Nearest })
        {
            if (town?.Town.Name is { Length: > 0 } name)
            {
                places.Add(new ChatPlace(name.Trim(), name.Trim(), string.IsNullOrEmpty(country) ? null : country));
            }
        }

        foreach (var area in new[] { fix.Region, fix.Sea })
        {
            if (area?.Name is { Length: > 0 } name)
            {
                places.Add(new ChatPlace(name.Trim(), name.Trim(), null, ChatPlaceKind.Area));
            }
        }

        if (!string.IsNullOrEmpty(country))
        {
            // The same title the region facts ask for ("Georgia (country)").
            places.Add(new ChatPlace(country, Immersion.RegionFactCore.SourceTitle(fix) ?? country, null, ChatPlaceKind.Country));
        }

        return places;
    }

    /// <summary>The shortest name that counts: "Ob" or "Po" in a sentence is not a place question.</summary>
    internal const int ChatPlaceMinLength = 4;

    /// <summary>The place the question names: a name of the list as whole words in the
    /// question. When the question names more than one ("Oslo in Norway", flight of
    /// 2026-12-22: the answer was about Norway), the most specific wins - a town before a
    /// region or a sea, those before the country. A name that is part of a longer name of the
    /// question does not count ("Testville" in "New Testville", "Test" in "Test Hills").
    /// Of two of the same kind the longest wins, the first of the list on a tie.
    /// Null = the question names none: ordinary small talk. Pure.</summary>
    public static ChatPlace? NamedChatPlace(string question, IEnumerable<ChatPlace> places)
    {
        ArgumentNullException.ThrowIfNull(places);
        if (string.IsNullOrWhiteSpace(question))
        {
            return null;
        }

        var text = " " + CommandMatcher.Normalize(question) + " ";
        var named = new List<(ChatPlace Place, string Name)>();
        foreach (var place in places)
        {
            var name = CommandMatcher.Normalize(place.Name);
            if (name.Length >= ChatPlaceMinLength && text.Contains(" " + name + " ", StringComparison.Ordinal))
            {
                named.Add((place, name));
            }
        }

        ChatPlace? best = null;
        var bestLength = 0;
        foreach (var (place, name) in named)
        {
            var partOfALongerName = named.Any(other => other.Name.Length > name.Length
                && (" " + other.Name + " ").Contains(" " + name + " ", StringComparison.Ordinal));
            if (partOfALongerName)
            {
                continue;
            }

            if (best is null || place.Kind < best.Kind || (place.Kind == best.Kind && name.Length > bestLength))
            {
                best = place;
                bestLength = name.Length;
            }
        }

        return best;
    }

    /// <summary>For a question about a real place with no SOURCE text: the hedge alone
    /// ("say you're not sure rather than guess") did not stop an invented story on the flight
    /// of 2026-12-19.</summary>
    public const string NoInventInstruction =
        "The Captain asked about a real place (the PLACE line below). Say only facts about it that are widely "
        + "known and that you are certain of. Do not invent a story, a person, a name, a date or a number, and do "
        + "not add details to make it more interesting. If you are not certain, say in one sentence that you do "
        + "not know much about the place. ";

    /// <summary>The small-talk instructions for a question about a place of this flight: with a
    /// SOURCE text the facts come from that text only (the rule of the place answer and the
    /// region facts), without one the model is told not to invent. All the other rules of
    /// <see cref="ChatSystemPrompt"/> stay.</summary>
    public static string ChatPlaceSystemPrompt(string personaFragment, bool hasSource)
        => (personaFragment ?? "")
            + "You are the First Officer of an Airbus A320, making conversation with the Captain on the "
            + "flight deck. The Captain asked about a place on our flight (the PLACE line below), not about "
            + "the flight itself. Answer in one or two short spoken sentences — friendly, stay in character. "
            + (hasSource
                ? SourceOnlyInstruction + "If the SOURCE does not answer the question, say one sentence about the place from the SOURCE. " + NumbersAsWordsInstruction
                : NoInventInstruction + HedgeInstruction)
            + "Plain English for text-to-speech: no markdown, no lists, no emoji. Never say anything about this flight's "
            + "fuel, weights, speeds, altitudes, times, weather, route or passengers, and never tell the "
            + "Captain to do anything. If the question turns out to be about this flight or the aircraft "
            + $"state, reply with exactly: \"{LetMeCheck}\" and nothing more."
            + (hasSource ? "" : Immersion.RegionFactCore.NoFalseHereInstruction);

    public static string ChatPlaceUserPrompt(string question, string placeName, string? source)
        => "PLACE: " + placeName
            + (string.IsNullOrWhiteSpace(source) ? "" : "\nSOURCE: " + source)
            + "\n\nCAPTAIN SAYS: " + question + "\n\nReply now.";

    public static string SystemPrompt(string personaFragment)
        => (personaFragment ?? "")
            + "You are the First Officer of an Airbus A320 answering the Captain's question out loud. "
            + "Answer from the FACTS list below and from nothing else — never invent, estimate or "
            + "recall figures that are not in the list. If the facts do not answer the question, say "
            + $"exactly: \"{DontHaveThat}\" and nothing more. One or two short spoken sentences, plain "
            + "English for text-to-speech: no markdown, no lists, no headings, no preamble. Read "
            + "flight levels, headings, frequencies, runway numbers and QNH digit by digit; read "
            + "weights, distances, times and speeds normally ('six point two tonnes', 'one hundred "
            + "and forty knots'). Spell single letters as NATO words ('information Bravo'). "
            + "Say runway letters as words: L is 'left', R is 'right', C is 'center'; use the 'say:' "
            + "form given in the facts. Never "
            + "tell the Captain to do anything and never give an instruction to any system.";

    public static string UserPrompt(FoFactSheet sheet, string question)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        return "FACTS:\n" + (sheet.IsEmpty ? "(none available)" : sheet.Text)
            + "\n\nCAPTAIN ASKS: " + question + "\n\nAnswer now.";
    }

    public static string StrictUserPrompt(FoFactSheet sheet, string question)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        return UserPrompt(sheet, question).Replace("\n\nAnswer now.", "", StringComparison.Ordinal)
            + "\n\nUse ONLY these numbers, exactly as written, and no others: "
            + NumberVerifier.DescribeAllowed(sheet.AllowedNumbers)
            + $"\nIf you cannot answer with only those numbers, say exactly: \"{DontHaveThat}\"\n\nAnswer now.";
    }
}
