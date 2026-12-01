using GTFO.LobbyExpansion.Util;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;

namespace GTFO.LobbyExpansion.Compatibility;

public class ForgeCorePatch : IModCompatibilityPatch
{
    public const string PluginGuid = "NAinfini.ForgeCore";
    private const bool VerboseLogging = false;

    public static ForgeCorePatch Instance { get; } = new();

    private ForgeCorePatch() { }

    public bool ShouldApply() => BepInExUtil.IsPluginLoaded(PluginGuid);

    public void Apply(Harmony harmony)
    {
        CompatibilityPatchLog.Register(nameof(ForgeCorePatch), static () => VerboseLogging);

        var pluginInstance = BepInExUtil.GetPluginInstance(PluginGuid);
        var assembly = pluginInstance.GetType().Assembly;

        PatchResolveParserCrash(assembly);
        ExpandStaticPlayerArrays(assembly);
        PatchInstanceConstructors(harmony, assembly);

        PatchNamedTypeMethod(harmony, assembly, "GameCompass", "Lookup", "HardcodedFourLoop_Transpiler");
        PatchNamedTypeMethod(harmony, assembly, "GameCompass", "AddMate", "HardcodedFourLoop_Transpiler");
        PatchGameCompassConstructor(harmony, assembly);
        PatchOwnHits(harmony, assembly);

        CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Applied compatibility patches for {PluginConfig.MaxPlayers} player slots (OwnHits wire width: {GetWireCountBytes()} bytes).");
    }

    // Forge Core private reflection is safe because it only replaces known player-array fields with larger arrays.
#pragma warning disable S3011
    private static void ExpandStaticPlayerArrays(Assembly assembly)
    {
        foreach (var type in GetTypes(assembly))
        {
            if (type.ContainsGenericParameters)
                continue;

            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!field.FieldType.IsArray || field.FieldType.GetArrayRank() != 1 || field.IsInitOnly || !IsPlayerField(field.Name))
                    continue;

                if (field.GetValue(null) is not Array array)
                    continue;

                if (array.Length >= PluginConfig.MaxPlayers)
                {
                    CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Static player array {type.FullName}.{field.Name} already has {array.Length} slots (configured: {PluginConfig.MaxPlayers}).");
                    continue;
                }

                var expanded = Array.CreateInstance(field.FieldType.GetElementType()!, PluginConfig.MaxPlayers);
                Array.Copy(array, expanded, array.Length);
                field.SetValue(null, expanded);
                CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Expanded static player array {type.FullName}.{field.Name} from {array.Length} to {PluginConfig.MaxPlayers} slots.");
            }
        }
    }

    // Forge Core constructor reflection is safe because it inspects only array fields whose names match player-slot state.
    private static void PatchInstanceConstructors(Harmony harmony, Assembly assembly)
    {
        foreach (var type in GetTypes(assembly))
        {
            if (type.ContainsGenericParameters || type.IsValueType)
                continue;

            var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(field => field.FieldType.IsArray
                    && field.FieldType.GetArrayRank() == 1
                    && IsPlayerField(field.Name));

            if (!fields.Any())
                continue;

            foreach (var constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(constructor => !constructor.ContainsGenericParameters))
            {
                try
                {
                    harmony.Patch(constructor, postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(ExpandInstanceArrays_Postfix))));
                    CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Installed player-array expansion on {constructor.DeclaringType?.FullName}..ctor().");
                }
                catch (Exception ex)
                {
                    L.Warning($"Skipping Forge Core constructor patch for {constructor.DeclaringType?.FullName}: {ex.Message}");
                }
            }
        }
    }

    // Forge Core postfix reflection is safe because it copies existing values and enlarges only player-slot array fields.
    [HarmonyWrapSafe]
    private static void ExpandInstanceArrays_Postfix(object __instance)
    {
        if (__instance is null)
            return;

        var type = __instance.GetType();
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (!field.FieldType.IsArray || field.FieldType.GetArrayRank() != 1 || !IsPlayerField(field.Name))
                continue;

            if (field.GetValue(__instance) is not Array array)
                continue;

            if (array.Length >= PluginConfig.MaxPlayers)
            {
                CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Instance player array {type.FullName}.{field.Name} already has {array.Length} slots (configured: {PluginConfig.MaxPlayers}).");
                continue;
            }

            var expanded = Array.CreateInstance(field.FieldType.GetElementType()!, PluginConfig.MaxPlayers);
            Array.Copy(array, expanded, array.Length);
            field.SetValue(__instance, expanded);
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Expanded instance player array {type.FullName}.{field.Name} from {array.Length} to {PluginConfig.MaxPlayers} slots.");
        }
    }
