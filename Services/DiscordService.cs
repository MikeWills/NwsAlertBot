using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Posts alerts to a Discord channel via an Incoming Webhook.
/// API docs: https://discord.com/developers/docs/resources/webhook#execute-webhook
/// </summary>
public class DiscordService
{
    private const int EmbedDescriptionLimit = 4096;

    private readonly HttpClient _http;
    private readonly DiscordSettings _settings;
    private readonly ILogger<DiscordService> _logger;

    // Worst damage threat already mentioned, per webhook and event. In memory only: after a restart an
    // ongoing event can mention once more, which is better than missing one.
    private readonly ConcurrentDictionary<(string Url, string Event), int> _mentioned = new();

    public DiscordService(HttpClient http, DiscordSettings settings, ILogger<DiscordService> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    public bool IsEnabled => _settings.Enabled;
    public IPlatformFilterSettings Filter => _settings;
    public List<string> ConfigWarnings => ConfigReport.DiscordWarnings(_settings);

    public Task<bool> SendConfirmationAsync(string message) =>
        SendAsync(content: message, embed: null, label: "confirmation", alert: null);

    public async Task<bool> PostAlertAsync(NwsAlert alert)
    {
        if (!_settings.Enabled) return false;

        var embed = new Dictionary<string, object?>
        {
            ["title"]       = PlatformHelpers.EmbedTitle(alert),
            ["description"] = alert.FormatPost(EmbedDescriptionLimit, headlineInTitle: true),
            ["color"]       = PlatformHelpers.DiscordSeverityColor(alert.Severity),
        };
        if (!string.IsNullOrWhiteSpace(alert.SenderName))
            embed["footer"] = new { text = alert.SenderName };

        return await SendAsync(content: null, embed: embed, label: alert.Event, alert: alert);
    }

    private async Task<bool> SendAsync(string? content, Dictionary<string, object?>? embed, string label, NwsAlert? alert)
    {
        if (!_settings.Enabled) return false;

        // Servers first, so its tags win if a URL is in both lists. The template's placeholder can show
        // through when a local config has fewer WebhookUrls entries than appsettings.json, so skip it.
        var targets = _settings.Servers
            .Concat(_settings.WebhookUrls.Select(u => new DiscordServerSettings { WebhookUrl = u }))
            .Where(t => !string.IsNullOrWhiteSpace(t.WebhookUrl) && !t.WebhookUrl.StartsWith("YOUR_", StringComparison.Ordinal))
            .DistinctBy(t => t.WebhookUrl)
            .ToList();
        if (targets.Count == 0)
        {
            _logger.LogWarning("Discord: No WebhookUrls or Servers configured. Skipping {Label}.", label);
            return false;
        }

        return await PlatformHelpers.FanOutAsync(targets, t => PostToServerAsync(t, content, embed, label, alert));
    }

    private async Task<bool> PostToServerAsync(DiscordServerSettings server, string? content, Dictionary<string, object?>? embed, string label, NwsAlert? alert)
    {
        var roles = alert == null ? [] : RoleIdsFor(alert, server.Tags);
        if (alert == null || roles.Count == 0 || !ShouldMention(alert, server.WebhookUrl))
            return await PostToWebhookAsync(server.WebhookUrl, content, embed, label, alert?.MapImageBytes, []);

        // Discord only notifies for mentions in the message text, not the embed. The title goes with them
        // so the phone notification says what happened.
        string text = string.Join(" ", roles.Select(r => $"<@&{r}>")) + " " + PlatformHelpers.EmbedTitle(alert);
        bool sent = await PostToWebhookAsync(server.WebhookUrl, text, embed, label, alert.MapImageBytes, roles);
        if (sent && EventKey(alert) is { } key)
            _mentioned.AddOrUpdate((server.WebhookUrl, key), ThreatRank(alert), (_, worst) => Math.Max(worst, ThreatRank(alert)));
        return sent;
    }

    /// <summary>The roles tagged for this alert. Anything that isn't a numeric ID is skipped (and reported at startup).</summary>
    internal static List<string> RoleIdsFor(NwsAlert alert, Dictionary<string, List<string>> tags) => tags
        .Where(t => NameMatches(t.Key, alert.Event) || t.Key.Trim().Equals(FeedName(alert), StringComparison.OrdinalIgnoreCase))
        .SelectMany(t => t.Value.Select(id => id.Trim()))
        .Where(ConfigReport.IsDiscordId)
        .Distinct()
        .ToList();

    /// <summary>Whole-name match, ignoring case, where * stands for any text.</summary>
    private static bool NameMatches(string pattern, string evt) =>
        Regex.IsMatch(evt, "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The feed's name as in the Include* settings. Add new feeds here. Null for NWS alerts.</summary>
    private static string? FeedName(NwsAlert alert) => alert switch
    {
        { IsSpcOutlook: true }   => "SpcOutlooks",
        { IsSpcMcd: true }       => "SpcMcd",
        { IsHwo: true }          => "Hwo",
        { IsEro: true }          => "Ero",
        { IsPwpf: true }         => "Pwpf",
        { IsWssi: true }         => "Wssi",
        { IsWeatherStory: true } => "WeatherStory",
        { IsCpc: true }          => "Cpc",
        _                        => null,
    };

    /// <summary>
    /// Mention once per event, then again only if it spreads to a new area or its damage threat gets worse.
    /// Goes by the VTEC event rather than MessageType, because NWS labels some continuing alerts "Alert",
    /// and because an event's first alert can be replaced by an update between two polls.
    /// </summary>
    private bool ShouldMention(NwsAlert alert, string webhookUrl)
    {
        if (alert.MessageType.Equals("Cancel", StringComparison.OrdinalIgnoreCase)) return false;
        if (EventKey(alert) is not { } key) return !alert.MessageType.Equals("Update", StringComparison.OrdinalIgnoreCase);

        return alert.VtecAction switch
        {
            "CAN" or "EXP" or "UPG" => false,
            "EXA" or "EXB"          => true,
            _ => !_mentioned.TryGetValue((webhookUrl, key), out int worst) || ThreatRank(alert) > worst,
        };
    }

    private static string? EventKey(NwsAlert alert) => alert.VtecEtn is { } etn
        ? $"{alert.VtecWfo}.{alert.VtecPhenomena}.{alert.VtecSignificance}.{etn}.{alert.Sent.Year}"
        : null;

    private static int ThreatRank(NwsAlert alert) => alert.DamageThreat?.ToUpperInvariant() switch
    {
        "CATASTROPHIC" or "DESTRUCTIVE" => 2,
        "CONSIDERABLE"                  => 1,
        _                               => 0,
    };

    private async Task<bool> PostToWebhookAsync(string webhookUrl, string? content, Dictionary<string, object?>? embed, string label, byte[]? imageBytes, List<string> roles)
    {
        try
        {
            HttpResponseMessage response;

            if (imageBytes != null)
            {
                var embedWithImage = new Dictionary<string, object?>(embed ?? new())
                {
                    ["image"] = new { url = "attachment://map.png" }
                };

                var payloadObj = new Dictionary<string, object?>();
                if (!string.IsNullOrWhiteSpace(content)) payloadObj["content"] = content;
                payloadObj["embeds"] = new[] { embedWithImage };
                if (roles.Count > 0) payloadObj["allowed_mentions"] = AllowedMentions(roles);
                if (!string.IsNullOrWhiteSpace(_settings.Username)) payloadObj["username"] = _settings.Username;

                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(JsonSerializer.Serialize(payloadObj), Encoding.UTF8, "application/json"), "payload_json");
                var imageContent = new ByteArrayContent(imageBytes);
                imageContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(imageContent, "files[0]", "map.png");

                response = await _http.PostAsync(webhookUrl, form);
            }
            else
            {
                var payload = new Dictionary<string, object?>();
                if (!string.IsNullOrWhiteSpace(content)) payload["content"] = content;
                if (embed is not null) payload["embeds"] = new[] { embed };
                if (roles.Count > 0) payload["allowed_mentions"] = AllowedMentions(roles);
                if (!string.IsNullOrWhiteSpace(_settings.Username)) payload["username"] = _settings.Username;

                var json = JsonSerializer.Serialize(payload);
                using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                response = await _http.SendAsync(request);
            }

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Discord: Posted {Label}.", label);
                return true;
            }

            var body = await response.Content.ReadAsStringAsync();
            _logger.LogError("Discord: Post failed. Status={Status} Body={Body}", response.StatusCode, body);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Discord: Exception posting {Label}.", label);
            return false;
        }
    }

    /// <summary>Only the configured roles can be mentioned, whatever the alert text contains.</summary>
    private static object AllowedMentions(List<string> roles) => new { parse = Array.Empty<string>(), roles };
}
