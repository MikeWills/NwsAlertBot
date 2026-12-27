using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NwsAlertBot.Config;
using NwsAlertBot.Models;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public sealed class AlertHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nwsalertbot-history").FullName;
    private string DbPath => Path.Combine(_dir, "alert_history.db");
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private AlertHistoryService History(bool enabled = true, string? path = null) =>
        new(new HistorySettings { Enabled = enabled }, NullLogger<AlertHistoryService>.Instance, path ?? DbPath);

    private List<object?[]> Query(string sql)
    {
        using var db = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i)).ToArray());
        return rows;
    }

    private static NwsAlert Warning(string id = "a1", string action = "NEW") => new()
    {
        Id = id, Event = "Tornado Warning", MessageType = "Alert", Severity = "Extreme", Urgency = "Immediate", Certainty = "Observed",
        Headline = "It's a \"test\"; DROP TABLE alerts", Description = "desc", Instruction = "go", AreaDesc = "Hall, GA",
        SenderName = "NWS Peachtree City GA", GeocodeUgc = ["GAC139", "GAC135"],
        Sent = new(2026, 12, 26, 14, 0, 0, TimeSpan.FromHours(-5)), Expires = new(2026, 12, 26, 14, 45, 0, TimeSpan.FromHours(-5)),
        VtecAction = action, VtecWfo = "FFC", VtecPhenomena = "TO", VtecSignificance = "W", VtecEtn = 5,
        DamageThreat = "CONSIDERABLE", GeometryJson = "{}", DetailsUrl = "https://example.com",
    };

    [Fact]
    public void SavesAnNwsAlertWithUtcTimes()
    {
        History().Record(Warning());
        var row = Assert.Single(Query("SELECT id, feed, event, severity, headline, area, ugc, sent, expires, ends, vtec_event, vtec_action, damage_threat FROM alerts"));
        Assert.Equal(["a1", "Nws", "Tornado Warning", "Extreme", "It's a \"test\"; DROP TABLE alerts", "Hall, GA", "GAC139,GAC135",
            "2026-12-26T19:00:00Z", "2026-12-26T19:45:00Z", null, "FFC.TO.W.5.2026", "NEW", "CONSIDERABLE"], row);
        Assert.EndsWith("Z", (string)Query("SELECT recorded FROM alerts")[0][0]!);
    }

    [Fact]
    public void UpdatesAreSeparateRowsThatShareTheEvent()
    {
        var history = History();
        history.Record(Warning());
        history.Record(Warning("a2", "CON"));
        history.Record(Warning("a3", "CAN"));
        Assert.Equal([3L, 1L], Query("SELECT COUNT(*), COUNT(DISTINCT vtec_event) FROM alerts")[0]);
    }

    [Fact]
    public void TheSameAlertIsSavedOnce_AlsoAfterARestart()
    {
        History().Record(Warning());
        History().Record(Warning());
        Assert.Equal(1L, Query("SELECT COUNT(*) FROM alerts")[0][0]);
    }

    [Fact]
    public void FeedPostsKeepTheirFeedNameAndText()
    {
        History().Record(new NwsAlert { Id = "h1", IsHwo = true, Event = "Hazardous Weather Outlook", HwoText = "full text", Sent = DateTimeOffset.UnixEpoch });
        Assert.Equal(["Hwo", "full text", null, null], Query("SELECT feed, description, vtec_event, severity FROM alerts")[0]);
    }

    [Fact]
    public void OffMeansNoFile()
    {
        History(enabled: false).Record(Warning());
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public void AProblemWithTheFileNeverThrows() // history must not be able to stop an alert
    {
        History(path: Path.Combine(_dir, "missing", "x.db")).Record(Warning());

        var history = History();
        File.WriteAllText(DbPath, "not a database, and long enough that SQLite reads the header and rejects it.");
        history.Record(Warning());
    }
}
