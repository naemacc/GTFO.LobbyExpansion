using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Player;
using SNetwork;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using static Player.PlayerBotActionBase.Descriptor;

namespace GTFO.LobbyExpansion.Compatibility;

/**
 * ZombifiedInitiative caches each bot's PlayerAgent in ZombieComp.Initialize(). If the agent is
 * destroyed or another Update() dependency is missing, its component can flood the log with
 * NullReferenceExceptions. This patch disables orphaned or failing components and also networks
 * sentry-mode changes from non-host clients to the host. Sentry changes use ZINetInfo FUNC 6 and
 * reset movement status when re-enabling movement.
 */
public class ZombifiedInitiativePatch : IModCompatibilityPatch
{
    public const string PluginGuid = "com.hirnukuono.zombified_initiative";
    private const bool VerboseLogging = false;

    public static ZombifiedInitiativePatch Instance { get; } = new();

    private Type? _zombieCompType;

    private FieldInfo? _myselfField;

    // --- Sentry mode networking fix ---
    private const int SentryModeFunc = 6; // ZombifiedInitiative's own ZINetInfo.FUNC uses 0-5; 6 is unused.
    private const int AllBotsSlotSentinel = 8; // matches ZombifiedInitiative's own "AllBots" convention.

    private ConstructorInfo? _zinetInfoCtor;
    private FieldInfo? _botTableField;
    private FieldInfo? _allowedMoveField;
    private FieldInfo? _followActionField;
    private FieldInfo? _travelActionField;
    private MethodInfo? _invokeEventMethod;

    private static Dictionary<string, bool>? _allowedMoveSnapshot;

    private ZombifiedInitiativePatch() { }

