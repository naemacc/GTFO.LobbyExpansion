using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using SNetwork;

namespace GTFO.LobbyExpansion.Compatibility;

/**
 * PlayerSync.StaminaSync.HandlePacket() dereferences sender.Lookup without a null check. The sender
 * may be absent when a stamina packet arrives during leave/rejoin. This patch applies AmmoSync's
 * null-check pattern through reflection, since StaminaSync has no compile-time reference.
 */
public class PlayerSyncPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "io.takina.gtfo.PlayerSync";
    private const bool VerboseLogging = false;

    public static PlayerSyncPatch Instance { get; } = new();

    private PlayerSyncPatch() { }

    public bool ShouldApply()
    {
        return BepInExUtil.IsPluginLoaded(PluginGuid);
    }

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(PlayerSyncPatch), static () => VerboseLogging);

        try
        {
            var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
            var assembly = pluginInstance.GetType().Assembly;

            var staminaSyncType = ReflectionUtil.GetRequiredTypeByName("StaminaSync", assembly);

            var original = AccessTools.Method(
                staminaSyncType,
                "HandlePacket",
                [typeof(byte[]), typeof(SNet_Player)]) ?? throw new MissingMethodException($"Unable to find {staminaSyncType.FullName}::HandlePacket(byte[], SNet_Player).");
            var prefix = AccessTools.Method(typeof(PlayerSyncPatch), nameof(StaminaSync__HandlePacket__Prefix));
            harmony.Patch(original, prefix: new HarmonyMethod(prefix));

            CompatibilityPatchLog.Verbose(nameof(PlayerSyncPatch), $"Patched {staminaSyncType.FullName}::HandlePacket(byte[], SNet_Player) to ignore unresolved senders safely.");
        }
        catch (Exception ex)
        {
            L.Error($"{nameof(PlayerSyncPatch)}.Apply() failed: {ex}");
            throw;
        }
    }

    // Skips the original entirely when sender couldn't be resolved, instead of letting it
    // NullReferenceException on sender.Lookup. Mirrors AmmoSync's own (correct) null-check.
    [HarmonyWrapSafe]
    private static bool StaminaSync__HandlePacket__Prefix(SNet_Player? sender)
    {
        if (sender is not null)
            return true; // let the original run as normal

        L.Warning($"{nameof(PlayerSyncPatch)}: dropped a StaminaSync packet with an unresolved sender (likely a leave/rejoin race).");
        return false; // skip the original, avoid the NRE
    }
}
