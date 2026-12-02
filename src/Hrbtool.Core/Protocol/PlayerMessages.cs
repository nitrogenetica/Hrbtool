using System.Buffers.Binary;

namespace Hrbtool.Core.Protocol;

public enum PlayerFaction { Unknown, Elyos, Asmodian }

/// <summary>A named player. <see cref="PcId"/> is the raw u32 after the name (0 when cut off). <see cref="Faction"/> stays
/// <see cref="PlayerFaction.Unknown"/> unless pcId, race and gender agree; <see cref="RankCode"/> is null unless the
/// observed tail matches exactly, and <see cref="RankName"/> is only set for codes matched to the rank shown in-game.</summary>
public readonly record struct PlayerIdentity(uint EntityId, string Name, uint PcId, PlayerFaction Faction, uint? RankCode,
    string? RankName, bool RiftPvpCandidate = false)
{
    public int? ServerId { get; init; }
}

/// <summary>
/// Passive decoders for player records (Global, docs/FINDINGS.md O6–O9). The name prefix is verified on real records
/// (fixtures/players); everything after it is checked so strictly that a mismatch degrades to "unknown", never to a guess:
/// <code>
/// identity  id varint, mask1 u32, mask2 u8 (bit 0 set), name length u8 (1..36), name UTF-8, then
///   other   pcId u32, race u8, gender u8, …, rank block (see RankTail)
///   self    server u16, pcId u32, race u8, …
/// position  id varint, absolute: 2 bytes | else: flags u8, [u8 if flags &amp; 1]; then x y z f32
/// removed   id varint, ≥ 2 bytes (meaning unknown)
/// </code>
/// The faction is never derived from the entity id or a server band; level and all other fields are not decoded.
/// </summary>
public static class PlayerMessages
{
    public static bool TryParseKillCredit(ReadOnlySpan<byte> body, out uint victim, out uint killer,
        out int serverId, out string killerName, out bool playerKill)
    {
        var offset = 0;
        victim = killer = 0;
        serverId = 0;
        killerName = "";
        playerKill = false;
        if (!TryId(body, ref offset, out victim) || body.Length - offset < 3) return false;
        offset += 3;
        if (!Wire.TryU8(body, ref offset, out var format) || format != 1 ||
            !TryId(body, ref offset, out killer) || !Wire.TryU16(body, ref offset, out var server) ||
            server is < 1000 or > 2999 || !Wire.TryU8(body, ref offset, out var nameLength) ||
            nameLength is < 1 or > 36 || body.Length - offset < nameLength ||
            !Wire.TryName(body.Slice(offset, nameLength), out killerName)) return false;
        offset += nameLength;
        if (!Wire.TryU8(body, ref offset, out var guildLength) || body.Length - offset != guildLength + 9 ||
            body[^2] != 1 || body[^1] > 1) return false;
        serverId = server;
        playerKill = body[^1] == 1;
        return true;
    }

    /// <summary>The rank anchor without its first (tag) byte.</summary>
    private static ReadOnlySpan<byte> AnchorSuffix => [0xF4, 0xCB, 0x1F];

    public static long? ReadSelfRankPoints(ReadOnlySpan<byte> body)
    {
        ReadOnlySpan<byte> anchor = [0x21, 0xF4, 0xCB, 0x1F];
        var at = body.IndexOf(anchor);
        if (at < 9 || body.LastIndexOf(anchor) != at || body.Length - at < 16 ||
            body[at - 1] > 3 || body[(at - 9)..(at - 1)].ContainsAnyExcept((byte)0) ||
            Wire.U32(body, at + 12) != 3800) return null;

        // SelfInfo snapshots matched the latest 0x73E2 total across multiple zone loads.
        var total = BinaryPrimitives.ReadInt64LittleEndian(body[(at + 4)..]);
        return total >= 0 ? total : null;
    }

