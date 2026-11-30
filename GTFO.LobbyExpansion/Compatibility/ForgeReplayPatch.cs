using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using MonoMod.Cil;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;

namespace GTFO.LobbyExpansion.Compatibility;

public class ForgeReplayPatch : IModCompatibilityPatch
{
    public const string PluginGuid = "NAinfini.ForgeReplay";
    private const bool VerboseLogging = false;
    private const string BUILD_PAGES = "BuildPages";
    private const string DIRECTOR_CHOOSE = "Choose";
    private const string SUPPLY = "Supply";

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
            PatchMethodSafe(harmony, presence, "Write", nameof(SlotUpperBound_Transpiler));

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
        PatchPlayerBounds(harmony, puppeteer, "SyncPlayers");

        return puppeteer;
    }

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
            PatchPlayerBounds(harmony, reportJson, "Write");
            PatchGeneratedPlayerMethods(harmony, reportJson, "Write");
        }
    }

    private static void PatchHostSynchronization(Harmony harmony, Assembly assembly)
    {
        if (PluginConfig.MaxPlayers > HostSyncSlotCapacity)
            LogWarning($"Forge Replay host-sync packets support at most {HostSyncSlotCapacity} player slots; configured slots above that are not host-synced.");
        if (PluginConfig.MaxPlayers > 4)
            LogWarning("Forge Replay HostSync.Hit retains its packed four-slot format; hit-detail events for players 5+ will not be synced.");

        var hostLink = GetTypes(assembly).FirstOrDefault(type => type.Name == "HostLink");
        var hostSync = GetTypes(assembly).FirstOrDefault(type => type.Name == "HostSync");
        if (hostLink is null || hostSync is null)
        {
            LogWarning("Skipping expanded Forge Replay host sync: HostLink or HostSync was not found.");
            return;
        }

        var writer = AccessTools.Inner(hostLink, "Writer");
        if (writer is not null)
        {
            foreach (var methodName in new[] { "Hurt", SUPPLY, "Pack", "Ray" })
                PatchMethodSafe(harmony, writer, methodName, nameof(HostWriterSlotMasks_Transpiler));
            PatchMethodSafe(harmony, writer, "Snapshot", nameof(HostSnapshotWriter_Transpiler));
        }
        else
        {
            LogWarning("Skipping Forge Replay host-sync writer patches: HostLink.Writer was not found.");
        }

        PatchMethodSafe(harmony, hostLink, "Walk", nameof(HostLinkWalk_Transpiler));
        PatchMethodSafe(harmony, hostLink, "ReadLink", nameof(HostReadLink_Transpiler));
        PatchMethodSafe(harmony, hostLink, "WriteLink", nameof(HostWriteLink_Transpiler));
        PatchHostSyncNetworkVersion(harmony, hostSync);
        PatchMethodSafe(harmony, hostSync, "HostTick", nameof(HostSyncSnapshot_Transpiler));
        foreach (var methodName in new[] { "Hurt", SUPPLY, "Pack", "Ray" })
            PatchMethodSafe(harmony, hostSync, methodName, nameof(HostSlotBounds_Transpiler));
        PatchMethodSafe(harmony, hostSync, "Wake", nameof(HostWakeSlot_Transpiler));

        foreach (var type in GetTypes(assembly))
        {
            if (AccessTools.Method(type, "HostTotalsOf") is null)
                continue;

            PatchPlayerBounds(harmony, type, "HostTotalsOf");
            PatchSlotMasks(harmony, type, "Tally");
        }

        var analysis = GetTypes(assembly).FirstOrDefault(type => type.Name == "Analysis");
        if (analysis is not null)
            PatchPlayerBounds(harmony, analysis, "TakeSnapshot");
    }

    private const int HostSyncSlotCapacity = 8;

    private static int GetHostPlayerCount() => Math.Min((int)PluginConfig.MaxPlayers, HostSyncSlotCapacity);
    private static int GetHostLastPlayerSlot() => GetHostPlayerCount() - 1;
    private static int GetHostPlayerMask() => (1 << GetHostPlayerCount()) - 1;
    private static int GetHostInvalidPlayerMask() => ~GetHostPlayerMask();

    private static void PatchHostSyncNetworkVersion(Harmony harmony, Type hostSync)
    {
        var install = AccessTools.Method(hostSync, "Install");
        if (install is null)
        {
            LogWarning("Forge Replay HostSync.Install was not found; older and widened host-sync packet formats may be mixed.");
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
            content.SetValue(network, "frpl-14");
        }
        catch (Exception ex)
        {
            LogWarning($"Unable to update the Forge Replay host-sync content tag: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static bool TryValidateHostWriterSlotMasks(MethodBase originalMethod, int[] masks, int[] extraPlayerMasks, int hitFlag, int expected)
    {
        if (expected < 0)
        {
            LogWarning($"Skipping host slot mask rewrite for {originalMethod.DeclaringType?.FullName}::{originalMethod.Name}(): found {masks.Length} slot masks, expected {expected}.");
            return false;
        }

        if (masks.Length != expected)
        {
            LogWarning($"Skipping host slot mask rewrite for {originalMethod.DeclaringType?.FullName}::{originalMethod.Name}(): found {masks.Length} slot masks, expected {expected}.");
            return false;
        }

        if (originalMethod.Name == "Hurt" && extraPlayerMasks.Length != 2)
        {
            LogWarning($"Skipping host slot mask rewrite for {originalMethod.DeclaringType?.FullName}::{originalMethod.Name}(): found {masks.Length} slot masks, expected {expected}.");
            return false;
        }

        if (originalMethod.Name == "Ray" && hitFlag < 0)
        {
            LogWarning($"Skipping host slot mask rewrite for {originalMethod.DeclaringType?.FullName}::{originalMethod.Name}(): found {masks.Length} slot masks, expected {expected}.");
            return false;
        }

        return true;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostWriterSlotMasks_Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var codes = instructions.Select(code => code.Clone()).ToList();
        var masks = Enumerable.Range(0, codes.Count - 1)
            .Where(index => codes[index].LoadsConstant(3) && codes[index + 1].opcode == OpCodes.And)
            .ToArray();
        var expected = __originalMethod.Name switch
        {
            "Hurt" or "Pack" or "Ray" => 1,
            SUPPLY => 3,
            _ => -1
        };
        var extraPlayerMasks = __originalMethod.Name == "Hurt"
            ? Enumerable.Range(0, codes.Count - 1)
                .Where(index => codes[index].LoadsConstant(7) && codes[index + 1].opcode == OpCodes.And)
                .ToArray()
            : [];
        var hitFlag = __originalMethod.Name == "Ray"
            ? Enumerable.Range(0, codes.Count - 1)
                .FirstOrDefault(index => codes[index].LoadsConstant(4) && codes[index + 1].opcode == OpCodes.Or, -1)
            : -1;
        if (!TryValidateHostWriterSlotMasks(__originalMethod, masks, extraPlayerMasks, hitFlag, expected))
            return codes;

        var replaceCount = __originalMethod.Name switch { "Hurt" or "Pack" or "Ray" => 1, _ => 2 };
        for (var i = 0; i < replaceCount; i++)
            Nop(codes[masks[i]], codes[masks[i] + 1]);

        if (__originalMethod.Name == "Hurt")
        {
            var fromPlayerMask = extraPlayerMasks[1];
            codes[fromPlayerMask].opcode = OpCodes.Ldc_I4_S;
            codes[fromPlayerMask].operand = (sbyte)15;
        }
        else if (__originalMethod.Name == "Ray")
        {
            codes[hitFlag].opcode = OpCodes.Ldc_I4_S;
            codes[hitFlag].operand = (sbyte)8;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostSnapshotWriter_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
        var loopBounds = ReplaceHostPlayerLoopBounds(codes);
        var masks = ReplaceHostMask(codes, 15, nameof(GetHostPlayerMask));
        if (loopBounds != 1 || masks != 1)
        {
            LogWarning($"Skipping Forge Replay HostLink.Writer.Snapshot widening: found {loopBounds} player loops and {masks} masks (expected 1/1).");
            return originalCodes;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostWriteLink_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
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
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
        var getCapacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerCount));
        var getMask = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerMask));
        var arrayCount = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].LoadsConstant(4) && codes[i + 1].opcode == OpCodes.Newarr
                && codes[i + 1].operand is Type { Name: "HostTotals" })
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
    private static IEnumerable<CodeInstruction> HostLinkWalk_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
        var loopBounds = ReplaceHostPlayerLoopBounds(codes);
        var invalidMasks = ReplaceHostMask(codes, -16, nameof(GetHostInvalidPlayerMask));
        if (loopBounds != 1 || invalidMasks != 1)
        {
            LogWarning($"Skipping Forge Replay host reader widening: found {loopBounds} snapshot loops and {invalidMasks} mask validations (expected 1/1).");
            return originalCodes;
        }

        var lastSlot = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostLastPlayerSlot));
        if (!TryReplaceHostLinkWakeBound(codes, lastSlot)
            || !TryReplaceFromPlayerMask(codes)
            || !TryReplaceHostLinkByteMasks(codes)
            || !TryReplaceHostLinkRayMasks(codes)
            || !TryReplaceHostLinkRayValidation(codes, lastSlot)
            || !TryReplaceHostTotalsSpan(codes))
        {
            return originalCodes;
        }

        return codes;
    }

    private static bool TryReplaceHostLinkWakeBound(List<CodeInstruction> codes, MethodInfo lastSlot)
    {
        var wakeBounds = ReplaceConstantBeforeGreaterThanBranch(codes, 4, lastSlot);
        if (wakeBounds == 1)
            return true;

        LogWarning($"Skipping Forge Replay host wake reader widening: found {wakeBounds} player bounds (expected 1).");
        return false;
    }

    private static int ReplaceConstantBeforeGreaterThanBranch(List<CodeInstruction> codes, int constant, MethodInfo getter)
    {
        var replacements = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(constant) || !IsGreaterThanBranch(codes[i + 1].opcode))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getter;
            replacements++;
        }

        return replacements;
    }

    private static bool TryReplaceFromPlayerMask(List<CodeInstruction> codes)
    {
        var fromPlayerMasks = Enumerable.Range(0, codes.Count - 1)
            .Where(index => codes[index].LoadsConstant(7) && codes[index + 1].opcode == OpCodes.And)
            .ToArray();
        var fromPlayerMask = fromPlayerMasks.FirstOrDefault(index => index >= 2
            && codes[index - 1].opcode is var shift && (shift == OpCodes.Shr || shift == OpCodes.Shr_Un)
            && codes[index - 2].LoadsConstant(3)
            && index + 2 < codes.Count
            && codes[index + 2].opcode == OpCodes.Ldc_I4_1
            && index + 3 < codes.Count
            && codes[index + 3].opcode == OpCodes.Sub, -1);
        if (fromPlayerMask < 0)
        {
            LogWarning("Skipping Forge Replay host hurt reader widening: encoded from-player slot mask changed.");
            return false;
        }

        codes[fromPlayerMask].opcode = OpCodes.Ldc_I4_S;
        codes[fromPlayerMask].operand = (sbyte)15;
        return true;
    }

    private static bool TryReplaceHostLinkByteMasks(List<CodeInstruction> codes)
    {
        var byteMasks = Enumerable.Range(0, codes.Count - 2)
            .Where(index => codes[index].opcode == OpCodes.Ldelem_U1
                && codes[index + 1].LoadsConstant(3)
                && codes[index + 2].opcode == OpCodes.And)
            .ToArray();
        if (byteMasks.Length != 4)
        {
            LogWarning($"Skipping Forge Replay host hurt/supply/pack reader slot rewrite: found {byteMasks.Length} direct byte masks, expected 4.");
            return false;
        }

        foreach (var byteMask in byteMasks)
            Nop(codes[byteMask + 1], codes[byteMask + 2]);

        return true;
    }

    private static bool TryReplaceHostLinkRayMasks(List<CodeInstruction> codes)
    {
        var rayMasks = Enumerable.Range(0, codes.Count - 1)
            .Where(index => IsHostRayMask(codes, index, 3))
            .ToArray();
        var rayHitMasks = Enumerable.Range(0, codes.Count - 1)
            .Where(index => IsHostRayMask(codes, index, 4))
            .ToArray();
        if (rayMasks.Length != 1 || rayHitMasks.Length != 1)
        {
            LogWarning($"Skipping Forge Replay host ray reader widening: found {rayMasks.Length} slot masks and {rayHitMasks.Length} hit masks (expected 1/1).");
            return false;
        }

        codes[rayMasks[0]].opcode = OpCodes.Ldc_I4_S;
        codes[rayMasks[0]].operand = (sbyte)7;
        codes[rayHitMasks[0]].opcode = OpCodes.Ldc_I4_S;
        codes[rayHitMasks[0]].operand = (sbyte)8;
        return true;
    }

    private static bool IsHostRayMask(List<CodeInstruction> codes, int index, int constant) =>
        codes[index].LoadsConstant(constant)
        && codes[index + 1].opcode == OpCodes.And
        && codes.Skip(index + 2).Take(12).Any(code => code.operand is ConstructorInfo { DeclaringType.Name: "HostRay" });

    private static bool TryReplaceHostLinkRayValidation(List<CodeInstruction> codes, MethodInfo lastSlot)
    {
        var rayValidationMasks = Enumerable.Range(0, codes.Count - 1)
            .Where(index => codes[index].LoadsConstant(248) && codes[index + 1].opcode == OpCodes.And)
            .ToArray();
        if (rayValidationMasks.Length != 1)
        {
            LogWarning($"Skipping Forge Replay host ray validation widening: found {rayValidationMasks.Length} invalid-bit masks (expected 1).");
            return false;
        }

        codes[rayValidationMasks[0]].opcode = OpCodes.Ldc_I4;
        codes[rayValidationMasks[0]].operand = 240;

        var fromPlayerBounds = ReplaceConstantBeforeGreaterThanBranch(codes, 3, lastSlot);
        if (fromPlayerBounds == 1)
            return true;

        LogWarning($"Forge Replay host hurt reader from-player bound rewritten {fromPlayerBounds} times (expected 1).");
        return false;
    }

    private static bool TryReplaceHostTotalsSpan(List<CodeInstruction> codes)
    {
        var spanConstructor = codes.FindIndex(code => code.opcode == OpCodes.Newobj
            && code.operand is ConstructorInfo constructor
            && constructor.DeclaringType is { IsGenericType: true } spanType
            && spanType.GetGenericTypeDefinition() == typeof(Span<>)
            && spanType.GetGenericArguments()[0].Name == "HostTotals");
        if (spanConstructor < 1 || !codes[spanConstructor - 1].LoadsConstant(4)
            || codes[spanConstructor].operand is not ConstructorInfo spanCtor)
        {
            LogWarning("Skipping Forge Replay host snapshot stack allocation rewrite: HostTotals Span allocation shape changed.");
            return false;
        }

        var hostTotalsSpan = spanCtor.DeclaringType;
        if (hostTotalsSpan is null || !hostTotalsSpan.IsGenericType
            || hostTotalsSpan.GetGenericTypeDefinition() != typeof(Span<>)
            || hostTotalsSpan.GetGenericArguments()[0].Name != "HostTotals")
        {
            LogWarning("Skipping Forge Replay host snapshot stack allocation rewrite: HostTotals Span allocation shape changed.");
            return false;
        }

        var hostTotalsSize = System.Runtime.InteropServices.Marshal.SizeOf(hostTotalsSpan.GetGenericArguments()[0]);
        var localloc = codes.FindLastIndex(spanConstructor - 1, code => code.opcode == OpCodes.Localloc);
        if (localloc < 2 || !codes[localloc - 1].opcode.Name!.StartsWith("conv.u", StringComparison.Ordinal)
            || !codes[localloc - 2].LoadsConstant(4 * hostTotalsSize))
        {
            LogWarning("Skipping Forge Replay host snapshot stack allocation rewrite: HostTotals stack size shape changed.");
            return false;
        }

        var getCapacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostPlayerCount));
        codes[spanConstructor - 1].opcode = OpCodes.Call;
        codes[spanConstructor - 1].operand = getCapacity;
        codes[localloc - 2].opcode = OpCodes.Call;
        codes[localloc - 2].operand = getCapacity;
        codes.Insert(localloc - 1, new CodeInstruction(OpCodes.Ldc_I4, hostTotalsSize));
        codes.Insert(localloc + 1, new CodeInstruction(OpCodes.Mul));
        return true;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HostSyncSnapshot_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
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
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
        var getLast = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostLastPlayerSlot));
        var matches = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(3) || !IsUpperBoundBranch(codes[i + 1].opcode))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getLast;
            matches++;
        }

        var expected = __originalMethod.Name switch
        {
            "Hurt" or SUPPLY => 2,
            "Pack" or "Ray" => 1,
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
        var codes = instructions.Select(code => code.Clone()).ToList();
        var originalCodes = codes.Select(code => code.Clone()).ToList();
        var getLast = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetHostLastPlayerSlot));
        var replacements = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (!codes[i].LoadsConstant(4)
                || !codes.Skip(i + 1).Take(4).Any(code => code.operand is MethodInfo { Name: "Clamp" }))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getLast;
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

    private static void Nop(CodeInstruction first, CodeInstruction second)
    {
        first.opcode = OpCodes.Nop;
        first.operand = null;
        second.opcode = OpCodes.Nop;
        second.operand = null;
    }

    private static bool IsLessThanBranch(OpCode opcode) => opcode == OpCodes.Clt || opcode == OpCodes.Clt_Un
        || opcode == OpCodes.Blt || opcode == OpCodes.Blt_S || opcode == OpCodes.Blt_Un || opcode == OpCodes.Blt_Un_S;

    private static bool IsGreaterThanBranch(OpCode opcode) => opcode == OpCodes.Cgt || opcode == OpCodes.Cgt_Un
        || opcode == OpCodes.Bgt || opcode == OpCodes.Bgt_S || opcode == OpCodes.Bgt_Un || opcode == OpCodes.Bgt_Un_S;

    private static bool IsUpperBoundBranch(OpCode opcode) => IsGreaterThanBranch(opcode)
        || opcode == OpCodes.Ble || opcode == OpCodes.Ble_S || opcode == OpCodes.Ble_Un || opcode == OpCodes.Ble_Un_S;

