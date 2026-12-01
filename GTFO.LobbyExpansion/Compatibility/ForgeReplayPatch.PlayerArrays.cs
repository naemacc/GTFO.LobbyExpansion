using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace GTFO.LobbyExpansion.Compatibility;

public partial class ForgeReplayPatch
{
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
        FillNewStringSlots(expanded, array);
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

    // New slots in an expanded string[] must not be null. The mod's own 4-slot initializers use "".
    private static void FillNewStringSlots(Array expanded, Array original)
    {
        if (expanded is not string[] strings || original is not string[] source || expanded.Rank != 1)
            return;

        // Only fill when the original array was fully populated; arrays that are
        // legitimately null by default (e.g. new string[4]) keep null semantics.
        if (source.Any(item => item is null))
            return;

        for (var i = source.Length; i < strings.Length; i++)
            strings[i] ??= "";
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
        FillNewStringSlots(expanded, array);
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

}
