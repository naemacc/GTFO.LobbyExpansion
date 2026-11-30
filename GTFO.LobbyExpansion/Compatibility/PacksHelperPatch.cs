// Credit to Dinorush for a large part of the fix.

using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using System.Linq;

namespace GTFO.LobbyExpansion.Compatibility;

public class PacksHelperPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "Localia.PacksHelper";
    private const bool VerboseLogging = false;

    public bool ShouldApply()
    {
        return BepInExUtil.IsPluginLoaded(PluginGuid);
    }

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(PacksHelperPatch), static () => VerboseLogging);

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var types = pluginInstance.GetType().Assembly.GetTypes();
        var managerType = types.FirstOrDefault(t => t.Name.Equals("PH_Manager", StringComparison.OrdinalIgnoreCase));

        if (managerType is null)
        {
            L.Error($"Could not apply PacksHelper patch: {nameof(managerType)} was null.");

            return;
        }

        PatchManagerType(managerType);
        CompatibilityPatchLog.Verbose(nameof(PacksHelperPatch), $"Applied PacksHelper player-array expansion for {PluginConfig.MaxPlayers} slots.");
    }

    protected static void PatchManagerType(Type managerType)
    {
        ReflectionUtil.SetStaticField(managerType, "health", new string[PluginConfig.MaxPlayers]);
        ReflectionUtil.SetStaticField(managerType, "standard", new string[PluginConfig.MaxPlayers]);
        ReflectionUtil.SetStaticField(managerType, "special", new string[PluginConfig.MaxPlayers]);
        ReflectionUtil.SetStaticField(managerType, "tool", new string[PluginConfig.MaxPlayers]);
        ReflectionUtil.SetStaticField(managerType, "ori_all_info", new string[PluginConfig.MaxPlayers]);
        ReflectionUtil.SetStaticField(managerType, "now_show_info", new string[PluginConfig.MaxPlayers]);
    }
}
