using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using NwsAlertBot.Config;
using NwsAlertBot.Models;
using NwsAlertBot.Services;
using static NwsAlertBot.Services.SpcOutlookService;

namespace NwsAlertBot.Tests;

public class TelegramQuietUpdatesTests
{
    private static NwsAlert Outlook(bool highlighted = false, string severity = "Moderate") =>
        new() { IsSpcOutlook = true, IsHighlighted = highlighted, Severity = severity };

    [Fact]
    public void RoutineFeedPostsAreRoutine()
    {
        Assert.True(Outlook().IsRoutine);
        Assert.True(new NwsAlert { IsHwo = true, Severity = "Unknown" }.IsRoutine);
        Assert.True(new NwsAlert { IsEro = true, Severity = "Severe" }.IsRoutine);
        Assert.True(new NwsAlert { IsPwpf = true }.IsRoutine);
        Assert.True(new NwsAlert { IsWssi = true }.IsRoutine);
        Assert.True(new NwsAlert { IsWeatherStory = true }.IsRoutine);
        Assert.True(new NwsAlert { IsCpc = true }.IsRoutine);
    }

    [Theory]
    [InlineData("Tornado Warning", "Extreme")]
    [InlineData("Severe Thunderstorm Watch", "Severe")]
    [InlineData("Special Weather Statement", "Minor")]
    public void AnythingIssuedByNwsAlwaysSounds(string evt, string severity)
        => Assert.False(new NwsAlert { Event = evt, Severity = severity }.IsRoutine);

    [Fact]
    public void WhatMattersSounds()
    {
        Assert.False(Outlook(highlighted: true).IsRoutine);
        Assert.False(Outlook(severity: "Extreme").IsRoutine);
        Assert.False(new NwsAlert { IsSpcMcd = true, Severity = "Severe" }.IsRoutine);
        Assert.True(new NwsAlert { IsSpcOutlook = true, MessageType = "Cancel", Severity = "Extreme" }.IsRoutine);
    }

    [Theory]
    [InlineData(0.05, null, true)]   // at the focus
    [InlineData(0.02, null, false)]
    [InlineData(0.02, 0.05, false)]  // went down
    [InlineData(0.02, 0.0, true)]    // went up, still below the focus (0.0 = below 2%)
    public void Highlighted_AtTheFocusOrRising(double now, double? before, bool expected)
    {
        var settings = new SpcSettings { TornadoFocusPercent = 5 };
        OutlookRisk Risk(double? torn) => new(1, 4, "SLGT", "Slight Risk",
            new(true, torn == 0 ? null : torn, null), new(true, null, null), new(true, null, null),
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch.AddDays(1), null, null);

        Assert.Equal(expected, IsHighlighted(Risk(now), before == null ? null : Risk(before), settings));
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)] // setting off: everything sounds, as before
    public async Task SendsDisableNotificationOnlyWhenQuietAndRoutine(bool quiet, bool routine, bool photo, bool expected)
    {
        var capture = new Capture();
        var telegram = new TelegramService(new HttpClient(capture),
            new TelegramSettings { Enabled = true, BotToken = "t", ChatId = "1", QuietUpdates = quiet },
            NullLogger<TelegramService>.Instance);
        var alert = Outlook(highlighted: !routine);
        if (photo) alert.MapImageBytes = [1];

        Assert.True(await telegram.SendAlertAsync(alert));
        Assert.Equal(expected, capture.Body.Contains("disable_notification"));
    }
}
