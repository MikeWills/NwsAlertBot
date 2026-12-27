using Microsoft.Extensions.Logging.Abstractions;
using NwsAlertBot.Models;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class DeliveryRetryTests
{
    private DateTimeOffset _now = new(2026, 5, 20, 21, 0, 0, TimeSpan.Zero);

    private DeliveryRetryQueue NewQueue() => new(NullLogger.Instance, () => _now);

    private NwsAlert Warning(string id = "urn:test:1") =>
        new() { Id = id, Event = "Tornado Warning", Expires = _now.AddMinutes(45) };

    /// <summary>A pretend set of platforms. Each one fails the given number of times, then works.</summary>
    private sealed class FakePlatforms(Dictionary<string, int> failuresLeft)
    {
        public Dictionary<string, int> Sends { get; } = failuresLeft.Keys.ToDictionary(k => k, _ => 0);

        public Task<IReadOnlyCollection<string>> Deliver(NwsAlert alert, IReadOnlySet<string>? only)
        {
            var failed = new List<string>();
            foreach (var name in failuresLeft.Keys.ToList())
            {
                if (only != null && !only.Contains(name)) continue;
                Sends[name]++;
                if (failuresLeft[name] > 0) { failuresLeft[name]--; failed.Add(name); }
            }
            return Task.FromResult<IReadOnlyCollection<string>>(failed);
        }
    }

    [Fact]
    public async Task AFailedPlatformIsSentAgainAndTheOthersAreNot()
    {
        var platforms = new FakePlatforms(new() { ["Discord"] = 0, ["Telegram"] = 1 });
        var queue = NewQueue();
        var alert = Warning();

        queue.Add(alert, await platforms.Deliver(alert, null));
        _now = _now.AddMinutes(1);
        await queue.RetryAsync(platforms.Deliver);

        Assert.Equal(1, platforms.Sends["Discord"]);
        Assert.Equal(2, platforms.Sends["Telegram"]);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task NothingIsQueuedWhenEveryPlatformWorked()
    {
        var platforms = new FakePlatforms(new() { ["Discord"] = 0 });
        var queue = NewQueue();
        var alert = Warning();

        queue.Add(alert, await platforms.Deliver(alert, null));

        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task ItGivesUpAfterThreeRetries()
    {
        var platforms = new FakePlatforms(new() { ["Telegram"] = 100 });
        var queue = NewQueue();
        var alert = Warning();

        queue.Add(alert, await platforms.Deliver(alert, null));
        for (int i = 0; i < 6; i++)
        {
            _now = _now.AddMinutes(1);
            await queue.RetryAsync(platforms.Deliver);
        }

        Assert.Equal(1 + DeliveryRetryQueue.MaxRetries, platforms.Sends["Telegram"]);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task ItGivesUpAfterFifteenMinutes()
    {
        var platforms = new FakePlatforms(new() { ["Telegram"] = 100 });
        var queue = NewQueue();
        var alert = Warning();

        queue.Add(alert, await platforms.Deliver(alert, null));
        _now = _now.AddMinutes(16);
        await queue.RetryAsync(platforms.Deliver);

        Assert.Equal(1, platforms.Sends["Telegram"]);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task AnExpiredAlertIsNotSentAgain()
    {
        var platforms = new FakePlatforms(new() { ["Telegram"] = 1 });
        var queue = NewQueue();
        var alert = Warning();
        alert.Expires = _now.AddMinutes(2);

        queue.Add(alert, await platforms.Deliver(alert, null));
        _now = _now.AddMinutes(3);
        await queue.RetryAsync(platforms.Deliver);

        Assert.Equal(1, platforms.Sends["Telegram"]);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task ARetrySkipsRecipientsThatAlreadyGotTheAlert()
    {
        var sends = new List<string>();
        bool bWorks = false;
        Task<bool> Send(string to) { sends.Add(to); return Task.FromResult(to == "A" || bWorks); }
        string id = "Twilio|" + Guid.NewGuid();

        Assert.False(await PlatformHelpers.FanOutAsync(["A", "B"], Send, id));
        bWorks = true;
        Assert.True(await PlatformHelpers.FanOutAsync(["A", "B"], Send, id));

        Assert.Equal(["A", "B", "B"], sends);
    }

    [Fact]
    public async Task AConfirmationGoesToEveryRecipientEachTime()
    {
        var sends = new List<string>();
        Task<bool> Send(string to) { sends.Add(to); return Task.FromResult(true); }

        await PlatformHelpers.FanOutAsync(["A", "B"], Send);
        await PlatformHelpers.FanOutAsync(["A", "B"], Send);

        Assert.Equal(4, sends.Count);
    }
}