    /// <param name="isSelf">Own record layout (server id before pcId) instead of the other-player one.</param>
    public static bool TryParseIdentity(ReadOnlySpan<byte> body, bool isSelf, out PlayerIdentity identity)
    {
        identity = default;
        var o = 0;
        if (!TryId(body, ref o, out var id) || o + 6 > body.Length) return false;
        var riftPvpCandidate = !isSelf && (body[o + 2] & 0x04) == 0 && (body[o + 3] & 0x02) != 0;
        var hasExtendedRankTail = (body[o + 3] & 0x04) != 0;
        o += 4; // mask1
        if ((body[o++] & 1) == 0) return false;
        int n = body[o++];
        if (n is < 1 or > 36 || o + n > body.Length || !Wire.TryName(body.Slice(o, n), out var name)) return false;
        o += n;

        uint pcId = 0;
        var faction = PlayerFaction.Unknown;
        uint? rank = null;
        int? serverId = null;
        if (isSelf)
        {
            // The server id only has to be plausible; its band is not used to tell the faction. No rank for the own player.
            if (Wire.TryU16(body, ref o, out var server) && Wire.TryU32(body, ref o, out pcId) &&
                Wire.TryU8(body, ref o, out var race) && server is >= 1000 and <= 2999)
            {
                serverId = server;
                faction = Faction(pcId, race, gender: null);
            }
        }
        else if (Wire.TryU32(body, ref o, out pcId) && Wire.TryU8(body, ref o, out var race) &&
                 Wire.TryU8(body, ref o, out var gender))
        {
            faction = Faction(pcId, race, gender);
            if (faction != PlayerFaction.Unknown)
                serverId = ReadPlayerServer(body, o - 6);
            rank = RankTail(body[o..], hasExtendedRankTail);
        }
        identity = new PlayerIdentity(id, name, pcId, faction, rank, RankName(rank), riftPvpCandidate) { ServerId = serverId };
        return true;
    }

    private static int? ReadPlayerServer(ReadOnlySpan<byte> body, int afterName)
    {
        // In the observed Global records, the server follows variable-length appearance fields.
        // With guild data it repeats before the guild name. Without it, a short sentinel follows.
        int? guildServer = null;
        int? soloServer = null;
        for (int i = afterName + 80; i < Math.Min(afterName + 145, body.Length - 12); i++)
        {
            var server = BinaryPrimitives.ReadUInt16LittleEndian(body[i..]);
            if (server is < 1000 or > 2999) continue;
            var length = body[i + 10];
            if (server == BinaryPrimitives.ReadUInt16LittleEndian(body[(i + 8)..]) &&
                length is >= 1 and <= 36 && i + 11 + length < body.Length &&
                Wire.TryName(body.Slice(i + 11, length), out _) &&
                body[i + 11 + length] is 1 or 2)
            {
                if (guildServer is not null && guildServer != server) return null;
                guildServer = server;
            }
            else if (body[i + 2] is >= 1 and <= 60 && body[i + 3] is 0x10 or 0x11 &&
                     !body.Slice(i + 9, 4).ContainsAnyExcept((byte)0xFF))
            {
                if (soloServer is not null && soloServer != server) return null;
                soloServer = server;
            }
        }
        return guildServer ?? soloServer;
    }

    /// <param name="absolute">2 bytes before x y z; otherwise a flags byte, plus one more byte when bit 0 is set.</param>
    public static bool TryParsePosition(ReadOnlySpan<byte> body, bool absolute, out PositionFix fix)
    {
        fix = default;
        var o = 0;
        if (!TryId(body, ref o, out var id)) return false;
        if (absolute) o += 2;
        else
        {
            if (!Wire.TryU8(body, ref o, out var flags)) return false;
            if ((flags & 1) != 0) o++;
        }
        if (o + 12 > body.Length) return false;
        var x = BinaryPrimitives.ReadSingleLittleEndian(body[o..]);
        var y = BinaryPrimitives.ReadSingleLittleEndian(body[(o + 4)..]);
        var z = BinaryPrimitives.ReadSingleLittleEndian(body[(o + 8)..]);
        if (!PositionMessages.IsWorldPosition(x, y, z)) return false;
        fix = new PositionFix(id, x, y, z, PositionKind.OtherPlayer);
        return true;
    }

