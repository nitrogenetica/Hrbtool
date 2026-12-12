using Hrbtool.Core.Protocol;

namespace Hrbtool.Core.Radar;

public enum PlayerAlertKind { Detected, DetectedXform, Xform, Defense }

public sealed partial class RadarEngine
{
    public const int CapturedArenaMapId = 61;
    public event Action<PlayerIdentity, PlayerAlertKind, int?>? PlayerAlert;

    private readonly Dictionary<uint, TrackedPlayer> _players = new();
    private readonly Dictionary<uint, long> _playerDeaths = new();
    private readonly Dictionary<uint, long> _pendingDetections = new();
    private const long DetectionGraceMs = 400;
    private PlayerFaction _configuredFaction;
    private PlayerFaction _detectedFaction;
    private string? _rankPointsCharacter;
    private long? _rankPointsTotal;
    private long _rankPointsTime;
    private readonly Queue<(long TimeMs, long Gain)> _rankPointGains = new();
    private PlayerFaction EffectiveOwnFaction => _configuredFaction != PlayerFaction.Unknown ? _configuredFaction : _detectedFaction;

    private void NotifyPlayer(TrackedPlayer player, PlayerAlertKind kind)
    {
        var identity = player.Identity;
        if (!IsEnemyContact(player)) return;
        if (kind is PlayerAlertKind.Detected or PlayerAlertKind.DetectedXform)
            player.DetectionReported = true;
        PlayerAlert?.Invoke(identity, kind, MapId);
    }

    private bool IsEnemyContact(TrackedPlayer player)
    {
        var identity = player.Identity;
        return IsEnemy(identity) == true && identity.EntityId != SelfId &&
            !_playerDeaths.ContainsKey(identity.EntityId);
    }

    private void ScheduleDetection(TrackedPlayer player, long timeMs)
    {
        if (IsEnemyContact(player))
            _pendingDetections.TryAdd(player.Identity.EntityId, timeMs + DetectionGraceMs);
    }

    private void FlushDetections(long now)
    {
        if (_pendingDetections.Count == 0) return;
        var due = _pendingDetections.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray();
        foreach (var id in due)
        {
            _pendingDetections.Remove(id);
            if (_players.TryGetValue(id, out var player) && now - player.LastSeenMs <= 10_000)
                NotifyPlayer(player, player.HasEffect(PlayerEffectKind.Transform, now)
                    ? PlayerAlertKind.DetectedXform : PlayerAlertKind.Detected);
        }
    }

    private bool? IsEnemy(PlayerIdentity identity)
    {
        if (MapId == CapturedArenaMapId && _players.GetValueOrDefault(identity.EntityId) is { ArenaOpponent: true })
            return true;
        if (MapId == AbyssMatchup.MapId && _ownCombatServer is { } ownServer &&
            PlayerServer(identity) is { } server)
            return server != ownServer;
        var ownFaction = EffectiveOwnFaction;
        return ownFaction == PlayerFaction.Unknown || identity.Faction == PlayerFaction.Unknown
            ? null : identity.Faction != ownFaction;
    }

    private int? PlayerServer(PlayerIdentity identity) =>
        identity.ServerId ??
        (_opponentServers.TryGetValue(identity.EntityId, out var known) && known.Name == identity.Name
            ? known.ServerId : null);

    public bool HasOtherRecentEnemy(uint entityId, bool riftOnly)
    {
        lock (_gate)
            return _players.Values.Any(player => player.Identity.EntityId != entityId &&
                player.DetectionReported && LastPacketMs - player.LastSeenMs <= 10_000 &&
                (!riftOnly || player.Identity.RiftPvpCandidate) && IsEnemyContact(player));
    }

    private sealed class TrackedPlayer(PlayerIdentity identity, long t)
    {
        public PlayerIdentity Identity { get; set; } = identity;
        public long FirstSeenMs { get; } = t;
        public long LastSeenMs { get; set; } = t;
        public bool DetectionReported { get; set; }
        public bool ArenaOpponent { get; set; }
        public PositionFix? Position { get; set; }
        public Dictionary<uint, TrackedPlayerEffect> Effects { get; } = new();

        public bool HasEffect(PlayerEffectKind kind, long now) =>
            Effects.Values.Any(effect => effect.Kind == kind && effect.End > now);
        public Queue<(long Time, bool Defended)> HitResults { get; } = new();

