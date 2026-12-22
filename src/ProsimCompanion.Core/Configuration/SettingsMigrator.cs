using System.Text.Json.Nodes;

namespace ProsimCompanion.Core.Configuration;

/// <summary>
/// Stamps and upgrades the user settings file across application versions. Runs at startup
/// before the configuration system reads the file.
///
/// Note the division of labour: *additive* settings changes never need migration — every option
/// has a safe default and unknown JSON content is preserved on save. Migrations exist only for
/// *breaking* changes (renames, restructures, semantic changes), applied stepwise per version —
/// the same model that served Prosim2GSX through 33 config versions.
/// </summary>
public static class SettingsMigrator
{
    /// <summary>Version written by this build. Bump only alongside a new migration step.</summary>
    public const int CurrentVersion = 6;

    private const string VersionKey = "configVersion";

    /// <summary>
    /// Upgrades the settings file to <see cref="CurrentVersion"/> if it is older. Missing or
    /// unversioned files are treated as version 0. No write occurs when already current.
    /// </summary>
    /// <returns>The version the file was at before migration.</returns>
    /// <param name="file">The settings file.</param>
    /// <param name="notes">Gets one line for each old value that a step moved or dropped. The
    /// logger does not exist yet when this runs, so the caller writes the lines (INFO).</param>
    public static int Migrate(JsonSettingsFile file, ICollection<string>? notes = null)
        => Migrate(file, Path.Combine(AppContext.BaseDirectory, LegacyRotationsFolderName), Directory.Exists, notes);

    /// <summary>Testable core of <see cref="Migrate(JsonSettingsFile)"/>: the v3 step must
    /// know whether the pre-2026-10-13 rotations folder under the exe is really there.</summary>
    /// <param name="legacyRotationsFolder">Full path of the old "rotations" folder under the exe.</param>
    /// <param name="directoryExists">The probe for it (Directory.Exists in production).</param>
    /// <param name="notes">Gets one line for each old value that a step moved or dropped.</param>
    public static int Migrate(JsonSettingsFile file, string legacyRotationsFolder, Func<string, bool> directoryExists, ICollection<string>? notes = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(legacyRotationsFolder);
        ArgumentNullException.ThrowIfNull(directoryExists);

        var foundVersion = ReadVersion(file.Read());
        if (foundVersion >= CurrentVersion)
        {
            return foundVersion;
        }

        if (foundVersion < 5)
        {
            KeepTheFileOfBefore(file.Path, Version4BackupSuffix, notes);
        }
        else
        {
            // Version 6 takes one name away (the steering switch): the same copy as at 5.
            KeepTheFileOfBefore(file.Path, Version5BackupSuffix, notes);
        }

        file.Update(root =>
        {
            var version = ReadVersion(root);

            // Stepwise migration ladder. Each step upgrades exactly one version and must be
            // safe to run on a partial file.

            if (version < 2)
            {
                MigrateDepartureServicesToSteps(root);
                version = 2;
            }

            if (version < 3)
            {
                MigrateRotationsFolderDefault(root, keepLegacy: directoryExists(legacyRotationsFolder));
                version = 3;
            }

            if (version < 4)
            {
                RemoveRetiredListeningTone(root);
                version = 4;
            }

            if (version < 5)
            {
                RetiredFieldsMigration.Apply(root, notes ?? []);
                version = 5;
            }

            if (version < 6)
            {
                MigrateSteeringSwitchToMode(root, notes);
                version = 6;
            }

            _ = version;
            root[VersionKey] = CurrentVersion;
        });

        return foundVersion;
    }

    /// <summary>The name part of the copy that is made before the version 5 step.</summary>
    public const string Version4BackupSuffix = ".v4.bak";

    /// <summary>
    /// Version 5 removes 18 old names from the file (<see cref="RetiredFieldsMigration"/>). The
    /// file as it was is copied one time to <c>settings.json.v4.bak</c> beside it, so a pilot
    /// (or a support ticket) can see the old values. A copy that is there already is kept: a
    /// second upgrade must not replace the first backup. The secrets in it are in the same
    /// form as in the file. A copy that cannot be made does not stop the start.
    /// </summary>
    private static void KeepTheFileOfBefore(string path, string suffix, ICollection<string>? notes)
    {
        if (!File.Exists(path))
        {
            return; // a new installation: nothing to keep
        }

        var name = Path.GetFileName(path) + suffix;
        try
        {
            var backup = path + suffix;
            if (File.Exists(backup))
            {
                notes?.Add($"the settings file of before this version is in {name} (it was there already, not written again)");
                return;
            }

            File.Copy(path, backup);
            notes?.Add($"the settings file of before this version is kept as {name}, in the same folder");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes?.Add($"the backup {name} could not be written ({ex.GetType().Name}); the settings are migrated without it");
        }
    }

    /// <summary>The name part of the copy that is made before the version 6 step (a file
    /// that was at version 5).</summary>
    public const string Version5BackupSuffix = ".v5.bak";