#pragma warning disable S3011
    // Resize matching static player arrays during allocation, avoiding early type initialization.
    private static void PatchStaticArrayInitializers(Harmony harmony, Assembly assembly)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StaticPlayerArrays_Transpiler)));
        var postfix = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(InitializeStaticPlayerArrays_Postfix)));
        foreach (var type in GetTypes(assembly))
        {
            if (type.ContainsGenericParameters)
                continue;

            if (!type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(field => field.FieldType.IsArray && field.FieldType.GetArrayRank() <= 2 && IsPlayerArrayField(field)))
                continue;

            var constructor = type.TypeInitializer;
            if (constructor is not null)
            {
                harmony.Patch(constructor, postfix: postfix, transpiler: transpiler);
                CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched static player-array initialization in {type.FullName}.");
            }
        }
    }


    // After static initialization, update only Forge Replay's private player-slot label array.
    [HarmonyWrapSafe]
    private static void InitializeStaticPlayerArrays_Postfix(MethodBase __originalMethod)
    {
        if (__originalMethod.DeclaringType?.GetField("Numbers", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is not string[] numbers)
            return;

        for (var slot = 0; slot < numbers.Length; slot++)
            numbers[slot] = (slot + 1).ToString();
    }

    // Patch constructors only for instance array fields identified as player-slot state.
    private static void PatchInstanceConstructors(Harmony harmony, Assembly assembly)
    {
        foreach (var type in GetTypes(assembly))
        {
            if (type.ContainsGenericParameters)
                continue;

            var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(field => field.FieldType.IsArray
                    && field.FieldType.GetArrayRank() <= 2
                    && IsPlayerField(field.Name));

            if (!fields.Any())
                continue;

            foreach (var constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                harmony.Patch(constructor, postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(ExpandInstanceArrays_Postfix))));
                CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched player-array expansion in {constructor.DeclaringType?.FullName}..ctor().");
            }
        }
    }

    // Expand only rank-appropriate player-state arrays, preserving existing values.
    [HarmonyWrapSafe]
    private static void ExpandInstanceArrays_Postfix(object __instance)
    {
        if (__instance is null)
            return;

        var type = __instance.GetType();
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            ExpandInstanceArray(__instance, field);
    }

    private static void ExpandInstanceArray(object instance, FieldInfo field)
    {
        if (!field.FieldType.IsArray || field.FieldType.GetArrayRank() is < 1 or > 2 || !IsPlayerField(field.Name))
            return;

        if (field.GetValue(instance) is not Array array)
            return;

        var size = PlayerArrayLength(field.Name);
        if (size <= array.GetLength(0))
            return;

        var lengths = Enumerable.Range(0, array.Rank).Select(array.GetLength).ToArray();
        lengths[0] = size;
        var expanded = Array.CreateInstance(field.FieldType.GetElementType()!, lengths);
        Array.Copy(array, expanded, array.Length);
        InitializeExpandedArrayElements(expanded);
        field.SetValue(instance, expanded);
        CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Expanded {instance.GetType().FullName}.{field.Name} from {array.GetLength(0)} to {size} slots.");
    }