        public System.Numerics.Vector3? Velocity { get; set; }
        public long PositionMs { get; set; }
    }

    /// <summary>Auto uses a validated self identity; a manual choice also works when capture starts mid-session.</summary>
    public void SetOwnFaction(string faction)
    {
        var parsed = faction.Trim().ToLowerInvariant() switch
        {
            "auto" => PlayerFaction.Unknown,
            "elyos" => PlayerFaction.Elyos,
            "asmodian" => PlayerFaction.Asmodian,
            _ => throw new FormatException("Choose Auto, Elyos, or Asmodian as your faction."),
        };
        lock (_gate) _configuredFaction = parsed;
    }

    private void OnSelfIdentity(ReadOnlySpan<byte> body, long timeMs)
    {
        if (!PlayerMessages.TryParseIdentity(body, isSelf: true, out var identity)) return;
        var previousServer = _ownCombatServer;
        var sameName = string.Equals(_rankPointsCharacter, identity.Name, StringComparison.Ordinal);
        _ownCombatServer = identity.ServerId ?? (sameName ? _ownCombatServer : null);
        if (!sameName || previousServer is not null && previousServer != _ownCombatServer)
        {
            _rankPointsTotal = null;
            _rankPointsTime = 0;
            _rankPointGains.Clear();
        }
        _rankPointsCharacter = identity.Name;
        if (timeMs >= _rankPointsTime && PlayerMessages.ReadSelfRankPoints(body) is { } total)
        {
            _rankPointsTotal = total;
            _rankPointsTime = timeMs;
        }
        var previous = EffectiveOwnFaction;
        _detectedFaction = identity.Faction;
        if (previous != EffectiveOwnFaction || MapId == AbyssMatchup.MapId && previousServer != _ownCombatServer)
            foreach (var player in _players.Values)
                if (!player.DetectionReported && LastPacketMs - player.LastSeenMs <= 10_000)
                    ScheduleDetection(player, timeMs);
    }

    public event Action<long>? RankPointsEarned;

    private RankPointCharacter? CurrentRankPointCharacter => _rankPointsCharacter is { } name ? new(name, _ownCombatServer) : null;

    private void RecordRankPoints(long timeMs, ReadOnlySpan<byte> body)
    {
        // Global capture: a zero-prefixed little-endian total updated alongside PvP kill credit.
        if (body.Length != 9 || body[0] != 0 || timeMs < _rankPointsTime) return;
        var total = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        if (total < 0) return;
        if (_rankPointsTotal is { } previous && total != previous)
        {
            var delta = total - previous;
            _rankPointGains.Enqueue((timeMs, delta));
            if (_store is ICombatJournal journal) journal.SaveRankPointChange(timeMs, total, delta, CurrentRankPointCharacter);
            if (delta > 0) RankPointsEarned?.Invoke(delta);
        }
        _rankPointsTotal = total;
        _rankPointsTime = timeMs;
        TrimRankPoints(timeMs);
    }

    private void TrimRankPoints(long now)
    {
        while (_rankPointGains.TryPeek(out var entry) && now - entry.TimeMs >= 20 * 60_000)
            _rankPointGains.Dequeue();
    }

    private const long PlayerHpFreshMs = 15_000;
    private readonly Dictionary<uint, (uint Value, long TimeMs)> _playerHp = new();
    private long _nextHpCleanupMs;

    private uint? PlayerHp(uint id, long now) =>
        _playerHp.TryGetValue(id, out var hp) && now - hp.TimeMs <= PlayerHpFreshMs ? hp.Value : null;

    private void ClearPlayerContacts()
    {
        FlushCombat(LastPacketMs, close: true);
        _opponentServers.Clear();
        _ownDeath = null;
        _selectedTargetId = null;
        _unidentifiedEffects.Clear();
        _nextEffectCleanupMs = 0;
        _selectedTargetDefense = default;
        _playerHp.Clear();
        _nextHpCleanupMs = 0;
        _players.Clear();
        _playerDeaths.Clear();
        _pendingDetections.Clear();
    }

