using Microsoft.Extensions.Logging;
using NwsAlertBot.Models;

namespace NwsAlertBot.Services;

/// <summary>
/// Alerts that some platforms failed to deliver. Each poll sends them again to only the platforms
/// that failed, up to <see cref="MaxRetries"/> times within <see cref="Window"/> and never after the
/// alert expires. In memory only: a restart forgets them, which is no worse than before this existed.
/// See docs/TECHNICAL.md "Failed deliveries".
/// </summary>
public sealed class DeliveryRetryQueue
{
    public const int MaxRetries = 3;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private sealed class Entry(NwsAlert alert, HashSet<string> platforms, DateTimeOffset firstFailed)
    {
        public NwsAlert Alert { get; } = alert;
        public HashSet<string> Platforms { get; set; } = platforms;
        public DateTimeOffset FirstFailed { get; } = firstFailed;
        public int Retries { get; set; }
    }

    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly List<Entry> _entries = new();

    public DeliveryRetryQueue(ILogger logger, Func<DateTimeOffset>? now = null)
    {
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public int Count => _entries.Count;

    /// <summary>Remembers the platforms that failed. Does nothing when none did.</summary>
    public void Add(NwsAlert alert, IReadOnlyCollection<string> failedPlatforms)
    {
        if (failedPlatforms.Count == 0) return;
        _entries.Add(new Entry(alert, failedPlatforms.ToHashSet(StringComparer.Ordinal), _now()));
        _logger.LogWarning("Delivery: {Platforms} failed for {Event}; will try again on the next poll.",
            string.Join(", ", failedPlatforms), alert.Event);
    }

    /// <summary>
    /// Sends each waiting alert again. <paramref name="deliver"/> posts to the named platforms only and
    /// returns the ones that failed again.
    /// </summary>
    public async Task RetryAsync(Func<NwsAlert, IReadOnlySet<string>?, Task<IReadOnlyCollection<string>>> deliver)
    {
        foreach (var entry in _entries.ToList())
        {
            var now = _now();
            if (now - entry.FirstFailed > Window || (entry.Alert.Ends ?? entry.Alert.Expires) <= now)
            {
                GiveUp(entry);
                continue;
            }

            entry.Retries++;
            var stillFailed = await deliver(entry.Alert, entry.Platforms);
            var delivered = entry.Platforms.Except(stillFailed).ToList();
            if (delivered.Count > 0)
                _logger.LogInformation("Delivery: {Platforms} delivered {Event} on retry {Retry}.",
                    string.Join(", ", delivered), entry.Alert.Event, entry.Retries);

            entry.Platforms = entry.Platforms.Intersect(stillFailed).ToHashSet(StringComparer.Ordinal);
            if (entry.Platforms.Count == 0)
                _entries.Remove(entry);
            else if (entry.Retries >= MaxRetries)
                GiveUp(entry);
        }
    }

    private void GiveUp(Entry entry)
    {
        _entries.Remove(entry);
        _logger.LogError("Delivery: Gave up on {Platforms} for {Event} after {Retries} retries.",
            string.Join(", ", entry.Platforms), entry.Alert.Event, entry.Retries);
    }
}
