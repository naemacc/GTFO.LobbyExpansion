using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace GTFO.LobbyExpansion.Compatibility;

public partial class ForgeReplayPatch
{
    // Host-sync wire format "le2": replaces HostLink.Writer's record writers and HostLink.Read outright, so the packet layout no
    // longer depends on bit-packed slot fields or MaxPlayers. Packets still start with byte 72; records follow:
    //   Hit      1  flags(kind|limb<<2|lethal<<4|behind<<5)  slot  key16  taken  age  gear  distance
    //   Wake     2  key16  flags(propagated|heard<<1|detection<<2|hasPropagator<<5)  player+1  action  [propagatorKey16]  age
    //   Snapshot 3  count  mask[ceil(count/8)]  10 totals per set bit
    //   Hurt     4  slot  kind  fromPlayer+1  key16  damage  age
    //   Supply   5  giver  receiver  kind  age
    //   Pack     6  slot  age
    //   Ray      7  slot  hit  age
    // slot/kind/player/action/count are single bytes; key16 is little-endian; everything else is an LEB128 varint.
    // Records for slots beyond the local MaxPlayers are skipped instead of rejecting the packet, so mismatched settings degrade gracefully.
    private static class HostWire
    {
        internal const string ContentSuffix = "+le2";

        private const byte DataPacket = 72;
        private const int HeaderBytes = 1;
        private const int MaxPacketBytes = 1000;
        private const int RecordRoomBytes = 64;
        private const int RecordHit = 1;
        private const int RecordWake = 2;
        private const int RecordSnapshot = 3;
        private const int RecordHurt = 4;
        private const int RecordSupply = 5;
        private const int RecordPack = 6;
        private const int RecordRay = 7;
        private const int MaxHurtKind = 6;
        private const int MaxSupplyKind = 2;
        private const int MaxWakeAction = 15;
        private const int DamageTotalFields = 3;
        private const uint MaxAgeMs = 600_000u;
        private const uint MaxTakenTenths = 100_000u;
        private const uint MaxDistanceCm = 100_000u;
        private const uint MaxHurtTenths = 1_000_000u;
        private const uint MaxDamageTotal = 100_000_000u;
        private const uint MaxCount = 1_000_000u;

        private delegate void SnapshotSink<TTarget, T>(TTarget target, int mask, ReadOnlySpan<T> totals);

        internal static WireBindings? Bindings { get; private set; }

        internal static bool TryInstall(Harmony harmony, Assembly assembly, Type hostLink, Type hostSync)
        {
            var writer = AccessTools.Inner(hostLink, "Writer");
            var bindings = WireBindings.TryCreate(assembly, hostLink, hostSync);
            if (writer is null || bindings is null)
            {
                LogWarning("Skipping Forge Replay host-sync wire replacement: HostLink.Writer or the host record types were not found.");
                return false;
            }

            (Type Owner, string Method, string Patch)[] targets =
            [
                (hostLink, "Read", nameof(ReadPacket)),
                (writer, "Hit", nameof(WriteHit)),
                (writer, "Wake", nameof(WriteWake)),
                (writer, "Hurt", nameof(WriteHurt)),
                (writer, SUPPLY, nameof(WriteSupply)),
                (writer, "Pack", nameof(WritePack)),
                (writer, "Ray", nameof(WriteRay)),
                (writer, "Snapshot", nameof(WriteSnapshot))
            ];

            var applied = new List<(MethodBase Original, MethodInfo Prefix)>();
            Bindings = bindings;
            try
            {
                foreach (var (owner, method, patch) in targets)
                {
                    var original = AccessTools.Method(owner, method)
                        ?? throw new MissingMethodException($"Unable to find {owner.FullName}.{method}.");
                    var prefix = AccessTools.Method(typeof(HostWire), patch);
                    harmony.Patch(original, prefix: new HarmonyMethod(prefix));
                    applied.Add((original, prefix));
                }
            }
            catch (Exception ex)
            {
                foreach (var (original, prefix) in applied)
                    harmony.Unpatch(original, prefix);

                Bindings = null;
                LogWarning($"Skipping Forge Replay host-sync wire replacement: {ex.InnerException?.Message ?? ex.Message}");
                return false;
            }

            CompatibilityPatchLog.Verbose(nameof(ForgeReplayPatch), $"Replaced Forge Replay host-sync record writers and reader with the slot-width-independent wire format.");
            return true;
        }