#pragma warning restore S3011

    private static bool IsPlayerField(string name)
    {
        var lower = name.ToLowerInvariant();

        // "ring" and "tag" also match unrelated names (string, spring, stage, _rings of a decal pool, ...).
        if (lower.Contains("string") || lower.Contains("spring") || lower is "_rings" or "placevalues")
            return false;

        return lower.Contains("slot") || lower.Contains("player") || lower.Contains("mate")
            || lower.Contains("holder") || lower.Contains("health") || lower.Contains("infection")
            || lower.Contains("stamina") || lower.Contains("down") || lower.Contains("aim")
            || lower.Contains("wield") || lower.Contains("kit") || lower.Contains("gear")
            || lower.Contains("boost") || lower.Contains("shot") || lower.Contains("hurt")
            || lower.Contains("rescue") || lower.Contains("pack") || lower.Contains("sentry")
            || lower.Contains("mine") || lower.Contains("ammo") || lower.Contains("present")
            || lower.Contains("status") || lower.Contains("loadout")
            || lower.Contains("part") || lower.Contains("motion") || lower.Contains("place")
            || lower.Contains("hand") || lower.Contains("tag") || lower.Contains("ring")
            || lower.Contains("matecolour") || lower.Contains("mateslot");
    }

    private static IEnumerable<Type> GetTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(type => type is not null)!; }
    }

    private static void PatchNamedTypeMethod(Harmony harmony, Assembly assembly, string typeName, string methodName, string transpilerName)
    {
        var type = GetTypes(assembly).FirstOrDefault(candidate => candidate.Name == typeName);
        if (type is null)
        {
            L.Warning($"Forge Core patch target {typeName}.{methodName} not found: type is missing (ForgeCore renamed or removed it?).");
            return;
        }

        var method = AccessTools.Method(type, methodName);
        if (method is null)
        {
            L.Warning($"Forge Core patch target {typeName}.{methodName} not found: method is missing.");
            return;
        }

        try
        {
            harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), transpilerName)));
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Applied {transpilerName} to {type.FullName}::{methodName}().");
        }
        catch (Exception ex)
        {
            L.Warning($"Skipping Forge Core patch for {typeName}.{methodName}: {ex.Message}");
        }
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> HardcodedFourLoop_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeCorePatch), nameof(GetMaxPlayers));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();

        for (var i = 0; i < codes.Count - 2; i++)
        {
            if (IsLdloc(codes[i].opcode)
                && codes[i + 1].opcode == OpCodes.Ldc_I4_4
                && IsCompareOrBranch(codes[i + 2].opcode))
                matches.Add(i + 1);

            if (codes[i].opcode == OpCodes.Ldc_I4_4
                && IsCompareOrBranch(codes[i + 1].opcode))
                matches.Add(i);
        }

        matches = [.. matches.Distinct()];
        if (matches.Count == 0)
        {
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"No hardcoded four-player loop comparison was found in the patched method.");
            return codes;
        }

        CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Replacing {matches.Count} hardcoded four-player loop bound(s) with MaxPlayers={PluginConfig.MaxPlayers}.");
        foreach (var index in matches)
        {
            var target = codes[index];
            target.opcode = OpCodes.Call;
            target.operand = getMax;
        }

        return codes;
    }

    private static bool IsLdloc(OpCode opcode) => opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1
        || opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3 || opcode == OpCodes.Ldloc_S || opcode == OpCodes.Ldloc;

    private static bool IsCompareOrBranch(OpCode opcode) => opcode == OpCodes.Clt || opcode == OpCodes.Clt_Un
        || opcode == OpCodes.Blt || opcode == OpCodes.Blt_S || opcode == OpCodes.Blt_Un || opcode == OpCodes.Blt_Un_S
        || opcode == OpCodes.Bge || opcode == OpCodes.Bge_S || opcode == OpCodes.Bge_Un || opcode == OpCodes.Bge_Un_S;

    private static EventHandler<PatchManager.PatcherResolverEventArgs>? _forgeResolve;

    // Forge Core resolves hooks through an IL parser that can reject valid managed methods.
    // Wrap resolution and ignore only unsupported managed-IL parser failures.
    private static void PatchResolveParserCrash(Assembly assembly)
    {
        var resolve = GetTypes(assembly)
            .Where(type => type.Name == "Hooks")
            .Select(type => AccessTools.Method(type, "Resolve"))
            .FirstOrDefault(method => method is not null
                && method.GetParameters() is [_, { ParameterType: var argsType }]
                && argsType == typeof(PatchManager.PatcherResolverEventArgs));

        if (resolve is null)
        {
            L.Warning("Forge Core Hooks.Resolve was not found; patches on methods with unusual IL may still be refused.");
            return;
        }

        _forgeResolve = (EventHandler<PatchManager.PatcherResolverEventArgs>)Delegate.CreateDelegate(
            typeof(EventHandler<PatchManager.PatcherResolverEventArgs>), resolve);

        PatchManager.ResolvePatcher -= _forgeResolve;
        PatchManager.ResolvePatcher += SafeResolve;
        CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Installed the guarded Forge Core hook resolver to tolerate unsupported IL in managed methods.");
    }

    private static void SafeResolve(object? sender, PatchManager.PatcherResolverEventArgs args)
    {
        try
        {
            _forgeResolve!(sender, args);
        }
        catch (NotSupportedException ex) when (ex.Message.StartsWith("Unknown opcode", StringComparison.Ordinal)
            && !typeof(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase).IsAssignableFrom(args.Original.DeclaringType))
        {
            // MiniIlParser could not read a managed method's IL; it is not a native Il2Cpp hook, so let the patch proceed.
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Ignored unsupported managed IL in {args.Original.DeclaringType?.FullName}::{args.Original.Name}().");
        }
    }

    // GameCompass allocates four teammate arrays and CompassReading(38). Expand both capacities
    // so teammate and ping points are not silently dropped in larger lobbies.
    private static void PatchGameCompassConstructor(Harmony harmony, Assembly assembly)
    {
        var type = GetTypes(assembly).FirstOrDefault(candidate => candidate.Name == "GameCompass");
        if (type is null)
        {
            L.Warning("Forge Core GameCompass was not found; the compass keeps its original teammate capacity.");
            return;
        }

        foreach (var constructor in AccessTools.GetDeclaredConstructors(type, false))
        {
            try
            {
                harmony.Patch(constructor, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(GameCompassConstructor_Transpiler))));
                CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Patched {constructor.DeclaringType?.FullName}..ctor() to expand compass teammate arrays and reading capacity.");
            }
            catch (Exception ex)
            {
                L.Warning($"Skipping Forge Core GameCompass constructor patch: {ex.InnerException?.Message ?? ex.Message}");
            }
        }
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> GameCompassConstructor_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getMax = AccessTools.Method(typeof(ForgeCorePatch), nameof(GetMaxPlayers));
        var getCapacity = AccessTools.Method(typeof(ForgeCorePatch), nameof(GetCompassCapacity));
        var codes = new List<CodeInstruction>(instructions);
        int arrays = 0, capacities = 0;

        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4 && codes[i + 1].opcode == OpCodes.Newarr)
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getMax;
                arrays++;
            }
            else if (codes[i].LoadsConstant(38)
                && codes[i + 1].opcode == OpCodes.Newobj
                && codes[i + 1].operand is ConstructorInfo { DeclaringType.Name: "CompassReading" })
            {
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = getCapacity;
                capacities++;
            }
        }

        if (capacities != 1)
            L.Warning($"Forge Core GameCompass: expected one CompassReading(38), found {capacities}; compass capacity was not raised.");

        if (arrays == 0)
            L.Warning("Forge Core GameCompass: no new T[4] teammate arrays found in the constructor.");

        CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"GameCompass transpiler found {arrays} teammate array(s) and {capacities} CompassReading capacity constant(s); configured capacity is {GetCompassCapacity()}.");
        return codes;
    }

    private static int GetCompassCapacity() => 38 + Math.Max(0, PluginConfig.MaxPlayers - 4);

    // OwnHits tracks hit counts by slot. Slots 0-3 retain the packed uint wire format; slots 4+
    // use an expanded row, with host and clients required to use the same MaxPlayers.
    private const int NativeCountedSlots = 4;
    private const int ExtraHitCountsLimit = 4096;
    private static readonly Dictionary<nint, byte[]> ExtraHitCounts = [];

    private static int GetWireCountBytes() => Math.Max(NativeCountedSlots, (int)PluginConfig.MaxPlayers);

    private static void PatchOwnHits(Harmony harmony, Assembly assembly)
    {
        var type = GetTypes(assembly).FirstOrDefault(candidate => candidate.Name == "OwnHits");
        if (type is null)
        {
            L.Warning("Forge Core OwnHits was not found; hits from players 5+ are not deduplicated or synced.");
            return;
        }

        PatchOwnHitsCounted(harmony, type);
        PatchOwnHitsCleanup(harmony, type);

        if (GetWireCountBytes() > NativeCountedSlots)
        {
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Enabling widened OwnHits wire format with {GetWireCountBytes()} count bytes per enemy row.");
            PatchOwnHitsWire(harmony, type);
        }
        else
        {
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"OwnHits wire format remains vanilla ({NativeCountedSlots} count bytes); configured players: {PluginConfig.MaxPlayers}.");
        }
    }

    private static void PatchOwnHitsCounted(Harmony harmony, Type type)
    {
        var method = AccessTools.Method(type, "Counted");
        if (method is null)
        {
            L.Warning("Forge Core OwnHits.Counted was not found; hits from players 5+ are not deduplicated.");
            return;
        }

        try
        {
            harmony.Patch(method, prefix: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(OwnHitsCounted_Prefix))));
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Patched OwnHits.Counted() to track slots beyond the four native counters.");
        }
        catch (Exception ex)
        {
            L.Warning($"Skipping Forge Core OwnHits.Counted patch: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    [HarmonyWrapSafe]
    private static bool OwnHitsCounted_Prefix(nint receiver, int slot, bool add, ref byte __result)
    {
        // Slots 0-3 keep the original packed counter; anything outside the wire range keeps the original "0".
        if (slot < NativeCountedSlots || slot >= GetWireCountBytes())
            return true;

        lock (ExtraHitCounts)
        {
            if (!ExtraHitCounts.TryGetValue(receiver, out var counts))
            {
                if (!add)
                {
                    __result = 0;
                    return false;
                }

                // Safety net only: Gone() and the world-change hook below normally keep this table small.
                if (ExtraHitCounts.Count >= ExtraHitCountsLimit)
                    ExtraHitCounts.Clear();

                counts = new byte[GetWireCountBytes() - NativeCountedSlots];
                ExtraHitCounts[receiver] = counts;
            }

            if (add)
                counts[slot - NativeCountedSlots]++;

            __result = counts[slot - NativeCountedSlots];
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"OwnHits.Counted({receiver}, slot {slot}, add={add}) returned {__result}.");
        }

        return false;
    }

    // ForgeCore forgets an enemy's packed counts when it dies or despawns (OwnHits.Gone) and on every world change; mirror both.
    private static void PatchOwnHitsCleanup(Harmony harmony, Type type)
    {
        var gone = AccessTools.Method(type, "Gone");
        if (gone is not null)
        {
            try
            {
                harmony.Patch(gone, postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(OwnHitsGone_Postfix))));
            }
            catch (Exception ex)
            {
                L.Warning($"Skipping Forge Core OwnHits.Gone cleanup: {ex.InnerException?.Message ?? ex.Message}");
            }
        }
        else
        {
            L.Warning("Forge Core OwnHits.Gone was not found; extra hit counts are only cleared on world change or at the size limit.");
        }

        try
        {
            // Net.WorldChanged is Action<NetWorld> where NetWorld is a struct of ForgeCore, so build the delegate without referencing it.
            var worldChanged = type.Assembly.GetTypes().FirstOrDefault(candidate => candidate.Name == "Net")?.GetEvent("WorldChanged", BindingFlags.Public | BindingFlags.Static);
            var handlerType = worldChanged?.EventHandlerType;
            if (worldChanged is null || handlerType is null)
                throw new MissingMemberException("Net.WorldChanged");

            var argument = Expression.Parameter(handlerType.GetMethod("Invoke")!.GetParameters()[0].ParameterType);
            var handler = Expression.Lambda(handlerType, Expression.Call(AccessTools.Method(typeof(ForgeCorePatch), nameof(ClearExtraHitCounts))), argument).Compile();
            worldChanged.AddEventHandler(null, handler);
        }
        catch (Exception ex)
        {
            L.Warning($"Forge Core world-change hook for extra hit counts not installed: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    public static void ClearExtraHitCounts()
    {
        lock (ExtraHitCounts)
            ExtraHitCounts.Clear();
    }

    [HarmonyWrapSafe]
    private static void OwnHitsGone_Postfix(object enemy)
    {
        if (enemy is null)
            return;

        lock (ExtraHitCounts)
        {
            if (ExtraHitCounts.Count == 0)
                return;
        }

        // Counts are keyed by the enemy's Dam_EnemyDamageBase pointer, the same key ForgeCore uses.
        if (AccessTools.Property(enemy.GetType(), "Damage")?.GetValue(enemy) is not Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase damage)
            return;

        lock (ExtraHitCounts)
            ExtraHitCounts.Remove(damage.Pointer);
    }

    private static void PatchOwnHitsWire(Harmony harmony, Type type)
    {
        var report = AccessTools.Method(type, "Report");
        var told = AccessTools.Method(type, "HealthTold");
        if (report is null || told is null)
        {
            L.Warning("Forge Core OwnHits.Report / HealthTold not found; the enemy-health message stays 4 slots wide (slots 5+ get no host correction).");
            return;
        }

        var reportPatched = false;
        var toldPatched = false;

        try
        {
            reportPatched = harmony.Patch(report, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(OwnHitsReport_Transpiler)))) is not null;
            toldPatched = harmony.Patch(told, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ForgeCorePatch), nameof(OwnHitsHealthTold_Transpiler)))) is not null;
        }
        catch (Exception ex)
        {
            L.Warning($"Forge Core enemy-health message widening failed: {ex.InnerException?.Message ?? ex.Message}");
        }

        // Sender and reader must agree on the row size; if only one side changed, put both back.
        if (reportPatched && toldPatched)
        {
            CompatibilityPatchLog.Verbose(nameof(ForgeCorePatch), $"Widened OwnHits.Report and HealthTold together to {GetWireCountBytes()} count bytes per enemy row.");
            return;
        }

        harmony.Unpatch(report, HarmonyPatchType.Transpiler, harmony.Id);
        harmony.Unpatch(told, HarmonyPatchType.Transpiler, harmony.Id);
        L.Warning($"Forge Core enemy-health message layout changed (sender patched: {reportPatched}, reader patched: {toldPatched}); left at 4 slots.");
    }

    // The row size is `int num = HandleBytes + 4 + 4;` -> ldsfld HandleBytes, ldc.i4.4, add, ldc.i4.4, add. The last 4 is the count field.
    private static int FindRowSizeCountTerm(List<CodeInstruction> codes)
    {
        var found = -1;
        for (var i = 0; i < codes.Count - 4; i++)
        {
            if (codes[i].opcode == OpCodes.Ldsfld && codes[i].operand is FieldInfo { Name: "HandleBytes" }
                && codes[i + 1].opcode == OpCodes.Ldc_I4_4 && codes[i + 2].opcode == OpCodes.Add
                && codes[i + 3].opcode == OpCodes.Ldc_I4_4 && codes[i + 4].opcode == OpCodes.Add)
            {
                if (found >= 0)
                    return -1;
                found = i + 3;
            }
        }

        return found;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> OwnHitsReport_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var rowSize = FindRowSizeCountTerm(codes);

        // Counts.TryGetValue(told.Receiver, out var value2): ldsfld Counts, <load told>, ldfld Receiver, ldloca value2, callvirt TryGetValue
        var counts = codes.FindIndex(code => code.opcode == OpCodes.Ldsfld && code.operand is FieldInfo { Name: "Counts" });
        var write = counts < 0 ? -1 : codes.FindIndex(counts, code => code.opcode == OpCodes.Call
            && code.operand is MethodInfo { Name: "Write", IsGenericMethod: true } method
            && method.GetGenericArguments()[0] == typeof(uint));

        if (rowSize < 0 || counts < 0 || counts + 3 >= codes.Count || write < 0
            || codes[counts + 2].opcode != OpCodes.Ldfld || codes[counts + 2].operand is not FieldInfo { Name: "Receiver" }
            || !codes[counts + 3].opcode.Name!.StartsWith("ldloca", StringComparison.Ordinal)
            || !codes[write - 1].opcode.Name!.StartsWith("ldloca", StringComparison.Ordinal)
            || !Equals(codes[counts + 3].operand, codes[write - 1].operand))
            return codes;

        var loadReceiver = codes[counts + 1].Clone();
        var readReceiver = codes[counts + 2].Clone();
        var packed = codes[write - 1];

        // Stack before: Span<byte>, ref uint. After: Span<byte>, receiver, uint -> WriteCounts(span, receiver, packed)
        loadReceiver.labels.AddRange(packed.labels);
        packed.labels.Clear();
        packed.opcode = OpCodes.Ldloc;
        codes.Insert(write - 1, loadReceiver);
        codes.Insert(write, readReceiver);
        codes[write + 2].operand = AccessTools.Method(typeof(ForgeCorePatch), nameof(WriteCounts));

        codes[rowSize].opcode = OpCodes.Call;
        codes[rowSize].operand = AccessTools.Method(typeof(ForgeCorePatch), nameof(GetWireCountBytes));
        return codes;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> OwnHitsHealthTold_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var rowSize = FindRowSizeCountTerm(codes);

        // `num2 >= 0 && num2 < 4` (the client's slot must fit the count field) is the only 4 followed by a comparison.
        var slotBound = -1;
        var slotBounds = 0;
        for (var i = 0; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldc_I4_4 && IsCompareOrBranch(codes[i + 1].opcode))
            {
                slotBound = i;
                slotBounds++;
            }
        }

        if (rowSize < 0 || slotBounds != 1)
            return codes;

        var getBytes = AccessTools.Method(typeof(ForgeCorePatch), nameof(GetWireCountBytes));
        codes[rowSize].opcode = OpCodes.Call;
        codes[rowSize].operand = getBytes;
        codes[slotBound].opcode = OpCodes.Call;
        codes[slotBound].operand = getBytes;
        return codes;
    }

    // Replaces MemoryMarshal.Write(array.AsSpan(offset), ref counts): the packed uint (slots 0-3) first, then one byte per extra slot.
    private static void WriteCounts(Span<byte> destination, nint receiver, uint packed)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, packed);

        var extra = GetWireCountBytes() - NativeCountedSlots;
        if (extra <= 0)
            return;

        lock (ExtraHitCounts)
        {
            if (ExtraHitCounts.TryGetValue(receiver, out var counts))
                counts.AsSpan(0, Math.Min(extra, counts.Length)).CopyTo(destination[NativeCountedSlots..]);
        }
    }

    private static int GetMaxPlayers() => PluginConfig.MaxPlayers;
}
