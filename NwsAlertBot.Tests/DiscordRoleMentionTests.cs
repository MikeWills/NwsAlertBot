using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NwsAlertBot.Config;
using NwsAlertBot.Models;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class DiscordRoleMentionTests
{
    private const string UrlA = "https://discord.com/api/webhooks/1/a";
    private const string UrlB = "https://discord.com/api/webhooks/2/b";

    private static readonly DiscordRoleSettings Roles = new() { Tornado = "11", Warnings = "22", Watches = "33" };

    private static NwsAlert Alert(string evt = "Tornado Warning", string action = "NEW", string messageType = "Alert",
        int etn = 5, string? threat = null, string phenomena = "TO", string significance = "W") => new()
    {
        Event = evt, AreaDesc = "Hall, GA", Headline = evt + " issued", MessageType = messageType, Severity = "Extreme",
        Sent = DateTimeOffset.UnixEpoch, VtecAction = action, VtecWfo = "FFC", VtecPhenomena = phenomena,
        VtecSignificance = significance, VtecEtn = etn, DamageThreat = threat,
    };

    private sealed class Capture : HttpMessageHandler
    {
        public readonly List<(string Url, string Body)> Sent = new();
        public HttpStatusCode Status = HttpStatusCode.NoContent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (Sent) Sent.Add((request.RequestUri!.ToString(), body));
            return new HttpResponseMessage(Status) { Content = new StringContent("") };
        }
        public string? LastContent(string url = UrlA)
        {
            var root = JsonDocument.Parse(Sent.Last(s => s.Url == url).Body).RootElement;
            return root.TryGetProperty("content", out var c) ? c.GetString() : null;
        }
    }

    private static DiscordService Service(Capture capture, DiscordSettings? settings = null) =>
        new(new HttpClient(capture),
            settings ?? new DiscordSettings { Enabled = true, Servers = [new() { WebhookUrl = UrlA, Roles = Roles }] },
            NullLogger<DiscordService>.Instance);

    [Theory]
    [InlineData("Tornado Warning", "11,22")]
    [InlineData("Tornado Watch", "11,33")]
    [InlineData("Severe Thunderstorm Warning", "22")]
    [InlineData("Severe Thunderstorm Watch", "33")]
    [InlineData("Wind Advisory", "")]
    [InlineData("Special Weather Statement", "")]
    [InlineData("SPC Day 1 Convective Outlook", "")]
    public void RolesFollowTheEventName(string evt, string expected)
        => Assert.Equal(expected, string.Join(",", DiscordService.RoleIdsFor(evt, Roles)));

    [Theory]
    [InlineData("Tornado Warning", "11,22,44")]
    [InlineData("Wind Advisory", "44")]
    [InlineData("SPC Day 1 Convective Outlook", "44")]
    public void AllMatchesEveryEvent(string evt, string expected)
        => Assert.Equal(expected, string.Join(",", DiscordService.RoleIdsFor(evt,
            new() { Tornado = "11", Warnings = "22", Watches = "33", All = "44" })));

    [Theory]
    [InlineData("", true)]        // the bot's own feeds leave it blank on a new post
    [InlineData("Update", false)]
    [InlineData("Cancel", false)] // e.g. "Risk dropped"
    public async Task AllMentionsForNewFeedPostsOnly(string messageType, bool pings)
    {
        var capture = new Capture();
        var settings = new DiscordSettings { Enabled = true, Servers = [new() { WebhookUrl = UrlA, Roles = new() { All = "44" } }] };
        await Service(capture, settings).PostAlertAsync(new NwsAlert
            { IsSpcOutlook = true, Event = "SPC Day 1 Convective Outlook", Headline = "TODAY: Tornado 5%", MessageType = messageType });
        Assert.Equal(pings ? "<@&44> TODAY: Tornado 5%" : null, capture.LastContent());
    }

    [Fact]
    public void BlankAndInvalidRoleIdsAreSkipped()
        => Assert.Equal(["22"], DiscordService.RoleIdsFor("Tornado Warning", new() { Tornado = "@Tornado", Warnings = " 22 " }));

    [Fact]
    public async Task MentionIsOutsideTheEmbedAndLimitedToTheConfiguredRoles()
    {
        var capture = new Capture();
        Assert.True(await Service(capture).PostAlertAsync(Alert()));

        // The title follows the mention so the phone notification says what happened, not just "@Tornado".
        Assert.Equal("<@&11> <@&22> Tornado Warning — Hall, GA", capture.LastContent());
        var mentions = JsonDocument.Parse(capture.Sent[0].Body).RootElement.GetProperty("allowed_mentions");
        Assert.Empty(mentions.GetProperty("parse").EnumerateArray());
        Assert.Equal(["11", "22"], mentions.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!));
    }

    [Fact]
    public async Task MentionIsSentWithAMapImageToo()
    {
        var capture = new Capture();
        var alert = Alert();
        alert.MapImageBytes = [1];
        Assert.True(await Service(capture).PostAlertAsync(alert));
        Assert.Contains("allowed_mentions", capture.Sent[0].Body);
        Assert.Contains("Tornado Warning", capture.Sent[0].Body);
    }

    [Theory]
    [InlineData("CON", "Update")]
    [InlineData("EXT", "Update")]
    [InlineData("CON", "Alert")] // NWS labels some continuing watches "Alert"
    [InlineData("CAN", "Cancel")]
    [InlineData("EXP", "Update")]
    [InlineData("EXP", "Alert")]
    [InlineData("UPG", "Cancel")]
    public async Task OnlyTheFirstPostOfAnEventPings(string action, string messageType)
    {
        var capture = new Capture();
        var service = Service(capture);
        await service.PostAlertAsync(Alert());
        await service.PostAlertAsync(Alert(action: action, messageType: messageType));
        Assert.Equal(2, capture.Sent.Count);
        Assert.Null(capture.LastContent());
    }

    [Theory]
    [InlineData("CAN", "Cancel")]
    [InlineData("EXP", "Update")]
    [InlineData("UPG", "Alert")]
    public async Task EndingsNeverPingEvenWhenSeenFirst(string action, string messageType)
    {
        var capture = new Capture();
        await Service(capture).PostAlertAsync(Alert(action: action, messageType: messageType));
        Assert.Null(capture.LastContent());
    }

    [Fact]
    public async Task AnUpdateSeenFirstPings() // the original was replaced between two polls
    {
        var capture = new Capture();
        await Service(capture).PostAlertAsync(Alert(action: "CON", messageType: "Update"));
        Assert.NotNull(capture.LastContent());
    }

    [Fact]
    public async Task ADifferentEventOrAnAddedAreaPings()
    {
        var capture = new Capture();
        var service = Service(capture);
        await service.PostAlertAsync(Alert());
        await service.PostAlertAsync(Alert(etn: 6));
        Assert.NotNull(capture.LastContent());
        await service.PostAlertAsync(Alert(action: "EXA"));
        Assert.NotNull(capture.LastContent());
    }

    [Fact]
    public async Task AWorseDamageThreatPingsOnce()
    {
        var capture = new Capture();
        var service = Service(capture);
        await service.PostAlertAsync(Alert());
        foreach (var (threat, pings) in new[] { ("CONSIDERABLE", true), ("CONSIDERABLE", false), ("CATASTROPHIC", true), ("CONSIDERABLE", false), ("CATASTROPHIC", false) })
        {
            await service.PostAlertAsync(Alert(action: "CON", messageType: "Update", threat: threat));
            Assert.Equal(pings, capture.LastContent() != null);
        }
    }

    [Fact]
    public async Task AFailedPingIsTriedAgainOnTheNextUpdate()
    {
        var capture = new Capture { Status = HttpStatusCode.InternalServerError };
        var service = Service(capture);
        Assert.False(await service.PostAlertAsync(Alert()));
        capture.Status = HttpStatusCode.NoContent;
        await service.PostAlertAsync(Alert(action: "CON", messageType: "Update"));
        Assert.NotNull(capture.LastContent());
    }

    [Theory]
    [InlineData("Alert", true)]
    [InlineData("Update", false)]
    [InlineData("Cancel", false)]
    public async Task WithoutVtecTheMessageTypeDecides(string messageType, bool pings)
    {
        var capture = new Capture();
        await Service(capture).PostAlertAsync(new NwsAlert { Event = "Civil Danger Warning", MessageType = messageType });
        Assert.Equal(pings, capture.LastContent() != null);
    }

    [Fact]
    public async Task WebhookUrlsKeepPostingWithoutMentions_AndServersWinsForADuplicate()
    {
        var capture = new Capture();
        var settings = new DiscordSettings
        {
            Enabled = true,
            WebhookUrls = ["YOUR_DISCORD_WEBHOOK_URL", "", UrlA, UrlB],
            Servers = [new() { WebhookUrl = UrlA, Roles = Roles }],
        };
        Assert.True(await Service(capture, settings).PostAlertAsync(Alert()));
        Assert.Equal([UrlA, UrlB], capture.Sent.Select(s => s.Url).Order());
        Assert.NotNull(capture.LastContent(UrlA));
        Assert.Null(capture.LastContent(UrlB));
        Assert.DoesNotContain("allowed_mentions", capture.Sent.Single(s => s.Url == UrlB).Body);
    }

    [Fact]
    public void DamageThreatIsReadFromTheAlertParameters()
    {
        static string? Read(string json) => NwsAlertService.ParseDamageThreat(JsonDocument.Parse(json).RootElement);
        Assert.Equal("CONSIDERABLE", Read("""{"tornadoDamageThreat":["CONSIDERABLE"]}"""));
        Assert.Equal("DESTRUCTIVE", Read("""{"thunderstormDamageThreat":["DESTRUCTIVE"]}"""));
        Assert.Equal("CATASTROPHIC", Read("""{"flashFloodDamageThreat":["CATASTROPHIC"]}"""));
        Assert.Null(Read("""{"windThreat":["RADAR INDICATED"],"tornadoDamageThreat":[]}"""));
    }

    [Fact]
    public void ConfigWarningsNameBadRoleIdsAndServersWithoutAUrl()
    {
        var warnings = ConfigReport.DiscordWarnings(new DiscordSettings
        {
            Enabled = true,
            Servers = [new() { WebhookUrl = UrlA, Roles = new() { Watches = "@Watches", Warnings = "22", All = "@All" } }, new() { Roles = Roles }],
        });
        Assert.Equal(3, warnings.Count);
        Assert.Contains("Roles.Watches", warnings[0]);
        Assert.Contains("Roles.All", warnings[1]);
        Assert.Contains("WebhookUrl", warnings[2]);
        Assert.DoesNotContain(warnings, w => w.Contains("discord.com")); // the URL is a secret
        Assert.Empty(ConfigReport.DiscordWarnings(new DiscordSettings { Servers = [new()] })); // disabled
    }
}
