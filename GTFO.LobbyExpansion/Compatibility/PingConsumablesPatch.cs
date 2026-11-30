using BepInEx.Logging;
using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using System.Linq;
using System.Reflection;

namespace GTFO.LobbyExpansion.Compatibility;

/**
 * PingConsumables repeatedly emits routine pickup diagnostics at Info level. This patch filters
 * those repetitive messages at DiskLogListener, scoped to the mod's own logger, without affecting
 * other mods or the startup/cleanup diagnostics that remain useful.
 */
public class PingConsumablesPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "PingConsumables";
    private const bool VerboseLogging = false;

    public static PingConsumablesPatch Instance { get; } = new();

    // Substrings identifying the two specific recurring log lines to suppress. Add more here
    // if other messages turn out to be similarly spammy - everything else stays untouched.
    private static readonly string[] SpammyMessageSubstrings =
    [
        "spawnnode and locatorbeacon position",
        "removed from terminals as it was picked up",
    ];

    private FieldInfo? _loggerField;

    private PingConsumablesPatch() { }

    public bool ShouldApply()
    {
        return BepInExUtil.IsPluginLoaded(PluginGuid);
    }

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(PingConsumablesPatch), static () => VerboseLogging);

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var pluginType = pluginInstance.GetType();

        _loggerField = AccessTools.Field(pluginType, "L") ?? throw new MissingFieldException($"Unable to find {pluginType.FullName}.L; PingConsumables' internals may have changed.");

        var logEventMethod = AccessTools.Method(typeof(DiskLogListener), nameof(DiskLogListener.LogEvent)) ?? throw new MissingMethodException("Unable to find DiskLogListener.LogEvent(object, LogEventArgs).");
        var prefix = AccessTools.Method(typeof(PingConsumablesPatch), nameof(LogEvent_Prefix));
        harmony.Patch(logEventMethod, prefix: new HarmonyMethod(prefix));

        CompatibilityPatchLog.Verbose(nameof(PingConsumablesPatch), $"Installed the scoped LogOutput filter for {SpammyMessageSubstrings.Length} recurring PingConsumables messages.");
    }

    [HarmonyWrapSafe]
    private static bool LogEvent_Prefix(LogEventArgs eventArgs)
    {
        if (eventArgs.Level != LogLevel.Info)
            return true; // only Info-level spam is the problem here

        var pingConsumablesLogger = (ManualLogSource?)Instance._loggerField!.GetValue(null);
        if (!ReferenceEquals(eventArgs.Source, pingConsumablesLogger))
            return true; // not PingConsumables' logger - leave every other mod's logging alone

        var text = eventArgs.Data?.ToString() ?? "";
        var matchedMessage = SpammyMessageSubstrings.FirstOrDefault(substring => text.Contains(substring));
        if (matchedMessage is not null)
        {
            CompatibilityPatchLog.Verbose(nameof(PingConsumablesPatch), $"Suppressed recurring PingConsumables log containing '{matchedMessage}'.");
            return false; // skip writing this line to the log file
        }

        return true; // everything else (cleanup notice, per-level setup summary) stays visible
    }
}