        // ---- reader (replaces HostLink.Read) ----

        internal static bool ReadPacket(byte[]? data, object[] __args, ref bool __result)
        {
            if (Bindings is not { } bindings)
                return true;

            __result = TryReadPacket(bindings, data, __args[1]);
            return false;
        }

        private static bool TryReadPacket(WireBindings bindings, byte[]? data, object? target)
        {
            if (target is null || data is null || data.Length <= HeaderBytes || data.Length > MaxPacketBytes || data[0] != DataPacket)
                return false;

            // Parse and validate the whole packet first; nothing is delivered unless every record is well formed.
            var parser = new PacketParser(bindings, data, GetHostWireSlotCount());
            if (!parser.TryParse())
                return false;

            foreach (var record in parser.Records)
                record.Deliver(bindings, target, parser.Span);

            return true;
        }

        // ---- writers (replace HostLink.Writer.Hit/Wake/Hurt/Supply/Pack/Ray/Snapshot) ----
#pragma warning disable S117
        // Harmony injects a private field through a parameter named "___" + the field name, so these parameter names are fixed by the game's field names.

        internal static bool WriteHit(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var v = bindings.Hit.Take(__args[0]);
            var slot = AsInt(v[2]);
            if (!HasRoom(____buffer, ____length) || !IsWireSlot(slot))
                return false;

            var at = ____length;
            var flags = (AsInt(v[1]) & 3) | (Math.Clamp(AsInt(v[3]), 0, 2) << 2) | (AsBool(v[4]) ? 16 : 0) | (AsBool(v[5]) ? 32 : 0);
            PutByte(____buffer, ref at, RecordHit);
            PutByte(____buffer, ref at, flags);
            PutByte(____buffer, ref at, slot);
            PutKey(____buffer, ref at, AsInt(v[0]));
            PutVar(____buffer, ref at, AsUInt(v[6]));
            PutVar(____buffer, ref at, AsUInt(v[9]));
            PutVar(____buffer, ref at, AsUInt(v[7]));
            PutVar(____buffer, ref at, AsUInt(v[8]));
            ____length = at;
            return false;
        }

        internal static bool WriteWake(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            if (!HasRoom(____buffer, ____length))
                return false;

            var v = bindings.Wake.Take(__args[0]);
            var hasPropagator = AsBool(v[6]);
            var flags = (AsBool(v[1]) ? 1 : 0) | (AsBool(v[2]) ? 2 : 0) | ((AsInt(v[3]) & 7) << 2) | (hasPropagator ? 32 : 0);
            var at = ____length;
            PutByte(____buffer, ref at, RecordWake);
            PutKey(____buffer, ref at, AsInt(v[0]));
            PutByte(____buffer, ref at, flags);
            PutByte(____buffer, ref at, Math.Clamp(AsInt(v[4]), 0, byte.MaxValue));
            PutByte(____buffer, ref at, Math.Clamp(AsInt(v[5]), 0, MaxWakeAction));
            if (hasPropagator)
                PutKey(____buffer, ref at, AsInt(v[7]));

            PutVar(____buffer, ref at, AsUInt(v[8]));
            ____length = at;
            return false;
        }

        internal static bool WriteHurt(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var v = bindings.Hurt.Take(__args[0]);
            var slot = AsInt(v[0]);
            if (!HasRoom(____buffer, ____length) || !IsWireSlot(slot))
                return false;

            var at = ____length;
            PutByte(____buffer, ref at, RecordHurt);
            PutByte(____buffer, ref at, slot);
            PutByte(____buffer, ref at, Math.Clamp(AsInt(v[1]), 0, MaxHurtKind));
            PutByte(____buffer, ref at, Math.Clamp(AsInt(v[2]) + 1, 0, byte.MaxValue));
            PutKey(____buffer, ref at, AsInt(v[3]));
            PutVar(____buffer, ref at, AsUInt(v[4]));
            PutVar(____buffer, ref at, AsUInt(v[5]));
            ____length = at;
            return false;
        }

