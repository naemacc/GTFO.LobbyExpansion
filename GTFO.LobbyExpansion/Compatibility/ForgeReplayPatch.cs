using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace GTFO.LobbyExpansion.Compatibility;

public partial class ForgeReplayPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "NAinfini.ForgeReplay";
    private const bool VerboseLogging = false;
    private const string BUILD_PAGES = "BuildPages";
    private const string DIRECTOR_CHOOSE = "Choose";
    private const string SUPPLY = "Supply";
    private const string HOST_TOTALS = "HostTotals";
    private const string WRITE = "Write";

    public static ForgeReplayPatch Instance { get; } = new();

    private static readonly Dictionary<FieldInfo, Array> ExpandedStaticPlayerArrays = [];
    private static MethodInfo? _firstPersonForget;
    private static MethodInfo? _replayCameraModeGetter;
    private FieldInfo[] _rosterPlayerArrays = [];
    private bool _rosterCapacityWarningLogged;

    private ForgeReplayPatch() { }

    private static void LogWarning(string message) => L.Warning($"[{nameof(ForgeReplayPatch)}] {message}");

    public bool ShouldApply() => BepInExUtil.IsPluginLoaded(PluginGuid);

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(ForgeReplayPatch), static () => VerboseLogging);
        CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"BEGIN verbose patch details.");

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var assembly = pluginInstance.GetType().Assembly;

        PatchStaticArrayInitializers(harmony, assembly);
        PatchInstanceConstructors(harmony, assembly);

        PatchHooks(harmony, assembly);
        var replayScreen = PatchReplayScreen(harmony, assembly);
        var puppeteer = PatchRecorders(harmony, assembly);
        var analysis = PatchAnalysis(harmony, assembly);
        PatchPresentation(harmony, assembly, replayScreen, puppeteer);
        var runReport = PatchRunReport(harmony, assembly);
        PatchDirector(harmony, assembly);
        PatchReplayMetadata(harmony, assembly, replayScreen, runReport, analysis);
        PatchAdditionalPlayerSlots(harmony, assembly);
        PatchHostSynchronization(harmony, assembly);

        CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"END verbose patch details.");
        L.Info($"[{nameof(ForgeReplayPatch)}] Compatibility patch applied.");
    }

    private static void PatchHooks(Harmony harmony, Assembly assembly)
    {
        var hooks = ReflectionUtil.GetRequiredTypeByName("Hooks", assembly);
        PatchPlayerBounds(harmony, hooks, "EnemyDamage");
        PatchSpawnEnemyFinalizer(harmony);

        var presence = AccessTools.Inner(hooks, "Presence");
        if (presence is not null)
            PatchMethodSafe(harmony, presence, WRITE, nameof(SlotUpperBound_Transpiler));

        // Hooks.Supply.Write only forwards to HostSync.Supply when both slots are <= 3.
        var supply = AccessTools.Inner(hooks, SUPPLY);
        if (supply is not null)
            PatchMethodSafe(harmony, supply, WRITE, nameof(SlotUpperBound_Transpiler));

        PatchEnemyLimbRecordDiagnostic(harmony, hooks);

        PatchPlayerBounds(harmony, hooks, "NoteCharge");
        var noteCharge = AccessTools.Method(hooks, "NoteCharge");
        if (noteCharge is not null)
        {
            try
            {
                harmony.Patch(noteCharge, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StaticPlayerArrayAccess_Transpiler))));
                CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched static player-array access in Hooks::NoteCharge().");
            }
            catch (Exception ex)
            {
                LogWarning($"Skipping Forge Replay static-array patch for Hooks.NoteCharge: {ex.Message}");
            }
        }
    }

    private Type PatchReplayScreen(Harmony harmony, Assembly assembly)
    {
        var replayScreen = ReflectionUtil.GetRequiredTypeByName("ReplayScreen", assembly);
        _rosterPlayerArrays = [.. new[] { "Names", "Loadouts", "NameColours", "InRecording", "Known", "CardStatus" }
            .Select(name => AccessTools.Field(replayScreen, name)
                ?? throw new MissingFieldException($"Unable to find {replayScreen.FullName}.{name}."))];
        PatchStaticPlayerArrayAccesses(harmony, replayScreen);

        foreach (var methodName in new[]
        {
            "On", "Mark", "Statistics", "BuildRating", "ClearRating",
            "RatingSelected", "ApplyRatingSelection", "BuildCompare", "RatingBody", "NameColour",
            "MarkColour", "WorldMarks", BUILD_PAGES
        })
        {
            PatchPlayerBounds(harmony, replayScreen, methodName);
        }

        PatchPlayerBounds(harmony, replayScreen, "Tick"); // director result >= 4 means "enemy", not "player"
        PatchMethod(harmony, replayScreen, "Roster", nameof(RosterPlayerBounds_Transpiler));
        PatchMethod(harmony, replayScreen, "Mark", nameof(PlayerLocalArrays_Transpiler));
        PatchMethod(harmony, replayScreen, "Statistics", nameof(PlayerMatrix_Transpiler));
        PatchMethod(harmony, replayScreen, "RatingLayout", nameof(PlayerRatingLayout_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "Stats", nameof(StatsWidth_Transpiler));

        foreach (var outerMethod in new[] { BUILD_PAGES, "BuildCompare", "BuildRating", "RatingBody", "BuildTeamTable" })
        {
            try
            {
                PatchGeneratedPlayerMethods(harmony, replayScreen, outerMethod);
            }
            catch (Exception ex)
            {
                LogWarning($"Skipping Forge Replay generated-lambda patch for ReplayScreen.{outerMethod}: {ex.Message}");
            }
        }

        var statsClock = ReflectionUtil.GetRequiredTypeByName("StatsClock", assembly);
        PatchMethod(harmony, statsClock, "Advance", nameof(NewPlayerStatsArray_Transpiler));
        var advance = AccessTools.Method(statsClock, "Advance")!;
        harmony.Patch(advance,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StatsClock_Advance_Postfix))),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StatsClock_Advance_Postfix))));
        CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched StatsClock::Advance() for expanded player statistics.");

        return replayScreen;
    }

    private static Type PatchRecorders(Harmony harmony, Assembly assembly)
    {
        var recorder = ReflectionUtil.GetRequiredTypeByName("PlayerRecorder", assembly);
        PatchStaticPlayerArrayAccesses(harmony, recorder);
        PatchPlayerBounds(harmony, recorder, "Tick");
        PatchPlayerBounds(harmony, recorder, "FullState");

        var puppeteer = ReflectionUtil.GetRequiredTypeByName("Puppeteer", assembly);
        var enemyLimb = AccessTools.Method(puppeteer, "EnemyLimb");
        if (enemyLimb is not null)
            harmony.Patch(enemyLimb, prefix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(EnemyLimb_DiagPrefix))));
        PatchPlayerBounds(harmony, puppeteer, "SyncPlayers");

        return puppeteer;
    }

    private static void PatchEnemyLimbRecordDiagnostic(Harmony harmony, Type hooks)
    {
        var destroyed = AccessTools.Method(hooks, "EnemyLimbDestroyed");
        if (destroyed is null)
            return;

        try
        {
            harmony.Patch(destroyed, prefix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(EnemyLimbRecord_DiagPrefix))));
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping enemy-limb recording diagnostic: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void EnemyLimbRecord_DiagPrefix() =>
        LogWarning("[diag] record enemy-limb hook fired (a limb was destroyed while this build was running)");

    private static void EnemyLimb_DiagPrefix(int entity, ulong limb) =>
        LogWarning($"[diag] replay enemy-limb event: entity={entity} limb={limb}");

    private static Type PatchAnalysis(Harmony harmony, Assembly assembly)
    {
        var recorded = ReflectionUtil.GetRequiredTypeByName("Recorded", assembly);
        PatchPlayerBounds(harmony, recorded, "Read");
        PatchSlotMasks(harmony, recorded, "Holder");
        PatchSlotMasks(harmony, recorded, "LoadoutOf");

        var analysis = ReflectionUtil.GetRequiredTypeByName("Analysis", assembly);
        try
        {
            harmony.Patch(AccessTools.Method(analysis, "Run"),
                ilmanipulator: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerBounds_Manipulator))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched Analysis::Run() player bounds.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay patch for Analysis::Run(): {ex.InnerException?.Message ?? ex.Message}");
        }

        PatchPlayerBounds(harmony, analysis, "EstimateStruck");
        PatchMethodSafe(harmony, analysis, "EstimateStruck", nameof(SlotUpperBound_Transpiler));
        PatchPlayerBounds(harmony, analysis, "TakeSnapshot");
        PatchPlayerBounds(harmony, analysis, "Take");
        PatchPlayerBounds(harmony, analysis, "Wiped");
        PatchPlayerBounds(harmony, analysis, "Rescued");
        PatchPlayerBounds(harmony, analysis, "NearestPlayer");
        PatchSlotMasks(harmony, analysis, "EstimateShot");
        // NOTE: Analysis.Run intentionally gets no SlotUpperBound - it causes "IL Compile Error".
        PatchSlotMasks(harmony, analysis, "Take");
        PatchSlotMasks(harmony, analysis, "Infer");
        PatchSlotMasks(harmony, analysis, "WeaponOf");
        PatchSlotMasks(harmony, analysis, "Damaged");

        foreach (var methodName in new[]
        {
            "Tally", "Count", "PacksExact", "HurtExact", "DamageKnown", "KillsKnown", "HitsKnown"
        })
        {
            PatchSlotMasks(harmony, analysis, methodName);
        }

        try
        {
            harmony.Patch(AccessTools.Method(analysis, "Run"),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(LogReportFailure_Postfix))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched Analysis::Run() report-failure diagnostics.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Analysis.Run failure logger: {ex.Message}");
        }

        return analysis;
    }

    private static void PatchPresentation(Harmony harmony, Assembly assembly, Type replayScreen, Type puppeteer)
    {
        var inference = ReflectionUtil.GetRequiredTypeByName("ClientInference", assembly);
        PatchSlotMasks(harmony, inference, "HealthSeen");
        PatchSlotMasks(harmony, inference, "TakenFraction");
        PatchPlayerBounds(harmony, inference, "Sample");
        foreach (var name in new[] { "Woke", "Reviver", "Retracted" })
            PatchPlayerBounds(harmony, inference, name);
        PatchPlayerBoundsAllOverloads(harmony, inference, "Settle"); // Settle(Drop) / Settle(Wakeup) are overloaded
        PatchSlotMasks(harmony, inference, "Take");
        PatchMethodSafe(harmony, inference, "Take", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, inference, "Retracted", nameof(SlotUpperBound_Transpiler));

        var highlights = ReflectionUtil.GetRequiredTypeByName("Highlights", assembly);
        PatchPlayerBounds(harmony, highlights, "Pick");
        PatchSlotMasks(harmony, highlights, "Pick");
        PatchMethod(harmony, highlights, "Pick", nameof(PlayerArrayAlloc_Transpiler));

        var hitMatch = ReflectionUtil.GetRequiredTypeByName("HitMatch", assembly);
        PatchSlotMasks(harmony, hitMatch, "Hit");
        PatchSlotMasks(harmony, hitMatch, "Shot");
        PatchMethodSafe(harmony, hitMatch, "Match", nameof(StackallocPlayerSpan_Transpiler));

        foreach (var methodName in new[] { "WieldedOf", "StandInOf", "SyncPlayers" })
            PatchSlotMasks(harmony, puppeteer, methodName);

        var noiseRebuild = ReflectionUtil.GetRequiredTypeByName("NoiseRebuild", assembly);
        PatchSlotMasks(harmony, noiseRebuild, "Locomotion");
        PatchSlotMasks(harmony, noiseRebuild, "Take");
        PatchPlayerBounds(harmony, noiseRebuild, "Nearest");

        var firstPerson = ReflectionUtil.GetRequiredTypeByName("FirstPerson", assembly);
        // FirstPerson.Keep also has gear-slot arrays/loops of 4 (primary/special/tool/melee); those must stay 4, so only its player masks are patched.
        foreach (var name in new[] { "Muzzle", "Frame", "Sway", "Keep", "Event", "Charge" })
            PatchSlotMasks(harmony, firstPerson, name);

        var replayer = ReflectionUtil.GetRequiredTypeByName("Replayer", assembly);
        InitializeCardPaging(replayer, replayScreen);
        PatchSlotMasks(harmony, replayer, "LandedAt");
        PatchReplayAnalysisRecovery(harmony, replayer);
    }

    private static Type PatchRunReport(Harmony harmony, Assembly assembly)
    {
        var runReport = ReflectionUtil.GetRequiredTypeByName("RunReport", assembly);
        PatchConstructorPlayerBounds(harmony, runReport);
        foreach (var constructor in AccessTools.GetDeclaredConstructors(runReport, false))
        {
            try
            {
                harmony.Patch(constructor, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerMatrixAllocations_Transpiler))));
                CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched player-matrix allocation in {constructor.DeclaringType?.FullName}..ctor().");
            }
            catch (Exception ex)
            {
                LogWarning($"Skipping Forge Replay matrix patch for {constructor.DeclaringType?.FullName}..ctor: {ex.InnerException?.Message ?? ex.Message}");
            }
        }

        PatchPlayerBounds(harmony, runReport, "WeaponsOf");
        PatchMethodSafe(harmony, runReport, "WeaponsOf", nameof(PlayerArrayAlloc_Transpiler));
        PatchPlayerBounds(harmony, runReport, "DownsOf");
        PatchMethodSafe(harmony, runReport, "DownsOf", nameof(DownsArray_Transpiler));
        PatchMethodSafe(harmony, runReport, "AddDown", nameof(SlotUpperBound_Transpiler));
        PatchSlotMasks(harmony, runReport, "Finish");
        PatchPlayerBounds(harmony, runReport, "Sample");
        PatchPlayerBounds(harmony, runReport, "TakeEvent");
        PatchSlotMasks(harmony, runReport, "TakeEvent");
        PatchPlayerBounds(harmony, runReport, "Finish");
        PatchPlayerBounds(harmony, runReport, "Nearest");

        var enemyRecorder = ReflectionUtil.GetRequiredTypeByName("EnemyRecorder", assembly);
        PatchEnemyEntityOffsets(harmony, enemyRecorder);
        return runReport;
    }

    private static void PatchDirector(Harmony harmony, Assembly assembly)
    {
        var director = ReflectionUtil.GetRequiredTypeByName("Director", assembly);
        PatchPlayerBounds(harmony, director, DIRECTOR_CHOOSE);
        PatchPlayerBounds(harmony, director, "EnemyScore");
        PatchMethodSafe(harmony, director, DIRECTOR_CHOOSE, nameof(StackallocPlayerSpan_Transpiler));
        PatchMethodSafe(harmony, director, DIRECTOR_CHOOSE, nameof(EnemyLoopStart_Transpiler));

        try
        {
            harmony.Patch(AccessTools.Method(director, DIRECTOR_CHOOSE),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(DirectorChoose_Finalizer))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched Director::Choose() finalizer.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay Director.Choose finalizer: {ex.Message}");
        }
    }

    private static Exception? DirectorChoose_Finalizer(Exception? __exception, int current, ref int __result)
    {
        if (__exception is null)
            return null;

        __result = current;
        return null;
    }

    private static void PatchReplayMetadata(Harmony harmony, Assembly assembly, Type replayScreen, Type runReport, Type analysis)
    {
        var replayCamera = ReflectionUtil.GetRequiredTypeByName("ReplayCamera", assembly);
        PatchPlayerBounds(harmony, replayCamera, "WatchEnemy");
        PatchReplayCameraModeReset(harmony, replayCamera);

        var replayProbe = ReflectionUtil.GetRequiredTypeByName("ReplayProbe", assembly);
        PatchSlotMasks(harmony, replayProbe, "Watch");

        var replayList = ReflectionUtil.GetRequiredTypeByName("ReplayList", assembly);
        PatchPlayerBounds(harmony, replayList, "Slots");
        PatchPlayerBounds(harmony, replayList, "RatingText");
        PatchMethodSafe(harmony, replayList, "Players", nameof(TeamReportTotalRow_Transpiler));

        var ratingStore = ReflectionUtil.GetRequiredTypeByName("RatingStore", assembly);
        PatchMethod(harmony, ratingStore, "Record", nameof(PlayerRange_Transpiler));
        PatchPlayerBounds(harmony, ratingStore, "OfRecording");
        PatchMethod(harmony, ratingStore, "OfRecording", nameof(PlayerArrayAlloc_Transpiler));

        var session = ReflectionUtil.GetRequiredTypeByName("Session", assembly);
        PatchGeneratedIteratorIL(harmony, session, "HeaderSteps");

        var timeline = ReflectionUtil.GetRequiredTypeByName("Timeline", assembly);
        PatchSlotMasks(harmony, timeline, "Apply");

        PatchMethodSafe(harmony, analysis, "Take", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, analysis, "Placed", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, analysis, "Waked", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, runReport, "TakeEvent", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "Cards", nameof(PlayerCardPage_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "InfoOf", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "CameraButtons", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "WatchPlayer", nameof(SlotUpperBound_Transpiler));
        PatchMethodSafe(harmony, replayScreen, "BuildTeamTable", nameof(PlayerRangeAny_Transpiler));
        PatchMethodSafe(harmony, replayScreen, BUILD_PAGES, nameof(PlayerRangeAny_Transpiler));

        var summary = ReflectionUtil.GetRequiredTypeByName("RunSummary", assembly);
        PatchPlayerBounds(harmony, summary, "Decode");
    }

    private static void PatchReplayCameraModeReset(Harmony harmony, Type replayCamera)
    {
        var firstPerson = GetTypes(replayCamera.Assembly).FirstOrDefault(type => type.Name == "FirstPerson");
        _firstPersonForget = firstPerson is null ? null : AccessTools.Method(firstPerson, "Forget");
        _replayCameraModeGetter = AccessTools.PropertyGetter(replayCamera, "Mode");
        var setMode = AccessTools.Method(replayCamera, "SetMode");
        if (_firstPersonForget is null || _replayCameraModeGetter is null || setMode is null)
        {
            LogWarning("Skipping first-person camera-transition reset: Forge Replay mode or FirstPerson.Forget was not found.");
            return;
        }

        try
        {
            harmony.Patch(setMode,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(ReplayCamera_SetMode_Prefix))),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(ReplayCamera_SetMode_Postfix))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Installed first-person equipment refresh when leaving Eye view.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping first-person camera-transition reset: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void ReplayCamera_SetMode_Prefix(object[] __args, ref bool __state)
    {
        var currentMode = _replayCameraModeGetter?.Invoke(null, null)?.ToString();
        var requestedMode = __args.Length > 0 ? __args[0]?.ToString() : null;
        __state = currentMode == "Eye" && requestedMode != "Eye";
    }

    private static void ReplayCamera_SetMode_Postfix(bool __state)
    {
        if (!__state || _firstPersonForget is null)
            return;

        try
        {
            _firstPersonForget.Invoke(null, null);
        }
        catch (TargetInvocationException ex)
        {
            LogWarning($"First-person equipment refresh failed after leaving Eye view: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void PatchAdditionalPlayerSlots(Harmony harmony, Assembly assembly)
    {
        var replayAssist = GetTypes(assembly).FirstOrDefault(type => type.Name == "ReplayAssist");
        if (replayAssist is not null)
            PatchPlayerBounds(harmony, replayAssist, "Frame");

        var replayCamera = GetTypes(assembly).FirstOrDefault(type => type.Name == "ReplayCamera");
        if (replayCamera is not null)
        {
            PatchPlayerBounds(harmony, replayCamera, "Keys");
            PatchPlayerBounds(harmony, replayCamera, "Place");
            PatchStaticPlayerArrayAccessesIn(harmony, replayCamera, "Keys", "Place");
        }

        var replayKeys = GetTypes(assembly).FirstOrDefault(type => type.Name == "ReplayKeys");
        if (replayKeys is not null)
        {
            PatchPlayerBounds(harmony, replayKeys, "Load");
            PatchStaticPlayerArrayAccesses(harmony, replayKeys);
        }

        var carried = GetTypes(assembly).FirstOrDefault(type => type.Name == "Carried");
        if (carried is not null)
            PatchPlayerBounds(harmony, carried, "Frame");

        var deployables = GetTypes(assembly).FirstOrDefault(type => type.Name == "Deployables");
        if (deployables is not null)
        {
            PatchSlotMasks(harmony, deployables, "Note");
            PatchSlotMasks(harmony, deployables, "NoteFoam");
        }

        var eventPresenter = GetTypes(assembly).FirstOrDefault(type => type.Name == "EventPresenter");
        if (eventPresenter is not null)
        {
            foreach (var methodName in new[] { "Present", "Shot", "Downed", "StateChanged" })
                PatchSlotMasks(harmony, eventPresenter, methodName);
            PatchPlayerBounds(harmony, eventPresenter, "DownedAt");
        }

        var statsExport = GetTypes(assembly).FirstOrDefault(type => type.Name == "StatsExport");
        if (statsExport is not null)
        {
            PatchPlayerBounds(harmony, statsExport, "Json");
            PatchMethodSafe(harmony, statsExport, "Json", nameof(PlayerRangeAny_Transpiler));
        }

        var reportJson = GetTypes(assembly).FirstOrDefault(type => type.Name == "ReportJson");
        if (reportJson is not null)
        {
            PatchPlayerBounds(harmony, reportJson, WRITE);
            PatchGeneratedPlayerMethods(harmony, reportJson, WRITE);
        }
    }

    private static void PatchHostSynchronization(Harmony harmony, Assembly assembly)
    {
        if (PluginConfig.MaxPlayers > HostLinkSlotCapacity)
            LogWarning($"Forge Replay stored host-link snapshots cover at most {HostLinkSlotCapacity} player slots; slots above that are still host-synced live but are not stored in the replay.");
        if (PluginConfig.MaxPlayers > HostWireSlotLimit)
            LogWarning($"Forge Replay host-sync packets address at most {HostWireSlotLimit} player slots; configured slots above that are not host-synced.");

        var hostLink = GetTypes(assembly).FirstOrDefault(type => type.Name == "HostLink");
        var hostSync = GetTypes(assembly).FirstOrDefault(type => type.Name == "HostSync");
        if (hostLink is null || hostSync is null)
        {
            LogWarning("Skipping expanded Forge Replay host sync: HostLink or HostSync was not found.");
            return;
        }

        // The stored link keeps Forge Replay's file format; only its slot loop and mask widen.
        PatchMethodSafe(harmony, hostLink, "ReadLink", nameof(HostReadLink_Transpiler));
        PatchMethodSafe(harmony, hostLink, "WriteLink", nameof(HostWriteLink_Transpiler));
        PatchStaticPlayerArrayAccessesIn(harmony, hostSync, "HostTick");

        foreach (var type in GetTypes(assembly))
        {
            if (!AccessTools.GetDeclaredMethods(type).Any(m => m.Name == "HostTotalsOf"))
                continue;

            PatchPlayerBounds(harmony, type, "HostTotalsOf");
            PatchSlotMasks(harmony, type, "Tally");
        }

        var analysis = GetTypes(assembly).FirstOrDefault(type => type.Name == "Analysis");
        if (analysis is not null)
            PatchPlayerBounds(harmony, analysis, "TakeSnapshot");

        // Everything below only makes sense once both ends speak the new packet format, so it is all-or-nothing.
        if (!HostWire.TryInstall(harmony, assembly, hostLink, hostSync))
        {
            LogWarning("Forge Replay host sync stays in its original four-slot packet format; players 5+ are not host-synced.");
            return;
        }

        PatchHostSyncNetworkVersion(harmony, hostSync);
        PatchMethodSafe(harmony, hostSync, "HostTick", nameof(HostSyncSnapshot_Transpiler));
        foreach (var methodName in new[] { "Hit", "Hurt", SUPPLY, "Pack", "Ray" })
            PatchMethodSafe(harmony, hostSync, methodName, nameof(HostSlotBounds_Transpiler));
        PatchMethodSafe(harmony, hostSync, "Wake", nameof(HostWakeSlot_Transpiler));
    }

    // WriteLink/ReadLink keep an int slot mask, so the stored link covers at most 32 slots.
    private const int HostLinkSlotCapacity = 32;

    // Host-sync packets address slots with one byte; slot + 1 (the "none" encoding of Wake/Hurt) must still fit in it.
    private const int HostWireSlotLimit = 254;

    private static int GetHostPlayerCount() => Math.Min((int)PluginConfig.MaxPlayers, HostLinkSlotCapacity);

    private static int GetHostPlayerMask()
    {
        var count = GetHostPlayerCount();
        return count >= HostLinkSlotCapacity ? -1 : (1 << count) - 1;
    }

    private static int GetHostWireSlotCount() => Math.Min((int)PluginConfig.MaxPlayers, HostWireSlotLimit);

    private static int GetHostWireLastSlot() => GetHostWireSlotCount() - 1;

    private static void PatchHostSyncNetworkVersion(Harmony harmony, Type hostSync)
    {
        var install = AccessTools.Method(hostSync, "Install");
        if (install is null)
        {
            LogWarning("Forge Replay HostSync.Install was not found; the original and widened host-sync packet formats may be mixed.");
            return;
        }

        try
        {
            harmony.Patch(install, postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(HostSyncInstall_Postfix))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Installed runtime host-sync content-tag update.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay host-sync content-tag patch: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    // The tag is derived from Forge Replay's own value, so a Forge Replay format bump still separates incompatible peers.
    private static void HostSyncInstall_Postfix(MethodBase __originalMethod)
    {
        var hostSync = __originalMethod.DeclaringType;
        var networkField = hostSync is null ? null : AccessTools.GetDeclaredFields(hostSync)
            .FirstOrDefault(field => field.IsStatic && field.FieldType.Name == "NetChannel");
        var network = networkField?.GetValue(null);
        var content = network is null ? null : AccessTools.Property(network.GetType(), "Content");
        if (network is null || content?.SetMethod is null)
        {
            LogWarning("Unable to set the Forge Replay host-sync content tag: NetChannel.Content was not found after Install.");
            return;
        }

        try
        {
            var current = content.GetMethod is null ? null : content.GetValue(network) as string;
            var tag = string.IsNullOrEmpty(current) ? "frpl" : current;
            if (!tag.EndsWith(HostWire.ContentSuffix, StringComparison.Ordinal))
                content.SetValue(network, tag + HostWire.ContentSuffix);
        }
        catch (Exception ex)
        {
            LogWarning($"Unable to update the Forge Replay host-sync content tag: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostWriteLink_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        var originalCodes = codes.Select(code => new CodeInstruction(code)).ToList();
        var loopBounds = ReplaceHostPlayerLoopBounds(codes);
        var masks = ReplaceHostMask(codes, 15, nameof(GetHostPlayerMask));
        if (loopBounds != 1 || masks != 1)
        {
            LogWarning($"Skipping Forge Replay HostLink.WriteLink widening: found {loopBounds} player loops and {masks} masks (expected 1/1).");
            return originalCodes;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostReadLink_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        var originalCodes = codes.Select(code => new CodeInstruction(code)).ToList();
        var getCapacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerCount));
        var getMask = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerMask));
        var arrayCount = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].LoadsConstant(4) && codes[i + 1].opcode == OpCodes.Newarr
                && codes[i + 1].operand is Type { Name: HOST_TOTALS })
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getCapacity;
                arrayCount++;
            }
        }

        var loopBounds = ReplaceHostPlayerLoopBounds(codes);
        var masks = ReplaceHostMask(codes, 15, getMask);
        if (arrayCount != 1 || loopBounds != 1 || masks != 1)
        {
            LogWarning($"Skipping Forge Replay HostLink.ReadLink widening: found {arrayCount} HostTotals arrays, {loopBounds} player loops, and {masks} masks (expected 1/1/1).");
            return originalCodes;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostSyncSnapshot_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        var originalCodes = codes.Select(code => new CodeInstruction(code)).ToList();
        var getMask = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerMask));
        var replacements = 0;
        for (var i = 0; i < codes.Count - 2; i++)
        {
            if (!codes[i].LoadsConstant(15))
                continue;

            var end = Math.Min(codes.Count, i + 5);
            if (!codes.Skip(i + 1).Take(end - i - 1).Any(code => code.operand is MethodInfo { Name: "Snapshot" }))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMask;
            replacements++;
        }

        if (replacements != 1)
        {
            LogWarning($"Skipping Forge Replay HostSync.HostTick snapshot mask rewrite: found {replacements} candidates (expected 1).");
            return originalCodes;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostSlotBounds_Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var codes = instructions.ToList();
        var originalCodes = codes.Select(code => new CodeInstruction(code)).ToList();
        var getLast = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostWireLastSlot));
        var matches = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(3) || !IsUpperBoundBranch(codes[i + 1].opcode))
                continue;

            // HostSync.Hit(enemy, kind, slot, ...) also range-checks `kind` (0..3, not a slot); only its slot argument (arg 2) widens.
            if (__originalMethod.Name == "Hit" && (i == 0 || !codes[i - 1].IsLdarg(2)))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getLast;
            matches++;
        }

        var expected = __originalMethod.Name switch
        {
            "Hurt" or SUPPLY => 2,
            "Hit" or "Pack" or "Ray" => 1,
            _ => -1
        };
        if (matches != expected)
        {
            LogWarning($"Skipping Forge Replay HostSync.{__originalMethod.Name} slot-bound rewrite: found {matches} comparisons (expected {expected}).");
            return originalCodes;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostWakeSlot_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        var originalCodes = codes.Select(code => new CodeInstruction(code)).ToList();
        // HostSync.Wake clamps `player`, which is slot + 1 (0 = none), so the ceiling is the slot count, not the last slot.
        var getCount = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostWireSlotCount));
        var replacements = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(4)
                || !codes.Skip(i + 1).Take(4).Any(code => code.operand is MethodInfo { Name: "Clamp" }))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getCount;
            replacements++;
        }

        if (replacements != 1)
        {
            LogWarning($"Skipping Forge Replay HostSync.Wake slot-bound rewrite: found {replacements} candidates (expected 1).");
            return originalCodes;
        }

        return codes;
    }

    private static int ReplaceHostPlayerLoopBounds(List<CodeInstruction> codes)
    {
        var getCapacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerCount));
        var replacements = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(4) || !IsLessThanBranch(codes[i + 1].opcode))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getCapacity;
            replacements++;
        }

        return replacements;
    }

    private static int ReplaceHostMask(List<CodeInstruction> codes, int oldMask, string getterName) =>
        ReplaceHostMask(codes, oldMask, AccessTools.Method(typeof(ForgeReplayPatch), getterName));

    private static int ReplaceHostMask(List<CodeInstruction> codes, int oldMask, MethodInfo? getter)
    {
        var replacements = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(oldMask) || codes[i + 1].opcode != OpCodes.And)
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getter;
            replacements++;
        }

        return replacements;
    }

    private static bool IsLessThanBranch(OpCode opcode) => opcode == OpCodes.Clt || opcode == OpCodes.Clt_Un
        || opcode == OpCodes.Blt || opcode == OpCodes.Blt_S || opcode == OpCodes.Blt_Un || opcode == OpCodes.Blt_Un_S;

    private static bool IsGreaterThanBranch(OpCode opcode) => opcode == OpCodes.Cgt || opcode == OpCodes.Cgt_Un
        || opcode == OpCodes.Bgt || opcode == OpCodes.Bgt_S || opcode == OpCodes.Bgt_Un || opcode == OpCodes.Bgt_Un_S;

    private static bool IsUpperBoundBranch(OpCode opcode) => IsGreaterThanBranch(opcode)
        || opcode == OpCodes.Ble || opcode == OpCodes.Ble_S || opcode == OpCodes.Ble_Un || opcode == OpCodes.Ble_Un_S;

    private const int CardsPerPage = 4;
    private static MethodInfo? _followGetter;
    private static FieldInfo? _inRecordingField;
    private static int _cardPageFrame = -1;
    private static int _cardPageStart;
    private static int _cardPageEnd;

    private static void InitializeCardPaging(Type replayer, Type replayScreen)
    {
        _followGetter = AccessTools.PropertyGetter(replayer, "Follow");
        _inRecordingField = AccessTools.Field(replayScreen, "InRecording");
    }

    private static void RefreshCardPage()
    {
        var frame = UnityEngine.Time.frameCount;
        if (frame == _cardPageFrame)
            return;

        _cardPageFrame = frame;

        var used = 4;
        if (_inRecordingField is not null && ExpandStaticPlayerArray(_inRecordingField) is bool[] inRecording)
        {
            for (var i = inRecording.Length - 1; i >= 0; i--)
            {
                if (!inRecording[i])
                    continue;

                used = Math.Max(used, i + 1);
                break;
            }
        }

        used = Math.Max(1, Math.Min(used, PluginConfig.MaxPlayers));

        var follow = _followGetter?.Invoke(null, null) is int value ? value : 0;
        follow = Math.Clamp(follow, 0, used - 1);

        _cardPageStart = follow / CardsPerPage * CardsPerPage;
        _cardPageEnd = Math.Min(_cardPageStart + CardsPerPage, used);
    }

    private static int GetCardPageStart() { RefreshCardPage(); return _cardPageStart; }
    private static int GetCardPageEnd() { RefreshCardPage(); return _cardPageEnd; }
    private static int GetCardPageCapacity() { RefreshCardPage(); return Math.Max(1, _cardPageEnd - _cardPageStart); }
    private static int GetLastPlayerSlot() => PluginConfig.MaxPlayers - 1;

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerCardPage_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var pageStart = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetCardPageStart));
        var pageEnd = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetCardPageEnd));
        var capacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetCardPageCapacity));
        var codes = new List<CodeInstruction>(instructions);
        int loops = 0, bounds = 0, layouts = 0;

        for (var i = 0; i < codes.Count - 2; i++)
        {
            var op = codes[i].opcode;
            if (op == OpCodes.Ldc_I4_0
                && codes[i + 1].opcode.Name!.StartsWith("stloc", StringComparison.Ordinal)
                && (codes[i + 2].opcode == OpCodes.Br || codes[i + 2].opcode == OpCodes.Br_S))
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = pageStart;
                loops++;
            }
            else if (op == OpCodes.Ldc_I4_4)
            {
                if (IsCompareOrBranch(codes[i + 1].opcode))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = pageEnd;
                    bounds++;
                }
                else if (codes[i + 1].opcode.Name!.StartsWith("ldloc", StringComparison.Ordinal)
                    && codes[i + 2].opcode == OpCodes.Sub)
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = capacity;
                    layouts++;
                }
            }
        }

        if (loops != 2 || bounds != 2 || layouts != 1)
            throw new InvalidOperationException($"Unexpected ReplayScreen.Cards() shape: {loops} loop starts, {bounds} loop bounds, {layouts} layout terms (expected 2/2/1).");

        return codes;
    }

    // WatchPlayer only accepts slots 0..3 ("slot <= 3").
    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> SlotUpperBound_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getLast = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetLastPlayerSlot));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_3)
                continue;

            var next = i + 1;
            while (next < codes.Count && IsConv(codes[next].opcode))
                next++;

            if (next >= codes.Count)
                break;

            var name = codes[next].opcode.Name ?? "";
            if (!(name.StartsWith("ble") || name.StartsWith("bgt") || name.StartsWith("cgt")))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getLast;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> DownsArray_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var fill = AccessTools.Method(typeof(ForgeReplayPatch), nameof(FillWithMinusOne));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4
                || codes[i + 1].opcode != OpCodes.Newarr
                || codes[i + 1].operand is not Type elementType
                || elementType != typeof(long))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;
            codes.Insert(i + 2, new CodeInstruction(OpCodes.Dup));
            codes.Insert(i + 3, new CodeInstruction(OpCodes.Call, fill));

            // The compiler's constant-blob initializer only fits the original 4 elements; the fill above replaces it.
            for (var j = i + 4; j < codes.Count; j++)
            {
                if (codes[j].operand is MethodInfo { Name: "InitializeArray" })
                {
                    codes[j].opcode = OpCodes.Pop;   // consumes the field handle
                    codes[j].operand = null;
                    codes.Insert(j + 1, new CodeInstruction(OpCodes.Pop));   // consumes the array
                    return codes;
                }
            }

            throw new InvalidOperationException("RunReport.DownsOf() InitializeArray call not found after the long[4] allocation.");
        }

        throw new InvalidOperationException("RunReport.DownsOf() long[4] allocation not found.");
    }

    private static void FillWithMinusOne(long[] array) => Array.Fill(array, -1L);

    private static void PatchSpawnEnemyFinalizer(Harmony harmony)
    {
        var allocator = AccessTools.TypeByName("Enemies.EnemyAllocator");
        var spawn = allocator is null ? null : AccessTools.GetDeclaredMethods(allocator).FirstOrDefault(method => method.Name == "SpawnEnemy");
        if (spawn is null)
            return;

        try
        {
            harmony.Patch(spawn, finalizer: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(SpawnEnemy_Finalizer))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched EnemyAllocator::SpawnEnemy() finalizer.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping SpawnEnemy finalizer: {ex.Message}");
        }
    }

    private static Exception? SpawnEnemy_Finalizer(Exception? __exception)
        => __exception is not null && __exception.ToString().Contains("TumorShadowFix", StringComparison.Ordinal) ? null : __exception;

    private static void PatchPlayerBoundsAllOverloads(Harmony harmony, Type type, string methodName)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerBounds_Transpiler)));
        var found = 0;
        foreach (var method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == methodName))
        {
            try
            {
                harmony.Patch(method, transpiler: transpiler);
                found++;
            }
            catch (Exception ex)
            {
                LogWarning($"Skipping Forge Replay PlayerBounds patch for {type.FullName}::{methodName}(): {ex.InnerException?.Message ?? ex.Message}");
            }
        }

        if (found == 0)
            LogWarning($"Skipping Forge Replay PlayerBounds patch for {type.FullName}::{methodName}(): method not found.");
    }

    // Replaces stackalloc T[4] sizing and the Span<T> length with the configured player capacity.
    // stackalloc of a 4-byte element x4 compiles to: ldc.i4.s 16 ; conv.u ; localloc ; ldc.i4.4 ; newobj Span<T>(void*, int)
    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> StackallocPlayerSpan_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var found = 0;

        for (var i = 0; i < codes.Count - 4; i++)
        {
            if (!codes[i].LoadsConstant(16)
                || codes[i + 1].opcode != OpCodes.Conv_U
                || codes[i + 2].opcode != OpCodes.Localloc
                || codes[i + 3].opcode != OpCodes.Ldc_I4_4
                || codes[i + 4].opcode != OpCodes.Newobj
                || codes[i + 4].operand is not ConstructorInfo { DeclaringType: { IsGenericType: true } spanType }
                || spanType.GetGenericTypeDefinition() != typeof(Span<>))
                continue;

            codes[i + 3].opcode = OpCodes.Call;   // span length = MaxPlayers
            codes[i + 3].operand = getMax;
            codes[i].opcode = OpCodes.Call;       // byte size = MaxPlayers * 4
            codes[i].operand = getMax;
            codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldc_I4_4));
            codes.Insert(i + 2, new CodeInstruction(OpCodes.Mul));
            found++;
            break;
        }

        if (found != 1)
            throw new InvalidOperationException($"Expected one stackalloc player span, found {found}.");

        return codes;
    }

    // Director.Choose scans enemy entities with `for (j = 4; j < 4096; j++)`. Enemy entities start after the player block, so the start must follow MaxPlayers.
    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> EnemyLoopStart_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var found = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4 || codes[i + 1].opcode.Name?.StartsWith("stloc", StringComparison.Ordinal) != true)
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;
            found++;
        }

        if (found != 1)
            throw new InvalidOperationException($"Expected one enemy-loop start (j = 4) in Director.Choose(), found {found}.");

        return codes;
    }

    private static int GetMaxPlayers() => PluginConfig.MaxPlayers;

}