#pragma warning restore S3011

    private static bool IsPlayerField(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower is "gearslots" or "loadoutslots" or "itemslots" or "flashnames" or "blockslots" or "hintnames"
            or "_loadout" or "_on" or "_asked")
            return false;

        return lower is "inrecording" or "noaimtold" or "topweapon" or "topenemy" or "tagsplaced" or "numbers" or "chatlabels" or "_hosted" or "_guessed"
            or "_matchcounts" or "_lastusems" or "_gave" or "_lastdropms" or "_grabbedms"
            or "healedshare" or "foamfired" or "boxesby" or "levelitemheld" or "_in"
            or "ally" or "seen" or "lastinteract" or "lastthrow" or "blocks" or "gave" or "got"
            || lower.Contains("slot") || lower.Contains("player") || lower.Contains("mate")
            || lower.Contains("holder") || lower.Contains("health") || lower.Contains("infection")
            || lower.Contains("damage")
            || lower.Contains("stamina") || lower.Contains("down") || lower.Contains("aim")
            || lower.Contains("wield") || lower.Contains("kit") || lower.Contains("gear")
            || lower.Contains("boost") || lower.Contains("shot") || lower.Contains("hurt")
            || lower.Contains("rescue") || lower.Contains("pack") || lower.Contains("sentry")
            || lower.Contains("mine") || lower.Contains("ammo") || lower.Contains("present")
            || lower.Contains("status") || lower.Contains("name") || lower.Contains("loadout")
            || lower.Contains("card") || lower.Contains("radar") || lower.Contains("grade")
            || lower.Contains("rating") || lower.Contains("carry") || lower.Contains("everheld")
            || lower.Contains("known") || lower.Contains("parts") || lower.Contains("motion")
            || lower.Contains("place") || lower.Contains("hands") || lower.Contains("hosted")
            || lower.Contains("guessed") || lower.Contains("anchor") || lower.Contains("swing")
            || lower.Contains("charg") || lower.Contains("kindof") || lower.Contains("retry")
            || lower.Contains("asked") || lower.Contains("agents") || lower.Contains("bodies")
            || lower.Contains("totals")
            || lower.Contains("remote");
    }

    private static IEnumerable<Type> GetTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(type => type is not null)!; }
    }

    private static IEnumerable<CodeInstruction> StaticPlayerArrays_Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var declaringType = __originalMethod.DeclaringType
            ?? throw new InvalidOperationException("Forge Replay static constructor has no declaring type.");
        var playerFields = GetStaticPlayerArrayFields(declaringType);
        var codes = new List<CodeInstruction>(instructions);

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i + 1].opcode != OpCodes.Newarr
                || !TryGetStoredPlayerField(codes, i + 2, playerFields, out var field, out var storeIndex)
                || !TryGetArraySizeGetter(codes[i], field, out var getter))
                continue;

            var initializeArrayIndex = FindInitializeArrayCall(codes, i + 2, storeIndex);
            if (initializeArrayIndex >= 0)
            {
                var elementType = field.FieldType.GetElementType()!;
                var expand = AccessTools.Method(typeof(ForgeReplayPatch), nameof(ExpandInitializedArray))!
                    .MakeGenericMethod(elementType);
                codes.Insert(initializeArrayIndex + 1, new CodeInstruction(OpCodes.Call, getter));
                codes.Insert(initializeArrayIndex + 2, new CodeInstruction(OpCodes.Call, expand));
            }
            else
            {
                ReplaceIntegerWithCall(codes[i], getter);
            }
        }

        for (var i = 0; i < codes.Count; i++)
        {
            if (!TryGetTwoDimensionalPlayerField(codes, i, playerFields, out var field))
                continue;

            var dimension = FindPlayerDimension(codes, i, field);
            ReplaceIntegerWithCall(codes[dimension], AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers)));
        }

        return codes;
    }

