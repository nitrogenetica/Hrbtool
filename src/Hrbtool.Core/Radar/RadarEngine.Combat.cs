using Hrbtool.Core.Protocol;

namespace Hrbtool.Core.Radar;

public sealed partial class RadarEngine
{
    private const long FightGapMs = 15_000;
    private const long AssistWindowMs = 30_000;
    private sealed record ActiveFight(CombatFight Data, PositionFix? Position, long PositionMs, bool Dirty);
    private readonly Dictionary<uint, ActiveFight> _activeFights = new();
    private readonly Dictionary<uint, (string Name, int ServerId)> _opponentServers = new();
    private readonly Dictionary<uint, long> _recentKills = new();
    private readonly Dictionary<uint, long> _recentAssistHits = new();
    private int? _ownCombatServer;
    private AbyssMatchup? _abyssMatchup;
    private int? AbyssOpponentServer => MapId == AbyssMatchup.MapId ? _abyssMatchup?.ServerId : null;
    private CombatOutcome? _ownDeath;
    public event Action<long, uint?>? PlayerKillConfirmed;
    private long _nextCombatFlush;

    private void TrackCombat(uint opponent, TrackedPlayer player, CombatHit hit, bool defended)
    {
        if (_store is not ICombatJournal) return;
        var (t, skill, outgoing, _, critical, _) = hit;
        var identity = player.Identity;
        int? server = PlayerServer(identity) ?? AbyssOpponentServer;
        var active = _activeFights.GetValueOrDefault(opponent);
        if (active is null || t - active.Data.EndedMs > FightGapMs || active.Data.Opponent != identity.Name)
        {
            SaveFight(active);
            active = new(new(Guid.NewGuid().ToString("N"), t, t, identity.Name, server, MapId, identity.RankCode,
                new(), new(), 0, 0, 0, 0), null, 0, false);
        }
        if (t < active.Data.StartedMs) return;
        var skills = outgoing ? active.Data.SkillsUsed : active.Data.SkillsReceived;
        skills[skill] = skills.GetValueOrDefault(skill) + 1;
        active.Data.Hits.Add(hit);
        _activeFights[opponent] = active with
        {
            Position = player.Position ?? active.Position,
            PositionMs = Math.Max(player.PositionMs, active.PositionMs),
            Dirty = true,
            Data = active.Data with
            {
                EndedMs = Math.Max(t, active.Data.EndedMs),
                ServerId = PlayerServer(identity) ?? active.Data.ServerId ?? server,
                RankCode = identity.RankCode ?? active.Data.RankCode,
                CriticalDealt = active.Data.CriticalDealt + (outgoing && critical ? 1 : 0),
                CriticalReceived = active.Data.CriticalReceived + (!outgoing && critical ? 1 : 0),
                DefendedAgainst = active.Data.DefendedAgainst + (outgoing && defended ? 1 : 0),
                DefendedByYou = active.Data.DefendedByYou + (!outgoing && defended ? 1 : 0),
            },
        };
    }

    private void SaveFight(ActiveFight? active)
    {
        if (active is { Dirty: true } && _store is ICombatJournal journal)
            journal.SaveCombatFight(active.Data);
    }

    private void FlushCombat(long t, bool close)
    {
        if (!close && t < _nextCombatFlush) return;
        _nextCombatFlush = t + 1000;
        foreach (var (id, fight) in _activeFights.ToArray())
        {
            SaveFight(fight);
            if (close || t - fight.Data.EndedMs > FightGapMs) _activeFights.Remove(id);
            else if (fight.Dirty) _activeFights[id] = fight with { Dirty = false };
        }
        foreach (var (id, time) in _recentKills.ToArray())
            if (close || t - time > 2000) _recentKills.Remove(id);
        foreach (var (id, time) in _recentAssistHits.ToArray())
            if (close || t - time > AssistWindowMs) _recentAssistHits.Remove(id);
    }

    public void FlushCombatJournal()
    {
        lock (_gate) FlushCombat(LastPacketMs, close: true);
    }

