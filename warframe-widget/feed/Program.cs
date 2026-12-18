using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace WarframeFeed
{
    /// <summary>
    /// WarframeFeed.exe            runs in the background: fetches the void fissures (from the game's world state) and the
    ///                             open-world cycles (from api.warframestat.us) every 3 minutes (sooner when one ends) and
    ///                             pushes them to PhoneBox
    /// WarframeFeed.exe once       fetches once and prints what it would push
    /// WarframeFeed.exe stop       ends the background program
    /// Options: --port &lt;n&gt; (PhoneBox's local port, default 8765), --key &lt;name&gt; (push key, default warframe),
    ///          --platform &lt;pc|ps4|xb1|swi&gt; (default pc; since cross-save pc is the shared world state).
    /// </summary>
    internal static class Program
    {
        private const string MutexName = "Local\\PhoneBoxWarframeFeed";
        private const string StopName = "Local\\PhoneBoxWarframeFeedStop";
        private const string WakeName = "Local\\PhoneBoxWarframeFeedWake";

        // The choices of the alert form on the phone. A rule is stored as their positions, so these lists only ever grow:
        // new entries go at the end.
        private static readonly string[] Relics = { "Any relic", "Lith", "Meso", "Neo", "Axi", "Requiem" };
        private static readonly string[] Missions = { "Any mission", "Capture", "Extermination", "Survival", "Defense", "Mobile Defense",
            "Interception", "Excavation", "Disruption", "Rescue", "Sabotage", "Spy", "Hijack", "Hive", "Defection", "Infested Salvage",
            "Void Cascade", "Void Flood", "Void Armageddon", "Alchemy", "Mirror Defense", "Assault", "Skirmish", "Volatile", "Orphix" };
        private static readonly string[] Locations = { "Any location", "Mercury", "Venus", "Earth", "Lua", "Mars", "Phobos", "Deimos",
            "Ceres", "Jupiter", "Europa", "Saturn", "Uranus", "Neptune", "Pluto", "Sedna", "Eris", "Void", "Kuva Fortress", "Zariman",
            "Tau", "Veil", "Höllvania" };
        private static readonly string[] Modes = { "Any mode", "Normal", "Steel Path", "Normal + Steel Path", "Void Storm", "Omnia only" };
        private const int MaxRules = 20;
        private static string _rulesFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rules.json");
        private static readonly string[] CycleEndpoints = { "cetusCycle", "earthCycle", "vallisCycle", "cambionCycle", "zarimanCycle", "duviriCycle" };
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static int _port = 8765;
        private static string _key = "warframe";
        private static string _platform = "pc";
        private static string _watchFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "watch.txt");
        private static readonly string NamesFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "names.txt");
        private const string NamesTemplate =
@"# Node names the feed doesn't know yet (new regions such as Tau), as the game shows them. One per line:
#   <node> = <name> (<planet>)
# A node the feed has no name for shows in the fissure widget by its number, such as ""Node 157 · Tau"". Write it
# with its region: TauNode157 for the Tau system, SolNode157 for the Origin system. A line here wins over the
# downloaded name; the feed reads the file at every fetch, so no restart is needed.
#
# TauNode999 = Name (Perita)
";

        private const string WatchTemplate =