    private void OnPlayerRecord(RecordKind kind, long t, ReadOnlySpan<byte> body)
    {
        switch (kind)
        {
            case RecordKind.PlayerInfo:
                if (!PlayerMessages.TryParseIdentity(body, isSelf: false, out var identity) || identity.EntityId == SelfId) return;
                if (_players.TryGetValue(identity.EntityId, out var known))
                {
                    if (t < known.LastSeenMs) return;
                    if (known.Identity.Name != identity.Name ||
                        known.Identity.ServerId is { } previousServer && identity.ServerId is { } server &&
                        previousServer != server)
                    {
                        _pendingDetections.Remove(identity.EntityId);
                        _playerDeaths.Remove(identity.EntityId);
                        _playerHp.Remove(identity.EntityId);
                        _players[identity.EntityId] = new TrackedPlayer(identity, t);
                        break;
                    }
                    var previous = known.Identity;
                    identity = identity with { ServerId = identity.ServerId ?? previous.ServerId };
                    var compatible = identity.Faction == PlayerFaction.Unknown ||
                        previous.Faction == identity.Faction;
                    if (compatible)
                        identity = identity with
                        {
                            Faction = identity.Faction == PlayerFaction.Unknown ? previous.Faction : identity.Faction,
                            RankCode = identity.RankCode ?? previous.RankCode,
                            RankName = identity.RankName ?? (identity.RankCode is null ? previous.RankName : null)
                        };
                    known.Identity = identity;
                    known.LastSeenMs = t;
                }
                else _players[identity.EntityId] = new TrackedPlayer(identity, t);
                break;
            case RecordKind.PlayerPosition:
            case RecordKind.PlayerMove:
            case RecordKind.PlayerMoveAlt:
            case RecordKind.PlayerMoveVelocity:
                if (PlayerMessages.TryParsePosition(body, absolute: kind == RecordKind.PlayerPosition, out var fix))
                    UpdatePlayerPosition(fix, t, kind == RecordKind.PlayerMoveVelocity ? PlayerMessages.ReadMoveVelocity(body) : null);
                break;
            case RecordKind.PlayerRemoved:
                if (PlayerMessages.TryParseRemoved(body, out var departed))
                    RemovePlayerContact(departed, t);
                break;
            case RecordKind.PlayerHp:
                var offset = 0;
                if (Wire.TryVarint(body, ref offset, out var entity))
                {
                    var payload = body[offset..];
                    if ((payload.Length == 11 && payload[0] == 2 && payload[1] == 1 && payload[2] is 0 or 7) ||
                        (payload.Length == 20 && payload[0] == 2 && payload[1] == 2 && payload[2] == 0 && (payload[11] == 7 || payload[15] == 7)))
                    {
                        var hp = Wire.U32(payload, 3);
                        if (_playerHp.TryGetValue(entity, out var prior) && t < prior.TimeMs) break;
                        if (t >= _nextHpCleanupMs)
                        {
                            foreach (var id in _playerHp.Where(entry => t - entry.Value.TimeMs > PlayerHpFreshMs)
                                .Select(entry => entry.Key).ToArray())
                                _playerHp.Remove(id);
                            _nextHpCleanupMs = t + PlayerHpFreshMs;
                        }
                        _playerHp[entity] = (hp, t);
                        if (hp == 0)
                        {
                            RecordPlayerDeath(entity, t);
                            break;
                        }
                        if (entity == SelfId && _ownDeath is { } death && t - death.TimeMs > 2000)
                            _ownDeath = null;
                        if (_playerDeaths.TryGetValue(entity, out var deathMs) && t > deathMs)
                        {
                            _playerDeaths.Remove(entity);
                            if (_players.TryGetValue(entity, out var revived))
                                ScheduleDetection(revived, t);
                        }
                    }
                }
                break;
            case RecordKind.PlayerDeath:
                // A2Tools/Daevalog: flags 3 and 7 indicate a death.
                var deathOffset = 0;
                if (Wire.TryVarint(body, ref deathOffset, out var dead) &&
                    Wire.TryVarint(body, ref deathOffset, out _) &&
                    Wire.TryVarint(body, ref deathOffset, out var deathFlag) && deathFlag is 3 or 7)
                    RecordPlayerDeath(dead, t);
                break;
            case RecordKind.PlayerKilled:
                if (PlayerMessages.TryParseKillCredit(body, out var victim, out var killer, out var killerServer,
                    out var killerName, out var playerKill))
                {
                    TrackKillCredit(t, victim, killer, killerServer, killerName, playerKill);
                    if (victim != SelfId) RecordPlayerDeath(victim, t);
                }
                break;
        }
    }

