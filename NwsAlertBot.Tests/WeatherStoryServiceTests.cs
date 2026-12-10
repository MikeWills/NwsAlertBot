using NwsAlertBot.Models;
using NwsAlertBot.Services;
using static NwsAlertBot.Services.WeatherStoryService;

namespace NwsAlertBot.Tests;

public class WeatherStoryServiceTests
{
    // Trimmed from the live MPX feed (2026-12-10). Note the root element is a bare <xml version="1.0">
    // (not an XML declaration), entry 3 is long expired, and entry 2 has StartTime == EndTime.
    private const string Feed = """
        <xml version="1.0">
          <head>
            <product concise-name="graphicast"><creation-date>2026-12-09T22:17:47.394Z</creation-date></product>
            <source><credit>http://www.weather.gov/mpx</credit><production-center>Twin Cities/Chanhassen, MN</production-center></source>
          </head>
          <graphicasts>
            <graphicast>
              <StartTime>1791811740</StartTime><EndTime>1793214000</EndTime>
              <graphicNumber>3</graphicNumber><order>3</order>
              <title><![CDATA[Weekly NWR Test Postponed]]></title>
              <description><![CDATA[Expired entry.]]></description>
              <FullImage>https://www.weather.gov/images/mpx/wxstory/Tab3FileL.png</FullImage>
            </graphicast>
            <graphicast>
              <StartTime>1796854380</StartTime><EndTime>1796940780</EndTime>
              <graphicNumber>4</graphicNumber><order>4</order>
              <title><![CDATA[Weekend Snowfall Potential]]></title>
              <description>
                <![CDATA[Chances for a mix of rain and snow continue.
                Some uncertainty remains. ]]>
              </description>
              <FullImage>https://www.weather.gov/images/mpx/wxstory/Tab4FileL.png</FullImage>
            </graphicast>
            <graphicast>
              <StartTime>1796854020</StartTime><EndTime>1796940420</EndTime>
              <graphicNumber>1</graphicNumber><order>1</order>
              <title><![CDATA[4-Day Forecast]]></title>
              <description><![CDATA[Patchy light drizzle.]]></description>
              <FullImage>https://www.weather.gov/images/mpx/wxstory/Tab1FileL.png</FullImage>
            </graphicast>
            <graphicast>
              <StartTime>1792230960</StartTime><EndTime>1792230960</EndTime>
              <graphicNumber>2</graphicNumber><order>2</order>
              <title><![CDATA[Zero-length]]></title>
              <description><![CDATA[Start equals end.]]></description>
              <FullImage>https://www.weather.gov/images/mpx/wxstory/Tab2FileL.png</FullImage>
            </graphicast>
          </graphicasts>
        </xml>
        """;

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1796863718);

    [Fact]
    public void ParseFeed_KeepsOnlyCurrentStories_SortedByOrder()
    {
        var feed = ParseFeed(Feed, Now);

        Assert.Equal(new[] { 1, 4 }, feed.Stories.Select(s => s.GraphicNumber));
    }

    [Fact]
    public void ParseFeed_ReadsFieldsAndOffice()
    {
        var feed = ParseFeed(Feed, Now);
        var s = feed.Stories[1];

        Assert.Equal("Twin Cities/Chanhassen, MN", feed.OfficeName);
        Assert.Equal("Weekend Snowfall Potential", s.Title);
        Assert.Equal("https://www.weather.gov/images/mpx/wxstory/Tab4FileL.png", s.ImageUrl);
        Assert.Equal(1796854380, s.StartTime);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796940780), s.EndsUtc);
    }

    [Fact]
    public void ParseFeed_CollapsesWhitespaceInDescription()
    {
        var s = ParseFeed(Feed, Now).Stories[1];

        Assert.Equal("Chances for a mix of rain and snow continue. Some uncertainty remains.", s.Description);
    }

    [Fact]
    public void ParseFeed_EndTimeIsExclusive()
    {
        var atEnd = DateTimeOffset.FromUnixTimeSeconds(1796940420);

        Assert.DoesNotContain(ParseFeed(Feed, atEnd).Stories, s => s.GraphicNumber == 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml at all")]
    [InlineData("<html><body>Forbidden</body></html>")]
    public void ParseFeed_GarbageInput_ReturnsEmpty(string body)
        => Assert.Empty(ParseFeed(body, Now).Stories);

    [Fact]
    public void ParseFeed_SkipsEntryWithoutImageOrTimes()
    {
        const string xml = """
            <xml version="1.0"><graphicasts>
              <graphicast><title>No image</title><StartTime>1</StartTime><EndTime>9999999999</EndTime><graphicNumber>1</graphicNumber></graphicast>
              <graphicast><title>No times</title><FullImage>https://x/y.png</FullImage><graphicNumber>2</graphicNumber></graphicast>
            </graphicasts></xml>
            """;

        Assert.Empty(ParseFeed(xml, Now).Stories);
    }

    [Fact]
    public void BuildAlert_SetsKeyImageAndFlags()
    {
        var feed = ParseFeed(Feed, Now);
        var alert = BuildAlert("MPX", feed.OfficeName, feed.Stories[1], TimeZoneInfo.Utc);

        Assert.Equal("WXSTORY-MPX-4-1796854380", alert.Id);
        Assert.True(alert.IsWeatherStory);
        Assert.Equal("Weather Story", alert.Event);
        Assert.Equal("Weekend Snowfall Potential", alert.Headline);
        Assert.Equal("https://www.weather.gov/images/mpx/wxstory/Tab4FileL.png", alert.MapImageUrl);
        Assert.Equal("https://www.weather.gov/mpx/weatherstory", alert.DetailsUrl);
        Assert.Equal("National Weather Service Twin Cities/Chanhassen, MN", alert.SenderName);
    }

    [Fact]
    public void BuildAlert_NewIssuanceInSameSlot_GetsNewId()
    {
        var a = new WeatherStory(4, 1000, 2000, 4, "T", "D", "https://x/y.png");
        var b = a with { StartTime = 1500 };

        Assert.NotEqual(BuildAlert("MPX", null, a, TimeZoneInfo.Utc).Id, BuildAlert("MPX", null, b, TimeZoneInfo.Utc).Id);
    }

    [Fact]
    public void FormatPost_ShortPlatform_KeepsTitleAndCaption()
    {
        var feed = ParseFeed(Feed, Now);
        var alert = BuildAlert("MPX", feed.OfficeName, feed.Stories[1], TimeZoneInfo.Utc);

        var post = alert.FormatPost(280);

        Assert.True(post.Length <= 280);
        Assert.Contains("Weekend Snowfall Potential", post);
        Assert.Contains("Chances for a mix of rain and snow continue.", post);
        Assert.DoesNotContain("Issued by", post);
        Assert.DoesNotContain("⚠️", post);
    }
}
