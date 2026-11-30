using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using SNetwork;
using System.Collections;
using System.Reflection;

namespace GTFO.LobbyExpansion.Compatibility;

#pragma warning disable S101

/**
 * OptionalNetworkAPI tracks bots in dictionaries keyed by Lookup. An interrupted bot removal can
 * leave stale entries, so OnAddPlayer() throws when a bot reuses that Lookup. Before adding a bot,
 * this patch clears any existing player/bot entry for the incoming Lookup. Human-player entries
 * remain untouched because SNet_SessionHub removal is reliable for them.
 */
public class OptionalNetworkAPIPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "Dinorush.OptionalNetworkAPI";
    private const bool VerboseLogging = false;

    public static OptionalNetworkAPIPatch Instance { get; } = new();

    private FieldInfo? _playersField;
    private FieldInfo? _botsField;

    private OptionalNetworkAPIPatch() { }

    public bool ShouldApply()
    {
        return BepInExUtil.IsPluginLoaded(PluginGuid);
    }

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(OptionalNetworkAPIPatch), static () => VerboseLogging);

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var assembly = pluginInstance.GetType().Assembly;

        var modManagerType = ReflectionUtil.GetRequiredTypeByName("ModManager", assembly);

        _playersField = AccessTools.Field(modManagerType, "_players") ?? throw new MissingFieldException($"Unable to find {modManagerType.FullName}._players.");

        _botsField = AccessTools.Field(modManagerType, "_bots") ?? throw new MissingFieldException($"Unable to find {modManagerType.FullName}._bots.");

        var onAddPlayer = AccessTools.Method(modManagerType, "OnAddPlayer") ?? throw new MissingMethodException($"Unable to find {modManagerType.FullName}.OnAddPlayer(SNet_Player).");
        var prefix = AccessTools.Method(typeof(OptionalNetworkAPIPatch), nameof(OnAddPlayer_Prefix));
        harmony.Patch(onAddPlayer, prefix: new HarmonyMethod(prefix));

        CompatibilityPatchLog.Verbose(nameof(OptionalNetworkAPIPatch), $"Patched OptionalNetworkAPI bot registration to clear stale tracking entries before re-adding.");
    }

    [HarmonyWrapSafe]
    private static void OnAddPlayer_Prefix(SNet_Player player)
    {
        if (!player.IsBot)
            return; // real players go through SNet_SessionHub.OnLeftLobby reliably - leave them alone

        var lookup = player.Lookup;

        ClearStaleEntry(Instance._playersField, lookup);
        ClearStaleEntry(Instance._botsField, lookup);
    }

    private static void ClearStaleEntry(FieldInfo? field, ulong lookup)
    {
        if (field?.GetValue(null) is not IDictionary dict)
            return;

        if (!dict.Contains(lookup))
            return;

        L.Warning(
            $"{nameof(OptionalNetworkAPIPatch)}: clearing a stale bot entry (lookup {lookup}) from OptionalNetworkAPI's " +
            "tracking before re-adding it - likely left behind by an interrupted bot removal elsewhere.");
        dict.Remove(lookup);
    }
}
