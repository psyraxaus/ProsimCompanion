using System.Text.Json.Nodes;

namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// Settings version 4 → 5 (1.0.0-rc.20, 2026-12-19): the 18 old fields that the app read only
/// as a fallback are gone from the options classes. This step moves each value that the file
/// still has to the field that replaced it, then removes the old name from the file:
/// <list type="bullet">
/// <item><c>gsx.autoPca</c> → <c>gsx.pcaMode</c> ("always").</item>
/// <item>the eight flat push-to-talk fields of <c>speech</c> → <c>speech.pttBinding</c> and
/// <c>speech.atcMuteBinding</c>.</item>
/// <item><c>briefing.llmWakeOnLan</c> → a row of <c>wakeOnLan.targets</c>.</item>
/// <item><c>mixer.host</c> / <c>port</c> / <c>token</c> / <c>panelStrips</c> / <c>panelBuses</c>
/// → <c>mixer.agents[0]</c>.</item>
/// </list>
/// The new field wins when it has a value: the old value is dropped and a note says so. A
/// note never has a token in it. Before this step the settings pages moved the values on
/// their first visit (and the services read the old fields until then); a pilot who never
/// opened the page still had the old shape, so the move is done here for each file.
/// </summary>
internal static class RetiredFieldsMigration
{
    public static void Apply(JsonObject root, ICollection<string> notes)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(notes);
        Pca(root, notes);
        if (Find(root, SpeechOptions.SectionName) is JsonObject speech)
        {
            Binding(speech, "pttBinding", "pttKey", "pttJoystickDevice", "pttJoystickButton", "pttJoystickDeviceName", notes);
            Binding(speech, "atcMuteBinding", "atcMuteKey", "atcMuteJoystickDevice", "atcMuteJoystickButton", "atcMuteJoystickDeviceName", notes);
        }