        internal static bool WriteSupply(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var v = bindings.Supply.Take(__args[0]);
            var giver = AsInt(v[0]);
            var receiver = AsInt(v[1]);
            if (!HasRoom(____buffer, ____length) || !IsWireSlot(giver) || !IsWireSlot(receiver))
                return false;

            var at = ____length;
            PutByte(____buffer, ref at, RecordSupply);
            PutByte(____buffer, ref at, giver);
            PutByte(____buffer, ref at, receiver);
            PutByte(____buffer, ref at, Math.Clamp(AsInt(v[2]), 0, MaxSupplyKind));
            PutVar(____buffer, ref at, AsUInt(v[3]));
            ____length = at;
            return false;
        }

        internal static bool WritePack(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var v = bindings.Pack.Take(__args[0]);
            var slot = AsInt(v[0]);
            if (!HasRoom(____buffer, ____length) || !IsWireSlot(slot))
                return false;

            var at = ____length;
            PutByte(____buffer, ref at, RecordPack);
            PutByte(____buffer, ref at, slot);
            PutVar(____buffer, ref at, AsUInt(v[1]));
            ____length = at;
            return false;
        }

        internal static bool WriteRay(object[] __args, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var v = bindings.Ray.Take(__args[0]);
            var slot = AsInt(v[0]);
            if (!HasRoom(____buffer, ____length) || !IsWireSlot(slot))
                return false;

            var at = ____length;
            PutByte(____buffer, ref at, RecordRay);
            PutByte(____buffer, ref at, slot);
            PutByte(____buffer, ref at, AsBool(v[1]) ? 1 : 0);
            PutVar(____buffer, ref at, AsUInt(v[2]));
            ____length = at;
            return false;
        }

        // The original takes a ReadOnlySpan<HostTotals>, which cannot be boxed into __args. HostSync.HostTick is its only caller and always
        // passes HostSync.Totals, so the same (already expanded) array is read here directly.
        internal static bool WriteSnapshot(int mask, byte[] ____buffer, ref int ____length)
        {
            if (Bindings is not { } bindings)
                return true;

            var totals = ExpandStaticPlayerArray(bindings.TotalsField);
            var count = Math.Min(totals.Length, HostWireSlotLimit);
            var maskBytes = (count + 7) / 8;
            var budget = ____buffer.Length - ____length - 2 - maskBytes;
            uint[]?[] rows = new uint[count][];
            for (var slot = 0; slot < count; slot++)
            {
                if (slot < HostLinkSlotCapacity && ((mask >> slot) & 1) == 0)
                    continue;

                var row = bindings.RowOf(totals.GetValue(slot));
                var size = VarBytes(row);
                if (size > budget)
                {
                    LogWarning($"Forge Replay host-sync snapshot does not fit one packet; slots {slot}+ were left out of it.");
                    break;
                }

                budget -= size;
                rows[slot] = row;
            }

            var at = ____length;
            PutByte(____buffer, ref at, RecordSnapshot);
            PutByte(____buffer, ref at, count);
            for (var index = 0; index < maskBytes; index++)
                PutByte(____buffer, ref at, MaskByte(rows, index));

            foreach (var row in rows)
            {
                if (row is null)
                    continue;

                foreach (var value in row)
                    PutVar(____buffer, ref at, value);
            }

            ____length = at;
            return false;
        }
#pragma warning restore S117

        // ---- byte-level helpers ----

        private static bool HasRoom(byte[] buffer, int length) => buffer.Length - length >= RecordRoomBytes;

        private static bool IsWireSlot(int slot) => slot is >= 0 and <= HostWireSlotLimit;

        private static void PutByte(byte[] buffer, ref int at, int value)
        {
            buffer[at] = (byte)value;
            at++;
        }