    private void RecordPlayerDeath(uint entityId, long timeMs)
    {
        if (entityId == SelfId)
        {
            TrackOwnDeath(timeMs);
            return;
        }
        if (_players.TryGetValue(entityId, out var player) && timeMs < player.FirstSeenMs) return;
        _playerDeaths[entityId] = Math.Max(_playerDeaths.GetValueOrDefault(entityId, long.MinValue), timeMs);
        RemovePlayerContact(entityId, timeMs, died: true);
    }

    private void RemovePlayerContact(uint entityId, long timeMs, bool died = false)
    {
        _pendingDetections.Remove(entityId);
        _unidentifiedEffects.Remove(entityId);
        if (_playerHp.TryGetValue(entityId, out var hp) && timeMs >= hp.TimeMs && (!died || hp.Value != 0))
            _playerHp.Remove(entityId);
        if (!_players.TryGetValue(entityId, out var killed) || timeMs < killed.FirstSeenMs) return;
        var duplicates = _players.Where(entry => entry.Value.FirstSeenMs <= timeMs &&
            entry.Value.Identity.Faction == killed.Identity.Faction &&
            PlayerServer(entry.Value.Identity) == PlayerServer(killed.Identity) &&
            string.Equals(entry.Value.Identity.Name, killed.Identity.Name, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Key).ToArray();
        foreach (var id in duplicates)
        {
            _pendingDetections.Remove(id);
            if (died) _playerDeaths[id] = Math.Max(_playerDeaths.GetValueOrDefault(id, long.MinValue), timeMs);
            if (id != entityId) _playerHp.Remove(id);
            _players.Remove(id);
        }
    }

    private void RememberUnidentifiedEffects(uint entityId, ushort opcode, ReadOnlySpan<byte> body, int offset, long timeMs)
    {
        if (timeMs >= _nextEffectCleanupMs)
        {
            foreach (var (id, cached) in _unidentifiedEffects.ToArray())
            {
                foreach (var instance in cached.Where(effect => effect.Value.End <= timeMs).Select(effect => effect.Key).ToArray())
                    cached.Remove(instance);
                if (cached.Count == 0) _unidentifiedEffects.Remove(id);
            }
            _nextEffectCleanupMs = timeMs + 1_000;
        }

        _effectBuffer.Clear();
        var known = _unidentifiedEffects.TryGetValue(entityId, out var effects);
        effects ??= _effectBuffer;
        if (opcode == 0x4536) PlayerEffects.ReadSpawn(body, offset, effects);
        else if (opcode != 0x2C38 || known) PlayerEffects.Apply(opcode, body, offset, effects);
        foreach (var instance in effects.Where(effect => effect.Value.End <= timeMs ||
                     effect.Value.Kind is PlayerEffectKind.Transform or PlayerEffectKind.Hide).Select(effect => effect.Key).ToArray())
            effects.Remove(instance);
        if (effects.Count == 0) _unidentifiedEffects.Remove(entityId);
        else if (!known) _unidentifiedEffects.Add(entityId, new(effects));
    }

    private void UpdatePlayerPosition(PositionFix fix, long t, System.Numerics.Vector3? velocity = null)
    {
        if (fix.EntityId == SelfId)
        {
            if (t >= SelfFixMs) AdoptFix(fix, t);
            return;
        }
        if (!_players.TryGetValue(fix.EntityId, out var player) || t < player.PositionMs) return;
        // Ignore duplicate timestamps, which can otherwise erase a valid velocity.
        if (t == player.PositionMs && player.Position is not null) return;
        if (player.Position is { } previous)
        {
            var elapsed = t - player.PositionMs;
            var delta = new System.Numerics.Vector3(fix.X - previous.X, fix.Y - previous.Y, fix.Z - previous.Z);
            if (elapsed is >= 20 and <= 1000)
            {
                var measured = delta * (1000f / elapsed);
                // Discontinuities are treated as teleports, never extrapolated.
                if (measured.Length() <= 20_000)
                    velocity ??= measured;
                else
                    velocity = null;
            }
            else
                velocity = null;
        }
        if (velocity is { } candidate &&
            (!float.IsFinite(candidate.X) || !float.IsFinite(candidate.Y) ||
             !float.IsFinite(candidate.Z) || candidate.Length() > 20_000))
            velocity = null;
        player.Position = fix;
        player.Velocity = velocity;
        player.PositionMs = t;
        player.LastSeenMs = Math.Max(player.LastSeenMs, t);
    }

    private void RecordAttack(ReadOnlySpan<byte> body, long time)
    {
        // First hit in a damage frame (A2Tools damage plotter layout).
        var offset = body.StartsWith(new byte[] { 1, 0 }) ? 2 : 0;
        if (SelfId is not { } self ||
            !Wire.TryVarint(body, ref offset, out var target) ||
            !Wire.TryVarint(body, ref offset, out var flags) ||
            !Wire.TryVarint(body, ref offset, out _) ||
            !Wire.TryVarint(body, ref offset, out var actor) || (actor != self && target != self) ||
            offset + 5 >= body.Length) return;

        var skill = Wire.U32(body, offset);
        if (skill is 0 or > 299_999_999) return;
        offset += 5;
        if (!Wire.TryVarint(body, ref offset, out var hitType)) return;

        var layout = flags & 15;
        var contact = _players.GetValueOrDefault(actor == self ? target : actor);
        if (CombatHealing.IsDirectHeal(skill))
        {
            if (layout is >= 4 and <= 7 && hitType is 2 or 3 &&
                ReadDirectHitDamage(body, offset, layout) is > 0 and var amount &&
                _store is ICombatJournal journal)
            {
                journal.SaveCombatHealing(new(time, skill, actor == self,
                    actor == target ? "Self" : contact?.Identity.Name, amount));
            }
            return;
        }

        if (actor == target || contact is not { } player ||
            MapId != CapturedArenaMapId && IsEnemy(player.Identity) == false) return;

        uint? damage;
        string? result = null;
        bool defended;
        if (layout is 0 or 2 && hitType is 1 or 6)
        {
            defended = true; // Miss or resist.
            damage = 0;
            result = hitType == 1 ? "Miss" : "Resist";
        }
        else if (layout is >= 4 and <= 7 && offset < body.Length)
        {
            var hitFlags = (layout & 2) != 0 ? body[offset] : 0;
            defended = (hitFlags & 0x43) != 0;
            result = (hitFlags & 0x40) != 0 ? "Perfect block" : (hitFlags & 1) != 0 ? "Block" : (hitFlags & 2) != 0 ? "Parry" : null;
            damage = ReadDirectHitDamage(body, offset, layout);
        }
        else return;

        if (MapId == CapturedArenaMapId && !player.ArenaOpponent)
        {
            player.ArenaOpponent = true;
            ScheduleDetection(player, time);
        }
        TrackCombat(actor == self ? target : actor, player, new(time, skill, actor == self, damage, hitType == 3, result), defended);
        if (actor == self && target == _selectedTargetId && result is not null && time >= _selectedTargetDefense.At)
            _selectedTargetDefense = (result, time);
        if (actor == self && (damage is > 0 || damage is null && hitType is 2 or 3))
            _recentAssistHits[target] = Math.Max(time, _recentAssistHits.GetValueOrDefault(target));
        if (actor != self || layout is 0 or 2 && hitType == 6) return;
        var hits = player.HitResults;
        while (hits.TryPeek(out var first) && (time - first.Time > 5000 || hits.Count >= 128))
            hits.Dequeue();
        hits.Enqueue((time, defended));
        if (defended && PlayerEffects.ActiveProtection(player.Effects.Values, time) is null or TargetProtection.NezekansShield)
            NotifyPlayer(player, PlayerAlertKind.Defense);
    }

    private static uint? ReadDirectHitDamage(ReadOnlySpan<byte> body, int offset, uint layout)
    {
        // A2Tools damage plotter layout. The value is after the attacker's power scalar,
        // which can be prefixed by a zero pad. Restoration HP can span multiple bytes.
        var width = layout switch { 5 => 12, 6 => 10, 7 => 14, _ => 8 };
        if ((layout & 2) != 0)
        {
            var end = offset + 1;
            if (!Wire.TryVarint(body, ref end, out _)) return null;
            width += end - offset - 2;
        }
        offset += width;
        if (!Wire.TryVarint(body, ref offset, out var scalar)) return null;
        if (scalar == 0 && !Wire.TryVarint(body, ref offset, out scalar)) return null;
        return scalar is >= 1000 and <= 200_000 && Wire.TryVarint(body, ref offset, out var damage) && damage <= int.MaxValue
            ? damage : null;
    }

    private static bool HasDefenseWarning(TrackedPlayer player, long now)
    {
        var hits = player.HitResults;
        while (hits.TryPeek(out var first) && now - first.Time > 5000) hits.Dequeue();
        var defended = hits.Count(hit => hit.Defended);
        return defended >= 4 && defended * 5 >= hits.Count * 3;
    }

    private List<PlayerView> PlayerViews(long now, double? ox, double? oy, double? oz)
    {
        var ownEstimated = SelfFix is null || now - SelfFixMs > _cfg.FixFreshSeconds * 1000 ||
                           (Ring is { } ring && ring.TimeMs > SelfFixMs);
        return _players.Values.Where(p => p.Identity.EntityId != SelfId && !_playerDeaths.ContainsKey(p.Identity.EntityId))
            .GroupBy(p => (p.Identity.Faction, p.Identity.Name.ToUpperInvariant(), PlayerServer(p.Identity)))
            .Select(group => group.OrderByDescending(p => p.LastSeenMs)
                .ThenByDescending(p => p.PositionMs).First()).Select(p =>
        {
            var i = p.Identity;
            var enemy = IsEnemy(i);
            var pos = p.Position;
            var positionAge = Math.Max(0, now - p.PositionMs);
            var projected = pos.HasValue && p.Velocity.HasValue && positionAge > 0;
            if (projected && pos is { } raw && p.Velocity is { } velocity)
            {
                var shift = velocity * (Math.Min(positionAge, 250) / 1000f);
                pos = raw with { X = raw.X + shift.X, Y = raw.Y + shift.Y, Z = raw.Z + shift.Z };
            }
            double? distance = pos is { } f && ox is { } x && oy is { } y
                ? Units.Planar(x, y, f.X, f.Y) / Units.PerMetre : null;
            double? bearing = pos is { } fp && ox is { } px && oy is { } py ? _north.Bearing(px, py, fp.X, fp.Y) : null;
            long? age = pos is not null ? positionAge : null;
            return new PlayerView(i.EntityId, i.Name, i.Faction.ToString(), i.RankCode,
                PvpRanks.Name(i.RankCode), PvpRanks.IsVerified(i.RankCode), enemy,
                pos?.X, pos?.Y, pos?.Z, p.FirstSeenMs, p.LastSeenMs, pos is not null ? p.PositionMs : null, age,
                age is null or > 10_000, distance, distance is not null && (projected || ownEstimated || age > 10_000),
                bearing, bearing is { } b ? Orientation.Compass(b) : null,
                pos is { } z ? z.Z - oz : null, i.RiftPvpCandidate, i.Faction != PlayerFaction.Unknown && i.PcId is >= 5 and <= 36 ? (int)((i.PcId - 5) / 4) : null, PlayerHp(i.EntityId, now), p.HasEffect(PlayerEffectKind.Transform, now), HasDefenseWarning(p, now))
            {
                IsInHide = p.HasEffect(PlayerEffectKind.Hide, now),
                HasSalvation = p.HasEffect(PlayerEffectKind.Salvation, now)
            };
        }).OrderBy(p => p.IsEnemy == true ? 0 : p.IsEnemy is null ? 1 : 2)
          .ThenBy(p => p.DistanceM ?? double.MaxValue).ToList();
    }
}

public sealed record PlayerView(uint EntityId, string Name, string Faction, uint? RankCode, string? RankName, bool RankVerified, bool? IsEnemy,
    double? X, double? Y, double? Z, long FirstSeenMs, long LastSeenMs, long? PositionMs, long? PositionAgeMs,
    bool PositionStale, double? DistanceM, bool DistanceEstimated, double? Bearing, string? Compass, double? DzUnits, bool RiftPvpCandidate = false, int? ClassGroup = null, uint? Hp = null, bool IsXform = false, bool DefenseWarning = false)
{
    public bool IsInHide { get; init; }
    public bool HasSalvation { get; init; }
    public string RankSymbol => PvpRanks.Symbol(RankCode);
}
