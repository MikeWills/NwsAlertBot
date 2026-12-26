using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Saves every alert the bot handles to a SQLite file for later statistics. Never throws: a history
/// problem is logged and must not get in the way of an alert.
/// </summary>
public class AlertHistoryService
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS alerts (
            id            TEXT PRIMARY KEY,
            recorded      TEXT NOT NULL,
            feed          TEXT NOT NULL,
            event         TEXT NOT NULL,
            message_type  TEXT,
            severity      TEXT,
            urgency       TEXT,
            certainty     TEXT,
            headline      TEXT,
            description   TEXT,
            instruction   TEXT,
            area          TEXT,
            ugc           TEXT,
            sender        TEXT,
            sent          TEXT,
            valid_from    TEXT,
            expires       TEXT,
            ends          TEXT,
            vtec_event    TEXT,
            vtec_action   TEXT,
            damage_threat TEXT,
            geometry      TEXT,
            details_url   TEXT
        );
        CREATE INDEX IF NOT EXISTS alerts_sent ON alerts (sent);
        PRAGMA user_version = 1;
        """;

    private readonly HistorySettings _settings;
    private readonly ILogger<AlertHistoryService> _logger;
    private readonly string _connectionString;

    public AlertHistoryService(HistorySettings settings, ILogger<AlertHistoryService> logger, string filePath = "alert_history.db")
    {
        _settings = settings;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = filePath, Pooling = false }.ToString();
        if (!settings.Enabled) return;

        // Open it now so a problem shows in the startup log, not at the first alert.
        try
        {
            NativeSqlite.EnsureExtracted();
            using var db = Open();
            using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM alerts";
            _logger.LogInformation("History: Saving alerts to {File} ({Count} so far).", Path.GetFullPath(filePath), count.ExecuteScalar());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "History: Could not open {File}. Alerts still post, but are not saved.", filePath);
        }
    }

    public void Record(NwsAlert alert)
    {
        if (!_settings.Enabled) return;
        try
        {
            using var db = Open();
            using var insert = db.CreateCommand();
            var values = new (string Column, object? Value)[]
            {
                ("id",            alert.Id),
                ("recorded",      Utc(DateTimeOffset.UtcNow)),
                ("feed",          alert.FeedName ?? "Nws"),
                ("event",         alert.Event),
                ("message_type",  Text(alert.MessageType)),
                ("severity",      Text(alert.Severity)),
                ("urgency",       Text(alert.Urgency)),
                ("certainty",     Text(alert.Certainty)),
                ("headline",      Text(alert.Headline)),
                ("description",   Text(alert.HwoText) ?? Text(alert.Description)),
                ("instruction",   Text(alert.Instruction)),
                ("area",          Text(alert.AreaDesc)),
                ("ugc",           Text(string.Join(",", alert.GeocodeUgc))),
                ("sender",        Text(alert.SenderName)),
                ("sent",          Utc(alert.Sent)),
                ("valid_from",    Utc(alert.ValidFrom)),
                ("expires",       Utc(alert.Expires)),
                ("ends",          Utc(alert.Ends)),
                ("vtec_event",    alert.VtecEventKey),
                ("vtec_action",   alert.VtecAction),
                ("damage_threat", alert.DamageThreat),
                ("geometry",      alert.GeometryJson),
                ("details_url",   alert.DetailsUrl),
            };
            insert.CommandText = $"INSERT OR IGNORE INTO alerts ({string.Join(", ", values.Select(v => v.Column))}) " +
                                 $"VALUES ({string.Join(", ", values.Select(v => "$" + v.Column))})";
            foreach (var (column, value) in values)
                insert.Parameters.AddWithValue("$" + column, value ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "History: Could not save {Event} ({Id}).", alert.Event, alert.Id);
        }
    }

    /// <summary>Opens the file, creating the table when needed, so a deleted file simply starts over.</summary>
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open();
            using var schema = db.CreateCommand();
            schema.CommandText = Schema;
            schema.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // UTC in one fixed format, so text order is time order and SQLite's date functions work.
    private static string? Utc(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
