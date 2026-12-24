using System.Text.Json;
using NwsAlertBot.Config;
using static NwsAlertBot.Services.SpcOutlookService;

namespace NwsAlertBot.Services;

/// <summary>
/// Remembers the last outlook seen for each convective day, so posts can show a trend and unchanged
/// updates can be skipped. Keyed by the outlook's end time, which stays the same when Day 2 becomes
/// Day 1. AlertTrackerService can't do this: it knows which IDs were posted, not what they said.
/// Persisted to spc_outlook_state.json. See docs/TECHNICAL.md.
/// </summary>
internal class SpcOutlookHistory
{
    internal enum Action { None, Post, Dropped }

    /// <summary>An outlook as last seen. Qualified = it met MinRisk/TornadoFocusPercent, so it was announced.</summary>
    internal record Entry(OutlookRisk Risk, bool Qualified);

    /// <summary>What to do with an outlook, what it is compared against, and what to remember (null = nothing new).</summary>
    internal record Decision(Action Action, Entry? Previous, Entry? Next);

    private record State(string Area, List<Entry> Entries);

    /// <summary>SPC categories, lowest first.</summary>
    internal static readonly string[] Categories = { "TSTM", "MRGL", "SLGT", "ENH", "MDT", "HIGH" };

    // Matches AlertTrackerService, which stops an expired outlook SPC never replaced from re-posting.
    private static readonly TimeSpan KeepAfterExpiry = TimeSpan.FromDays(AlertTrackerService.MaxAgeDays);

    private readonly string? _path;
    private readonly string _area;
    private readonly Dictionary<DateTimeOffset, Entry> _entries = new();

    /// <param name="path">State file, or null to keep history in memory only.</param>
    /// <param name="area">The monitored area. Saved history for a different area is discarded: comparing the two would show false trends.</param>
    internal SpcOutlookHistory(string? path = null, string area = "")
    {
        _path = path;
        _area = area;
        if (path == null || !File.Exists(path)) return;
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            if (state?.Area != area) return;
            foreach (var entry in state.Entries) Remember(entry);
        }
        catch
        {
            // Unreadable state just means a fresh start: the next outlook posts without a trend.
            _entries.Clear();
        }
    }

    private static DateTimeOffset? KeyOf(OutlookRisk risk) => risk.Expire ?? risk.Issue;

    private Entry? Find(OutlookRisk risk) =>
        KeyOf(risk) is { } key && _entries.TryGetValue(key, out var entry) ? entry : null;

    /// <summary>
    /// False for an outlook already handled, or older than the one remembered for the same day (for about
    /// an hour after the 06Z Day 1, SPC's Day 2 file still holds yesterday's outlook for that same day).
    /// </summary>
    internal bool IsNew(OutlookRisk risk) =>
        Find(risk) is not { } previous || (risk.Issue ?? risk.Expire) > (previous.Risk.Issue ?? previous.Risk.Expire);

    internal Decision Decide(OutlookRisk risk, SpcSettings settings)
    {
        var previous = Find(risk);
        if (!IsNew(risk)) return new(Action.None, previous, null);

        bool qualifies = Qualifies(risk, settings);
        var next = new Entry(CarryForward(risk, previous?.Risk), qualifies);

        if (qualifies)
        {
            bool unchanged = previous is { Qualified: true } && SameRisk(previous.Risk, next.Risk);
            return new(settings.SkipUnchanged && unchanged ? Action.None : Action.Post, previous, next);
        }

        // Once silence can mean "no change" or "below your minimum", a drop has to be announced.
        bool announceDrop = previous is { Qualified: true } && (settings.SkipUnchanged || Rank(settings.MinRisk) >= 0);
        return new(announceDrop ? Action.Dropped : Action.None, previous, next);
    }

    private static int Rank(string? label) =>
        Array.FindIndex(Categories, c => c.Equals(label?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool Qualifies(OutlookRisk risk, SpcSettings settings)
    {
        if (risk.Label == null) return false;
        int min = Rank(settings.MinRisk);
        return min < 0 || Rank(risk.Label) >= min || MeetsTornadoFocus(risk, settings);
    }

    /// <summary>True at or above TornadoFocusPercent, and when the tornado value is unavailable: unknown must not be treated as low.</summary>
    internal static bool MeetsTornadoFocus(OutlookRisk risk, SpcSettings settings) =>
        settings.TornadoFocusPercent > 0 &&
        (!risk.Tornado.Available || Math.Round((risk.Tornado.Probability ?? 0) * 100) >= settings.TornadoFocusPercent);

    // An unavailable hazard keeps its last known value, so the next good reading is compared with that.
    private static OutlookRisk CarryForward(OutlookRisk risk, OutlookRisk? previous) => previous == null ? risk : risk with
    {
        Tornado = risk.Tornado.Available ? risk.Tornado : previous.Tornado,
        Wind    = risk.Wind.Available    ? risk.Wind    : previous.Wind,
        Hail    = risk.Hail.Available    ? risk.Hail    : previous.Hail,
    };

    private static bool SameRisk(OutlookRisk a, OutlookRisk b) =>
        a.Label == b.Label && a.Tornado == b.Tornado && a.Wind == b.Wind && a.Hail == b.Hail;

    internal void Remember(Entry entry)
    {
        if (KeyOf(entry.Risk) is { } key) _entries[key] = entry;
    }

    /// <summary>Writes the state file, dropping days that ended over a week ago. False if it couldn't be written.</summary>
    internal bool Save(DateTimeOffset now)
    {
        foreach (var key in _entries.Keys.Where(k => k + KeepAfterExpiry < now).ToList())
            _entries.Remove(key);
        if (_path == null) return true;
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(new State(_area, _entries.Values.ToList())));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
