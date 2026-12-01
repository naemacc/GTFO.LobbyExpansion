using HarmonyLib;
using MonoMod.Cil;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace GTFO.LobbyExpansion.Compatibility;

public partial class ForgeReplayPatch
{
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

    // Routes ldsfld of player arrays (possibly declared on other types) through the runtime-expanded copy.
    private static void PatchStaticPlayerArrayAccessesIn(Harmony harmony, Type type, params string[] methodNames)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(StaticPlayerArrayAccess_Transpiler)));
        foreach (var method in AccessTools.GetDeclaredMethods(type)
                     .Where(m => methodNames.Contains(m.Name) && !m.ContainsGenericParameters && m.GetMethodBody() is not null))
        {
            harmony.Patch(method, transpiler: transpiler);
            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Patched static player-array access in {method.DeclaringType?.FullName}::{method.Name}().");
        }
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

    private static bool IsConv(OpCode op) =>
        op == OpCodes.Conv_I8 || op == OpCodes.Conv_U8 || op == OpCodes.Conv_I ||
        op == OpCodes.Conv_U || op == OpCodes.Conv_I4 || op == OpCodes.Conv_U4;

    private static bool IsCompareOrBranch(OpCode opcode) => opcode == OpCodes.Clt || opcode == OpCodes.Clt_Un
        || opcode == OpCodes.Cgt || opcode == OpCodes.Cgt_Un
        || opcode == OpCodes.Blt || opcode == OpCodes.Blt_S || opcode == OpCodes.Blt_Un || opcode == OpCodes.Blt_Un_S
        || opcode == OpCodes.Bge || opcode == OpCodes.Bge_S || opcode == OpCodes.Bge_Un || opcode == OpCodes.Bge_Un_S
        || opcode == OpCodes.Ble || opcode == OpCodes.Ble_S || opcode == OpCodes.Ble_Un || opcode == OpCodes.Ble_Un_S
        || opcode == OpCodes.Bgt || opcode == OpCodes.Bgt_S || opcode == OpCodes.Bgt_Un || opcode == OpCodes.Bgt_Un_S;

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
    private static IEnumerable<CodeInstruction> StatsWidth_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getPageWidth = AccessTools.Method(typeof(ForgeReplayPatch), nameof(GetStatsPageWidth));
        var codes = new List<CodeInstruction>(instructions);
        var matches = new List<int>();

        for (var i = 0; i < codes.Count; i++)
        {
            if (codes[i].operand is not MethodInfo method
                || method.DeclaringType != typeof(Math)
                || method.Name != "Max"
                || method.ReturnType != typeof(float)
                || method.GetParameters() is not [{ ParameterType: var first }, { ParameterType: var second }]
                || first != typeof(float)
                || second != typeof(float))
                continue;

            matches.Add(i);
        }

        if (matches.Count != 1)
            throw new InvalidOperationException($"Unexpected ReplayScreen.Stats() width calculation: found {matches.Count} float maximum calls (expected 1).");

        codes[matches[0]].operand = getPageWidth;
        return codes;
    }

    private static float GetStatsPageWidth(float screenWidth, float pageWidth)
    {
        _ = screenWidth; // Preserve the original two-argument Math.Max call shape.
        return pageWidth;
    }

    [HarmonyWrapSafe]
    private static IEnumerable<CodeInstruction> TeamReportTotalRow_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        var emptyRatingCells = new List<int>();

        for (var i = 2; i < codes.Count - 1; i++)
        {
            if (codes[i].opcode == OpCodes.Ldstr
                && codes[i].operand is string { Length: 0 }
                && codes[i - 1].LoadsConstant(4)
                && codes[i + 1].opcode == OpCodes.Stelem_Ref)
                emptyRatingCells.Add(i);
        }

        if (emptyRatingCells.Count != 1)
            throw new InvalidOperationException($"Unexpected ReplayList.Players() total rating cell shape: found {emptyRatingCells.Count} empty fifth-column cells (expected 1).");

        var dim = codes.Select(code => code.operand)
            .OfType<MethodInfo>()
            .FirstOrDefault(method => method.Name == "Dim"
                && method.ReturnType == typeof(string)
                && method.GetParameters() is [{ ParameterType: var parameterType }]
                && parameterType == typeof(string))
            ?? throw new InvalidOperationException("Unable to find ReplayList.Dim(string) for the team rating placeholder.");

        var ratingCell = emptyRatingCells[0];
        codes[ratingCell].operand = "—";
        codes.Insert(ratingCell + 1, new CodeInstruction(OpCodes.Call, dim));
        return codes;
    }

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

}