    public bool ShouldApply()
    {
        return BepInExUtil.IsPluginLoaded(PluginGuid);
    }

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(ZombifiedInitiativePatch), static () => VerboseLogging);

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var assembly = pluginInstance.GetType().Assembly;

        _zombieCompType = ReflectionUtil.GetRequiredTypeByName("ZombieComp", assembly);

        _myselfField = AccessTools.Field(_zombieCompType, "myself");
        L.Assert(_myselfField is not null, $"{nameof(_myselfField)} is null.");

        ApplyPatches(harmony);

        try
        {
            ApplySentryModeNetworkingFix(harmony, assembly);
            CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Applied sentry-mode networking compatibility patches.");
        }
        catch (Exception ex)
        {
            // Non-fatal: the orphaned-ZombieComp fix above still works either way. Sentry mode
            // just goes back to being host-only if this fails.
            L.Error($"{nameof(ZombifiedInitiativePatch)}: sentry mode networking fix failed, sentry mode will remain host-only: {ex}");
        }
    }

    protected void ApplyPatches(Harmony harmony)
    {
        // Patched manually since we don't have a reference to the ZombieComp type at compile time.
        var original = AccessTools.Method(_zombieCompType, "Update") ?? throw new MissingMethodException($"Unable to find {nameof(_zombieCompType)}::Update().");
        var prefix = AccessTools.Method(typeof(ZombifiedInitiativePatch), nameof(ZombieComp__Update__Prefix));
        var finalizer = AccessTools.Method(typeof(ZombifiedInitiativePatch), nameof(ZombieComp__Update__Finalizer));
        harmony.Patch(original, prefix: new HarmonyMethod(prefix), finalizer: new HarmonyMethod(finalizer));

        CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Patched {_zombieCompType?.FullName}::Update() to stop orphaned and failing bot components.");
    }

    [HarmonyWrapSafe]
    private static bool ZombieComp__Update__Prefix(object __instance)
    {
        if (Instance._zombieCompType is null)
        {
            L.Error($"Update prefix can't run; {nameof(_zombieCompType)} is null.");

            return true; // let the original run; nothing else we can safely do
        }

        if (!Instance._zombieCompType.IsInstanceOfType(__instance))
        {
            L.Error(
                $"Update prefix was passed an instance that is NOT an instance of {nameof(_zombieCompType)} type? It was of type {__instance.GetType().FullName}");

            return true;
        }

        if (Instance._myselfField is null)
        {
            L.Error($"Update prefix can't run; {nameof(_myselfField)} is null.");

            return true;
        }

        var myself = Instance._myselfField.GetValue(__instance);

        // UnityEngine.Object overloads == to report true for destroyed native objects even
        // when the managed reference isn't C# null, so we have to go through that operator
        // (the same way ZombieComp's own Initialize() does its null check) rather than a plain
        // `myself is null` check.
        var isDestroyed = myself is null || (UnityEngine.Object)myself == null;

        if (!isDestroyed)
            return true; // myself is still a live PlayerAgent, let the original Update() run

        // The PlayerAgent this bot's ZombieComp was attached to no longer exists. Disable the
        // orphan rather than destroying it: ZombieComp.OnDestroy() dereferences the same agent.
        L.Warning("Disabling orphaned ZombieComp whose PlayerAgent no longer exists.");
        DisableZombieComp(__instance);

        return false; // skip the original Update()
    }

    private static Exception? ZombieComp__Update__Finalizer(Exception? __exception, object __instance)
    {
        if (__exception is not NullReferenceException)
            return __exception;

        DisableZombieComp(__instance);
        L.Warning($"Disabled ZombieComp after a NullReferenceException in Update: {__exception}");
        return null;
    }

    private static void DisableZombieComp(object instance)
    {
        if (instance is UnityEngine.Behaviour component && component != null)
            component.enabled = false;
    }

    // Patched manually since ZombieComp/ZombifiedInitiative/ZINetInfo aren't referenced at
    // compile time. GTFO.API.NetworkAPI lives in a separate shared library ZombifiedInitiative
    // depends on, not its own assembly, so it's located across the whole AppDomain instead.
    private void ApplySentryModeNetworkingFix(Harmony harmony, Assembly zombifiedAssembly)
    {
        var zombifiedInitiativeType = ReflectionUtil.GetRequiredTypeByName("ZombifiedInitiative", zombifiedAssembly);

        _botTableField = AccessTools.Field(zombifiedInitiativeType, "BotTable");
        RequireMember(_botTableField, nameof(_botTableField));

        // ZINetInfo is intentionally a private nested type required by the network compatibility patch.
#pragma warning disable S3011
        var zinetInfoType = zombifiedInitiativeType.GetNestedType("ZINetInfo", BindingFlags.Public | BindingFlags.NonPublic);
#pragma warning restore S3011
        if (zinetInfoType is null)
            throw new TypeLoadException("Unable to find ZombifiedInitiative.ZINetInfo.");

        _zinetInfoCtor = zinetInfoType.GetConstructor([typeof(int), typeof(int), typeof(int), typeof(int), typeof(int)]) ?? throw new MissingMethodException("Unable to find ZINetInfo(int,int,int,int,int) constructor.");
        _allowedMoveField = AccessTools.Field(_zombieCompType, "allowedmove");
        RequireMember(_allowedMoveField, nameof(_allowedMoveField));

        _followActionField = AccessTools.Field(_zombieCompType, "followaction");
        RequireMember(_followActionField, nameof(_followActionField));

        _travelActionField = AccessTools.Field(_zombieCompType, "travelaction");
        RequireMember(_travelActionField, nameof(_travelActionField));

        var networkApiType = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("GTFO.API.NetworkAPI"))
            .FirstOrDefault(t => t is not null) ?? throw new TypeLoadException("Unable to find GTFO.API.NetworkAPI in any loaded assembly.");
        var invokeEventGeneric = networkApiType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "InvokeEvent" && m.IsGenericMethodDefinition)
            .FirstOrDefault(m =>
            {
                // NetworkAPI has 3 overloads of InvokeEvent<T> (broadcast, single-target,
                // multi-target SNet_Player list) - all generic, all named the same. Match the
                // broadcast one specifically: (string, T, SNet_ChannelType), 3 parameters,
                // last one SNet_ChannelType. Matching by name alone risks reflection picking
                // whichever overload GetMethods() happens to enumerate first.
                var parameters = m.GetParameters();
                return parameters.Length == 3
                    && parameters[0].ParameterType == typeof(string)
                    && parameters[2].ParameterType == typeof(SNet_ChannelType);
            }) ?? throw new MissingMethodException("Unable to find GTFO.API.NetworkAPI.InvokeEvent<T>(string, T, SNet_ChannelType).");
        _invokeEventMethod = invokeEventGeneric.MakeGenericMethod(zinetInfoType);

        var zombieControllerType = ReflectionUtil.GetRequiredTypeByName("ZombieController", zombifiedAssembly);
        var receiveZinetInfo = AccessTools.Method(zombieControllerType, "ReceiveZINetInfo");
        RequireMember(receiveZinetInfo, nameof(receiveZinetInfo));

        var playConfirmSound = AccessTools.Method(typeof(CommunicationMenu), "PlayConfirmSound");
        RequireMember(playConfirmSound, nameof(playConfirmSound));

        harmony.Patch(playConfirmSound,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ZombifiedInitiativePatch), nameof(PlayConfirmSound_Prefix))),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(ZombifiedInitiativePatch), nameof(PlayConfirmSound_Postfix))));

        harmony.Patch(receiveZinetInfo,
            postfix: new HarmonyMethod(AccessTools.Method(typeof(ZombifiedInitiativePatch), nameof(ReceiveZINetInfo_Postfix))));
        CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Installed sentry-mode command forwarding and host-side reception patches.");
    }

    private static void RequireMember(object? member, string memberName)
    {
        if (member is null)
            throw new MissingMemberException($"Unable to find {memberName}; ZombifiedInitiative's internals may have changed.");
    }

    // Component.GetComponent(Il2CppSystem.Type) returns a wrapper whose C# reflection type is
    // UnityEngine.Component - not ZombieComp - even though the underlying native object really
    // is one. FieldInfo.GetValue/SetValue check the object's actual C# type, so calling them
    // directly on that wrapper throws "Field 'X' ... is not a field on the target object which
    // is of type 'UnityEngine.Component'". Every other mod's decompiled source we've looked at
    // handles this by calling .Cast<T>()/.TryCast<T>() right after GetComponent - this does the
    // same thing reflectively, producing a wrapper of the actual ZombieComp type that field
    // reflection can work with.
    private static object? GetZombieComp(PlayerAIBot bot)
    {
        var component = ((UnityEngine.Component)bot).GetComponent(Il2CppType.From(Instance._zombieCompType!));
        if (component is null)
            return null;

        var tryCast = typeof(Il2CppObjectBase)
            .GetMethod("TryCast", BindingFlags.Public | BindingFlags.Instance)
            ?.MakeGenericMethod(Instance._zombieCompType!);

        return tryCast?.Invoke(component, null);
    }

    private static Dictionary<string, bool> SnapshotAllowedMove()
    {
        var result = new Dictionary<string, bool>();
        var botTable = (Dictionary<string, PlayerAIBot>)Instance._botTableField!.GetValue(null)!;

        foreach (var (name, bot) in botTable)
        {
            var zombieComp = GetZombieComp(bot);
            if (zombieComp is null)
                continue;

            result[name] = (bool)Instance._allowedMoveField!.GetValue(zombieComp)!;
        }

        return result;
    }

    [HarmonyWrapSafe]
    private static void PlayConfirmSound_Prefix()
    {
        _allowedMoveSnapshot = SnapshotAllowedMove();
        CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Captured sentry-mode state for {_allowedMoveSnapshot.Count} bots before command handling.");
    }

    // Diffs allowedmove before/after the original ran. Any bot whose flag changed just had
    // sentry mode toggled locally by the original code - if we're the host that's already
    // authoritative and nothing more is needed; if not, forward it so the host actually acts on it.
    [HarmonyWrapSafe]
    private static void PlayConfirmSound_Postfix()
    {
        if (SNet.IsMaster || _allowedMoveSnapshot is null)
            return;

        var before = _allowedMoveSnapshot;
        _allowedMoveSnapshot = null;
        var after = SnapshotAllowedMove();
        var botTable = (Dictionary<string, PlayerAIBot>)Instance._botTableField!.GetValue(null)!;

        foreach (var (botName, wasAllowed) in before)
        {
            if (!after.TryGetValue(botName, out var isAllowedNow) || isAllowedNow == wasAllowed)
                continue; // this bot's sentry state wasn't touched by whatever command just ran

            if (!botTable.TryGetValue(botName, out var bot))
                continue;

            var slot = bot.m_playerAgent.PlayerSlotIndex;
            var zinetInfo = Instance._zinetInfoCtor!.Invoke([SentryModeFunc, slot, 0, 0, 0]);
            Instance._invokeEventMethod!.Invoke(null, ["ZINetInfo", zinetInfo, (SNet_ChannelType)2]);
            CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Forwarded sentry-mode change for bot '{botName}' in player slot {slot} to the host.");
        }
    }

    // `sender` is unused but must keep this exact name: Harmony matches postfix parameters to
    // the original method's parameters by name, and the original is
    // ReceiveZINetInfo(ulong sender, ZombifiedInitiative.ZINetInfo netInfo). Renaming it (even
    // to the usual `_`/`_1` unused-parameter convention) would make Harmony unable to bind it
    // and fail to apply this patch.
    [HarmonyWrapSafe]
    private static void ReceiveZINetInfo_Postfix(object netInfo)
    {
        if (!SNet.IsMaster)
            return;

        var netInfoType = netInfo.GetType();
        var func = (int)netInfoType.GetField("FUNC")!.GetValue(netInfo)!;
        if (func != SentryModeFunc)
            return;

        var slot = (int)netInfoType.GetField("SLOT")!.GetValue(netInfo)!;
        var botTable = (Dictionary<string, PlayerAIBot>)Instance._botTableField!.GetValue(null)!;

        foreach (var bot in botTable.Values)
        {
            if (slot != AllBotsSlotSentinel && bot.m_playerAgent.PlayerSlotIndex != slot)
                continue;

            ToggleSentryMode(bot);
        }
    }

    private static void ToggleSentryMode(PlayerAIBot bot)
    {
        var zombieComp = GetZombieComp(bot);
        if (zombieComp is null)
            return;

        var newValue = !(bool)Instance._allowedMoveField!.GetValue(zombieComp)!;
        Instance._allowedMoveField.SetValue(zombieComp, newValue);
        CompatibilityPatchLog.Verbose(nameof(ZombifiedInitiativePatch), $"Set sentry mode for bot in player slot {bot.m_playerAgent.PlayerSlotIndex} to {!newValue}.");

        if (!newValue)
            return; // sentry mode just turned ON - nothing further to reset

        // Mirrors the original code's own DescBase.Status = 0 reset: without this, a bot's
        // follow/travel action stays stuck at the "blocked" status ZombieComp's per-frame host
        // loop forces while allowedmove is false, and never un-sticks on its own.
        var followAction = (PlayerBotActionBase?)Instance._followActionField!.GetValue(zombieComp);
        var travelAction = (PlayerBotActionBase?)Instance._travelActionField!.GetValue(zombieComp);

        followAction?.DescBase.Status = (StatusType)0;

        travelAction?.DescBase.Status = (StatusType)0;
    }
}
