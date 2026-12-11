"use strict";

(() => {
  const byId = (id) => document.getElementById(id);
  const dayPicker = byId("combat-date");
  const status = byId("combat-status");
  const detail = byId("combat-detail");
  const canvas = byId("kill-map");
  const selection = byId("heatmap-selection");
  const copy = byId("heatmap-copy");
  const journalPage = byId("journal-page");
  const heatmapPage = byId("heatmap-page");
  const heatmapStatus = byId("heatmap-status");
  const opponentStats = byId("combat-opponent-stats");
  const opponentStatsPanel = byId("combat-opponent-stats-panel");
  const playerFilter = byId("combat-player-filter");
  const serverFilter = byId("combat-server-filter");
  const number = new Intl.NumberFormat("en-US");
  const percent = new Intl.NumberFormat("en-US", { style: "percent", maximumFractionDigits: 1 });
  const defenseResults = ["Resist", "Block", "Parry", "Miss"];
  const clock = new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit" });
  const zonedClock = new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit", timeZoneName: "short" });
  const dayLabel = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", year: "numeric" });
  const encounterTime = new Intl.DateTimeFormat("en-GB", { timeStyle: "medium" });
  const timelineTime = new Intl.DateTimeFormat("en-GB", {
    hour: "2-digit", minute: "2-digit", second: "2-digit", fractionalSecondDigits: 3,
  });
  const dateTime = new Intl.DateTimeFormat("en-GB", { dateStyle: "medium", timeStyle: "medium" });
  const mapImage = new Image();
  // Aion2Data's 1853 × 1531 artwork, calibrated against matching NPC spawns in map 20.
  const abyssMap = { width: 1853, height: 1531, offsetX: 863.93, offsetY: 725.72 };
  let currentRefresh = 0;
  let loadingDay = false;
  let loadingHistory = false;
  let history;
  let currentOpponent = 0;
  let currentHeatmapRefresh = 0;
  let currentStatsRefresh = 0;
  let heat = [];
  let plotted = [];
  let selected = null;
  let opponents = [];
  let skillCatalog;
  const healingSkills = new Map([
    [17100000, { name: "Healing Light", icon: "ICON_CL_SKILL_010" }],
    [17120000, { name: "Radiant Recovery", icon: "ICON_CL_SKILL_012" }],
    [17290000, { name: "Absolution", icon: "ICON_CL_SKILL_028" }],
    [18120000, { name: "Recuperation", icon: "ICON_CH_SKILL_013" }],
  ]);

  function directionIcon(outgoing, label, self = false) {
    const icon = element("span", self ? "↻" : outgoing ? "↗" : "↙");
    icon.className = "combat-direction";
    icon.dataset.direction = self ? "self" : outgoing ? "outgoing" : "incoming";
    icon.title = label;
    icon.setAttribute("role", "img");
    icon.setAttribute("aria-label", label);
    return icon;
  }

  function element(tag, text = "") {
    const el = document.createElement(tag);
    el.textContent = text;
    return el;
  }

  async function json(path, parameters = {}) {
    const query = new URLSearchParams(parameters);
    const response = await fetch(path + (query.size ? "?" + query : ""), { cache: "no-store" });
    if (!response.ok) throw new Error("The journal could not load.");
    return response.json();
  }

  function table(container, headings, rows, empty) {
    container.replaceChildren();
    if (!rows.length) {
      const message = element("p", empty);
      message.className = "empty";
      container.append(message);
      return;
    }
    const grid = element("table");
    const head = grid.createTHead().insertRow();
    for (const heading of headings) {
      const cell = element("th", heading);
      cell.scope = "col";
      head.append(cell);
    }
    const body = grid.createTBody();
    for (const row of rows) {
      const tr = body.insertRow();
      for (const value of row) {
        const td = tr.insertCell();
        if (value instanceof Node) td.append(value);
        else td.textContent = value;
      }
    }
    container.append(grid);
  }

  function dateKey(date) {
    return [date.getFullYear(), date.getMonth() + 1, date.getDate()].map((part) => String(part).padStart(2, "0")).join("-");
  }

  function rp(value) {
    return (value > 0 ? "+" : "") + number.format(value);
  }

  function button(text, action) {
    const control = element("button", text);
    control.type = "button";
    control.addEventListener("click", action);
    return control;
  }

  function rpRow(label, entry) {
    const netRp = entry?.netRp ?? 0;
    const amount = element("span", `${rp(netRp)} RP`);
    amount.className = "rp-amount";
    amount.dataset.trend = netRp > 0 ? "gain" : netRp < 0 ? "loss" : "flat";
    const record = element("span", `${entry?.kills ?? 0} / ${entry?.deaths ?? 0}`);
    record.className = "rp-record";
    return [label, amount, record];
  }

  function defenseByPeriod(entries) {
    const periods = new Map();
    for (const { period, result, count, resistibleCount } of entries) {
      if (!periods.has(period)) periods.set(period, { counts: new Map(), total: 0, resistibleTotal: 0, resisted: 0 });
      const stats = periods.get(period);
      stats.counts.set(result, count);
      stats.total += count;
      stats.resistibleTotal += resistibleCount;
      if (result === "Resist") stats.resisted = resistibleCount;
    }
    return periods;
  }

  function defenseCells(stats, previousStats) {
    const total = stats?.total ?? 0;
    return [number.format(total), ...defenseResults.map((result) => {
      if (!total) return "—";
      const count = stats.counts.get(result) ?? 0;
      const resist = result === "Resist";
      const denominator = resist ? stats.resistibleTotal : total;
      const numerator = resist ? stats.resisted : count;
      if (!denominator) return `${number.format(count)} (—)`;
      const value = `${number.format(count)} (${percent.format(numerator / denominator)})`;
      const previousTotal = resist ? previousStats?.resistibleTotal : previousStats?.total;
      if (!previousTotal || (result !== "Block" && result !== "Resist")) return value;

      const previousCount = resist ? previousStats.resisted : (previousStats.counts.get(result) ?? 0);
      const change = Math.sign(numerator * previousTotal - previousCount * denominator);
      const trend = change > 0 ? "Higher" : change < 0 ? "Lower" : "Unchanged";
      const label = `${result} rate: ${trend} compared to the previous day (${percent.format(previousCount / previousTotal)})`;
      const icon = element("span", change > 0 ? "↑" : change < 0 ? "↓" : "→");
      icon.className = "defense-trend";
      icon.title = label;
      icon.setAttribute("role", "img");
      icon.setAttribute("aria-label", label);
      const cell = element("span", value);
      cell.append(icon);
      return cell;
    })];
  }

  function renderAttackBreakdown(entries, date) {
    byId("combat-attack-breakdown").previousElementSibling.textContent = `PvP attack breakdown · ${dayLabel.format(date)}`;
    const results = ["Block", "Perfect block", "Parry", "Resist", "Miss"];
    const rate = (count, total) => total ? `${number.format(count)} (${percent.format(count / total)})` : "—";
    const rows = [true, false].map((outgoing) => {
      const direction = outgoing ? "Outgoing" : "Incoming";
      const label = element("span");
      label.append(directionIcon(outgoing, `${direction} attacks`), direction);
      const attacks = entries.filter((entry) => entry.outgoing === outgoing);
      const totals = { count: 0, critical: 0, landed: 0 };
      const counts = new Map();
      for (const { result, count, critical, landed } of attacks) {
        totals.count += count;
        totals.critical += critical;
        totals.landed += landed;
        counts.set(result, count);
      }
      return [label, number.format(totals.count), number.format(totals.landed),
        rate(totals.critical, totals.landed), ...results.map((result) => rate(counts.get(result) ?? 0, totals.count))];
    });
    table(byId("combat-attack-breakdown"), ["Direction", "Attacks", "Landed", "Critical", ...results],
      entries.length ? rows : [], "No recorded PvP attack details for this day.");
  }

  let displayedDate;

  function selectDay(value) {
    if (!value) {
      dayPicker.value = displayedDate ?? dateKey(new Date());
      return;
    }
    dayPicker.value = value;
    if (history) renderHistory();
    refresh();
  }

  function renderHistory() {
    const dailyDefense = defenseByPeriod(history.defense);
    const days = new Map(history.days.map((entry) => [entry.period, entry]));
    const dates = [...new Set([...days.keys(), ...dailyDefense.keys()])].sort().reverse();
    table(byId("combat-days"), ["Day", "Net RP", "Kills / Deaths", "Incoming", ...defenseResults], dates.map((date) => {
      const previousDay = new Date(date + "T00:00:00");
      const label = dayLabel.format(previousDay);
      previousDay.setDate(previousDay.getDate() - 1);
      const control = button(label, () => selectDay(date));
      if (date === dayPicker.value) control.setAttribute("aria-current", "date");
      return [...rpRow(control, days.get(date)), ...defenseCells(dailyDefense.get(date), dailyDefense.get(dateKey(previousDay)))];
    }), "No recorded RP changes or outcomes.");
  }

  async function refreshHistory() {
    if (loadingHistory) return;
    loadingHistory = true;
    try {
      history = await json("/api/combat/history");
      renderHistory();
    } catch (error) {
      console.error("Could not load daily history.", error);
    } finally {
      loadingHistory = false;
    }
  }

  async function refresh() {
    const value = dayPicker.value;
    if (!value || !dayPicker.validity.valid) return;
    if (loadingDay && displayedDate === value) return;
    const request = ++currentRefresh;
    loadingDay = true;
    if (displayedDate !== value) {
      displayedDate = value;
      currentOpponent++;
      detail.hidden = true;
      opponents = [];
      renderOpponents();
      status.textContent = `Loading ${value}…`;
      for (const id of ["combat-attack-breakdown", "combat-hours", "combat-healing"])
        byId(id).replaceChildren();
    }
    const start = new Date(value + "T00:00:00");
    const end = new Date(start);
    end.setDate(end.getDate() + 1);
    try {
      const day = await json("/api/combat/day", { fromMs: start.getTime(), untilMs: end.getTime() });
      if (request !== currentRefresh) return;
      renderAttackBreakdown(day.attacks ?? [], start);
      const healing = day.healing ?? [];
      table(byId("combat-healing"), ["Time", "Direction", "Player", "Skill", "HP"], healing.map((heal) => {
        const self = heal.player === "Self";
        const label = self ? "Self-healing" : heal.outgoing ? "Healing given" : "Healing received";
        return [timelineTime.format(heal.timeMs), directionIcon(heal.outgoing, label, self),
          heal.player ?? "Unknown player", skillCell(heal.skillId, healingSkills), number.format(heal.amount)];
      }), "No recorded direct healing.");
      const summary = day.hours.reduce((total, entry) => ({
        kills: total.kills + entry.kills, deaths: total.deaths + entry.deaths, netRp: total.netRp + entry.netRp
      }), { kills: 0, deaths: 0, netRp: 0 });
      status.textContent = `${value} · ${summary?.kills ?? 0} kills · ${summary?.deaths ?? 0} deaths · ${rp(summary?.netRp ?? 0)} net RP`;
      const outcomesHeading = "Kills / Deaths";
      const defenseHeadings = ["Incoming", ...defenseResults];
      const buckets = new Map(day.hours.map((entry) => [Number(entry.period), entry]));
      const hours = [];
      const hourlyDefense = defenseByPeriod(day.defense);
      const hourMs = 3600000;
      const hourLabel = end - start === 24 * hourMs ? clock : zonedClock;
      for (let time = Math.floor(start.getTime() / hourMs) * hourMs; time < end.getTime(); time += hourMs) {
        const from = Math.max(time, start.getTime());
        const until = Math.min(time + hourMs, end.getTime());
        const label = `${hourLabel.format(from)}–${hourLabel.format(until)}`;
        hours.push([...rpRow(label, buckets.get(time)), ...defenseCells(hourlyDefense.get(String(time)))]);
      }
      table(byId("combat-hours"), ["Time", "Net RP", outcomesHeading, ...defenseHeadings], hours, "No hourly activity.");
      opponents = day.opponents;
      const previousServer = serverFilter.value;
      const servers = [...new Set(opponents.map((entry) => entry.serverId ?? "unknown"))];
      serverFilter.replaceChildren(new Option("All servers", ""), ...servers.map((id) =>
        new Option(id === "unknown" ? "Unknown server" : `Server ${id}`, String(id))));
      if (servers.map(String).includes(previousServer)) serverFilter.value = previousServer;
      renderOpponents({ preserveScroll: true });
      if (!opponentStatsPanel.hidden) refreshOpponentStats();
    } catch (error) {
      if (request !== currentRefresh) return;
      console.error("Could not load combat history.", error);
      status.textContent = `Could not load ${value}.`;
    } finally {
      if (request === currentRefresh) loadingDay = false;
    }
  }

  async function refreshOpponentStats() {
    const request = ++currentStatsRefresh;
    try {
      const stats = await json("/api/combat/opponent-stats");
      if (request !== currentStatsRefresh) return;
      const leaderRows = (label, entries) => entries.map((entry) => [
        label, button(entry.name, () => openOpponent(entry)), entry.count,
      ]);
      table(opponentStats, ["Statistic", "Player", "Count"], [
        ...leaderRows("Most kills", stats.mostKilled),
        ...leaderRows("Most deaths against", stats.mostDeaths),
      ], "No named opponents with recorded kills or deaths.");
    } catch (error) {
      if (request !== currentStatsRefresh) return;
      console.error("Could not load opponent statistics.", error);
      opponentStats.replaceChildren(element("p", "Could not load all-time opponent statistics."));
    }
  }

  async function refreshHeatmap() {
    const request = ++currentHeatmapRefresh;
    try {
      const cells = await json("/api/combat/heatmap");
      if (request !== currentHeatmapRefresh) return;
      heat = cells;
      heatmapStatus.hidden = true;
      drawHeatmap();
    } catch {
      if (request !== currentHeatmapRefresh) return;
      heatmapStatus.textContent = "Could not load the kill heatmap.";
      heatmapStatus.hidden = false;
    }
  }

  function renderOpponents({ preserveScroll = false } = {}) {
    const container = byId("combat-opponents");
    const top = preserveScroll ? container.scrollTop : 0;
    const left = preserveScroll ? container.scrollLeft : 0;
    const term = playerFilter.value.trim().toLowerCase();
    const server = serverFilter.value;
    const filtered = opponents.filter((entry) => entry.name.toLowerCase().includes(term) &&
      (!server || String(entry.serverId ?? "unknown") === server));
    table(container, ["Player", "Last encounter", "PvP rank", "Kills", "Deaths", "Fights"], filtered.map((entry) => [
      button(entry.name, () => openOpponent(entry, displayedDate)),
      Number.isFinite(entry.lastActivityMs) ? encounterTime.format(entry.lastActivityMs) : "—",
      entry.rankCode == null ? "Unknown" : (entry.rankName ?? `Rank code ${entry.rankCode}`) + (entry.rankVerified ? "" : " *"),
      entry.kills, entry.deaths, entry.fights,
    ]), "No matching opponents on this day.");
    container.scrollTop = top;
    container.scrollLeft = left;
  }

  async function getSkillCatalog() {
    if (skillCatalog) return skillCatalog;
    const catalogs = await Promise.allSettled(["skills.json", "stigma_db.json"].map(async (file) => {
      const response = await fetch(`https://raw.githubusercontent.com/265ada/aion2-macros/main/data/${file}`, {
        referrerPolicy: "no-referrer", signal: AbortSignal.timeout(5000),
      });
      if (!response.ok) throw new Error("Skill catalog unavailable.");
      return response.json();
    }));
    const catalog = new Map();
    for (const source of catalogs) {
      if (source.status !== "fulfilled") continue;
      for (const [key, skill] of Object.entries(source.value)) {
        if (!skill?.id || !/^\d+$/.test(skill.id)) continue;
        const id = Number(skill.id);
        const previous = catalog.get(id);
        const icon = /^[A-Z0-9_]+$/i.test(skill.icon ?? "") ? skill.icon : null;
        catalog.set(id, { name: skill.en ?? previous?.name ?? key, icon: icon ?? previous?.icon ?? null });
      }
    }
    if (catalogs.every((source) => source.status === "fulfilled")) skillCatalog = catalog;
    return catalog;
  }

  function resolveSkill(id, catalog) {
    const family = id - id % 10000;
    const redirected = family === 17040000 && id % 10 === 7 ? catalog.get(17050000) : null;
    return redirected ?? catalog.get(id) ?? (id >= 11000000 && id < 20000000 ? catalog.get(family) : null);
  }

  function skillList(title, skills, catalog) {
    const group = element("div");
    group.className = "combat-skill-summary";
    group.append(element("strong", title));
    const list = element("div");
    const entries = Object.entries(skills).sort((a, b) => b[1] - a[1]);
    for (const [id, count] of entries) {
      const skill = skillCell(Number(id), catalog);
      skill.append(element("span", `×${count}`));
      list.append(skill);
    }
    if (!entries.length) list.textContent = "—";
    group.append(list);
    return group;
  }

  function skillCell(id, catalog) {
    const skill = resolveSkill(id, catalog);
    const cell = element("span");
    cell.className = "combat-skill";
    cell.title = `Skill ID ${id}`;
    const badge = element("span", "?");
    badge.className = "combat-skill-icon";
    badge.setAttribute("aria-hidden", "true");
    badge.title = "Game icon unavailable";
    if (skill?.icon) {
      const icon = element("img");
      icon.alt = "";
      icon.loading = "lazy";
      icon.referrerPolicy = "no-referrer";
      let usingFallback = false;
      icon.addEventListener("error", () => {
        if (usingFallback) {
          icon.remove();
          return;
        }
        usingFallback = true;
        icon.src = `https://aion2.app/db-item-icons/${skill.icon}.webp`;
      });
      icon.addEventListener("load", () => badge.removeAttribute("title"), { once: true });
      icon.src = `https://assets.playnccdn.com/static-aion2-gamedata/resources/${skill.icon}.png`;
      badge.append(icon);
    }
    cell.append(badge, element("span", skill?.name ?? `#${id}`));
    return cell;
  }

  function defenseSummary(hits) {
    if (!hits?.length) return "Your defense · No hit details recorded";

    const counts = new Map();
    let incoming = 0;
    for (const hit of hits) {
      if (hit.outgoing) continue;
      incoming++;
      const result = hit.result === "Perfect block" ? "Block" : hit.result;
      counts.set(result, (counts.get(result) ?? 0) + 1);
    }
    const count = (result) => number.format(counts.get(result) ?? 0);
    return `Your defense · ${number.format(incoming)} recorded incoming attacks · ` +
      `Resist ${count("Resist")} · Block ${count("Block")} · Parry ${count("Parry")} · Miss ${count("Miss")} · ` +
      "Immune and Evade unavailable";
  }

  function showTimeline(container, hits, catalog, timeLabel, outcomes = []) {
    // Stable sorting places hits before kill or death events with the same timestamp.
    const rows = [...hits, ...outcomes].sort((a, b) => a.timeMs - b.timeMs).map((event) => {
      const time = timeLabel(event.timeMs);
      if ("kill" in event) {
        const result = event.kill ? "Opponent died" : "You died";
        const outcome = element("strong", event.rankPoints == null
          ? result : `${result} · +${number.format(event.rankPoints)} RP`);
        return [time, event.kill ? "Kill" : "Death", "—", "—", outcome];
      }
      const direction = directionIcon(event.outgoing, event.outgoing ? "Outgoing attack" : "Incoming attack");
      return [
        time, direction,
        skillCell(event.skillId, catalog), event.damage == null ? "Unknown" : number.format(event.damage),
        [event.critical ? "Critical" : "", event.result].filter(Boolean).join(" · ") || "—",
      ];
    });
    table(container, ["Time", "Event", "Skill", "Damage", "Result"], rows, "No recorded combat events.");
  }

  function mapName(mapId) {
    return ({ 20: "Lower Abyss", 1010: "Verteron", 1110: "Altgard" })[mapId] || (mapId ? `Map ${mapId}` : "Unknown map");
  }

  async function openOpponent(entry, day) {
    const request = ++currentOpponent;
    detail.hidden = false;
    detail.replaceChildren(element("h3", entry.name), element("p", "Loading fight history…"));
    try {
      const query = { name: entry.name };
      if (entry.serverId != null) query.serverId = entry.serverId;
      const [history, catalog] = await Promise.all([json("/api/combat/opponent", query), getSkillCatalog()]);
      if (request !== currentOpponent) return;
      let data = history;
      let dayHits = [];
      if (day) {
        const from = new Date(day + "T00:00:00");
        const until = new Date(from);
        until.setDate(until.getDate() + 1);
        const onDay = (time) => time >= from.getTime() && time < until.getTime();
        const fights = history.fights.filter((fight) => fight.startedMs < until.getTime() && fight.endedMs >= from.getTime());
        dayHits = fights.flatMap((fight) => (fight.hits ?? []).filter((hit) => onDay(hit.timeMs)));
        data = { fights, outcomes: history.outcomes.filter((item) => onDay(item.timeMs)) };
      }
      const counter = data.outcomes.filter((item) => item.kill).length;
      const hits = day ? dayHits : data.fights.flatMap((fight) => fight.hits ?? []);
      const damage = { outgoing: 0, incoming: 0 };
      let unknownDamage = 0;
      for (const hit of hits) {
        if (hit.damage == null) {
          unknownDamage++;
          continue;
        }
        damage[hit.outgoing ? "outgoing" : "incoming"] += hit.damage;
      }
      const totals = element("div");
      totals.className = "combat-damage-totals";
      const damageRows = [["outgoing", "Outgoing", "↗"], ["incoming", "Incoming", "↙"]].map(([direction, label, arrow]) => {
        const marker = element("span", arrow);
        marker.className = "combat-direction";
        marker.dataset.direction = direction;
        marker.setAttribute("aria-hidden", "true");
        const heading = element("span");
        heading.className = "combat-damage-label";
        heading.append(marker, label);
        const amount = hits.length > unknownDamage ? number.format(damage[direction]) : "—";
        return [heading, amount];
      });
      table(totals, ["Direction", "Total damage"], damageRows);
      detail.replaceChildren(element("h3", entry.name),
        element("p", `${counter} kills · ${data.outcomes.length - counter} deaths · ${data.fights.length} fights`),
        totals);
      if (unknownDamage) {
        detail.append(element("p", `Hits with unknown damage: ${number.format(unknownDamage)}`));
      }
      const lookup = element("div");
      lookup.className = "profile-lookup";
      const label = element("label", "Shugo.GG server ");
      const server = element("input");
      server.type = "text";
      server.value = entry.serverId ?? "";
      server.placeholder = "Server ID or slug";
      label.append(server);
      const link = element("a");
      link.target = "_blank";
      link.rel = "noopener noreferrer";
      function updateLink() {
        const value = server.value.trim();
        link.href = value && /^[a-z0-9-]+$/i.test(value)
          ? `https://shugo.gg/character/global/${encodeURIComponent(value)}/${encodeURIComponent(entry.name)}`
          : "https://shugo.gg/";
        link.textContent = value && /^[a-z0-9-]+$/i.test(value) ? "Open profile on Shugo.GG" : "Search on Shugo.GG";
      }
      server.addEventListener("input", updateLink);
      updateLink();
      lookup.append(label, link);
      if (day) {
        const chronology = element("div");
        chronology.className = "combat-timeline";
        detail.append(element("h4", "Combat timeline · " + day), chronology);
        showTimeline(chronology, dayHits, catalog, (time) => timelineTime.format(time), data.outcomes);
      }
      detail.append(lookup);
      if (!day) {
        const events = element("div");
        detail.append(element("h4", "Kill and death times"), events);
        table(events, ["Time", "Outcome", "Map", "RP"], [...data.outcomes].sort((a, b) => a.timeMs - b.timeMs).map((item) => [
          dateTime.format(item.timeMs), item.kill ? "Kill" : "Death", mapName(item.mapId),
          item.rankPoints == null ? "—" : `+${number.format(item.rankPoints)}`,
        ]), "No kill or death record for this opponent.");
      }
      detail.append(element("h4", "Recorded fights"));
      for (const fight of data.fights) {
        const row = element("details");
        const rank = rankNames.get(fight.rankCode);
        row.append(element("summary", `${dateTime.format(fight.startedMs)} · ${mapName(fight.mapId)}`),
          element("p", `Rank: ${rank ? rank.rank + (rank.verified ? "" : " *") : "Unknown"} · Duration: ${Math.round((fight.endedMs - fight.startedMs) / 1000)} s`),
          skillList("Skills used", fight.skillsUsed, catalog), skillList("Skills received", fight.skillsReceived, catalog),
          element("p", `Critical hits dealt: ${fight.criticalDealt} · Received: ${fight.criticalReceived}`),
          element("p", `Attacks defended against: ${fight.defendedAgainst} · Defended by you: ${fight.defendedByYou}`),
          element("p", defenseSummary(fight.hits)));
        const timeline = element("div");
        timeline.className = "combat-timeline";
        row.append(timeline);
        row.addEventListener("toggle", () => {
          if (row.open && !timeline.hasChildNodes()) {
            showTimeline(timeline, fight.hits ?? [], catalog, (time) =>
              `+${((time - fight.startedMs) / 1000).toFixed(3)} s`);
          }
        });
        detail.append(row);
      }
      if (!data.fights.length) detail.append(element("p", "No decoded direct-hit details for this opponent."));
      detail.scrollIntoView({ block: "nearest" });
    } catch {
      if (request === currentOpponent) detail.replaceChildren(element("p", "Could not load this opponent's history."));
    }
  }

  function drawHeatmap() {
    const w = Math.round(canvas.clientWidth);
    const h = Math.round(canvas.clientHeight);
    if (w === 0 || h === 0) return;
    const ratio = window.devicePixelRatio || 1;
    canvas.width = Math.round(w * ratio);
    canvas.height = Math.round(h * ratio);
    const ctx = canvas.getContext("2d");
    ctx.scale(ratio, ratio);
    ctx.font = "12px Segoe UI, sans-serif";
    ctx.fillStyle = "#8b96a3";
    plotted = [];
    const hasMap = mapImage.naturalWidth === abyssMap.width && mapImage.naturalHeight === abyssMap.height;
    if (!hasMap && !heat.length) {
      ctx.textAlign = "center";
      ctx.fillText("No Lower Abyss kills with recorded positions.", w / 2, h / 2);
      return;
    }
    let project;
    if (hasMap) {
      const scale = Math.min(w / abyssMap.width, h / abyssMap.height);
      const left = (w - abyssMap.width * scale) / 2;
      const top = (h - abyssMap.height * scale) / 2;
      ctx.drawImage(mapImage, left, top, abyssMap.width * scale, abyssMap.height * scale);
      project = (cell) => {
        const x = cell.x / 100 + abyssMap.offsetX;
        const y = cell.y / 100 + abyssMap.offsetY;
        return x >= 0 && x <= abyssMap.width && y >= 0 && y <= abyssMap.height
          ? [left + x * scale, top + y * scale] : null;
      };
    } else {
      project = drawCoordinateGrid(ctx, w, h);
    }
    if (!project || !heat.length) return;
    const maximum = Math.max(...heat.map((cell) => cell.kills));
    for (const cell of heat) {
      const point = project(cell);
      if (!point) continue;
      const [px, py] = point;
      const radius = 13 + 17 * Math.sqrt(cell.kills / maximum);
      const gradient = ctx.createRadialGradient(px, py, 1, px, py, radius);
      gradient.addColorStop(0, "rgba(255, 224, 91, .95)");
      gradient.addColorStop(.45, "rgba(255, 89, 52, .7)");
      gradient.addColorStop(1, "rgba(255, 52, 41, 0)");
      ctx.fillStyle = gradient;
      ctx.fillRect(px - radius, py - radius, radius * 2, radius * 2);
      plotted.push({ cell, px, py });
      if (selected?.x === cell.x && selected?.y === cell.y) {
        ctx.strokeStyle = "#e6ebf0";
        ctx.beginPath(); ctx.arc(px, py, radius / 2, 0, Math.PI * 2); ctx.stroke();
      }
    }
  }

  function drawCoordinateGrid(ctx, w, h) {
    const xValues = heat.map((cell) => cell.x / 100);
    const yValues = heat.map((cell) => cell.y / 100);
    const xMid = (Math.min(...xValues) + Math.max(...xValues)) / 2;
    const yMid = (Math.min(...yValues) + Math.max(...yValues)) / 2;
    const pad = 46;
    const scale = Math.min((w - pad * 2) / Math.max(150, Math.max(...xValues) - Math.min(...xValues) + 50),
      (h - pad * 2) / Math.max(150, Math.max(...yValues) - Math.min(...yValues) + 50));
    if (scale <= 0) return;
    const x = (v) => w / 2 + (v - xMid) * scale;
    const y = (v) => h / 2 + (v - yMid) * scale;
    const step = Math.max(25, Math.ceil(65 / scale / 25) * 25);
    ctx.strokeStyle = "#2a323c";
    for (let v = Math.ceil((xMid - (w / 2 - pad) / scale) / step) * step; x(v) <= w - pad; v += step) {
      ctx.beginPath(); ctx.moveTo(x(v), pad); ctx.lineTo(x(v), h - pad); ctx.stroke();
      ctx.fillText(number.format(v), x(v) - 12, h - pad + 15);
    }
    for (let v = Math.ceil((yMid - (h / 2 - pad) / scale) / step) * step; y(v) <= h - pad; v += step) {
      ctx.beginPath(); ctx.moveTo(pad, y(v)); ctx.lineTo(w - pad, y(v)); ctx.stroke();
      ctx.fillText(number.format(v), 4, y(v) + 4);
    }
    ctx.fillText("X (m)", w - pad, h - 10);
    ctx.fillText("Y (m)", 6, 20);
    return (cell) => [x(cell.x / 100), y(cell.y / 100)];
  }

  canvas.addEventListener("click", (event) => {
    const pos = canvas.getBoundingClientRect();
    const x = event.clientX - pos.left, y = event.clientY - pos.top;
    const near = plotted.map((point) => ({ ...point, distance: Math.hypot(point.px - x, point.py - y) }))
      .sort((a, b) => a.distance - b.distance)[0];
    selected = near?.distance <= 24 ? near.cell : null;
    selection.textContent = selected ? `${selected.kills} kills · X ${(selected.x / 100).toFixed(1)} m · Y ${(selected.y / 100).toFixed(1)} m` +
      (selected.approximate ? ` · ${selected.approximate} approximate` : "") : "";
    copy.hidden = !selected;
    drawHeatmap();
  });
  copy.addEventListener("click", async () => {
    if (!selected) return;
    try {
      await navigator.clipboard.writeText(`${(selected.x / 100).toFixed(1)}, ${(selected.y / 100).toFixed(1)}`);
    } catch {
      selection.textContent += " · Could not copy coordinates.";
    }
  });
  const rankNames = new Map();
  json("/api/ranks").then((ranks) => {
    ranks.forEach((rank, i) => rankNames.set(i + 1, rank));
    table(byId("rank-legend"), ["Badge", "Rank", "Code-to-rank mapping"],
      ranks.map((rank) => [rank.symbol, rank.rank, rank.verified ? "Confirmed in-game" : "Not yet cross-checked"]), "");
  }).catch(() => { byId("rank-legend").textContent = "Rank list unavailable."; });
  dayPicker.value = dateKey(new Date());
  dayPicker.addEventListener("change", () => selectDay(dayPicker.value));
  for (const [id, offset] of [["combat-day-previous", -1], ["combat-day-next", 1]]) {
    byId(id).addEventListener("click", () => {
      const date = new Date((dayPicker.value || displayedDate || dateKey(new Date())) + "T00:00:00");
      date.setDate(date.getDate() + offset);
      selectDay(dateKey(date));
    });
  }
  for (const id of ["combat-opponents-toggle", "combat-healing-toggle", "combat-hours-toggle", "combat-opponent-stats-toggle"]) {
    const toggle = byId(id);
    const panel = byId(toggle.getAttribute("aria-controls"));
    toggle.addEventListener("click", () => {
      panel.hidden = !panel.hidden;
      toggle.setAttribute("aria-expanded", String(!panel.hidden));
      if (panel === opponentStatsPanel && !panel.hidden) refreshOpponentStats();
    });
  }
  playerFilter.addEventListener("input", renderOpponents);
  serverFilter.addEventListener("change", renderOpponents);
  window.addEventListener("resize", drawHeatmap);
  mapImage.addEventListener("load", drawHeatmap);
  mapImage.addEventListener("error", () => {
    byId("heatmap-attribution").textContent = "Map image unavailable. Kill positions are shown on the coordinate grid.";
    drawHeatmap();
  });
  mapImage.referrerPolicy = "no-referrer";
  const spawnGridPage = byId("spawn-grid-page");
  const spawnGridTable = byId("spawn-grid-cells");
  const spawnGridStatus = byId("spawn-grid-status");
  const spawnCells = Array.from({ length: 6 }, () => {
    const line = spawnGridTable.insertRow();
    return Array.from({ length: 6 }, () => line.insertCell());
  });
  function drawSpawnGrid(grid, status) {
    spawnGridStatus.textContent = status;
    for (const [row, cells] of spawnCells.entries()) {
      for (const [column, cell] of cells.entries()) {
        const marked = grid?.markedRow === row && grid?.markedColumn === column;
        cell.classList.toggle("spawn-marked", marked);
        cell.textContent = grid ? marked ? "◆" : "●" : "";
        cell.title = marked ? `Distinct spawn at X ${grid.x}, Y ${grid.y}` : "";
        cell.setAttribute("aria-label", cell.title || (grid ? "Spawn" : "Waiting for data"));
      }
    }
  }
  let spawnGridLoading = false;
  async function refreshSpawnGrid() {
    if (spawnGridLoading) return;
    spawnGridLoading = true;
    try {
      const { grid } = await json("/api/spawn-grid");
      drawSpawnGrid(grid, grid
        ? `Distinct spawn at X ${grid.x}, Y ${grid.y}`
        : "Waiting for a complete spawn grid.");
    } catch {
      drawSpawnGrid(null, "Spawn grid unavailable. Retrying…");
    } finally {
      spawnGridLoading = false;
    }
  }
  const pages = { journal: journalPage, heatmap: heatmapPage, "spawn-grid": spawnGridPage };
  function selectPage() {
    const requestedPage = location.hash.slice(1);
    const page = Object.hasOwn(pages, requestedPage) ? requestedPage : "journal";
    for (const [name, panel] of Object.entries(pages)) {
      const link = byId(name + "-nav");
      panel.hidden = name !== page;
      if (panel.hidden) link.removeAttribute("aria-current");
      else link.setAttribute("aria-current", "page");
    }
    if (page === "journal") {
      refresh();
      refreshHistory();
    } else if (page === "heatmap") {
      if (!mapImage.src) mapImage.src = "https://aion2data.com/game/maps/chaotic-lower-reshanta.webp";
      drawHeatmap();
      refreshHeatmap();
    } else {
      refreshSpawnGrid();
    }
  }
  window.addEventListener("hashchange", selectPage);
  selectPage();
  setInterval(() => {
    if (!document.hidden && !spawnGridPage.hidden) refreshSpawnGrid();
  }, 1000);
  setInterval(() => {
    if (document.hidden) return;
    if (!journalPage.hidden) {
      refresh();
      refreshHistory();
    }
    if (!heatmapPage.hidden) refreshHeatmap();
  }, 15000);
})();