        private static void PutKey(byte[] buffer, ref int at, int key)
        {
            PutByte(buffer, ref at, key & 0xFF);
            PutByte(buffer, ref at, (key >> 8) & 0xFF);
        }

        private static void PutVar(byte[] buffer, ref int at, uint value)
        {
            var rest = value;
            while (rest >= 0x80)
            {
                PutByte(buffer, ref at, (int)(rest & 0x7F) | 0x80);
                rest >>= 7;
            }

            PutByte(buffer, ref at, (int)rest);
        }

        private static int VarSize(uint value)
        {
            var size = 1;
            for (var rest = value; rest >= 0x80; rest >>= 7)
                size++;

            return size;
        }

        private static int VarBytes(uint[] row)
        {
            var size = 0;
            foreach (var value in row)
                size += VarSize(value);

            return size;
        }

        private static int MaskByte(uint[]?[] rows, int byteIndex)
        {
            var value = 0;
            for (var bit = 0; bit < 8 && (byteIndex * 8) + bit < rows.Length; bit++)
            {
                if (rows[(byteIndex * 8) + bit] is not null)
                    value |= 1 << bit;
            }

            return value;
        }

        private static int AsInt(object? value) => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);

        private static uint AsUInt(object? value) => Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture);

        private static bool AsBool(object? value) => Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture);

        // ---- parsing ----

        private sealed class PacketParser(WireBindings bindings, byte[] data, int slots)
        {
            private int _position = HeaderBytes;

            internal uint Span { get; private set; }

            internal List<WireRecord> Records { get; } = [];

            internal bool TryParse()
            {
                while (_position < data.Length)
                {
                    if (!TryRecord())
                        return false;
                }

                return true;
            }

            private bool TryRecord()
            {
                var id = (int)data[_position];
                _position++;
                return id switch
                {
                    RecordHit => TryHit(),
                    RecordWake => TryWake(),
                    RecordSnapshot => TrySnapshot(),
                    RecordHurt => TryHurt(),
                    RecordSupply => TrySupply(),
                    RecordPack => TryPack(),
                    RecordRay => TryRay(),
                    _ => false
                };
            }

            private void Add(int kind, object?[] args, int ageIndex, uint age) =>
                Records.Add(new WireRecord(kind, args, ageIndex, age));

            // The newest age in the packet anchors every record's relative age, exactly like the original reader.
            private void Note(uint age) => Span = Math.Max(Span, age);

            private bool TryHit()
            {
                if (!TryByte(out var flags) || !TryByte(out var slot) || !TryKey(out var key)
                    || !TryVar(MaxTakenTenths, out var taken) || !TryVar(MaxAgeMs, out var age)
                    || !TryVar(uint.MaxValue, out var gear) || !TryVar(MaxDistanceCm, out var distance))
                    return false;

                var limb = (flags >> 2) & 3;
                if (limb == 3 || (flags & 0xC0) != 0)
                    return false;

                Note(age);
                if (slot < slots)
                    Add(RecordHit, [key, flags & 3, slot, limb, (flags & 16) != 0, (flags & 32) != 0, taken, gear, distance, age], 9, age);

                return true;
            }

            private bool TryWake()
            {
                if (!TryKey(out var key) || !TryByte(out var flags) || !TryByte(out var player) || !TryByte(out var action))
                    return false;

                var hasPropagator = (flags & 32) != 0;
                ushort propagator = 0;
                if (hasPropagator && !TryKey(out propagator))
                    return false;

                if (!TryVar(MaxAgeMs, out var age) || (flags & 0xC0) != 0 || action > MaxWakeAction)
                    return false;

                Note(age);
                // A woken-by player beyond the local slot count is kept as "unknown" (0) instead of dropping the wake.
                var shown = player <= slots ? player : 0;
                Add(RecordWake, [key, (flags & 1) != 0, (flags & 2) != 0, (flags >> 2) & 7, shown, action, hasPropagator, propagator, age], 8, age);
                return true;
            }

            private bool TryHurt()
            {
                if (!TryByte(out var slot) || !TryByte(out var kind) || !TryByte(out var source) || !TryKey(out var key)
                    || !TryVar(MaxHurtTenths, out var damage) || !TryVar(MaxAgeMs, out var age) || kind > MaxHurtKind)
                    return false;

                Note(age);
                if (slot < slots)
                {
                    var fromPlayer = source - 1 < slots ? source - 1 : -1;
                    Add(RecordHurt, [slot, kind, fromPlayer, key, damage, age], 5, age);
                }

                return true;
            }

            private bool TrySupply()
            {
                if (!TryByte(out var giver) || !TryByte(out var receiver) || !TryByte(out var kind)
                    || !TryVar(MaxAgeMs, out var age) || kind > MaxSupplyKind)
                    return false;

                Note(age);
                if (giver < slots && receiver < slots)
                    Add(RecordSupply, [giver, receiver, kind, age], 3, age);

                return true;
            }

            private bool TryPack()
            {
                if (!TryByte(out var slot) || !TryVar(MaxAgeMs, out var age))
                    return false;

                Note(age);
                if (slot < slots)
                    Add(RecordPack, [slot, age], 1, age);

                return true;
            }

            private bool TryRay()
            {
                if (!TryByte(out var slot) || !TryByte(out var hit) || !TryVar(MaxAgeMs, out var age) || hit > 1)
                    return false;

                Note(age);
                if (slot < slots)
                    Add(RecordRay, [slot, hit == 1, age], 2, age);

                return true;
            }

            private bool TrySnapshot()
            {
                if (!TryByte(out var count))
                    return false;

                var maskBytes = (count + 7) / 8;
                var maskStart = _position;
                if (maskStart + maskBytes > data.Length)
                    return false;

                _position += maskBytes;
                if (count % 8 != 0 && (data[maskStart + maskBytes - 1] >> (count % 8)) != 0)
                    return false;

                var linkSlots = GetHostPlayerCount();
                var totals = Array.CreateInstance(bindings.TotalsType, linkSlots);
                var mask = 0;
                for (var slot = 0; slot < count; slot++)
                {
                    if ((data[maskStart + (slot / 8)] & (1 << (slot % 8))) == 0)
                        continue;

                    if (!TryTotals(out var row))
                        return false;

                    // Slots beyond the local capacity are consumed but not delivered.
                    if (slot >= linkSlots)
                        continue;

                    totals.SetValue(bindings.TotalsBox(row), slot);
                    mask |= 1 << slot;
                }

                Add(RecordSnapshot, [mask, totals], -1, 0);
                return true;
            }

            private bool TryTotals(out uint[] row)
            {
                row = new uint[bindings.TotalsFieldCount];
                for (var index = 0; index < row.Length; index++)
                {
                    if (!TryVar(index < DamageTotalFields ? MaxDamageTotal : MaxCount, out row[index]))
                        return false;
                }

                return true;
            }

            private bool TryByte(out int value)
            {
                value = 0;
                if (_position >= data.Length)
                    return false;

                value = data[_position];
                _position++;
                return true;
            }

            private bool TryKey(out ushort value)
            {
                value = 0;
                if (_position + 2 > data.Length)
                    return false;

                value = (ushort)(data[_position] | (data[_position + 1] << 8));
                _position += 2;
                return true;
            }

            private bool TryVar(uint max, out uint value)
            {
                value = 0;
                for (var shift = 0; shift < 35; shift += 7)
                {
                    if (_position >= data.Length)
                        return false;

                    var current = data[_position];
                    _position++;

                    // The fifth byte may only carry the top four bits of a 32-bit value.
                    if (shift == 28 && (current & 0xF0) != 0)
                        return false;

                    value |= (uint)(current & 0x7F) << shift;
                    if ((current & 0x80) == 0)
                        return value <= max;
                }

                return false;
            }
        }

        private sealed class WireRecord(int kind, object?[] args, int ageIndex, uint rawAge)
        {
            internal void Deliver(WireBindings bindings, object target, uint span)
            {
                if (ageIndex >= 0)
                    args[ageIndex] = span - rawAge;

                bindings.Deliver(kind, target, args);
            }
        }

        // ---- reflection into Forge Replay's internal record types ----

        internal sealed class RecordBinding
        {
            private readonly ConstructorInfo _constructor;
            private readonly MethodInfo _deconstruct;
            private readonly MethodInfo _sink;
            private readonly int _argumentCount;

            internal RecordBinding(ConstructorInfo constructor, MethodInfo deconstruct, MethodInfo sink)
            {
                _constructor = constructor;
                _deconstruct = deconstruct;
                _sink = sink;
                _argumentCount = constructor.GetParameters().Length;
            }

            // Positional record structs expose Deconstruct(out ...) in constructor order.
            internal object?[] Take(object? boxed)
            {
                var values = new object?[_argumentCount];
                _deconstruct.Invoke(boxed, values);
                return values;
            }

            internal void Deliver(object target, object?[] args) => _sink.Invoke(target, [_constructor.Invoke(args)]);
        }

        internal sealed class WireBindings
        {
            private static readonly string[] TotalsFieldNames =
                ["BulletTenths", "MeleeTenths", "ExplosionTenths", "Kills", "Landed", "Weak", "Backstabs", "Woken", "Packs", "Supplied"];

            private FieldInfo[] _totalsFields = [];
            private Delegate _snapshotSink = null!;
            private Action<Delegate, object, int, Array> _snapshotInvoker = null!;

            internal RecordBinding Hit { get; init; } = null!;

            internal RecordBinding Wake { get; init; } = null!;

            internal RecordBinding Hurt { get; init; } = null!;

            internal RecordBinding Supply { get; init; } = null!;

            internal RecordBinding Pack { get; init; } = null!;

            internal RecordBinding Ray { get; init; } = null!;

            internal Type TotalsType { get; init; } = null!;

            internal FieldInfo TotalsField { get; init; } = null!;

            internal int TotalsFieldCount => _totalsFields.Length;

            internal static WireBindings? TryCreate(Assembly assembly, Type hostLink, Type hostSync)
            {
                var sinkType = AccessTools.Inner(hostLink, "IRecords");
                var totalsType = GetTypes(assembly).FirstOrDefault(type => type.Name == HOST_TOTALS);
                var totalsField = AccessTools.Field(hostSync, "Totals");
                var snapshot = sinkType is null ? null : AccessTools.Method(sinkType, "OnSnapshot");
                if (sinkType is null || totalsType is null || snapshot is null || totalsField is null
                    || totalsField.FieldType != totalsType.MakeArrayType())
                    return Fail("HostLink.IRecords, HostTotals or HostSync.Totals changed shape.");

                var fields = TotalsFieldNames.Select(name => AccessTools.Field(totalsType, name)).OfType<FieldInfo>().ToArray();
                if (fields.Length != TotalsFieldNames.Length || fields.Any(field => field.FieldType != typeof(uint)))
                    return Fail("HostTotals fields changed shape.");

                var hit = Bind(assembly, sinkType, "HostHit", "OnHit",
                    typeof(ushort), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(uint), typeof(uint), typeof(uint), typeof(uint));
                var wake = Bind(assembly, sinkType, "HostWake", "OnWake",
                    typeof(ushort), typeof(bool), typeof(bool), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(ushort), typeof(uint));
                var hurt = Bind(assembly, sinkType, "HostHurt", "OnHurt",
                    typeof(int), typeof(int), typeof(int), typeof(ushort), typeof(uint), typeof(uint));
                var supply = Bind(assembly, sinkType, "HostSupply", "OnSupply", typeof(int), typeof(int), typeof(int), typeof(uint));
                var pack = Bind(assembly, sinkType, "HostPack", "OnPack", typeof(int), typeof(uint));
                var ray = Bind(assembly, sinkType, "HostRay", "OnRay", typeof(int), typeof(bool), typeof(uint));
                if (hit is null || wake is null || hurt is null || supply is null || pack is null || ray is null)
                    return Fail("a HostHit/HostWake/HostHurt/HostSupply/HostPack/HostRay record changed shape.");

                if (!TryCreateSnapshotInvoker(sinkType, totalsType, snapshot, out var sink, out var invoker))
                    return null;

                return new WireBindings
                {
                    Hit = hit,
                    Wake = wake,
                    Hurt = hurt,
                    Supply = supply,
                    Pack = pack,
                    Ray = ray,
                    TotalsType = totalsType,
                    TotalsField = totalsField,
                    _totalsFields = fields,
                    _snapshotSink = sink,
                    _snapshotInvoker = invoker
                };
            }

            internal uint[] RowOf(object? totals)
            {
                var row = new uint[_totalsFields.Length];
                for (var index = 0; index < row.Length; index++)
                    row[index] = AsUInt(_totalsFields[index].GetValue(totals));

                return row;
            }

            internal object TotalsBox(uint[] row)
            {
                var box = Activator.CreateInstance(TotalsType)
                    ?? throw new InvalidOperationException("Unable to create a HostTotals value.");
                for (var index = 0; index < row.Length; index++)
                    _totalsFields[index].SetValue(box, row[index]);

                return box;
            }

            internal void Deliver(int kind, object target, object?[] args)
            {
                switch (kind)
                {
                    case RecordHit:
                        Hit.Deliver(target, args);
                        break;
                    case RecordWake:
                        Wake.Deliver(target, args);
                        break;
                    case RecordHurt:
                        Hurt.Deliver(target, args);
                        break;
                    case RecordSupply:
                        Supply.Deliver(target, args);
                        break;
                    case RecordPack:
                        Pack.Deliver(target, args);
                        break;
                    case RecordRay:
                        Ray.Deliver(target, args);
                        break;
                    case RecordSnapshot:
                        _snapshotInvoker(_snapshotSink, target, AsInt(args[0]), (Array)args[1]!);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown Forge Replay host record kind {kind}.");
                }
            }

            private static WireBindings? Fail(string reason)
            {
                LogWarning($"Skipping Forge Replay host-sync wire replacement: {reason}");
                return null;
            }

            private static RecordBinding? Bind(Assembly assembly, Type sinkType, string typeName, string sinkName, params Type[] constructorTypes)
            {
                var type = GetTypes(assembly).FirstOrDefault(candidate => candidate.Name == typeName);
                var constructor = type is null ? null : AccessTools.Constructor(type, constructorTypes);
                var deconstruct = type is null ? null : AccessTools.Method(type, "Deconstruct");
                var sink = AccessTools.Method(sinkType, sinkName);
                if (constructor is null || deconstruct is null || sink is null
                    || deconstruct.GetParameters().Length != constructorTypes.Length
                    || sink.GetParameters() is not [{ ParameterType.IsByRef: true }])
                    return null;

                return new RecordBinding(constructor, deconstruct, sink);
            }

            // OnSnapshot takes a ReadOnlySpan<HostTotals>, which MethodInfo.Invoke cannot pass. An open delegate over the interface method plus a
            // small generic trampoline (array in, span out) calls it without emitting any IL.
            private static bool TryCreateSnapshotInvoker(Type sinkType, Type totalsType, MethodInfo snapshot, out Delegate sink, out Action<Delegate, object, int, Array> invoker)
            {
                sink = null!;
                invoker = null!;
                try
                {
                    sink = Delegate.CreateDelegate(typeof(SnapshotSink<,>).MakeGenericType(sinkType, totalsType), snapshot);
                    var trampoline = AccessTools.Method(typeof(WireBindings), nameof(InvokeSnapshot))!.MakeGenericMethod(sinkType, totalsType);
                    invoker = (Action<Delegate, object, int, Array>)Delegate.CreateDelegate(typeof(Action<Delegate, object, int, Array>), trampoline);
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException or MissingMethodException or InvalidOperationException)
                {
                    LogWarning($"Skipping Forge Replay host-sync wire replacement: unable to bind HostLink.IRecords.OnSnapshot: {ex.Message}");
                    return false;
                }
            }

            private static void InvokeSnapshot<TTarget, T>(Delegate sink, object target, int mask, Array totals) =>
                ((SnapshotSink<TTarget, T>)sink)((TTarget)target, mask, new ReadOnlySpan<T>((T[])totals));
        }
    }

}