    private void TrackKillCredit(long t, uint victim, uint killer, int server, string killerName, bool playerKill)
    {
        if (_store is not ICombatJournal journal) return;
        var self = SelfId;
        var ownKill = killer == self || (_ownCombatServer == server &&
            string.Equals(_rankPointsCharacter, killerName, StringComparison.OrdinalIgnoreCase));
        var knownKiller = _players.TryGetValue(killer, out var killerContact) && killerContact.Identity.Name == killerName;
        if (MapId == AbyssMatchup.MapId && playerKill && !ownKill &&
            _ownCombatServer is { } ownServer && server != ownServer &&
            (victim == self || knownKiller) &&
            (_abyssMatchup is null || t >= _abyssMatchup.ObservedMs))
        {
            var matchup = new AbyssMatchup(server, t);
            journal.SaveAbyssMatchup(matchup);
            if (_abyssMatchup is null)
            {
                foreach (var (id, pending) in _activeFights.ToArray())
                    if (pending.Data.MapId == AbyssMatchup.MapId && pending.Data.ServerId is null)
                        _activeFights[id] = pending with { Data = pending.Data with { ServerId = server }, Dirty = true };
            }
            else if (_abyssMatchup.ServerId != server)
            {
                foreach (var id in _activeFights.Keys.ToArray()) FinishFight(id);
            }
            _abyssMatchup = matchup;
        }
        if (!ownKill && (knownKiller || victim == self && playerKill))
        {
            _opponentServers[killer] = (killerName, server);
            if (_activeFights.TryGetValue(killer, out var fight) && fight.Data.Opponent == killerName)
                _activeFights[killer] = fight with { Data = fight.Data with { ServerId = server }, Dirty = true };
        }
        if (victim == self && (playerKill || knownKiller))
        {
            TrackOwnDeath(t, killerName, server);
            FinishFight(killer);
        }
        if (victim == self || !playerKill ||
            (_recentKills.TryGetValue(victim, out var previous) && t - previous is >= 0 and <= 2000)) return;
        var contributed = _recentAssistHits.TryGetValue(victim, out var hitTime) &&
            t - hitTime is >= 0 and <= AssistWindowMs;
        if (contributed) _recentAssistHits.Remove(victim);
        var active = _activeFights.GetValueOrDefault(victim);
        if (!ownKill)
        {
            if (contributed)
            {
                _recentKills[victim] = t;
                journal.SaveCombatAssist(t, victim);
            }
            return;
        }
        _recentKills[victim] = t;
        var player = _players.GetValueOrDefault(victim);
        var position = player?.Position ?? active?.Position;
        var positionMs = player?.Position is not null ? player.PositionMs : active?.PositionMs ?? 0;
        var approximate = position is null || t - positionMs is < 0 or > 3000;
        if (approximate) position = RecentOwnPosition(t);
        var victimName = player?.Identity.Name ?? active?.Data.Opponent;
        var victimServer = player is not null ? PlayerServer(player.Identity) : active?.Data.ServerId;
        victimServer ??= AbyssOpponentServer;
        journal.SaveCombatOutcome(new(Guid.NewGuid().ToString("N"), t, true, victimName,
            victimServer, MapId, position?.X, position?.Y, approximate));
        PlayerKillConfirmed?.Invoke(t, player?.Identity.RankCode ?? active?.Data.RankCode);
        FinishFight(victim);
    }

    private void TrackOwnDeath(long t, string? opponent = null, int? server = null)
    {
        if (_store is not ICombatJournal journal) return;
        if (_ownDeath is { } death && t - death.TimeMs is >= 0 and <= 10_000)
        {
            if (opponent is not null && death.Opponent is null)
            {
                _ownDeath = death with { Opponent = opponent, ServerId = server };
                journal.SaveCombatOutcome(_ownDeath);
            }
            return;
        }
        var position = RecentOwnPosition(t);
        _ownDeath = new(Guid.NewGuid().ToString("N"), t, false, opponent, server, MapId, position?.X, position?.Y, false);
        journal.SaveCombatOutcome(_ownDeath);
    }

    private PositionFix? RecentOwnPosition(long t) => t - SelfFixMs is >= 0 and <= 3000 ? SelfFix : null;

    private void FinishFight(uint id)
    {
        if (_activeFights.Remove(id, out var fight)) SaveFight(fight);
    }
}
