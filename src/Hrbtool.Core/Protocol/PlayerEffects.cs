namespace Hrbtool.Core.Protocol;

public enum PlayerEffectKind { Transform, Hide, Salvation, Tenaciousness, Hibernation, EvasionStance, BarrierSpell, NezekansShield }

public enum TargetProtection { Salvation, Tenaciousness, Hibernation, EvasionStance, BarrierSpell, NezekansShield }

public static class PlayerControlEffects
{
    public static string? Name(uint id) => id switch
    {
        150150 => "Silence",
        12464602 => "Petrify",
        100000801 => "Seal",
        _ => null
    };
}

internal readonly record struct TrackedPlayerEffect(uint Id, PlayerEffectKind? Kind, long End, uint SkillId = 0);

internal static class PlayerEffects
// Wire layouts adapted from A2Tools/Daevalog abnormal.rs (GPL-3.0), commit 537452fbac9fc1db1e46e0b06d42015594fa9f25
{
    private const long Earliest = 1_704_067_200_000;
    internal const long Never = 4_102_412_400_000;

    // These toggles have an activation effect (...01) and a short, refreshed aura (...11).
    internal static uint ToggleSkill(uint effectId) =>
        effectId / 100_000 is 1741 or 1816 or 1819 && effectId % 100 is 1 or 11
            ? effectId / 100_000 * 10_000
            : 0;

    private static PlayerEffectKind? Kind(uint id) => id switch
    {
        45001001 or 45002001 or 45003001 or 45003501 or 45004001 or 45005001 or
        45006001 or 45006501 or 45009001 or 45501001 or 50101 or 50201 or 50301 or 9000100 => PlayerEffectKind.Transform,
        131800201 or 141900201 => PlayerEffectKind.Hide,
        172700001 or 172700101 or 172700201 => PlayerEffectKind.Salvation,
        113800001 or 113800201 or 113800301 or 113800401 => PlayerEffectKind.Tenaciousness,
        154100001 or 154100201 or 154100301 or 154100401 => PlayerEffectKind.Hibernation,
        130800001 or 130800401 => PlayerEffectKind.EvasionStance,
        184400001 or 184400201 or 184400301 or 184400401 => PlayerEffectKind.BarrierSpell,
        123200001 => PlayerEffectKind.NezekansShield,
        _ => null,
    };

    public static TargetProtection? ActiveProtection(IEnumerable<TrackedPlayerEffect> effects, long now)
    {
        TargetProtection? active = null;
        var latestEnd = now;
        var bestPriority = -1;
        foreach (var (_, kind, end, _) in effects)
        {
            var protection = kind switch
            {
                PlayerEffectKind.Salvation => TargetProtection.Salvation,
                PlayerEffectKind.Tenaciousness => TargetProtection.Tenaciousness,
                PlayerEffectKind.Hibernation => TargetProtection.Hibernation,
                PlayerEffectKind.EvasionStance => TargetProtection.EvasionStance,
                PlayerEffectKind.BarrierSpell => TargetProtection.BarrierSpell,
                PlayerEffectKind.NezekansShield => TargetProtection.NezekansShield,
                _ => (TargetProtection?)null,
            };
            if (protection is null || end <= now) continue;
            var priority = protection == TargetProtection.NezekansShield ? 0 : 1;
            if (priority < bestPriority || (priority == bestPriority && end <= latestEnd)) continue;
            active = protection;
            latestEnd = end;
            bestPriority = priority;
        }
        return active;
    }

    private static bool Entry(ReadOnlySpan<byte> body, ref int at, bool listed,
        out uint instance, out uint effect, out long end, out uint skillId, out byte flags)
    {
        instance = effect = skillId = 0;
        end = 0;
        if (!Wire.TryU8(body, ref at, out flags) ||
            (listed && flags is not (0x10 or 0x11 or 0x13)) ||
            !Wire.TryVarint(body, ref at, out instance) || at + 20 > body.Length)
            return false;
        effect = Wire.U32(body, at);
        var duration = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(body[(at + 4)..]);
        end = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(body[(at + 12)..]);
        at += 20;
        if (effect is 0 or > 1_000_000_000 ||
            !(duration == -1 && end == Never ||
              duration is >= 0 and <= 34_560_000_000 && end is >= Earliest and < Never && end - duration >= Earliest))
            return false;
        if ((!listed || (flags & 1) != 0) && !Wire.TryVarint(body, ref at, out _)) return false;
        if (!Wire.TryU8(body, ref at, out _)) return false;
        if ((flags & 2) == 0) return true;
        if (body.Length - at < 4) return false;
        skillId = Wire.U32(body, at);
        at += 4;
        return true;
    }

    public static void Apply(ushort opcode, ReadOnlySpan<byte> body, int at, Dictionary<uint, TrackedPlayerEffect> active, bool includeUnknown = false)
    {
        if (opcode == 0x2C38)
        {
            if (!Wire.TryU8(body, ref at, out var count)) return;
            var removed = new List<uint>();
            for (var n = 0; n < count; n++)
            {
                if (!Wire.TryU8(body, ref at, out var kind) ||
                    !Wire.TryVarint(body, ref at, out var instance) ||
                    !Wire.TryU8(body, ref at, out _)) return;
                if ((kind & 7) == 7)
                {
                    if (!Wire.TryVarint(body, ref at, out _) || at + 8 > body.Length) return;
                    at += 8;
                }
                removed.Add(instance);
            }
            if (at == body.Length)
                foreach (var instance in removed) active.Remove(instance);
            return;
        }
        if (opcode == 0x2A38 && (!Wire.TryU8(body, ref at, out var countAdded) || countAdded != 1)) return;
        if (!Entry(body, ref at, false, out var key, out var effect, out var end, out var skillId, out var flags))
            return;
        // Change records with flags 0x1F carry six extra bytes after the skill ID.
        var tail = opcode == 0x2B38 && flags == 0x1F ? 19 : 13;
        if (body.Length - at == tail)
        {
            var kind = Kind(effect);
            if (kind is not null || includeUnknown && ShowOwnEffect(effect, end))
            {
                if (skillId == 0 && active.TryGetValue(key, out var previous) && previous.Id == effect)
                    skillId = previous.SkillId;
                active[key] = new(effect, kind, end, skillId);
            }
            else active.Remove(key);
        }
    }

    public static void ReadSpawn(ReadOnlySpan<byte> body, int start, Dictionary<uint, TrackedPlayerEffect> active, bool includeUnknown = false)
    {
        for (var offset = start; offset + 24 < body.Length; offset++)
        {
            int count = body[offset];
            if (count == 0 || body[offset + 1] is not (0x10 or 0x11 or 0x13)) continue;
            var paths = new List<(int At, Dictionary<uint, TrackedPlayerEffect> Effects)> { (offset + 1, new()) };
            for (var entry = 0; entry < count && paths.Count is > 0 and <= 4; entry++)
            {
                var next = new List<(int, Dictionary<uint, TrackedPlayerEffect>)>();
                foreach (var path in paths)
                {
                    var at = path.At;
                    if (!Entry(body, ref at, true, out var key, out var effect, out var end, out var skillId, out _)) continue;
                    for (var tail = 12; tail <= 13; tail++)
                    {
                        var after = at + tail;
                        if (after >= body.Length ||
                            (entry + 1 == count ? body[after] != 0x0F : body[after] is not (0x10 or 0x11 or 0x13)))
                            continue;
                        var effects = new Dictionary<uint, TrackedPlayerEffect>(path.Effects);
                        var kind = Kind(effect);
                        if (kind is not null || includeUnknown && ShowOwnEffect(effect, end))
                            effects[key] = new(effect, kind, end, skillId);
                        next.Add((after, effects));
                    }
                }
                paths = next;
            }
            if (paths.Count != 1) continue;
            var listed = paths[0].Effects;
            if (includeUnknown)
                foreach (var key in active.Where(pair => ToggleSkill(pair.Value.Id) != 0 && !listed.ContainsKey(pair.Key))
                             .Select(pair => pair.Key).ToArray())
                    active.Remove(key);
            if (listed.Count == 0 && !includeUnknown) continue;
            foreach (var (key, effect) in listed) active[key] = effect;
            return;
        }
    }

    // The permanent toggle record represents activation. The timed aura confirms who receives the buff.
    private static bool ShowOwnEffect(uint effect, long end) =>
        end != Never || PlayerControlEffects.Name(effect) is not null;
}
