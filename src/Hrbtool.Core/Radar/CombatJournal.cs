using System.Text.Json;

namespace Hrbtool.Core.Radar;

public sealed record CombatHit(long TimeMs, uint SkillId, bool Outgoing, uint? Damage, bool Critical, string? Result);
public sealed record CombatHealing(long TimeMs, uint SkillId, bool Outgoing, string? Player, uint Amount)
{
    internal static bool IsDirectHeal(uint skill) => skill / 10_000 is 1710 or 1712 or 1729 or 1812;
}

public sealed record CombatFight(string Id, long StartedMs, long EndedMs, string Opponent, int? ServerId, int? MapId,
    uint? RankCode, Dictionary<uint, int> SkillsUsed, Dictionary<uint, int> SkillsReceived,
    int CriticalDealt, int CriticalReceived, int DefendedAgainst, int DefendedByYou)
{
    public List<CombatHit> Hits { get; init; } = [];
}
public sealed record CombatOutcome(string Id, long TimeMs, bool Kill, string? Opponent, int? ServerId,
    int? MapId, double? X, double? Y, bool Approximate);
public sealed record CombatBucket(string Period, long NetRp, long Kills, long Deaths);
public sealed record CombatTotals(long NetRp, long Kills, long Deaths, long Assists);
public readonly record struct RankPointCharacter(string Name, int? ServerId);
public sealed record AbyssMatchup(int ServerId, long ObservedMs)
{
    internal const int MapId = 20;
}

public interface ICombatJournal
{
    void SaveCombatFight(CombatFight fight);
    void SaveCombatHealing(CombatHealing heal) { }
    void SaveCombatOutcome(CombatOutcome outcome);
    void SaveCombatAssist(long timeMs, uint victim) { }
    void SaveRankPointChange(long timeMs, long total, long delta);
    void SaveRankPointChange(long timeMs, long total, long delta, RankPointCharacter? character) =>
        SaveRankPointChange(timeMs, total, delta);
    AbyssMatchup? LoadAbyssMatchup() => null;
    void SaveAbyssMatchup(AbyssMatchup matchup) { }
}

public sealed partial class SqliteRadarStore
{
    private static readonly JsonSerializerOptions CombatJson = new(JsonSerializerDefaults.Web);
    private const string LegacyHealSkill = "CAST(json_extract(hit.value, '$.skillId') AS INTEGER) / 10000 IN (1710, 1712, 1729, 1812)";

