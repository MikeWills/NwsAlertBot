using System.Text;
using Microsoft.Extensions.Logging;
using NwsAlertBot.Config;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Sends push notifications via Pushover.
/// API docs: https://pushover.net/api
/// Priority 2 (emergency) repeats until acknowledged and bypasses Do Not Disturb.
/// </summary>
public class PushoverService
{
    private readonly HttpClient _http;
    private readonly PushoverSettings _settings;
    private readonly ILogger<PushoverService> _logger;

    private const string ApiUrl = "https://api.pushover.net/1/messages.json";

    public PushoverService(HttpClient http, PushoverSettings settings, ILogger<PushoverService> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    public bool IsEnabled => _settings.Enabled;
    public IPlatformFilterSettings Filter => _settings;

    public Task<bool> SendConfirmationAsync(string message) =>
        SendAsync("✅ NWS Alert Bot", message, priority: 0, label: "confirmation");

    public async Task<bool> SendAlertAsync(NwsAlert alert)
    {
        if (!_settings.Enabled) return false;

        int priority = alert.Severity.Equals("Extreme", StringComparison.OrdinalIgnoreCase)
            ? _settings.ExtremePriority
            : _settings.DefaultPriority;

        return await SendAsync(BuildTitle(alert), BuildBody(alert), priority, alert.Event);
    }

    private async Task<bool> SendAsync(string title, string message, int priority, string label)
    {
        if (!_settings.Enabled) return false;

        try
        {
            // Pushover 1024-char body limit
            message = PlatformHelpers.TruncateWithEllipsis(message, 1024);

            var formData = new List<KeyValuePair<string, string>>
            {
                new("token",    _settings.ApiToken),
                new("user",     _settings.UserKey),
                new("title",    title),
                new("message",  message),
                new("priority", priority.ToString()),
            };

            if (!string.IsNullOrWhiteSpace(_settings.Sound))
                formData.Add(new("sound", _settings.Sound));

            if (priority == 2)
            {
                formData.Add(new("retry",  _settings.EmergencyRetrySeconds.ToString()));
                formData.Add(new("expire", _settings.EmergencyExpireSeconds.ToString()));
            }

            var response = await _http.PostAsync(ApiUrl, new FormUrlEncodedContent(formData));
            var body     = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Pushover: Sent {Label} [priority {Priority}].", label, priority);
                return true;
            }

            _logger.LogError("Pushover: Send failed. Status={Status} Body={Body}", response.StatusCode, body);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pushover: Exception sending {Label}.", label);
            return false;
        }
    }

    internal static string BuildTitle(NwsAlert alert) =>
        PlatformHelpers.TruncateWithEllipsis($"⚠️ {(alert.IsGlance ? alert.Headline : alert.Event)}", 250);

    internal static string BuildBody(NwsAlert alert)
    {
        if (alert.IsGlance) return alert.FormatPost(1024, headlineInTitle: true);

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(alert.AreaDesc)) sb.AppendLine(alert.AreaDesc);
        var expiresAt = alert.Ends ?? alert.Expires;
        if (expiresAt.HasValue) sb.AppendLine($"Until: {expiresAt.Value.ToLocalTime():ddd h:mm tt zzz}");
        if (!string.IsNullOrWhiteSpace(alert.Instruction)) { sb.AppendLine(); sb.Append(alert.Instruction); }

        // Append the details link, unless SPC Outlook/MCD/ERO already baked it into Instruction.
        if (!string.IsNullOrWhiteSpace(alert.DetailsUrl) && !sb.ToString().Contains(alert.DetailsUrl, StringComparison.Ordinal))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append($"Details: {alert.DetailsUrl}");
        }

        return sb.ToString().Trim();
    }
}