    /// <summary>The switch of rc.21 that version 6 moves.</summary>
    public const string RetiredSteeringSwitch = "removeHighSpeedNosewheelSteering";

    /// <summary>v5 → v6 (2026-12-22, rc.22 EC): the switch
    /// <c>steering.removeHighSpeedNosewheelSteering</c> becomes the choice
    /// <c>steering.msfsNosewheelSteering</c>. On → "removeAbove130" (the same behaviour);
    /// off or not there → nothing is written (Off is the default). The old name goes. A
    /// choice that is in the file already is kept.</summary>
    private static void MigrateSteeringSwitchToMode(JsonObject root, ICollection<string>? notes)
    {
        if (root[SteeringOptions.SectionName] is not JsonObject steering || !steering.ContainsKey(RetiredSteeringSwitch))
        {
            return;
        }

        var on = steering[RetiredSteeringSwitch] is JsonValue value
            && ((value.TryGetValue<bool>(out var flag) && flag)
                || (value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) && parsed));
        steering.Remove(RetiredSteeringSwitch);
        if (on && steering["msfsNosewheelSteering"] is null)
        {
            steering["msfsNosewheelSteering"] = "removeAbove130";
            notes?.Add("steering.removeHighSpeedNosewheelSteering (on) is now steering.msfsNosewheelSteering = removeAbove130");
        }
        else
        {
            notes?.Add("steering.removeHighSpeedNosewheelSteering is removed (the setting is now steering.msfsNosewheelSteering)");
        }
    }

    private const string LegacyRotationsFolderName = "rotations";

    /// <summary>v2 → v3 (2026-10-13): <c>day.rotationsFolder</c> "rotations" — the old default,
    /// a folder under the exe nothing ever created — becomes "" = the per-user
    /// <c>%LOCALAPPDATA%\ProsimCompanion\config\rotations</c> the app now seeds. A custom
    /// folder is kept. So is "rotations" while that folder really exists under the exe
    /// (a pilot who made it and put plans there must not lose them to the empty seeded
    /// folder; review 2026-10-13) — <see cref="Day.RotationLoader.ResolveFolder(string?)"/>
    /// then keeps honouring it until it is gone.</summary>
    private static void MigrateRotationsFolderDefault(JsonObject root, bool keepLegacy)
    {
        if (!keepLegacy
            && root["day"] is JsonObject day
            && day["rotationsFolder"] is JsonValue value
            && value.TryGetValue<string>(out var folder)
            && string.Equals(folder.Trim().Trim('"'), LegacyRotationsFolderName, StringComparison.OrdinalIgnoreCase))
        {
            day["rotationsFolder"] = "";
        }
    }

    /// <summary>v3 → v4 (2026-11-03, issue #232): <c>speech.listeningTone</c> is dropped. The
    /// property was imported from Prosim2FO and written by every save, but nothing ever
    /// played a tone or read it, and it had no settings control; removing it from the file
    /// keeps the unknown-property report quiet for a file the app wrote itself.</summary>
    private static void RemoveRetiredListeningTone(JsonObject root)
    {
        if (root[SpeechOptions.SectionName] is JsonObject speech)
        {
            speech.Remove("listeningTone");
        }
    }

    private static int ReadVersion(JsonObject root)
        => root[VersionKey] is JsonValue value && value.TryGetValue<int>(out var version) ? version : 0;

    /// <summary>
    /// v1 → v2: <c>gsx.departureServiceOrder</c> + <c>concurrentServices</c> + <c>boardingAfter</c>
    /// become the ordered <c>gsx.departureServices</c> step list (per-service activation, the
    /// Prosim2GSX model). Order is preserved; concurrent maps to AfterCalled, sequential to
    /// AfterPrevCompleted, and Boarding always becomes AfterAllCompleted — a non-empty
    /// boardingAfter list has no exact equivalent (the old semantics "board once just these
    /// finish") and maps to the conservative board-after-all.
    /// </summary>
    private static void MigrateDepartureServicesToSteps(JsonObject root)
    {
        if (root["gsx"] is not JsonObject gsx)
        {
            return;
        }

        var order = gsx["departureServiceOrder"] as JsonArray;
        var concurrent = gsx["concurrentServices"] is JsonValue c && c.TryGetValue<bool>(out var flag) ? flag : true;

        if (gsx["departureServices"] is null && order is { Count: > 0 })
        {
            var steps = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in order)
            {
                var id = (string?)entry;
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                {
                    continue;
                }

                var activation = id.Equals("Boarding", StringComparison.OrdinalIgnoreCase)
                    ? "afterAllCompleted"
                    : concurrent ? "afterCalled" : "afterPrevCompleted";
                steps.Add(new JsonObject
                {
                    ["service"] = id,
                    ["activation"] = activation,
                    ["constraint"] = "always",
                });
            }

            gsx["departureServices"] = steps;
        }

        gsx.Remove("departureServiceOrder");
        gsx.Remove("concurrentServices");
        gsx.Remove("boardingAfter");
    }
}