    private void CreateCombatTables()
    {
        Exec($"""
        CREATE TABLE IF NOT EXISTS combat_fights (
          id TEXT PRIMARY KEY, started_ms INTEGER NOT NULL, ended_ms INTEGER NOT NULL,
          opponent TEXT NOT NULL, server_id INTEGER, detail TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS combat_outcomes (
          id TEXT PRIMARY KEY, time_ms INTEGER NOT NULL, kill INTEGER NOT NULL,
          opponent TEXT, server_id INTEGER, map_id INTEGER, x REAL, y REAL, approximate INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS combat_healing (
          time_ms INTEGER NOT NULL, skill_id INTEGER NOT NULL, outgoing INTEGER NOT NULL,
          player TEXT, amount INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS combat_healing_by_time ON combat_healing(time_ms);
        CREATE TABLE IF NOT EXISTS rank_point_changes (
          session TEXT NOT NULL, time_ms INTEGER NOT NULL, total INTEGER NOT NULL, delta INTEGER NOT NULL,
          PRIMARY KEY (session, time_ms, total));
        CREATE TABLE IF NOT EXISTS abyss_matchup (
          id INTEGER PRIMARY KEY CHECK (id = 1), server_id INTEGER NOT NULL, observed_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS combat_fights_by_opponent ON combat_fights(opponent, server_id, ended_ms);
        CREATE INDEX IF NOT EXISTS combat_fights_by_time ON combat_fights(ended_ms);
        CREATE INDEX IF NOT EXISTS combat_outcomes_by_time ON combat_outcomes(time_ms);
        CREATE TABLE IF NOT EXISTS combat_assists (
          session TEXT NOT NULL, time_ms INTEGER NOT NULL, victim INTEGER NOT NULL,
          PRIMARY KEY (session, time_ms, victim));
        CREATE INDEX IF NOT EXISTS combat_assists_by_time ON combat_assists(time_ms);
        CREATE INDEX IF NOT EXISTS combat_outcomes_by_opponent ON combat_outcomes(opponent, server_id, time_ms);
        CREATE INDEX IF NOT EXISTS rank_point_changes_by_time ON rank_point_changes(time_ms);
        CREATE VIEW IF NOT EXISTS legacy_heal_fights AS
          SELECT fight.* FROM combat_fights AS fight
          WHERE json_array_length(fight.detail, '$.hits') > 0
            AND NOT EXISTS (SELECT 1 FROM json_each(fight.detail, '$.hits') AS hit
                            WHERE NOT ({LegacyHealSkill}));
        CREATE VIEW IF NOT EXISTS pvp_combat_fights AS
          SELECT fight.* FROM combat_fights AS fight
          WHERE NOT EXISTS (SELECT 1 FROM legacy_heal_fights AS heal WHERE heal.id = fight.id);
        """);
        using var migration = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = migration;
        cmd.CommandText = "SELECT name FROM pragma_table_info('rank_point_changes')";
        var columns = new HashSet<string>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) columns.Add(rows.GetString(0));
        if (!columns.Contains("character_name"))
        {
            cmd.CommandText = "ALTER TABLE rank_point_changes ADD COLUMN character_name TEXT";
            cmd.ExecuteNonQuery();
        }
        if (!columns.Contains("character_server_id"))
        {
            cmd.CommandText = "ALTER TABLE rank_point_changes ADD COLUMN character_server_id INTEGER";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS rank_point_changes_by_character
            ON rank_point_changes(character_name, character_server_id, time_ms)
            """;
        cmd.ExecuteNonQuery();
        migration.Commit();
    }

    public AbyssMatchup? LoadAbyssMatchup()
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT server_id, observed_ms FROM abyss_matchup WHERE id = 1";
            using (var reader = cmd.ExecuteReader())
                if (reader.Read()) return new(reader.GetInt32(0), reader.GetInt64(1));

            cmd.CommandText = """
                SELECT server_id, observed_ms FROM (
                    SELECT server_id, time_ms AS observed_ms FROM combat_outcomes
                        WHERE map_id = $map AND kill = 1 AND server_id IS NOT NULL
                    UNION ALL
                    SELECT server_id, ended_ms FROM pvp_combat_fights
                        WHERE json_extract(detail, '$.mapId') = $map AND server_id IS NOT NULL
                ) ORDER BY observed_ms DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$map", AbyssMatchup.MapId);
            AbyssMatchup matchup;
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) return null;
                matchup = new(reader.GetInt32(0), reader.GetInt64(1));
            }
            SaveAbyssMatchup(matchup, includeLaterEntries: true);
            return matchup;
        }
    }

    public void SaveAbyssMatchup(AbyssMatchup matchup) => SaveAbyssMatchup(matchup, includeLaterEntries: false);

    private void SaveAbyssMatchup(AbyssMatchup matchup, bool includeLaterEntries)
    {
        lock (_gate)
        {
            const long recentCombatMs = 30 * 60 * 1000;
            using var transaction = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR IGNORE INTO abyss_matchup VALUES (1, $server, $observed)";
            cmd.Parameters.AddWithValue("$server", matchup.ServerId);
            cmd.Parameters.AddWithValue("$observed", matchup.ObservedMs);
            if (cmd.ExecuteNonQuery() == 1)
            {
                cmd.CommandText = """
                    UPDATE combat_outcomes SET server_id = $server
                    WHERE map_id = $map AND kill = 1 AND server_id IS NULL AND time_ms BETWEEN $since AND $until;
                    UPDATE combat_fights SET server_id = $server, detail = json_set(detail, '$.serverId', $server)
                    WHERE json_extract(detail, '$.mapId') = $map AND server_id IS NULL AND ended_ms BETWEEN $since AND $until;
                    """;
                cmd.Parameters.AddWithValue("$map", AbyssMatchup.MapId);
                cmd.Parameters.AddWithValue("$since", matchup.ObservedMs - recentCombatMs);
                cmd.Parameters.AddWithValue("$until", matchup.ObservedMs + (includeLaterEntries ? recentCombatMs : 0));
            }
            else
            {
                cmd.CommandText = """
                    UPDATE abyss_matchup SET server_id = $server, observed_ms = $observed
                    WHERE id = 1 AND observed_ms <= $observed
                    """;
            }
            cmd.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public void SaveCombatFight(CombatFight fight) => WriteCombat("""
        INSERT INTO combat_fights VALUES ($id, $start, $end, $opponent, $server, $detail)
        ON CONFLICT(id) DO UPDATE SET ended_ms = excluded.ended_ms, server_id = excluded.server_id, detail = excluded.detail
        """, ("$id", fight.Id), ("$start", fight.StartedMs), ("$end", fight.EndedMs),
        ("$opponent", fight.Opponent), ("$server", fight.ServerId), ("$detail", JsonSerializer.Serialize(fight, CombatJson)));

    public void SaveCombatOutcome(CombatOutcome outcome) => WriteCombat("""
        INSERT INTO combat_outcomes VALUES ($id, $t, $kill, $opponent, $server, $map, $x, $y, $approx)
        ON CONFLICT(id) DO UPDATE SET opponent = excluded.opponent, server_id = excluded.server_id
        """, ("$id", outcome.Id), ("$t", outcome.TimeMs), ("$kill", outcome.Kill),
        ("$opponent", outcome.Opponent), ("$server", outcome.ServerId), ("$map", outcome.MapId),
        ("$x", outcome.X), ("$y", outcome.Y), ("$approx", outcome.Approximate));

    public void SaveCombatHealing(CombatHealing heal) => WriteCombat("""
        INSERT INTO combat_healing VALUES ($time, $skill, $outgoing, $player, $amount)
        """, ("$time", heal.TimeMs), ("$skill", heal.SkillId), ("$outgoing", heal.Outgoing),
        ("$player", heal.Player), ("$amount", heal.Amount));

    private List<CombatHealing> CombatHealingForDay(long fromMs, long untilMs)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT time_ms, skill_id, outgoing, player, amount FROM combat_healing
            WHERE time_ms >= $from AND time_ms < $until
            UNION ALL
            SELECT json_extract(hit.value, '$.timeMs'), json_extract(hit.value, '$.skillId'),
                   json_extract(hit.value, '$.outgoing'), fight.opponent, json_extract(hit.value, '$.damage')
            FROM legacy_heal_fights AS fight, json_each(fight.detail, '$.hits') AS hit
            WHERE fight.ended_ms >= $from AND fight.started_ms < $until
              AND json_extract(hit.value, '$.timeMs') >= $from AND json_extract(hit.value, '$.timeMs') < $until
              AND json_extract(hit.value, '$.damage') > 0
            ORDER BY 1 DESC
            """;
        cmd.Parameters.AddWithValue("$from", fromMs);
        cmd.Parameters.AddWithValue("$until", untilMs);
        var heals = new List<CombatHealing>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            heals.Add(new(reader.GetInt64(0), (uint)reader.GetInt64(1), reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), (uint)reader.GetInt64(4)));
        return heals;
    }

    public void SaveRankPointChange(long timeMs, long total, long delta) => SaveRankPointChange(timeMs, total, delta, null);

    public void SaveRankPointChange(long timeMs, long total, long delta, RankPointCharacter? character) => WriteCombat("""
        INSERT OR IGNORE INTO rank_point_changes (session, time_ms, total, delta, character_name, character_server_id)
        VALUES ($session, $t, $total, $delta, $name, $server)
        """, ("$session", _session), ("$t", timeMs), ("$total", total), ("$delta", delta),
        ("$name", character?.Name), ("$server", character?.ServerId));

    public long RankPointsBetween(RankPointCharacter character, long fromMs, long untilMs)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(SUM(delta), 0) FROM rank_point_changes
                WHERE character_name = $name AND character_server_id IS $server AND time_ms >= $from AND time_ms < $until
                """;
            cmd.Parameters.AddWithValue("$name", character.Name);
            cmd.Parameters.AddWithValue("$server", (object?)character.ServerId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$until", untilMs);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void SaveCombatAssist(long timeMs, uint victim) => WriteCombat("""
        INSERT OR IGNORE INTO combat_assists VALUES ($session, $t, $victim)
        """, ("$session", _session), ("$t", timeMs), ("$victim", (long)victim));

    public CombatTotals CombatTotalsBetween(long fromMs, long untilMs)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT
                    (SELECT COALESCE(SUM(delta), 0) FROM rank_point_changes WHERE time_ms >= $from AND time_ms < $until),
                    COUNT(CASE WHEN kill = 1 THEN 1 END),
                    COUNT(CASE WHEN kill = 0 THEN 1 END),
                    (SELECT COUNT(*) FROM combat_assists WHERE time_ms >= $from AND time_ms < $until)
                FROM combat_outcomes WHERE time_ms >= $from AND time_ms < $until
                """;
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$until", untilMs);
            using var row = cmd.ExecuteReader();
            row.Read();
            return new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
        }
    }

    private void WriteCombat(string sql, params (string Name, object? Value)[] values)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public List<CombatBucket> CombatBuckets(long? fromMs = null, long? untilMs = null)
    {
        var rows = new List<CombatBucket>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            // Keep hours in UTC so the repeated local hour at a DST change has two distinct buckets.
            var period = fromMs is null ? "date(t / 1000.0, 'unixepoch', 'localtime')" : "CAST(t / 3600000 * 3600000 AS TEXT)";
            cmd.CommandText = $"""
                WITH events(t, rp, kills, deaths) AS (
                    SELECT time_ms, delta, 0, 0 FROM rank_point_changes
                    WHERE time_ms >= $from AND time_ms < $until
                    UNION ALL
                    SELECT time_ms, 0, kill, 1 - kill FROM combat_outcomes
                    WHERE time_ms >= $from AND time_ms < $until
                    UNION ALL
                    SELECT ended_ms, 0, 0, 0 FROM pvp_combat_fights
                    WHERE ended_ms >= $from AND ended_ms < $until
                )
                SELECT {period}, SUM(rp), SUM(kills), SUM(deaths)
                FROM events GROUP BY 1 ORDER BY 1 DESC
                """;
            cmd.Parameters.AddWithValue("$from", fromMs ?? 0);
            cmd.Parameters.AddWithValue("$until", untilMs ?? long.MaxValue);
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
        }
        return rows;
    }

    public object CombatDay(long fromMs, long untilMs)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT opponents.opponent, opponents.server_id, SUM(kills), SUM(deaths), SUM(fights),
                    (SELECT json_extract(detail, '$.rankCode') FROM pvp_combat_fights AS ranked
                     WHERE ranked.opponent = opponents.opponent AND ranked.server_id IS opponents.server_id
                       AND ranked.ended_ms < $until AND json_extract(detail, '$.rankCode') IS NOT NULL
                     ORDER BY ranked.ended_ms DESC LIMIT 1),
                    MAX(activity_ms)
                FROM (
                    SELECT opponent, server_id, kill AS kills, 1 - kill AS deaths, 0 AS fights, time_ms AS activity_ms
                    FROM combat_outcomes
                    WHERE time_ms >= $from AND time_ms < $until
                    UNION ALL
                    SELECT opponent, server_id, 0, 0, 1, ended_ms FROM pvp_combat_fights
                    WHERE ended_ms >= $from AND ended_ms < $until
                ) AS opponents WHERE opponents.opponent IS NOT NULL GROUP BY opponents.opponent, opponents.server_id
                ORDER BY MAX(activity_ms) DESC, opponents.opponent, opponents.server_id
                """;
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$until", untilMs);
            var healing = CombatHealingForDay(fromMs, untilMs);
            var healedPlayers = healing.Where(heal => heal.Outgoing && heal.Player is not null and not "Self")
                .Select(heal => heal.Player!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var opponents = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    if (healedPlayers.Contains(r.GetString(0))) continue;
                    var code = r.IsDBNull(5) ? (uint?)null : (uint)r.GetInt64(5);
                    opponents.Add(new { name = r.GetString(0), serverId = r.IsDBNull(1) ? (int?)null : r.GetInt32(1),
                        kills = r.GetInt64(2), deaths = r.GetInt64(3), fights = r.GetInt64(4),
                        rankCode = code, rankName = PvpRanks.Name(code), rankVerified = PvpRanks.IsVerified(code),
                        lastActivityMs = r.GetInt64(6) });
                }
            return new { hours = CombatBuckets(fromMs, untilMs), opponents, defense = CombatDefense(fromMs, untilMs),
                attacks = CombatAttackBreakdown(fromMs, untilMs), healing };
        }
    }

    private List<object> CombatAttackBreakdown(long fromMs, long untilMs)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"""
            WITH attacks AS (
                SELECT json_extract(hit.value, '$.outgoing') AS outgoing,
                    json_extract(hit.value, '$.critical') AS critical,
                    json_extract(hit.value, '$.damage') AS damage,
                    json_extract(hit.value, '$.result') AS result
                FROM pvp_combat_fights AS fight, json_each(fight.detail, '$.hits') AS hit
                WHERE fight.ended_ms >= $from AND fight.started_ms < $until
                    AND json_extract(hit.value, '$.timeMs') >= $from
                    AND json_extract(hit.value, '$.timeMs') < $until
                    AND json_extract(hit.value, '$.outgoing') IN (0, 1)
                    AND NOT ({LegacyHealSkill})
            )
            SELECT outgoing, result, COUNT(*),
                SUM(CASE WHEN critical = 1 THEN 1 ELSE 0 END),
                SUM(CASE WHEN critical = 1 OR (
                    COALESCE(result, '') NOT IN ('Miss', 'Resist', 'Evade', 'Immune')
                    AND (damage IS NULL OR damage > 0)
                ) THEN 1 ELSE 0 END)
            FROM attacks GROUP BY outgoing, result
            """;
        cmd.Parameters.AddWithValue("$from", fromMs);
        cmd.Parameters.AddWithValue("$until", untilMs);
        var attacks = new List<object>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            attacks.Add(new { outgoing = r.GetInt64(0) == 1, result = r.IsDBNull(1) ? null : r.GetString(1),
                count = r.GetInt64(2), critical = r.GetInt64(3), landed = r.GetInt64(4) });
        return attacks;
    }

    public object CombatHistory()
    {
        lock (_gate) return new { days = CombatBuckets(), defense = CombatDefense() };
    }

    private List<object> CombatDefense(long? fromMs = null, long? untilMs = null)
    {
        using var cmd = _db.CreateCommand();
        var period = fromMs is null ? "date(time_ms / 1000.0, 'unixepoch', 'localtime')" : "CAST(time_ms / 3600000 * 3600000 AS TEXT)";
        cmd.CommandText = $"""
            WITH resistible_skills AS (
                SELECT DISTINCT json_extract(hit.value, '$.skillId') AS skill_id
                FROM pvp_combat_fights AS fight, json_each(fight.detail, '$.hits') AS hit
                WHERE json_extract(hit.value, '$.outgoing') = 0
                    AND json_extract(hit.value, '$.result') = 'Resist'
                    AND json_extract(hit.value, '$.skillId') > 0
            )
            SELECT {period}, result, COUNT(*), COUNT(resistible_skills.skill_id)
            FROM (
                SELECT CAST(json_extract(hit.value, '$.timeMs') AS INTEGER) AS time_ms,
                    json_extract(hit.value, '$.skillId') AS skill_id,
                    CASE json_extract(hit.value, '$.result')
                        WHEN 'Perfect block' THEN 'Block'
                        ELSE json_extract(hit.value, '$.result')
                    END AS result
                FROM pvp_combat_fights AS fight, json_each(fight.detail, '$.hits') AS hit
                WHERE fight.ended_ms >= $from AND fight.started_ms < $until
                    AND json_extract(hit.value, '$.outgoing') = 0
            )
            LEFT JOIN resistible_skills USING (skill_id)
            WHERE time_ms >= $from AND time_ms < $until
            GROUP BY 1, 2
            """;
        cmd.Parameters.AddWithValue("$from", fromMs ?? 0);
        cmd.Parameters.AddWithValue("$until", untilMs ?? long.MaxValue);
        var defense = new List<object>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                defense.Add(new { period = r.GetString(0), result = r.IsDBNull(1) ? null : r.GetString(1),
                    count = r.GetInt64(2), resistibleCount = r.GetInt64(3) });
        return defense;
    }

    public object CombatOpponentStats()
    {
        var mostKilled = new List<object>();
        var mostDeaths = new List<object>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                WITH counts AS (
                    SELECT opponent, server_id, kill, COUNT(*) AS total
                    FROM combat_outcomes WHERE opponent IS NOT NULL AND opponent <> ''
                    GROUP BY opponent, server_id, kill
                )
                SELECT opponent, server_id, kill, total FROM counts
                WHERE total = (SELECT MAX(other.total) FROM counts AS other WHERE other.kill = counts.kill)
                ORDER BY opponent, server_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var leaders = r.GetBoolean(2) ? mostKilled : mostDeaths;
                leaders.Add(new { name = r.GetString(0), serverId = r.IsDBNull(1) ? (int?)null : r.GetInt32(1),
                    count = r.GetInt64(3) });
            }
        }
        return new { mostKilled, mostDeaths };
    }

    public object CombatOpponent(string name, int? serverId)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$server", (object?)serverId ?? DBNull.Value);
            cmd.CommandText = """
                SELECT detail FROM pvp_combat_fights WHERE opponent = $name AND server_id IS $server ORDER BY ended_ms DESC
                """;
            var fights = new List<CombatFight>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) fights.Add(JsonSerializer.Deserialize<CombatFight>(r.GetString(0), CombatJson)!);
            cmd.CommandText = """
                SELECT outcome.time_ms, outcome.kill, outcome.map_id,
                    CASE WHEN outcome.kill = 1 AND NOT EXISTS (
                        SELECT 1 FROM combat_outcomes AS other
                        WHERE other.time_ms = outcome.time_ms AND other.kill = 1 AND other.id <> outcome.id
                    ) THEN (
                        SELECT CASE WHEN COUNT(*) = 1 AND MAX(delta) > 0 THEN MAX(delta) END
                        FROM rank_point_changes WHERE time_ms = outcome.time_ms
                    ) END AS rank_points
                FROM combat_outcomes AS outcome
                WHERE outcome.opponent = $name AND outcome.server_id IS $server
                ORDER BY outcome.time_ms DESC
                """;
            var outcomes = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) outcomes.Add(new { timeMs = r.GetInt64(0), kill = r.GetBoolean(1),
                    mapId = r.IsDBNull(2) ? (int?)null : r.GetInt32(2),
                    rankPoints = r.IsDBNull(3) ? (long?)null : r.GetInt64(3) });
            return new { fights, outcomes };
        }
    }

    public List<object> CombatHeatmap()
    {
        var cells = new List<object>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT AVG(x), AVG(y), COUNT(*), SUM(approximate)
                FROM combat_outcomes WHERE kill = 1 AND map_id = 20 AND x IS NOT NULL AND y IS NOT NULL
                GROUP BY ROUND(x / 2500), ROUND(y / 2500)
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) cells.Add(new { x = r.GetDouble(0), y = r.GetDouble(1), kills = r.GetInt64(2), approximate = r.GetInt64(3) });
        }
        return cells;
    }
}