@"# Fissure reminders: one search per line. When a fissure turns up that fits every word of a line,
# PhoneBox shows a notification (once per fissure) and the fissure widget marks it with a bell.
# Words: a relic tier (lith, meso, neo, axi, requiem), omnia, a mission (capture, survival, void cascade...),
# a node, a planet, a faction (grineer, corpus, infested, orokin...), and steel / storm / normal.
# A line that starts with ""arbitration"" (or ""arbi"") is about arbitrations instead: you are told as soon as the
# next one fits (mission, node, planet or faction).
# Lines starting with # are ignored. Changes count from the next fetch (within 3 minutes).
#
# Void Cascade
# Axi Capture
# Steel Path Omnia
# arbitration defense
# arbi survival grineer
";

        private static int Main(string[] args)
        {
            string command = null, commandArg = null;
            for (var i = 0; i < args.Length; i++)
            {
                if (command != null && commandArg == null && !args[i].StartsWith("--")) { commandArg = args[i]; continue; }
                if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var p) && p > 0 && p < 65536) _port = p;
                else if (args[i] == "--key" && i + 1 < args.Length) _key = args[++i];
                else if (args[i] == "--platform" && i + 1 < args.Length) _platform = args[++i].ToLowerInvariant();
                else if (args[i] == "--watch" && i + 1 < args.Length) _watchFile = Path.GetFullPath(args[++i]);
                else command = args[i];
            }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // TLS 1.2 and 1.3
            switch (command)
            {
                case null: return Serve();
                case "stop":
                    try { using (var e = EventWaitHandle.OpenExisting(StopName)) e.Set(); } catch { }
                    return 0;
                case "rule":
                    return long.TryParse(commandArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && ChangeRules(code) ? 0 : 1;
                case "once":
                    var json = Fetch(out _, out var found);
                    foreach (var m in found) Console.WriteLine("watch match: " + m.Title + " | " + m.Text);
                    Console.WriteLine(json ?? "fetch failed: " + _lastError);
                    return json == null ? 1 : 0;
                default:
                    Console.WriteLine("unknown command: " + command);
                    return 2;
            }
        }

        private static int Serve()
        {
            using (new Mutex(true, MutexName, out var first))
            {
                if (!first) return 0;
                using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopName))
                using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName))
                {
                    if (!File.Exists(_watchFile)) try { File.WriteAllText(_watchFile, WatchTemplate); } catch { }
                    if (!File.Exists(NamesFile)) try { File.WriteAllText(NamesFile, NamesTemplate); } catch { }
                    PushRules(LoadRules());
                    var failures = 0;
                    var notified = new HashSet<string>();
                    while (true)
                    {
                        var json = Fetch(out var nextChange, out var matches);
                        TimeSpan wait;
                        if (json != null && Push(json))
                        {
                            failures = 0;
                            // one notification per fissure; a fissure that ended leaves the list
                            notified.IntersectWith(matches.Select(m => m.Id));
                            var fresh = matches.Where(m => !notified.Contains(m.Id)).ToList();
                            // switched off on the phone: the matches still get their bell, but no notification
                            var alertRules = LoadRules();
                            if (!alertRules.Enabled) { }
                            else if (fresh.Count > 3)
                                Notify(fresh.Count + " watched fissures", string.Join(" · ", fresh.Select(m => m.Title)), alertRules.Sound);
                            else foreach (var m in fresh) Notify(m.Title, m.Text, alertRules.Sound);
                            foreach (var m in fresh) notified.Add(m.Id);
                            wait = TimeSpan.FromMinutes(3);
                            // a fissure or cycle that ends sooner: fetch again shortly after, for its successor
                            if (nextChange is DateTime next)
                            {
                                var until = next - DateTime.UtcNow + TimeSpan.FromSeconds(20);
                                if (until < wait) wait = until < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : until;
                            }
                        }
                        else wait = TimeSpan.FromSeconds(Math.Min(180, 30 * ++failures));
                        // a rule changed on the phone wakes the feed: fetch now, so a fissure that fits it is told at once
                        if (WaitHandle.WaitAny(new WaitHandle[] { stop, wake }, wait) == 0) break;
                    }
                    Push(null);
                    return 0;
                }
            }
        }

        // ------------------------------------------------------------------ fetching

        private static string _lastError;

        /// <summary>What the widgets get: the fissures and cycles in a compact form, times in Unix milliseconds.</summary>
        private sealed class Match { public string Id, Title, Text; }

        /// <summary>The searches in watch.txt, each as its lowercase words; none when the file is missing.</summary>
        private static List<string[]> Watches()
        {
            try
            {
                return File.ReadAllLines(_watchFile)
                    .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#"))
                    .Select(l => l.ToLowerInvariant().Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries))
                    .Where(w => w.Length > 0).ToList();
            }
            catch { return new List<string[]>(); }
        }

        // ------------------------------------------------------------------ alert rules (set on the phone)

        private sealed class Rules { public bool Enabled = true, Sound = true; public List<int[]> List = new List<int[]>(); }

        private static Rules LoadRules()
        {
            var rules = new Rules();
            try
            {
                if (!(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(_rulesFile)) is Dictionary<string, object> d)) return rules;
                rules.Enabled = !(Get(d, "enabled") is bool on) || on;
                rules.Sound = !(Get(d, "sound") is bool loud) || loud;
                foreach (var r in (Get(d, "rules") as object[]) ?? new object[0])
                    if (r is object[] a && a.Length == 4) rules.List.Add(a.Select(x => Convert.ToInt32(x, CultureInfo.InvariantCulture)).ToArray());
            }
            catch { }
            return rules;
        }

        private static void SaveRules(Rules rules) => File.WriteAllText(_rulesFile, new JavaScriptSerializer().Serialize(
            new Dictionary<string, object> { ["enabled"] = rules.Enabled, ["sound"] = rules.Sound, ["rules"] = rules.List }));

        /// <summary>
        /// A change from the phone, as one number (a Custom HTML widget can send nothing else):
        /// 1RRMMLLOO adds a rule (relic, mission, location, mode: positions in the lists above), 2000000NN removes rule NN,
        /// 30000000X turns the notifications off (0) or on (1), 40000000X their chime off (0) or on (1).
        /// </summary>
        private static bool ChangeRules(long code)
        {
            var op = code / 100000000; var arg = code % 100000000;
            var rules = LoadRules();
            switch (op)
            {
                case 1:
                    var rule = new[] { (int)(arg / 1000000), (int)(arg / 10000 % 100), (int)(arg / 100 % 100), (int)(arg % 100) };
                    if (rule[0] >= Relics.Length || rule[1] >= Missions.Length || rule[2] >= Locations.Length || rule[3] >= Modes.Length) return false;
                    if (rule.All(x => x == 0)) return false;   // "any" four times would fit every fissure

                    if (rules.List.Count >= MaxRules || rules.List.Any(r => r.SequenceEqual(rule))) break;
                    rules.List.Add(rule);
                    break;
                case 2:
                    if (arg >= rules.List.Count) return false;
                    rules.List.RemoveAt((int)arg);
                    break;
                case 3:
                    rules.Enabled = arg != 0;
                    break;
                case 4:
                    rules.Sound = arg != 0;
                    break;
                default:
                    return false;
            }
            SaveRules(rules);
            PushRules(rules);
            if (op == 4) return true;   // the chime changes no match: no need to fetch again
            try { using (var e = EventWaitHandle.OpenExisting(WakeName)) e.Set(); } catch { }   // the running feed matches again now
            return true;
        }

        /// <summary>The rules and the lists to pick from, for the alert widget (push key "&lt;key&gt;-alerts").</summary>
        private static void PushRules(Rules rules) => Push(new JavaScriptSerializer().Serialize(new Dictionary<string, object>
        {
            ["enabled"] = rules.Enabled,
            ["sound"] = rules.Sound,
            ["rules"] = rules.List,
            ["lists"] = new Dictionary<string, object> { ["relics"] = Relics, ["missions"] = Missions, ["locations"] = Locations, ["modes"] = Modes },
            ["max"] = MaxRules,
        }), _key + "-alerts", ttl: false);

        /// <summary>The Tau system's own modes, as the mission of the list they play like.</summary>
        private static readonly Dictionary<string, string> MissionLike = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Harvest"] = "Defense", ["Sandstorm Survival"] = "Survival", ["Engineer Defense"] = "Mobile Defense",
        };

        private static bool RuleFits(int[] r, int tierNum, string mission, string planet, string region, bool sp, bool storm)
        {
            var omnia = tierNum == 6;
            // an Omnia fissure takes any relic but Requiem
            if (r[0] != 0 && !(tierNum == r[0] || (omnia && r[0] >= 1 && r[0] <= 4))) return false;
            if (r[1] != 0 && !string.Equals(Missions[r[1]], mission, StringComparison.OrdinalIgnoreCase)
                && !(mission != null && MissionLike.TryGetValue(mission, out var like) && string.Equals(Missions[r[1]], like, StringComparison.OrdinalIgnoreCase))) return false;
            // "Tau" takes every node of the Tau system, whose planets are Fornax, Perita...
            if (r[2] != 0 && !string.Equals(Locations[r[2]], planet, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Locations[r[2]], region, StringComparison.OrdinalIgnoreCase)) return false;
            switch (r[3])
            {
                case 1: return !sp && !storm;
                case 2: return sp;
                case 3: return !storm;
                case 4: return storm;
                case 5: return omnia;
                default: return true;
            }
        }

        private static bool IsArbitration(string[] words) => words[0] == "arbitration" || words[0] == "arbi";

        private static string Fetch(out DateTime? nextChange, out List<Match> matches)
        {
            nextChange = null;
            matches = new List<Match>();
            var watches = Watches();
            var rules = LoadRules();
            try
            {
                var now = DateTime.UtcNow;
                var fissures = new List<object>();
                var source = FissureSource(now).OfType<Dictionary<string, object>>().Where(d => Time(d, "expiry") > now).ToList();
                // a node with a Steel Path fissure shows only that one in the game, not a normal fissure on the same node
                var steelPathNodes = new HashSet<string>(source.Where(d => Get(d, "isHard") is bool h && h).Select(d => Str(d, "node") ?? ""));
                // a fissure that starts soon: fetch again then, so it shows on time
                if (_nextStart is DateTime starts) nextChange = Earlier(nextChange, starts);
                foreach (var d in source)
                {
                    var expiry = Time(d, "expiry");
                    if (!(Get(d, "isHard") is bool hard && hard) && !(Get(d, "isStorm") is bool st && st)
                        && steelPathNodes.Contains(Str(d, "node") ?? "")) continue;
                    Place(Str(d, "node"), out var node, out var planet);
                    var enemy = Str(d, "enemy");
                    if (enemy != null && Regex.IsMatch(enemy, @"Node\d")) enemy = null; // the API has no name for it yet
                    var sp = d.TryGetValue("isHard", out var hv) && hv is bool hb && hb;
                    var storm = d.TryGetValue("isStorm", out var sv) && sv is bool sb && sb;
                    var tier = Str(d, "tier"); var mission = Str(d, "missionType");
                    // everything a search word may hit
                    var words = string.Join(" ", tier, mission, node, planet, Str(d, "system"), enemy,
                        sp ? "steel path sp" : "", storm ? "storm railjack" : "", !sp && !storm ? "normal" : "").ToLowerInvariant();
                    var tierNum = d.TryGetValue("tierNum", out var tnv) ? Convert.ToInt32(tnv, CultureInfo.InvariantCulture) : 0;
                    var watched = watches.Any(w => !IsArbitration(w) && w.All(words.Contains))
                        || rules.List.Any(r => RuleFits(r, tierNum, mission, planet, Str(d, "system"), sp, storm));
                    // Fornax's nodes have no names in the game, only their mode ("Survival (Fornax)"): shown as
                    // "Fornax · Survival" rather than "Survival · Fornax"
                    if (planet != null && string.Equals(node, mission, StringComparison.OrdinalIgnoreCase)) { node = planet; planet = mission; }
                    if (watched)
                        matches.Add(new Match
                        {
                            Id = Str(d, "id") ?? (tier + mission + node + expiry),
                            Title = (sp ? "Steel Path " : storm ? "Void Storm " : "") + tier + " " + mission,
                            Text = string.Join(" · ", new[] { node, planet }.Where(s => !string.IsNullOrEmpty(s))) + (enemy != null ? " — " + enemy : "")
                                + ", " + Left(expiry.Value - now) + " left",
                        });
                    fissures.Add(new Dictionary<string, object>
                    {
                        ["watched"] = watched,
                        ["tier"] = tier,
                        ["tierNum"] = d.TryGetValue("tierNum", out var tn) ? tn : null,
                        ["mission"] = mission,
                        ["node"] = node,
                        ["planet"] = planet,
                        ["enemy"] = enemy,
                        ["sp"] = sp,
                        ["storm"] = storm,
                        ["x"] = Ms(expiry.Value),
                    });
                    nextChange = Earlier(nextChange, expiry.Value);
                }

                var cycles = new Dictionary<string, object>();
                Dictionary<string, object> duviri = null;
                foreach (var endpoint in CycleEndpoints)
                {
                    if (!(TryGet(endpoint) is Dictionary<string, object> c)) continue;
                    if (endpoint == "duviriCycle") duviri = c;
                    var expiry = Time(c, "expiry");
                    cycles[endpoint.Replace("Cycle", "")] = new Dictionary<string, object>
                    {
                        ["state"] = Str(c, "state"),
                        ["x"] = expiry == null ? (object)null : Ms(expiry.Value),
                    };
                    // a cycle the API still reports after its end: ask again soon (the caller waits at least 30 s)
                    if (expiry != null) nextChange = Earlier(nextChange, expiry > now ? expiry.Value : now);
                }

                var overview = Overview(now, duviri);

                // "arbitration defense" in watch.txt: told when the next arbitration (or the running one) fits
                if (Get(overview, "arbitration") is Dictionary<string, object> arbitration)
                {
                    // the next arbitration starts: fetch then, so the widget switches on time
                    if (Get(arbitration, "next") is Dictionary<string, object> upcoming && Get(upcoming, "start") != null)
                        nextChange = Earlier(nextChange, Epoch.AddMilliseconds(Convert.ToDouble(Get(upcoming, "start"), CultureInfo.InvariantCulture)));
                    foreach (var slot in new[] { "current", "next" })
                    {
                        if (!(Get(arbitration, slot) is Dictionary<string, object> a)) continue;
                        var text = string.Join(" ", Str(a, "node"), Str(a, "mission"), Str(a, "faction")).ToLowerInvariant();
                        if (!watches.Any(w => IsArbitration(w) && w.Skip(1).All(text.Contains))) continue;
                        var start = Epoch.AddMilliseconds(Convert.ToDouble(Get(a, "start"), CultureInfo.InvariantCulture));
                        a["watched"] = true;
                        matches.Add(new Match
                        {
                            Id = "arbitration-" + Get(a, "start"),
                            Title = "Arbitration: " + Str(a, "mission"),
                            Text = Str(a, "node") + " — " + Str(a, "faction") + (start > now ? ", starts in " + Left(start - now) : ", running now"),
                        });
                    }
                }

                return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                {
                    ["at"] = Ms(now),
                    ["fissures"] = fissures,
                    ["cycles"] = cycles,
                    ["overview"] = overview,
                });
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Baro Ki'Teer, Varzia, the sortie, the archon hunt, the Circuit, Teshin's reward, events, alerts and open
        /// invasions. Each part on its own: one the API can't answer is left out, the others still come.
        /// </summary>
        private static Dictionary<string, object> Overview(DateTime now, Dictionary<string, object> duviri)
        {
            var o = new Dictionary<string, object>();

            if (TryGet("voidTrader") is Dictionary<string, object> baro)
            {
                var arrive = Time(baro, "activation"); var leave = Time(baro, "expiry");
                var here = arrive <= now && leave > now;
                o["baro"] = new Dictionary<string, object>
                {
                    ["here"] = here, ["location"] = Str(baro, "location"),
                    ["arrive"] = arrive == null ? (object)null : Ms(arrive.Value), ["leave"] = leave == null ? (object)null : Ms(leave.Value),
                    ["items"] = !here ? new List<object>() : List(baro, "inventory").Take(40).Select(i => (object)new Dictionary<string, object>
                    {
                        ["item"] = Str(i, "item"), ["ducats"] = Get(i, "ducats"), ["credits"] = Get(i, "credits"),
                    }).ToList(),
                };
            }
            if (Arbitration(now) is Dictionary<string, object> arbi) o["arbitration"] = arbi;

            if (TryGet("vaultTrader") is Dictionary<string, object> varzia && Time(varzia, "expiry") is DateTime vx)
            {
                // the Prime Warframes, and the weapons and sentinels with them; packs, cosmetics and relics are left out
                var frames = new List<string>(); var gear = new List<string>();
                foreach (var i in List(varzia, "inventory"))
                {
                    var path = Str(i, "uniqueName") ?? ""; var name = Str(i, "item") ?? "";
                    if (path.Contains("/SentinelPowersuits/")) gear.Add(GameName(name.Replace(" Sentinel Power Suit", "")));
                    else if (path.Contains("/Powersuits/")) frames.Add(GameName(name));
                    else if (path.Contains("/Weapons/")) gear.Add(GameName(Regex.Replace(name, @"\s+(Sidearm\s+)?Weapon$", "")));
                }
                o["varzia"] = new Dictionary<string, object> { ["x"] = Ms(vx), ["frames"] = frames.Distinct().ToList(), ["gear"] = gear.Distinct().ToList() };
            }

            if (TryGet("sortie") is Dictionary<string, object> sortie && Time(sortie, "expiry") is DateTime sx)
                o["sortie"] = new Dictionary<string, object>
                {
                    ["boss"] = Str(sortie, "boss"), ["faction"] = Str(sortie, "faction"), ["x"] = Ms(sx),
                    ["missions"] = List(sortie, "variants").Select(v => (object)new Dictionary<string, object>
                    {
                        ["mission"] = Str(v, "missionType"), ["node"] = Str(v, "node"), ["modifier"] = Str(v, "modifier"),
                    }).ToList(),
                };

            if (TryGet("archonHunt") is Dictionary<string, object> archon && Time(archon, "expiry") is DateTime ax)
                o["archon"] = new Dictionary<string, object>
                {
                    ["boss"] = Str(archon, "boss"), ["x"] = Ms(ax),
                    ["missions"] = List(archon, "missions").Select(m => (object)new Dictionary<string, object>
                    {
                        ["mission"] = Str(m, "type"), ["node"] = Str(m, "node"),
                    }).ToList(),
                };

            if (duviri != null)
            {
                var circuit = new Dictionary<string, object>();
                foreach (var group in List(duviri, "choices"))
                    if (Str(group, "category") is string category && Get(group, "choices") is object[] names)
                        circuit[category] = names.OfType<string>().ToList();
                if (circuit.Count > 0) o["circuit"] = circuit;
            }

            if (TryGet("steelPath") is Dictionary<string, object> steel && Get(steel, "currentReward") is Dictionary<string, object> reward)
                o["teshin"] = new Dictionary<string, object>
                {
                    ["reward"] = Str(reward, "name"), ["x"] = Time(steel, "expiry") is DateTime tx ? (object)Ms(tx) : null,
                };

            if (TryGet("events") is object[] events)
                o["events"] = events.OfType<Dictionary<string, object>>().Where(e => !(Time(e, "expiry") <= now)).Select(e => (object)new Dictionary<string, object>
                {
                    ["name"] = Str(e, "description"), ["where"] = Str(e, "node"), ["x"] = Time(e, "expiry") is DateTime ex ? (object)Ms(ex) : null,
                    ["score"] = Get(e, "currentScore"), ["max"] = Get(e, "maximumScore"),
                    ["rewards"] = List(e, "rewards").Select(Reward).Where(r => r != "").ToList(),
                }).ToList();

            if (TryGet("alerts") is object[] alerts)
                o["alerts"] = alerts.OfType<Dictionary<string, object>>().Where(a => Time(a, "expiry") > now).Select(a =>
                {
                    var m = Get(a, "mission") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    return (object)new Dictionary<string, object>
                    {
                        ["mission"] = Str(m, "type"), ["node"] = Str(m, "node"), ["faction"] = Str(m, "faction"),
                        ["reward"] = Reward(Get(m, "reward") as Dictionary<string, object>), ["x"] = Ms(Time(a, "expiry").Value),
                    };
                }).ToList();

            if (TryGet("invasions") is object[] invasions)
                o["invasions"] = invasions.OfType<Dictionary<string, object>>().Where(i => !(Get(i, "completed") is bool done && done)).Select(i =>
                {
                    var att = Get(i, "attacker") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    var def = Get(i, "defender") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    return (object)new Dictionary<string, object>
                    {
                        ["node"] = Str(i, "node"), ["desc"] = Str(i, "desc"), ["pct"] = Get(i, "completion"),
                        ["attacker"] = Str(att, "faction"), ["attackerReward"] = Reward(Get(att, "reward") as Dictionary<string, object>),
                        ["defender"] = Str(def, "faction"), ["defenderReward"] = Reward(Get(def, "reward") as Dictionary<string, object>),
                    };
                }).ToList();

            return o;
        }

        // ------------------------------------------------------------------ fissures

        // The fissures come from the game's own world state (api.warframe.com, the file the game itself reads): the
        // community API can lag behind it by an hour and more, and then shows fissures that ended long ago, which the feed
        // drops. Node ids, mission types and relic tiers there are internal names; WFCD's lists turn them into the names
        // the game shows. Only for pc (since cross-save the shared world state); other platforms, or when the world state
        // doesn't answer, read api.warframestat.us as before.
        private const string WorldStateUrl = "https://api.warframe.com/cdn/worldState.php";
        private const string WfcdData = "https://raw.githubusercontent.com/WFCD/warframe-worldstate-data/master/data/";
        private static Dictionary<string, object> _nodes, _missionTypes, _modifiers;
        private static DateTime _listsAt = DateTime.MinValue;
        private static DateTime? _nextStart;   // the next fissure the world state lists ahead of its start

        /// <summary>WFCD's node, mission type and relic tier lists, fetched once a day; false while they are missing.</summary>
        private static bool Lists(DateTime now)
        {
            if (_nodes != null && _missionTypes != null && _modifiers != null && now - _listsAt < TimeSpan.FromHours(24)) return true;
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                var nodes = json.DeserializeObject(Download(WfcdData + "solNodes.json")) as Dictionary<string, object>;
                var types = json.DeserializeObject(Download(WfcdData + "missionTypes.json")) as Dictionary<string, object>;
                var tiers = json.DeserializeObject(Download(WfcdData + "fissureModifiers.json")) as Dictionary<string, object>;
                if (nodes != null && types != null && tiers != null) { _nodes = nodes; _missionTypes = types; _modifiers = tiers; _listsAt = now; }
            }
            catch (Exception ex) { _lastError = "WFCD lists: " + ex.Message; }
            return _nodes != null && _missionTypes != null && _modifiers != null;   // yesterday's lists still do
        }

        /// <summary>The running fissures, in the shape api.warframestat.us gives them.</summary>
        private static IEnumerable<object> FissureSource(DateTime now)
        {
            _nextStart = null;
            if (_platform == "pc")
            {
                try
                {
                    var fromGame = GameFissures(now);
                    if (fromGame != null) return fromGame;
                }
                catch (Exception ex) { _lastError = "world state: " + ex.Message; }
            }
            return (Get("fissures") as object[]) ?? new object[0];
        }

        /// <summary>The fissures and void storms of the game's world state; null when it is missing, stale or can't be read.</summary>
        private static List<object> GameFissures(DateTime now)
        {
            if (!Lists(now)) return null;
            var state = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 }.DeserializeObject(Download(WorldStateUrl)) as Dictionary<string, object>;
            if (state == null) return null;
            // a world state older than half an hour is not the live one
            var time = Get(state, "Time");
            if (time == null || now - Epoch.AddSeconds(Convert.ToDouble(time, CultureInfo.InvariantCulture)) > TimeSpan.FromMinutes(30)) return null;
            var names = OwnNames();
            var missions = List(state, "ActiveMissions").Select(m => new { m, storm = false })
                .Concat(List(state, "VoidStorms").Select(m => new { m, storm = true })).ToList();
            if (missions.Count == 0) return null;
            var list = new List<object>();
            foreach (var x in missions)
            {
                var m = x.m;
                var expiry = GameTime(Get(m, "Expiry"));
                if (expiry == null) continue;
                // a fissure the world state already lists but that starts later isn't in the game yet
                if (GameTime(Get(m, "Activation")) is DateTime start && start > now) { _nextStart = Earlier(_nextStart, start); continue; }
                var nodeId = Str(m, "Node");
                var node = Get(_nodes, nodeId ?? "") as Dictionary<string, object>;
                var tier = Get(_modifiers, Str(m, x.storm ? "ActiveMissionTier" : "Modifier") ?? "") as Dictionary<string, object>;
                if (tier == null) continue;   // not a relic mission
                var type = Str(m, "MissionType");
                // void storms carry no mission type: the node has one. So do the Tau system's nodes, whose own modes the
                // game runs under an older type (Coral's Harvest comes as MT_DEFENSE); elsewhere the node's type is
                // wordier than the game's mission name ("Dark Sector Survival").
                var mission = (nodeId ?? "").StartsWith("TauNode") ? Str(node, "type") : null;
                mission = mission ?? Str(Get(_missionTypes, type ?? "") as Dictionary<string, object>, "value") ?? Str(node, "type");
                list.Add(new Dictionary<string, object>
                {
                    ["id"] = Str(Get(m, "_id") as Dictionary<string, object>, "$oid"),
                    ["expiry"] = expiry.Value.ToString("o", CultureInfo.InvariantCulture),
                    ["node"] = NodeName(nodeId, node, names),
                    ["missionType"] = mission,
                    ["enemy"] = Str(node, "enemy"),
                    ["tier"] = Str(tier, "value"),
                    ["tierNum"] = Get(tier, "num"),
                    ["isHard"] = Get(m, "Hard") is bool hard && hard,
                    ["isStorm"] = x.storm,
                    ["system"] = (nodeId ?? "").StartsWith("TauNode") ? "Tau" : null,
                });
            }
            return list;
        }

        /// <summary>The names in names.txt, by node id; none when the file is missing.</summary>
        private static Dictionary<string, string> OwnNames()
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var line in File.ReadAllLines(NamesFile))
                {
                    var l = line.Trim();
                    var eq = l.IndexOf('=');
                    if (l.StartsWith("#") || eq <= 0) continue;
                    var id = l.Substring(0, eq).Trim(); var name = l.Substring(eq + 1).Trim();
                    if (id.Length > 0 && name.Length > 0) names[id] = name;
                }
            }
            catch { }
            return names;
        }

        /// <summary>
        /// "Carpo (Jupiter)": the own name from names.txt first, then WFCD's. A node WFCD doesn't know yet keeps its id
        /// ("TauNode157", shown as "Node 157 · Tau"), so it can be named in names.txt. (Fornax's nodes have no names in the
        /// game either: WFCD's "Survival (Fornax)" is right.)
        /// </summary>
        private static string NodeName(string id, Dictionary<string, object> node, Dictionary<string, string> names) =>
            id != null && names.TryGetValue(id, out var own) ? own : Str(node, "value") ?? id;

        /// <summary>{"$date":{"$numberLong":"1797570406795"}} → its UTC time.</summary>
        private static DateTime? GameTime(object value) =>
            Get(Get(value as Dictionary<string, object>, "$date") as Dictionary<string, object>, "$numberLong") is string ms
                && long.TryParse(ms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? Epoch.AddMilliseconds(n) : (DateTime?)null;

        // ------------------------------------------------------------------ arbitrations

        // api.warframestat.us has no working arbitration. browse.wf publishes the hourly schedule (computed from the game's
        // own data, years ahead) and WFCD's node list turns its node ids into names, mission types and factions. Both are
        // fetched once a day.
        private static List<KeyValuePair<long, string>> _arbys;
        private static DateTime _arbysAt = DateTime.MinValue;

        private static Dictionary<string, object> Arbitration(DateTime now)
        {
            try
            {
                if (_arbys == null || now - _arbysAt > TimeSpan.FromHours(24))
                {
                    var schedule = new List<KeyValuePair<long, string>>();
                    foreach (var line in Download("https://browse.wf/arbys.txt").Split('\n'))
                    {
                        var parts = line.Split(',');
                        if (parts.Length == 2 && long.TryParse(parts[0], out var ts)) schedule.Add(new KeyValuePair<long, string>(ts, parts[1].Trim()));
                    }
                    if (schedule.Count > 0) { _arbys = schedule; _arbysAt = now; }
                }
                if (_arbys == null || !Lists(now)) return null;
                var unix = (long)(now - Epoch).TotalSeconds;
                var i = _arbys.FindLastIndex(a => a.Key <= unix);
                if (i < 0 || i + 1 >= _arbys.Count) return null;
                Dictionary<string, object> Arbi(KeyValuePair<long, string> a, long end)
                {
                    var n = Get(_nodes, a.Value) as Dictionary<string, object>;
                    return new Dictionary<string, object>
                    {
                        ["node"] = Str(n, "value") ?? a.Value, ["mission"] = Str(n, "type"), ["faction"] = Str(n, "enemy"),
                        ["start"] = a.Key * 1000, ["end"] = end * 1000,
                    };
                }
                var next = _arbys[i + 1];
                return new Dictionary<string, object>
                {
                    ["current"] = Arbi(_arbys[i], next.Key),
                    ["next"] = Arbi(next, i + 2 < _arbys.Count ? _arbys[i + 2].Key : next.Key + 3600),
                };
            }
            catch (Exception ex) { _lastError = "arbitration: " + ex.Message; return null; }
        }

        private static string Download(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "PhoneBox-Warframe-Feed/1.2";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 30000;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        /// <summary>A reward as text: "Orokin Reactor", "3x Fieldron", "10,000 Credits".</summary>
        private static string Reward(Dictionary<string, object> r)
        {
            if (r == null) return "";
            var parts = new List<string>();
            if (Get(r, "items") is object[] items) parts.AddRange(items.OfType<string>());
            foreach (var c in List(r, "countedItems"))
            {
                var name = Str(c, "type") ?? Str(c, "key");
                if (name == null) continue;
                var count = Convert.ToInt32(Get(c, "count") ?? 1, CultureInfo.InvariantCulture);
                parts.Add(count > 1 ? count + "x " + name : name);
            }
            if (parts.Count == 0 && Get(r, "credits") is int credits && credits > 0) parts.Add(credits.ToString("N0", CultureInfo.InvariantCulture) + " Credits");
            // the API names some rewards both as an item and as a counted item
            return string.Join(", ", parts.Distinct());
        }

        /// <summary>"Prime Nami Skyla" → "Nami Skyla Prime", as the game writes it.</summary>
        private static string GameName(string name) => name.StartsWith("Prime ") ? name.Substring(6) + " Prime" : name;

        private static object Get(Dictionary<string, object> d, string key) => d != null && d.TryGetValue(key, out var v) ? v : null;
        private static IEnumerable<Dictionary<string, object>> List(Dictionary<string, object> d, string key) =>
            (Get(d, key) as object[] ?? new object[0]).OfType<Dictionary<string, object>>();

        /// <summary>One endpoint, or null when it doesn't answer (the rest of the data still goes out).</summary>
        private static object TryGet(string endpoint)
        {
            try { return Get(endpoint); }
            catch (Exception ex) { _lastError = endpoint + ": " + ex.Message; return null; }
        }

        private static object Get(string endpoint)
        {
            var request = (HttpWebRequest)WebRequest.Create("https://api.warframestat.us/" + Uri.EscapeDataString(_platform) + "/" + endpoint + "?language=en");
            request.UserAgent = "PhoneBox-Warframe-Feed/1.2";
            request.Accept = "application/json";
            request.Headers["Accept-Language"] = "en";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 15000;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(reader.ReadToEnd());
        }

        /// <summary>"Hepit (Void)" → Hepit, Void. A node the API has no name for yet ("TauNode124") → Node 124, Tau.</summary>
        private static void Place(string text, out string node, out string planet)
        {
            node = text ?? ""; planet = null;
            var named = Regex.Match(node, @"^(.*?)\s*\(([^()]*)\)\s*$");
            if (named.Success) { node = named.Groups[1].Value; planet = named.Groups[2].Value; return; }
            var raw = Regex.Match(node, @"^([A-Za-z]+?)Node(\d+)$");
            if (raw.Success) { node = "Node " + raw.Groups[2].Value; planet = raw.Groups[1].Value; }
        }

        private static string Left(TimeSpan t) => t.TotalHours >= 1 ? (int)t.TotalHours + "h " + t.Minutes + "m" : Math.Max(1, (int)t.TotalMinutes) + "m";

        /// <summary>A PhoneBox notification on the phone (toast and vibration, with the chime when sound is on).</summary>
        private static void Notify(string title, string text, bool sound)
        {
            // sound: true chimes and false stays silent, whatever "Sound when a notification arrives" says; the tone is the one picked there
            var j = new JavaScriptSerializer().Serialize(new Dictionary<string, object> { ["title"] = title, ["text"] = text, ["level"] = "ok", ["sound"] = sound });
            try
            {
                var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + _port + "/api/notify");
                request.Method = "POST"; request.Timeout = 5000; request.Proxy = null; request.ContentType = "application/json";
                var body = Encoding.UTF8.GetBytes(j);
                request.ContentLength = body.Length;
                using (var s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                using (request.GetResponse()) { }
            }
            catch { }
        }

        private static string Str(Dictionary<string, object> d, string key) => d != null && d.TryGetValue(key, out var v) ? v as string : null;

        private static DateTime? Time(Dictionary<string, object> d, string key) =>
            DateTime.TryParse(Str(d, key), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                ? t : (DateTime?)null;

        private static long Ms(DateTime t) => (long)(t - Epoch).TotalMilliseconds;
        private static DateTime? Earlier(DateTime? a, DateTime b) => a == null || b < a ? b : a;

        // ------------------------------------------------------------------ PhoneBox

        /// <summary>Sends the data to PhoneBox's push API; null removes it. Kept for 30 minutes, so data from a feed that stopped runs out.</summary>
        private static bool Push(string json, string key = null, bool ttl = true)
        {
            try
            {
                var url = "http://127.0.0.1:" + _port + "/api/push/" + Uri.EscapeDataString(key ?? _key) + (json == null || !ttl ? "" : "?ttl=1800");
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = json == null ? "DELETE" : "POST";
                request.Timeout = 5000;
                request.Proxy = null;
                if (json != null)
                {
                    var body = Encoding.UTF8.GetBytes(json);
                    request.ContentType = "application/json";
                    request.ContentLength = body.Length;
                    using (var s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse()) return (int)response.StatusCode < 300;
            }
            catch { return false; }
        }
    }
}