#pragma warning disable S3011
    // Private-field metadata is read only from Forge Replay and filtered to player-array fields before it guides allocation rewrites.
    private static HashSet<FieldInfo> GetStaticPlayerArrayFields(Type type) =>
        [.. type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => field.FieldType.IsArray && field.FieldType.GetArrayRank() is 1 or 2 && IsPlayerArrayField(field))];
#pragma warning restore S3011

    private static bool TryGetStoredPlayerField(List<CodeInstruction> codes, int start, HashSet<FieldInfo> playerFields, out FieldInfo field, out int storeIndex)
    {
        for (var i = start; i < codes.Count; i++)
        {
            if (codes[i].opcode != OpCodes.Stsfld)
                continue;

            if (codes[i].operand is FieldInfo storedField && playerFields.Contains(storedField))
            {
                field = storedField;
                storeIndex = i;
                return true;
            }

            break;
        }

        field = null!;
        storeIndex = -1;
        return false;
    }

    private static int FindInitializeArrayCall(List<CodeInstruction> codes, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (codes[i].opcode == OpCodes.Call
                && codes[i].operand is MethodInfo method
                && method.DeclaringType == typeof(System.Runtime.CompilerServices.RuntimeHelpers)
                && method.Name == nameof(System.Runtime.CompilerServices.RuntimeHelpers.InitializeArray))
                return i;
        }

        return -1;
    }

    private static bool TryGetArraySizeGetter(CodeInstruction instruction, FieldInfo field, out MethodInfo getter)
    {
        if (field.Name == "LastStatus" && instruction.opcode == OpCodes.Ldc_I4_S
            && Convert.ToInt32(instruction.operand) == 28)
        {
            getter = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetPlayerStatusLength));
            return true;
        }

        if (IsBodyStateField(field) && instruction.opcode == OpCodes.Ldc_I4_S
            && Convert.ToInt32(instruction.operand) == 36)
        {
            getter = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetBodyStateLength));
            return true;
        }

        if (instruction.opcode == OpCodes.Ldc_I4_4)
        {
            getter = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
            return true;
        }

        getter = null!;
        return false;
    }

    private static bool TryGetTwoDimensionalPlayerField(List<CodeInstruction> codes, int index, HashSet<FieldInfo> playerFields, out FieldInfo field)
    {
        if (codes[index].opcode == OpCodes.Newobj
            && codes[index].operand is ConstructorInfo constructor
            && constructor.DeclaringType?.IsArray == true
            && constructor.DeclaringType.GetArrayRank() == 2
            && TryGetStoredPlayerField(codes, index + 1, playerFields, out field, out _))
            return true;

        field = null!;
        return false;
    }

    private static int FindPlayerDimension(List<CodeInstruction> codes, int arrayConstructor, FieldInfo field)
    {
        var firstDimension = arrayConstructor - 2;
        if (firstDimension >= 0 && codes[firstDimension].opcode == OpCodes.Ldc_I4_4)
            return firstDimension;

        throw new InvalidOperationException($"Unable to find the first player dimension for {field.DeclaringType?.FullName}.{field.Name}.");
    }

    private static T[] ExpandInitializedArray<T>(T[] array, int length)
    {
        if (array.Length >= length)
            return array;

        var expanded = new T[length];
        Array.Copy(array, expanded, array.Length);
        return expanded;
    }

    private static Array GetExpandedStaticPlayerArray(RuntimeFieldHandle fieldHandle)
    {
        var field = FieldInfo.GetFieldFromHandle(fieldHandle);
        return ExpandStaticPlayerArray(field);
    }

    private static Array ExpandStaticPlayerArray(FieldInfo field)
    {
        lock (ExpandedStaticPlayerArrays)
        {
            if (ExpandedStaticPlayerArrays.TryGetValue(field, out var cached))
                return cached;

            if (field.GetValue(null) is not Array array)
                throw new InvalidOperationException($"Forge Replay player field {field.DeclaringType?.FullName}.{field.Name} is not initialized as an array.");

            var length = PlayerArrayLength(field);
            if (array.GetLength(0) >= length)
            {
                ExpandedStaticPlayerArrays.Add(field, array);
                return array;
            }

            var lengths = Enumerable.Range(0, array.Rank).Select(array.GetLength).ToArray();
            lengths[0] = length;
            var expanded = Array.CreateInstance(field.FieldType.GetElementType()!, lengths);
            Array.Copy(array, expanded, array.Length);
            InitializeExpandedArrayElements(expanded);

            if (expanded is string[] strings)
            {
                for (var i = 0; i < strings.Length; i++)
                    strings[i] ??= field.Name == "Numbers"
                        ? (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : "";
            }

            ExpandedStaticPlayerArrays.Add(field, expanded);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Expanded static player array {field.DeclaringType?.FullName}.{field.Name} from {array.GetLength(0)} to {length} slots.");
            return expanded;
        }
    }

    private static void ReplaceIntegerWithCall(CodeInstruction instruction, MethodInfo getter)
    {
        instruction.opcode = OpCodes.Call;
        instruction.operand = getter;
    }

    private static void PlayerBounds_Manipulator(ILContext il)
    {
        var getMax = il.Import(AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers)));
        foreach (var instr in il.Instrs)
        {
            if (instr.OpCode != Mono.Cecil.Cil.OpCodes.Ldc_I4_4)
                continue;

            var next = instr.Next;
            while (next is not null && next.OpCode.Code is Mono.Cecil.Cil.Code.Conv_I8 or Mono.Cecil.Cil.Code.Conv_U8 or Mono.Cecil.Cil.Code.Conv_I or Mono.Cecil.Cil.Code.Conv_U)
                next = next.Next;

            if (next is null || next.OpCode.Code is not (
                Mono.Cecil.Cil.Code.Clt or Mono.Cecil.Cil.Code.Clt_Un or Mono.Cecil.Cil.Code.Cgt or Mono.Cecil.Cil.Code.Cgt_Un
                or Mono.Cecil.Cil.Code.Blt or Mono.Cecil.Cil.Code.Blt_S or Mono.Cecil.Cil.Code.Blt_Un or Mono.Cecil.Cil.Code.Blt_Un_S
                or Mono.Cecil.Cil.Code.Bge or Mono.Cecil.Cil.Code.Bge_S or Mono.Cecil.Cil.Code.Bge_Un or Mono.Cecil.Cil.Code.Bge_Un_S
                or Mono.Cecil.Cil.Code.Ble or Mono.Cecil.Cil.Code.Ble_S or Mono.Cecil.Cil.Code.Bgt or Mono.Cecil.Cil.Code.Bgt_S))
                continue;

            instr.OpCode = Mono.Cecil.Cil.OpCodes.Call;
            instr.Operand = getMax;
        }
    }

    private static void PatchPlayerBounds(Harmony harmony, Type type, string methodName)
    {
        var method = AccessTools.Method(type, methodName);
        if (method is null)
        {
            LogWarning($"Skipping Forge Replay PlayerBounds patch for {type.FullName}::{methodName}(): method not found.");
            return;
        }
        try
        {
            harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerBounds_Transpiler))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched player bounds for {type.FullName}::{methodName}().");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay patch for {type.FullName}::{methodName}(): {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void PatchSlotMasks(Harmony harmony, Type type, string methodName)
    {
        var method = AccessTools.Method(type, methodName);
        if (method is null)
        {
            LogWarning($"Skipping Forge Replay slot-mask patch for {type.FullName}::{methodName}(): method not found.");
            return;
        }

        try
        {
            harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(SlotMask_Transpiler))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched slot masks for {type.FullName}::{methodName}().");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay slot-mask patch for {type.FullName}::{methodName}(): {ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

#pragma warning disable S3011
    // Patches only methods declared on a Forge Replay type that already holds player-slot arrays; no private members are invoked.
    // Third-party mod internals, no public API
    private static void PatchStaticPlayerArrayAccesses(Harmony harmony, Type type)
    {
        if (GetStaticPlayerArrayFields(type).Count == 0)
            return;

        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StaticPlayerArrayAccess_Transpiler)));
        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => !method.ContainsGenericParameters && method.GetMethodBody() is not null);
        foreach (var method in methods)
        {
            harmony.Patch(method, transpiler: transpiler);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched static player-array access in {method.DeclaringType?.FullName}::{method.Name}().");
        }
    }
