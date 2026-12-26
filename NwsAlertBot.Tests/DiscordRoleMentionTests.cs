using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NwsAlertBot.Config;
using NwsAlertBot.Models;
using NwsAlertBot.Services;

namespace NwsAlertBot.Tests;

public class DiscordRoleMentionTests
{
    private const string UrlA = "https://discord.com/api/webhooks/1/a";
    private const string UrlB = "https://discord.com/api/webhooks/2/b";

    private static readonly Dictionary<string, List<string>> Tags = new() { ["Tornado *"] = ["11"], ["* Warning"] = ["22"], ["* Watch"] = ["33"] };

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
            settings ?? new DiscordSettings { Enabled = true, Servers = [new() { WebhookUrl = UrlA, Tags = Tags }] },
            NullLogger<DiscordService>.Instance);

    private static string Ids(NwsAlert alert, Dictionary<string, List<string>> tags) =>
        string.Join(",", DiscordService.RoleIdsFor(alert, tags));

    [Theory]
    [InlineData("Tornado Warning", "11,22")]
    [InlineData("Tornado Watch", "11,33")]
    [InlineData("Severe Thunderstorm Warning", "22")]
    [InlineData("Wind Advisory", "")] // not listed, so no tag
    public void EveryMatchingTagApplies(string evt, string expected)
        => Assert.Equal(expected, Ids(new() { Event = evt }, Tags));

    [Theory]
    [InlineData("Tornado Warning", true)]
    [InlineData("tornado warning", true)]
    [InlineData("Tornado", false)] // a name without * must match in full
    [InlineData("*", true)]
    [InlineData("*Warning", true)]
    [InlineData("* Watch", false)]
    [InlineData("Torn.do Warning", false)] // only * is special
    public void TagNamesMatchTheEventName(string name, bool matches)
        => Assert.Equal(matches ? "1" : "", Ids(new() { Event = "Tornado Warning" }, new() { [name] = ["1"] }));

    [Fact]
    public void FeedsMatchByTheirIncludeName()
    {
        void Check(string name, NwsAlert alert)
        {
            alert.Event = "whatever";
            Assert.Equal("1", Ids(alert, new() { [name] = ["1"] }));
        }
        Check("SpcOutlooks", new() { IsSpcOutlook = true });
        Check("SpcMcd", new() { IsSpcMcd = true });
        Check("Hwo", new() { IsHwo = true });
        Check("Ero", new() { IsEro = true });
        Check("Pwpf", new() { IsPwpf = true });
        Check("Wssi", new() { IsWssi = true });
        Check("WeatherStory", new() { IsWeatherStory = true });
        Check("Cpc", new() { IsCpc = true });
    }

    [Fact]
    public void ATagCanBeSeveralRoles_WithoutRepeatsBlanksOrBadIds()
        => Assert.Equal("22,44", Ids(new() { Event = "Tornado Warning" },
            new() { ["Tornado Warning"] = [" 22 ", "44"], ["* Warning"] = ["22"], ["Tornado *"] = [], ["*"] = ["@Alerts", ""] }));

    [Fact]
    public void TagsLoadFromTheConfigFile()
    {
        using var json = new MemoryStream("""{"Discord":{"Servers":[{"WebhookUrl":"u","Tags":{"* Warning":["22","44"],"SpcMcd":"33"}}]}}"""u8.ToArray());
        var discord = new ConfigurationBuilder().AddJsonStream(json).Build().GetSection("Discord").Get<DiscordSettings>()!;
        Assert.Equal(["22", "44"], discord.Servers[0].Tags["* Warning"]);

        // Without the brackets .NET loads an empty list, so say so instead of never mentioning.
        discord.Enabled = true;
        Assert.Contains("SpcMcd", Assert.Single(ConfigReport.DiscordWarnings(discord)));
    }

    [Theory]
    [InlineData("", true)]        // the bot's own feeds leave it blank on a new post
    [InlineData("Update", false)]
    [InlineData("Cancel", false)] // e.g. "Risk dropped"
    public async Task FeedPostsMentionOnlyWhenNew(string messageType, bool pings)
    {
        var capture = new Capture();
        var settings = new DiscordSettings { Enabled = true, Servers = [new() { WebhookUrl = UrlA, Tags = new() { ["SpcOutlooks"] = ["44"] } }] };
        await Service(capture, settings).PostAlertAsync(new NwsAlert
            { IsSpcOutlook = true, Event = "SPC Day 1 Convective Outlook", Headline = "TODAY: Tornado 5%", MessageType = messageType });
        Assert.Equal(pings ? "<@&44> TODAY: Tornado 5%" : null, capture.LastContent());
    }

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
            Servers = [new() { WebhookUrl = UrlA, Tags = Tags }],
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
            Servers = [new() { WebhookUrl = UrlA, Tags = new() { ["* Watch"] = ["@Watches"], ["* Warning"] = ["22", "33"] } }, new() { Tags = Tags }],
        });
        Assert.Equal(2, warnings.Count);
        Assert.Contains("* Watch", warnings[0]);
        Assert.Contains("WebhookUrl", warnings[1]);
        Assert.DoesNotContain(warnings, w => w.Contains("discord.com")); // the URL is a secret
        Assert.Empty(ConfigReport.DiscordWarnings(new DiscordSettings { Servers = [new()] })); // disabled
    }
}
