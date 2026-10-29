using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LimLoToolkit.Tools;

/// <summary>
/// Builds the Keybound Brawler match report: a single self-contained HTML page (charts drawn in
/// the page, data embedded, nothing loaded from the network) from <c>keybound-history.jsonl</c>,
/// written beside it and opened in the default browser.
///
/// <para>Port of the dev-side <c>keybound_stats.py</c>, limited to this plugin's own history
/// (the standalone mandate: no other plugin's files). Matches saved before per-match tracking
/// have no mode, settings or play time; their words are recovered from the session total (the
/// difference from the previous line of the same session — a smaller total, or a gap of more
/// than 20 minutes, starts a new session) and their mode is shown as "unrecorded".</para>
/// </summary>
internal static class KeyboundReport
{
    private const string Resource = "LimLoToolkit.keybound-report.html";
    private const long MaxHistoryBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(20);

    /// <summary>Writes the report and returns its path. Throws with a readable message on failure.</summary>
    public static string Write(string historyPath)
    {
        if (!File.Exists(historyPath)) throw new InvalidOperationException("no matches have been saved yet");
        if (new FileInfo(historyPath).Length > MaxHistoryBytes) throw new InvalidOperationException("the match history is too large to read");

        var matches = new List<JObject>();
        var players = new List<JObject>();
        int? prevTotal = null;
        DateTime? prevEnd = null;

        foreach (var line in File.ReadLines(historyPath))
        {
            if (!line.StartsWith('{')) continue;
            JObject m;
            try { m = JObject.Parse(line); }
            catch (JsonException) { continue; }   // a torn last line must not sink the report

            if (m["players"] is not JArray board || board.Count == 0) continue;
            var me = board.FirstOrDefault(p => (bool?)p["me"] == true);
            if (me == null) continue;

            string endedAt = (string?)m["endedAt"] ?? string.Empty;
            if (!DateTime.TryParseExact(endedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ended)) continue;
            string id = ended.ToString("MM-dd HH:mm");
            var st = m["stats"] as JObject;

            int? total = (int?)m["wordsSubmittedThisSession"];
            int? words;
            if (st != null) words = (int?)st["words"];
            else if (total is not { } t) words = null;
            else
            {
                bool newSession = prevTotal is not { } p || t < p || prevEnd is not { } e || ended - e > SessionGap;
                words = newSession ? t : t - prevTotal!.Value;
            }
            prevTotal = total;
            prevEnd = ended;

            var others = board.Where(p => (bool?)p["me"] != true).Select(p => (int)p["score"]!).ToList();
            int myScore = (int)me["score"]!;
            int party = myScore + others.Sum();
            double? play = (double?)st?["playSec"];
            var s0 = st?["settingsAtStart"] as JObject;

            matches.Add(new JObject
            {
                ["match"] = id,
                ["endedAt"] = endedAt,
                ["day"] = ended.ToString("yyyy-MM-dd"),
                ["character"] = (string?)me["name"],
                ["mode"] = (string?)st?["mode"] ?? "unrecorded",
                ["modeBasis"] = st != null ? "tracked" : "saved before tracking began",
                ["tracked"] = st != null,
                ["joinedLate"] = (bool?)st?["joinedLate"] ?? false,
                ["myScore"] = myScore,
                ["myRank"] = (int?)m["myRank"],
                ["playerCount"] = board.Count,
                ["othersTotal"] = others.Sum(),
                ["othersMean"] = others.Count > 0 ? (int)Math.Round(others.Average()) : null,
                ["othersBest"] = others.Count > 0 ? others.Max() : null,
                ["myShare"] = party > 0 ? Math.Round((double)myScore / party, 4) : null,
                ["words"] = words,
                ["durationMin"] = play is > 0 ? Math.Round(play.Value / 60, 2) : null,
                ["wordsPerMin"] = play is > 0 && words is { } w ? Math.Round(w / (play.Value / 60), 1) : null,
                ["keyDelayMs"] = s0?["keyDelayMs"],
                ["jitterMs"] = s0?["jitterMs"],
                ["reactionMs"] = s0?["reactionMs"],
                ["verifyKeys"] = s0?["verifyKeys"],
                ["settingsChanged"] = st?["settingsChanged"],
                ["stuns"] = st?["stuns"],
                ["targetsLost"] = st?["targetsLost"],
                ["charsLost"] = st?["charsLost"],
                ["gazeHolds"] = st?["gazeHolds"],
                ["wallSwitches"] = st?["wallSwitches"],
                ["partyHpMin"] = st?["partyHpMin"],
                ["mgcAtStart"] = st?["mgcAtStart"],
            });
            foreach (var p in board)
                players.Add(new JObject { ["match"] = id, ["rank"] = p["rank"], ["score"] = p["score"], ["me"] = p["me"] });
        }
        if (matches.Count == 0) throw new InvalidOperationException("no readable matches in the history");

        // MGC earned: the next match's starting MGC minus this one's, same character.
        for (int i = 0; i < matches.Count; i++)
        {
            matches[i]["n"] = i + 1;
            string? who = (string?)matches[i]["character"];
            var next = matches.Skip(i + 1).FirstOrDefault(x => (string?)x["character"] == who);
            int? a = (int?)matches[i]["mgcAtStart"], b = (int?)next?["mgcAtStart"];
            matches[i]["mgcGain"] = a is >= 0 && b is >= 0 ? b - a : null;
        }

        string page;
        using (var stream = typeof(KeyboundReport).Assembly.GetManifestResourceStream(Resource)
                            ?? throw new InvalidOperationException("the report page is missing from the plugin"))
        using (var reader = new StreamReader(stream))
            page = reader.ReadToEnd();

        // "</" inside a <script> would end it early.
        static string Embed(object v) => JsonConvert.SerializeObject(v).Replace("</", "<\\/");
        page = page.Replace("/*MATCHES*/[]", Embed(matches))
                   .Replace("/*PLAYERS*/[]", Embed(players))
                   .Replace("/*GENERATED*/\"\"", Embed(DateTime.Now.ToString("yyyy-MM-dd HH:mm")));

        string outPath = Path.Combine(Path.GetDirectoryName(historyPath)!, "keybound-report.html");
        File.WriteAllText(outPath, page);
        return outPath;
    }

    /// <summary>Opens <paramref name="path"/> in the default browser.</summary>
    public static void Open(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
}