#pragma warning restore S3011

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> StaticPlayerArrayAccess_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var expand = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetExpandedStaticPlayerArray));
        var i = 0;
        while (i < codes.Count)
        {
            if (codes[i].opcode != OpCodes.Ldsfld
                || codes[i].operand is not FieldInfo field
                || !field.FieldType.IsArray
                || field.FieldType.GetArrayRank() is < 1 or > 2
                || !IsPlayerArrayField(field))
            {
                i++;
                continue;
            }

            codes[i].opcode = OpCodes.Ldtoken;
            codes.Insert(i + 1, new CodeInstruction(OpCodes.Call, expand));
            codes.Insert(i + 2, new CodeInstruction(OpCodes.Castclass, field.FieldType));
            i += 3;
        }

        return codes;
    }

#pragma warning disable S3011
    // Non-public constructors are patched only to expand the instance's player arrays after initialization.
    private static void PatchConstructorPlayerBounds(Harmony harmony, Type type)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerBounds_Transpiler)));
        var constructors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (constructors.Length == 0)
            throw new MissingMethodException($"Unable to find a constructor for {type.FullName}.");

        foreach (var constructor in constructors)
        {
            harmony.Patch(constructor, transpiler: transpiler);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched constructor player bounds in {constructor.DeclaringType?.FullName}..ctor().");
        }
    }

    // Forge Replay's player entities occupy [0, MaxPlayers); shift enemy entities so their IDs remain disjoint.
    // Private method discovery is limited to this fixed list of internal entity-ID helpers.
    private static void PatchEnemyEntityOffsets(Harmony harmony, Type type)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(EnemyEntityOffset_Transpiler)));
        var methods = new[] { "KeyOf", "Hot", "Mind", "Track", "End", "WriteSpawn", "WriteLook", "WriteMind", "SampleOne" };
        var candidates = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => methods.Contains(method.Name))
            .Where(method => method.Name != "Hot"
                || (method.GetParameters() is [{ ParameterType: var parameterType }] && parameterType == typeof(int)));

        foreach (var method in candidates)
        {
            harmony.Patch(method, transpiler: transpiler);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched enemy entity offsets in {method.DeclaringType?.FullName}::{method.Name}().");
        }
    }

    // Scan generated nested methods belonging to the requested owner method; no private game logic is invoked.
    private static void PatchGeneratedPlayerMethods(Harmony harmony, Type ownerType, string outerMethodName)
    {
        var boundsTranspiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(GeneratedPlayerBounds_Transpiler)));
        var arraysTranspiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(GeneratedPlayerArrays_Transpiler)));
        var staticArraysTranspiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StaticPlayerArrayAccess_Transpiler)));
        var generatedMethods = GetTypes(ownerType.Assembly)
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(method => method.Name.Contains($"<{outerMethodName}>", StringComparison.Ordinal));

        foreach (var method in generatedMethods)
        {
            harmony.Patch(method, transpiler: boundsTranspiler);
            harmony.Patch(method, transpiler: arraysTranspiler);
            harmony.Patch(method, transpiler: staticArraysTranspiler);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched generated player method {method.DeclaringType?.FullName}::{method.Name}().");
        }
    }