    public static System.Numerics.Vector3? ReadMoveVelocity(ReadOnlySpan<byte> body)
    {
        var offset = 0;
        if (!TryId(body, ref offset, out _) || !Wire.TryU8(body, ref offset, out var flags)) return null;
        offset += (flags & 1) + 12;
        if (body.Length - offset != 14) return null;
        var velocity = new System.Numerics.Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(body[offset..]),
            BinaryPrimitives.ReadSingleLittleEndian(body[(offset + 4)..]),
            BinaryPrimitives.ReadSingleLittleEndian(body[(offset + 8)..]));
        return velocity.LengthSquared() is > 0 and <= 25_000_000 ? velocity : null;
    }

    /// <summary>The bytes after the id are required but not interpreted.</summary>
    public static bool TryParseRemoved(ReadOnlySpan<byte> body, out uint entityId)
    {
        entityId = 0;
        var o = 0;
        if (!TryId(body, ref o, out var id) || o + 2 > body.Length) return false;
        entityId = id;
        return true;
    }

    /// <summary>A non-zero id. <c>Wire.TryVarint</c> drops the bits a 5th byte carries past 32; such an id is rejected
    /// here instead of wrapping.</summary>
    private static bool TryId(ReadOnlySpan<byte> b, ref int o, out uint id)
    {
        var start = o;
        if (Wire.TryVarint(b, ref o, out id) && id != 0 && (o - start < 5 || b[start + 4] <= 0x0F)) return true;
        id = 0;
        return false;
    }

    /// <summary>pcId 5..36 carries race and gender: race = (pcId − 5) % 4 / 2 + 1, gender = (pcId − 5) % 2 + 1. Race 1 is
    /// Elyos (the own record of a character confirmed Elyos in-game has 1), 2 Asmodian. The own record is not checked for
    /// a gender (<paramref name="gender"/> null).</summary>
    private static PlayerFaction Faction(uint pcId, byte race, byte? gender)
    {
        if (pcId is < 5 or > 36) return PlayerFaction.Unknown;
        var k = pcId - 5;
        if (race != k % 4 / 2 + 1 || (gender is { } g && g != k % 2 + 1)) return PlayerFaction.Unknown;
        return race == 1 ? PlayerFaction.Elyos : PlayerFaction.Asmodian;
    }

    /// <summary>
    /// The Global rank block contains the anchor, an unknown u32, the rank u32, and another unknown u32.
    /// Transformed spawns observed with mask bit 0x04000000 have one more u32 before five zero bytes.
    /// Tags 21, 24 and 26 occur in standard records. NoDexa's standard tag-24 records carry rank 7.
    /// Wellyoz's extended records use both tags 24 and 26 with the same rank code.
    /// Extended tag-21 records from ballast and MardEEn have six trailing zero bytes.
    /// </summary>
    private static uint? RankTail(ReadOnlySpan<byte> tail, bool hasExtendedRankTail)
    {
        var at = tail.IndexOf(AnchorSuffix) - 1;
        if (at < 8 || tail.LastIndexOf(AnchorSuffix) != at + 1) return null;
        var tag = tail[at];
        var length = tail.Length - at;
        var extended = hasExtendedRankTail && (length == 25 || tag == 0x21 && length == 26);
        if (tag is not (0x21 or 0x24 or 0x26)) return null;
        if (!extended && length is not (21 or 22)) return null;
        // Some real records have a small control byte (0..3) between the zero run and the anchor, e.g. AllyA=2.
        var zeroRun = !tail[(at - 8)..at].ContainsAnyExcept((byte)0);
        if (!zeroRun && at >= 9 && tail[at - 1] <= 3)
            zeroRun = !tail[(at - 9)..(at - 1)].ContainsAnyExcept((byte)0);
        var rest = tail[(at + (extended ? 20 : 16))..];
        if (rest[^1] == 1 && (tag == 0x24 && length == 22 || tag == 0x26 && !extended))
            rest = rest[..^1];
        if (!zeroRun || rest.ContainsAnyExcept((byte)0)) return null;
        var code = Wire.U32(tail, at + 8);
        return code <= 255 ? code : null;
    }

    /// <summary>
    /// These codes are matched to ranks observed in-game. Every other code keeps its number until corroborated. 15 was seen
    /// with tag 21 (one player) and tag 26 (another), 16 with tag 21 (one player); the name does not depend on the tag.
    /// </summary>
    private static string? RankName(uint? code) => code switch
    {
        7 => "3-Star Officer",
        19 => "Trainee",
        17 => "Eighth-Class Soldier",
        16 => "Seventh-Class Soldier",
        15 => "Sixth-Class Soldier",
        14 => "Fifth-Class Soldier",
        _ => null,
    };
}