        Wake(root, notes);
        Mixer(root, notes);
    }

    private static void Pca(JsonObject root, ICollection<string> notes)
    {
        if (Find(root, GsxOptions.SectionName) is not JsonObject gsx || Take(gsx, "autoPca") is not { } old)
        {
            return;
        }

        if (!Flag(old))
        {
            return; // off: an empty gsx.pcaMode means "never" now, the same result
        }

        if (Text(Find(gsx, "pcaMode")).Length > 0)
        {
            notes.Add("gsx.autoPca (on) is dropped: gsx.pcaMode has a value");
            return;
        }

        Set(gsx, "pcaMode", "always");
        notes.Add("gsx.autoPca (on) is now gsx.pcaMode 'always'");
    }

    /// <summary>The rule the Speech page had (SpeechPageRules.MigrateLegacyBindings): a
    /// joystick button wins over a key, because the hardware button was the deliberate
    /// choice. A button with no device and no device name never matched, so the key is used.</summary>
    private static void Binding(JsonObject speech, string binding, string keyName, string deviceName, string buttonName, string productName, ICollection<string> notes)
    {
        var key = Text(Take(speech, keyName)).Trim();
        var device = Number(Take(speech, deviceName));
        var button = Number(Take(speech, buttonName));
        var product = Text(Take(speech, productName));
        var joystick = button is not null && (device is not null || product.Trim().Length > 0);
        if (key.Length == 0 && !joystick)
        {
            return;
        }

        var old = joystick && key.Length > 0 ? $"speech.{keyName} and the joystick button" : joystick ? $"the joystick button of speech.{buttonName}" : $"speech.{keyName}";
        if (Find(speech, binding) is JsonObject existing && Text(Find(existing, "kind")).Length > 0)
        {
            notes.Add($"{old} is dropped: speech.{binding} has a value");
            return;
        }

        var moved = joystick
            ? new JsonObject { ["kind"] = "joystickButton", ["key"] = "", ["joystickDevice"] = device, ["joystickDeviceName"] = product, ["button"] = button }
            : new JsonObject { ["kind"] = "keyboard", ["key"] = key, ["joystickDevice"] = null, ["joystickDeviceName"] = "", ["button"] = null };
        Set(speech, binding, moved);
        notes.Add(joystick && key.Length > 0
            ? $"the joystick button is now speech.{binding}; speech.{keyName} is dropped (one binding, the button wins)"
            : $"{old} is now speech.{binding}");
    }

    private static void Wake(JsonObject root, ICollection<string> notes)
    {
        if (Find(root, BriefingOptions.SectionName) is not JsonObject briefing || Take(briefing, "llmWakeOnLan") is not JsonObject old)
        {
            return;
        }

        var mac = Text(Find(old, "macAddress")).Trim();
        if (mac.Length == 0)
        {
            return;
        }

        var wake = JsonSettingsFile.GetOrCreateSection(root, WakeTargetsOptions.SectionName);
        if (Find(wake, "targets") is not JsonArray targets)
        {
            targets = [];
            Set(wake, "targets", targets);
        }

        if (targets.OfType<JsonObject>().Any(t => string.Equals(CleanMac(Text(Find(t, "macAddress"))), CleanMac(mac), StringComparison.OrdinalIgnoreCase)))
        {
            notes.Add("briefing.llmWakeOnLan is dropped: wakeOnLan.targets has a row with this MAC address");
            return;
        }

        var enabled = Find(old, "enabled") is { } flag && Flag(flag);
        var broadcast = Text(Find(old, "broadcastAddress")).Trim();
        targets.Add(new JsonObject
        {
            ["name"] = "Language-model PC",
            ["enabled"] = enabled,
            ["macAddress"] = mac,
            ["broadcastAddress"] = broadcast.Length > 0 ? broadcast : "255.255.255.255",
            ["port"] = Number(Find(old, "port")) ?? 9,
        });
        notes.Add($"briefing.llmWakeOnLan is now a row of wakeOnLan.targets ({(enabled ? "on" : "off, as it was")})");
    }

    private static void Mixer(JsonObject root, ICollection<string> notes)
    {
        if (Find(root, MixerOptions.SectionName) is not JsonObject mixer)
        {
            return;
        }

        var host = Text(Take(mixer, "host")).Trim();
        var port = Number(Take(mixer, "port"));
        var token = Take(mixer, "token");
        var strips = Take(mixer, "panelStrips") as JsonArray;
        var buses = Take(mixer, "panelBuses") as JsonArray;
        if (host.Length == 0)
        {
            return; // no agent was set up: a token or a panel list with no host did nothing
        }

        if (Find(mixer, "agents") is JsonArray { Count: > 0 })
        {
            notes.Add("mixer.host (the old single agent) is dropped: mixer.agents has a row");
            return;
        }

        Set(mixer, "agents", new JsonArray(new JsonObject
        {
            ["name"] = MixerAgentOptions.LegacyName,
            ["enabled"] = true,
            ["host"] = host,
            ["port"] = port ?? 5088,
            ["token"] = Text(token), // as it is in the file (protected or plain; the write protects a plain one)
            ["panelStrips"] = strips ?? [],
            ["panelBuses"] = buses ?? [],
        }));
        notes.Add($"mixer.host, port, token and the panel lists are now the agent '{MixerAgentOptions.LegacyName}' in mixer.agents");
    }

    /// <summary>The configuration binder ignores the case of a name, so a hand-edited "AutoPca" counts.</summary>
    private static JsonNode? Find(JsonObject parent, string name)
        => parent.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>Removes the property and returns its value (null when it is not there or is null).</summary>
    private static JsonNode? Take(JsonObject parent, string name)
    {
        var found = parent.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));
        if (found.Key is null)
        {
            return null;
        }

        parent.Remove(found.Key);
        return found.Value;
    }

    /// <summary>Writes to the name the file has (any case), or to the camelCase name.</summary>
    private static void Set(JsonObject parent, string name, JsonNode? value)
    {
        var existing = parent.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Key;
        parent[existing ?? name] = value;
    }

    private static string Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static bool Flag(JsonNode node)
        => node is JsonValue value
           && (value.TryGetValue<bool>(out var flag) ? flag : value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) && parsed);

    private static int? Number(JsonNode? node)
        => node is not JsonValue value ? null
            : value.TryGetValue<int>(out var number) ? number
            : value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed) ? parsed : null;

    private static string CleanMac(string mac)
        => mac.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim();
}