#pragma warning restore S3011

    // Iterator MoveNext methods can contain try/finally exception blocks, so use the IL manipulator path.
    private static void PatchGeneratedIteratorIL(Harmony harmony, Type ownerType, string methodName)
    {
        var stateMachine = GetTypes(ownerType.Assembly)
            .FirstOrDefault(type => type.Name.Contains($"<{methodName}>", StringComparison.Ordinal))
            ?? throw new MissingMethodException($"Unable to find the generated {ownerType.FullName}.{methodName}() iterator.");
        var iteratorMethod = AccessTools.Method(stateMachine, "MoveNext")
            ?? throw new MissingMethodException($"Unable to find MoveNext() for the generated {ownerType.FullName}.{methodName}() iterator.");

        try
        {
            harmony.Patch(iteratorMethod, ilmanipulator: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(PlayerBounds_Manipulator))));
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched {ownerType.FullName}.{methodName}() through the IL manipulator.");
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay iterator patch for {ownerType.FullName}.{methodName}(): {ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void PatchMethod(Harmony harmony, Type type, string methodName, string transpilerName)
    {
        var method = AccessTools.Method(type, methodName);
        if (method is null)
            return;

        harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), transpilerName)));
        CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Applied {transpilerName} to {type.FullName}::{methodName}().");
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> RosterPlayerBounds_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getCapacity = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetRosterPlayerCount));
        var codes = new List<CodeInstruction>(instructions);
        var replacements = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4 || !IsCompareOrBranch(codes[i + 1].opcode))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getCapacity;
            replacements++;
        }

        if (replacements == 0)
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"No hardcoded four-player comparison found in ReplayScreen.Roster().");

        return codes;
    }

    private static int GetRosterPlayerCount()
    {
        var instance = Instance;
        var capacity = (int)PluginConfig.MaxPlayers;
        foreach (var field in instance._rosterPlayerArrays)
        {
            var array = ExpandStaticPlayerArray(field);
            capacity = Math.Min(capacity, array.GetLength(0));
        }

        if (capacity < PluginConfig.MaxPlayers && !instance._rosterCapacityWarningLogged)
        {
            LogWarning($"Forge Replay roster arrays are only expanded to {capacity} of {PluginConfig.MaxPlayers} configured player slots.");
            instance._rosterCapacityWarningLogged = true;
        }

        return capacity;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerBounds_Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var replacements = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4)
                continue;

            // skip conv.i8/conv.u8 etc. (ulong comparisons like `num2 > 4` in RunSummary.Decode)
            var next = i + 1;
            while (next < codes.Count && IsConv(codes[next].opcode))
                next++;

            if (next >= codes.Count || !IsCompareOrBranch(codes[next].opcode))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;
            replacements++;
        }

        if (replacements == 0)
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"No hardcoded four-player comparison found in {__originalMethod.DeclaringType?.FullName}::{__originalMethod.Name}().");

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> GeneratedPlayerBounds_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4 && IsCompareOrBranch(codes[i + 1].opcode))
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getMax;
            }
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> GeneratedPlayerArrays_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4
                && codes[i + 1].opcode == OpCodes.Newarr
                && codes[i + 1].operand is Type elementType
                && elementType.Name == "StatCell")
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getMax;
            }
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerRange_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4
                && codes[i + 1].operand is MethodInfo method
                && method.Name == "Range"
                && method.DeclaringType == typeof(Enumerable))
                matches.Add(i);
        }

        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected one four-slot Enumerable.Range() in Forge Replay rating cache, found {matches.Count}.");

        codes[matches[0]].opcode = OpCodes.Call;
        codes[matches[0]].operand = getMax;
        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerRangeAny_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4
                && codes[i + 1].operand is MethodInfo { Name: "Range" } method
                && method.DeclaringType == typeof(Enumerable))
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getMax;
            }
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerLocalArrays_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var replacements = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4 || codes[i + 1].opcode != OpCodes.Newarr)
                continue;

            if (codes[i + 1].operand is not Type elementType
                || (elementType != typeof(bool) && elementType != typeof(uint)))
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;
            replacements++;
        }

        if (replacements != 2)
            throw new InvalidOperationException($"Expected two player-indexed local arrays in Forge Replay.Mark(), found {replacements}.");

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerRatingLayout_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var getGaps = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetRatingCardGaps));
        var codes = new List<CodeInstruction>(instructions);
        var cardCount = new List<int>();
        var gaps = new List<int>();

        for (var i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_R4 || codes[i].operand is not float value)
                continue;

            if (value is > 3.99f and < 4.01f)
                cardCount.Add(i);
            else if (value is > 41.99f and < 42.01f)
                gaps.Add(i);
        }

        if (cardCount.Count != 1 || gaps.Count != 1)
            throw new InvalidOperationException($"Unexpected ReplayScreen.RatingLayout() shape: {cardCount.Count} card counts, {gaps.Count} gap totals (expected 1/1).");

        codes[gaps[0]].opcode = OpCodes.Call;
        codes[gaps[0]].operand = getGaps;

        codes[cardCount[0]].opcode = OpCodes.Call;
        codes[cardCount[0]].operand = getMax;
        codes.Insert(cardCount[0] + 1, new CodeInstruction(OpCodes.Conv_R4));
        return codes;
    }

    private static float GetRatingCardGaps() => (PluginConfig.MaxPlayers - 1) * 14f;

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerArrayAlloc_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4 && codes[i + 1].opcode == OpCodes.Newarr)
                matches.Add(i);
        }

        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected one four-slot player array in Forge Replay.Highlights.Pick(), found {matches.Count}.");

        codes[matches[0]].opcode = OpCodes.Call;
        codes[matches[0]].operand = getMax;
        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerMatrix_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4
                && codes[i + 1].opcode == OpCodes.Newobj
                && codes[i + 1].operand is ConstructorInfo constructor
                && constructor.DeclaringType?.IsArray == true
                && constructor.DeclaringType.GetArrayRank() == 2
                && constructor.DeclaringType.GetElementType()?.Name == "StatCell")
                matches.Add(i);
        }

        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected one player-sized StatCell matrix in Forge Replay.Statistics(), found {matches.Count}.");

        codes[matches[0]].opcode = OpCodes.Call;
        codes[matches[0]].operand = getMax;
        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> PlayerMatrixAllocations_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);

        for (var i = 0; i < codes.Count - 2; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4
                || codes[i + 2].opcode != OpCodes.Newobj
                || codes[i + 2].operand is not ConstructorInfo { DeclaringType: { IsArray: true } arrayType }
                || arrayType.GetArrayRank() != 2)
                continue;

            // first dimension is always the player slot
            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;

            // square player x player matrices (FriendlyDamage[4, 4])
            if (codes[i + 1].opcode == OpCodes.Ldc_I4_4)
            {
                codes[i + 1].opcode = OpCodes.Call;
                codes[i + 1].operand = getMax;
            }
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> EnemyEntityOffset_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_4)
                continue;

            // "Fields.Position + 4" is a byte offset to the Y component, not a player count.
            if (i + 1 < codes.Count && codes[i + 1].opcode == OpCodes.Add)
                continue;

            codes[i].opcode = OpCodes.Call;
            codes[i].operand = getMax;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> SlotMask_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode != OpCodes.Ldc_I4_3 || codes[i + 1].opcode != OpCodes.And)
                continue;

            codes[i].opcode = OpCodes.Nop;
            codes[i].operand = null;
            codes[i + 1].opcode = OpCodes.Nop;
            codes[i + 1].operand = null;
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> NewPlayerStatsArray_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4 && codes[i + 1].opcode == OpCodes.Newarr)
                matches.Add(i);
        }

        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected exactly 1 PlayerStats[4] allocation in StatsClock.Advance(), found {matches.Count}.");

        var target = codes[matches[0]];
        target.opcode = OpCodes.Call;
        target.operand = getMax;

        var fill = AccessTools.Method(typeof(ForgeReplayPatch), nameof(StatsClock_Advance_Postfix));
        for (var i = 0; i < codes.Count; i++)
        {
            if (codes[i].operand is MethodInfo { Name: "set_Players" })
            {
                codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_0));
                codes.Insert(i + 2, new CodeInstruction(OpCodes.Call, fill));
                break;
            }
        }

        return codes;
    }

    [HarmonyWrapSafe]
    private static void StatsClock_Advance_Postfix(object __instance)
    {
        var playersProperty = AccessTools.Property(__instance.GetType(), "Players");
        if (playersProperty?.GetValue(__instance) is not Array players)
            return;

        var playerStatsType = players.GetType().GetElementType()!;
        for (var slot = 0; slot < players.Length; slot++)
        {
            if (players.GetValue(slot) is null)
                players.SetValue(Activator.CreateInstance(playerStatsType, nonPublic: true), slot);
        }
    }

    private static bool IsBodyStateField(FieldInfo field) =>
    field.DeclaringType?.Name == "BodyRecorder" && field.Name is "Last" or "LastTime";

    private static bool IsPlayerArrayField(FieldInfo field) =>
        (field.DeclaringType?.Name == "ReplayKeys" && field.Name == "Watch")
        || IsPlayerField(field.Name) || IsBodyStateField(field);

    private static int GetBodyStateLength() => PluginConfig.MaxPlayers * 9;
    private static int PlayerArrayLength(FieldInfo field) =>
        IsBodyStateField(field) ? PluginConfig.MaxPlayers * 9 : PlayerArrayLength(field.Name);

    private static int PlayerArrayLength(string fieldName) => fieldName switch
    {
        "LastStatus" => PluginConfig.MaxPlayers * 7,
        "ChatLabels" => PluginConfig.MaxPlayers + 1,
        _ => PluginConfig.MaxPlayers
    };

    private static int GetPlayerStatusLength() => PluginConfig.MaxPlayers * 7;

    private static Exception? DirectorChoose_Finalizer(Exception? __exception, int current, ref int __result)
    {
        if (__exception is null)
            return null;

        __result = current;
        return null;
    }

    private static void InitializeExpandedArrayElements(Array array)
    {
        var elementType = array.GetType().GetElementType();
        if (elementType?.Name != "PlayerStats"
            && elementType?.Name != "Series"
            && elementType?.Name != "RadarChart"
            && !(elementType?.IsGenericType == true
                && elementType.GetGenericTypeDefinition().Name is "Shown`1" or "List`1" or "Dictionary`2"))
            return;

        for (var slot = 0; slot < array.Length; slot++)
        {
            if (array.GetValue(slot) is null)
                array.SetValue(Activator.CreateInstance(elementType, nonPublic: true), slot);
        }
    }

    private static bool IsConv(OpCode op) =>
        op == OpCodes.Conv_I8 || op == OpCodes.Conv_U8 || op == OpCodes.Conv_I ||
        op == OpCodes.Conv_U || op == OpCodes.Conv_I4 || op == OpCodes.Conv_U4;

    private static bool IsCompareOrBranch(OpCode opcode) => opcode == OpCodes.Clt || opcode == OpCodes.Clt_Un
        || opcode == OpCodes.Cgt || opcode == OpCodes.Cgt_Un
        || opcode == OpCodes.Blt || opcode == OpCodes.Blt_S || opcode == OpCodes.Blt_Un || opcode == OpCodes.Blt_Un_S
        || opcode == OpCodes.Bge || opcode == OpCodes.Bge_S || opcode == OpCodes.Bge_Un || opcode == OpCodes.Bge_Un_S
        || opcode == OpCodes.Ble || opcode == OpCodes.Ble_S || opcode == OpCodes.Ble_Un || opcode == OpCodes.Ble_Un_S
        || opcode == OpCodes.Bgt || opcode == OpCodes.Bgt_S || opcode == OpCodes.Bgt_Un || opcode == OpCodes.Bgt_Un_S;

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

    private static void PatchMethodSafe(Harmony harmony, Type type, string methodName, string transpilerName)
    {
        try
        {
            PatchMethod(harmony, type, methodName, transpilerName);
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay patch for {type.FullName}::{methodName}(): {ex.InnerException?.Message ?? ex.Message}");
        }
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

    private static void PatchReplayAnalysisRecovery(Harmony harmony, Type replayer)
    {
        var analyse = AccessTools.GetDeclaredMethods(replayer)
            .FirstOrDefault(method => method.Name == "Analyse"
                && method.ReturnType.IsGenericType
                && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>));
        if (analyse is null)
        {
            LogWarning($"Skipping Forge Replay analysis recovery for {replayer.FullName}: compatible Analyse method was not found.");
            return;
        }

        try
        {
            harmony.Patch(analyse,
                postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(Replayer_Analyse_Postfix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(Replayer_Analyse_Finalizer))));
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay analysis recovery for {replayer.FullName}::{analyse.Name}(): {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static bool TryGetReplayAnalysisInputs(MethodBase originalMethod, object[] args, out string path, out object header, out System.Threading.CancellationToken cancellationToken)
    {
        var parameters = originalMethod.GetParameters();
        path = "";
        header = null!;
        cancellationToken = default;
        var foundPath = false;

        for (var index = 0; index < parameters.Length && index < args.Length; index++)
        {
            if (parameters[index].ParameterType == typeof(string) && args[index] is string suppliedPath)
            {
                path = suppliedPath;
                foundPath = true;
            }
            else if (parameters[index].ParameterType.Name == "ReplayHeader" && args[index] is object suppliedHeader)
            {
                header = suppliedHeader;
            }
            else if (parameters[index].ParameterType == typeof(System.Threading.CancellationToken)
                && args[index] is System.Threading.CancellationToken suppliedCancellationToken)
            {
                cancellationToken = suppliedCancellationToken;
            }
        }

        return foundPath && header is not null;
    }

    private static void Replayer_Analyse_Postfix(object[] __args, MethodBase __originalMethod, ref object __result)
    {
        if (__result is null || !TryGetReplayAnalysisInputs(__originalMethod, __args, out var path, out var header, out var cancellationToken))
            return;

        try
        {
            var taskType = __result.GetType();
            if (!taskType.IsGenericType || taskType.GetGenericTypeDefinition() != typeof(Task<>))
                return;

            var recover = AccessTools.Method(typeof(ForgeReplayPatch), nameof(RecoverReplayAnalysisTask))!
                .MakeGenericMethod(taskType.GetGenericArguments()[0]);
            __result = recover.Invoke(null, [__result, path, header, __originalMethod.DeclaringType!.Assembly, cancellationToken])!;
        }
        catch (Exception ex)
        {
            LogWarning($"Unable to monitor Forge Replay analysis task for {Path.GetFileName(path)}: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static Exception? Replayer_Analyse_Finalizer(Exception? __exception, object[] __args, MethodBase __originalMethod, ref object __result)
    {
        if (__exception is null)
            return null;

        if (!TryGetReplayAnalysisInputs(__originalMethod, __args, out var path, out var header, out var cancellationToken))
        {
            LogWarning($"Forge Replay analysis setup failed and its signature was not recognized: {__exception}");
            return __exception;
        }

        try
        {
            if (__originalMethod is not MethodInfo methodInfo || !methodInfo.ReturnType.IsGenericType)
                throw new InvalidOperationException("Forge Replay Analyse does not return a generic task.");

            __result = CreateReplayAnalysisFallback(path, header, __originalMethod.DeclaringType!.Assembly, methodInfo.ReturnType.GetGenericArguments()[0], cancellationToken);
            LogWarning($"Forge Replay could not prepare optional game-data estimates for {Path.GetFileName(path)}; the recording will be analyzed without those estimates. Cause: {__exception.Message}");
            return null;
        }
        catch (Exception fallbackException)
        {
            LogWarning($"Forge Replay analysis setup and fallback both failed for {Path.GetFileName(path)}. Original: {__exception}; fallback: {fallbackException}");
            return __exception;
        }
    }

    private static async Task<T> RecoverReplayAnalysisTask<T>(Task<T> analysisTask, string path, object header, Assembly assembly, System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            return await analysisTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogWarning($"Forge Replay analysis failed for {Path.GetFileName(path)}; retrying without optional game-data estimates. Cause: {ex}");
            try
            {
                var fallbackTask = (Task<T>)CreateReplayAnalysisFallback(path, header, assembly, typeof(T), cancellationToken);
                return await fallbackTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception fallbackException)
            {
                LogWarning($"Forge Replay analysis retry also failed for {Path.GetFileName(path)}: {fallbackException}");
                throw new AggregateException("Forge Replay analysis and its compatibility fallback both failed.", ex, fallbackException);
            }
        }
    }

    private static object CreateReplayAnalysisFallback(string path, object header, Assembly assembly, Type analysisResultType, System.Threading.CancellationToken cancellationToken)
    {
        var fallback = AccessTools.Method(typeof(ForgeReplayPatch), nameof(RunReplayAnalysisFallbackAsync))!
            .MakeGenericMethod(analysisResultType);
        return fallback.Invoke(null, [path, header, assembly, cancellationToken])
            ?? throw new InvalidOperationException("Unable to start Forge Replay's compatibility analysis.");
    }

    private static Task<T> RunReplayAnalysisFallbackAsync<T>(string path, object header, Assembly assembly, System.Threading.CancellationToken cancellationToken) =>
        Task.Run(() => (T)RunReplayAnalysisFallback(path, header, assembly, typeof(T), cancellationToken), cancellationToken);

    private static object RunReplayAnalysisFallback(string path, object header, Assembly assembly, Type analysisResultType, System.Threading.CancellationToken cancellationToken)
    {
        var timelineType = GetTypes(assembly).FirstOrDefault(type => type.Name == "Timeline");
        var chunkLogType = GetTypes(assembly).FirstOrDefault(type => type.Name == "ChunkLog");
        var analysisType = GetTypes(assembly).FirstOrDefault(type => type.Name == "Analysis");
        var run = analysisType is null ? null : AccessTools.GetDeclaredMethods(analysisType)
            .FirstOrDefault(method => method.Name == "Run" && method.IsStatic
                && method.ReturnType == analysisResultType
                && method.GetParameters() is var parameters && parameters.Length == 8
                && parameters[0].ParameterType == timelineType
                && parameters[1].ParameterType == typeof(bool)
                && parameters[2].ParameterType == typeof(int)
                && parameters[7].ParameterType == typeof(System.Threading.CancellationToken));
        var open = chunkLogType is null ? null : AccessTools.GetDeclaredMethods(chunkLogType)
            .FirstOrDefault(method => method.Name == "Open" && method.IsStatic
                && method.GetParameters() is var parameters && parameters.Length == 2
                && parameters[0].ParameterType.IsAssignableFrom(typeof(FileStream))
                && (parameters[1].ParameterType == typeof(uint) || parameters[1].ParameterType == typeof(int)));
        var timelineConstructor = timelineType is null ? null : AccessTools.GetDeclaredConstructors(timelineType, false)
            .FirstOrDefault(constructor => constructor.GetParameters() is [{ ParameterType: var parameterType }]
                && chunkLogType is not null && parameterType == chunkLogType);
        if (timelineType is null || chunkLogType is null || analysisType is null || run is null || open is null
            || timelineConstructor is null || analysisResultType != run.ReturnType)
            throw new MissingMethodException("Forge Replay's timeline/analysis API does not match the supported fallback shape.");


#pragma warning disable S3011
        // Third-party mod internals, no public API
        // Read-only access to three named ReplayHeader members; fallback aborts if any are missing.
        var properties = header.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
#pragma warning restore S3011
        var exact = properties.FirstOrDefault(property => property.Name == "RecorderIsHost")?.GetValue(header) as bool?;
        var recorderSlot = properties.FirstOrDefault(property => property.Name == "RecorderSlot")?.GetValue(header) as int?;
        var players = properties.FirstOrDefault(property => property.Name == "Players")?.GetValue(header);
        if (exact is null || recorderSlot is null || players is null)
            throw new MissingMemberException("Forge Replay ReplayHeader is missing recorder or player metadata.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var chunkVersion = open.GetParameters()[1].ParameterType == typeof(uint) ? 13u : 13;
        var chunkLog = open.Invoke(null, [stream, chunkVersion])
            ?? throw new InvalidOperationException("Forge Replay ChunkLog.Open returned null.");
        var timeline = timelineConstructor.Invoke([chunkLog]);
        return run.Invoke(null, [timeline, exact.Value, recorderSlot.Value, null, null, null, players, cancellationToken])
            ?? throw new InvalidOperationException("Forge Replay Analysis.Run returned null.");
    }

#pragma warning disable S3011
    // Diagnostic: Analysis.Run swallows report failures into ReportFailure; surface them.
    // The known third-party result property is read only to report a string; no unrelated members are invoked or changed.
    private static void LogReportFailure_Postfix(object __result)
    {
        var failure = __result?.GetType()
            .GetProperty("ReportFailure", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(__result) as string;

        if (!string.IsNullOrEmpty(failure))
            LogWarning($"Forge Replay run report failed: {failure}");
    }
#pragma warning restore S3011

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
