using System.Globalization;

namespace NwsAlertBot.Models;

public class NwsAlert
{
    public string Id { get; set; } = "";
    public string Event { get; set; } = "";
    public string Headline { get; set; } = "";
    public string Description { get; set; } = "";
    public string Instruction { get; set; } = "";
    public string AreaDesc { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Urgency { get; set; } = "";
    public string Certainty { get; set; } = "";
    public string SenderName { get; set; } = "";
    public string MessageType { get; set; } = "";
    public DateTimeOffset Sent { get; set; }
    public DateTimeOffset? Expires { get; set; }

    /// <summary>When the forecast period starts, if that isn't the issue time (e.g. a Day 2 outlook). Shown only by the glance layout.</summary>
    public DateTimeOffset? ValidFrom { get; set; }

    public DateTimeOffset? Ends { get; set; }

    /// <summary>Raw GeoJSON geometry string from the NWS feature. Null when the alert carries no polygon.</summary>
    public string? GeometryJson { get; set; }

    /// <summary>UGC zone/county codes from the alert's geocode block (e.g. ["MNZ083", "MNC013"]).</summary>
    public List<string> GeocodeUgc { get; set; } = new();

    /// <summary>VTEC action code parsed from parameters.VTEC (e.g. "NEW", "CON", "EXT", "CAN", "EXP"). Null when no VTEC string is present.</summary>
    public string? VtecAction { get; set; }

    /// <summary>3-letter WFO code from the VTEC string, K-prefix stripped (e.g. "MPX"). Null when no VTEC string is present.</summary>
    public string? VtecWfo { get; set; }

    /// <summary>2-letter VTEC phenomena code (e.g. "HT" for heat, "TO" for tornado, "SV" for severe thunderstorm). Null when no VTEC string is present.</summary>
    public string? VtecPhenomena { get; set; }

    /// <summary>1-letter VTEC significance code (e.g. "W" for warning, "A" for watch, "Y" for advisory). Null when no VTEC string is present.</summary>
    public string? VtecSignificance { get; set; }

    /// <summary>VTEC event tracking number. Null when no VTEC string is present.</summary>
    public int? VtecEtn { get; set; }

    /// <summary>Identifies one NWS event across its updates, e.g. "FFC.TO.W.5.2026". Null when no VTEC string is present.</summary>
    public string? VtecEventKey => VtecEtn is { } etn ? $"{VtecWfo}.{VtecPhenomena}.{VtecSignificance}.{etn}.{Sent.Year}" : null;

    /// <summary>NWS damage tag on a tornado, severe thunderstorm or flash flood warning: "CONSIDERABLE", "DESTRUCTIVE" or "CATASTROPHIC". Null when there is none.</summary>
    public string? DamageThreat { get; set; }

    /// <summary>AFOS PIL from parameters.AWIPSidentifier (e.g. "SPSMPX"). Used to build IEM autoplot #217 image URLs for non-VTEC products like SPS.</summary>
    public string? AfosId { get; set; }

    /// <summary>WMO identifier from parameters.WMOidentifier (e.g. "WWUS83 KMPX 011045"). First 6 chars are the WMO routing code used in IEM product IDs.</summary>
    public string? WmoIdentifier { get; set; }

    /// <summary>Mapbox static map image URL populated by MapService before posting. Null when map generation is disabled or geometry is unavailable.</summary>
    public string? MapImageUrl { get; set; }

    /// <summary>Downloaded bytes of the map image, populated by SocialMediaOrchestrator once before all platforms post. Null when no image URL or download failed.</summary>
    public byte[]? MapImageBytes { get; set; }

    /// <summary>Link to the full alert detail record. Null when no such link is available. Included by every platform (via FormatPost, PushoverService.BuildBody, or PlatformHelpers.BuildSmsText) whenever it fits and isn't already duplicated in Instruction/HwoText.</summary>
    public string? DetailsUrl { get; set; }

    /// <summary>True when this alert was synthesized by SpcOutlookService rather than fetched from the NWS API.</summary>
    public bool IsSpcOutlook { get; set; }

    /// <summary>True when this alert was synthesized by SpcMcdService (SPC Mesoscale Discussion).</summary>
    public bool IsSpcMcd { get; set; }

    /// <summary>True when this alert was synthesized by HwoService (Hazardous Weather Outlook). Text-only — no map image.</summary>
    public bool IsHwo { get; set; }

    /// <summary>Pre-cleaned full HWO product text (teletype header/UGC/line-wrap formatting stripped). Only set when IsHwo is true.</summary>
    public string? HwoText { get; set; }

    /// <summary>True when this alert was synthesized by WpcEroService (WPC Excessive Rainfall Outlook).</summary>
    public bool IsEro { get; set; }

    /// <summary>True when this alert was synthesized by WpcPwpfService (WPC Probabilistic Winter Precipitation Forecast).</summary>
    public bool IsPwpf { get; set; }

    /// <summary>True when this alert was synthesized by WpcWssiService (WPC Winter Storm Severity Index).</summary>
    public bool IsWssi { get; set; }

    /// <summary>True when this alert was synthesized by WeatherStoryService (a local WFO's Weather Story graphic). The graphic is carried in MapImageUrl/MapImageBytes; the forecaster caption is in Instruction.</summary>
    public bool IsWeatherStory { get; set; }

    /// <summary>True when this alert was synthesized by CpcHazardsService (CPC Day 8-14 Hazards Outlook).</summary>
    public bool IsCpc { get; set; }

    /// <summary>The bot's own feed this came from, named as in the Include* settings. Null for NWS alerts. Add new feeds here.</summary>
    public string? FeedName => this switch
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

    /// <summary>PWPF only: the highest accumulation threshold (inches) that met Pwpf.MinProbabilityPercent — the one that triggered the post.</summary>
    public double PwpfThreshold { get; set; }

    /// <summary>PWPF only: the probability contour band (1/5/10/20…95) at PwpfThreshold.</summary>
    public int PwpfBand { get; set; }

    /// <summary>Time zone used to format Valid/Expires on SPC outlook posts. Set from Spc.TimeZone config.</summary>
    public TimeZoneInfo? DisplayTimeZone { get; set; }

    /// <summary>The product's own name for the glance layout's credit line (e.g. "SPC Mesoscale Discussion 1405"). Null uses Event.</summary>
    public string? ProductName { get; set; }

    /// <summary>SPC outlook only: tornado risk is at or above Spc.TornadoFocusPercent, unknown, or rising.</summary>
    public bool IsHighlighted { get; set; }

    /// <summary>
    /// True for a post that can arrive without a sound. Only the bot's own feed posts qualify: anything
    /// issued by NWS always sounds, so this can't silence a warning. Mesoscale discussions, highlighted
    /// outlooks and Extreme-severity posts sound too, unless the post is announcing that the risk dropped.
    /// </summary>
    public bool IsRoutine =>
        (IsSpcOutlook || IsHwo || IsEro || IsPwpf || IsWssi || IsWeatherStory || IsCpc)
        && !IsHighlighted
        && (MessageType == "Cancel" || !Severity.Equals("Extreme", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True for posts whose Headline is written to be the whole answer in a phone notification, with
    /// Instruction as short supporting text. Platforms with a title show Headline there.
    /// </summary>
    public bool IsGlance => IsSpcOutlook || IsSpcMcd;

    /// <summary>
    /// Formats a social media post. Truncates to fit within the given character limit.
    /// </summary>
    /// <param name="maxLength">The platform's character limit.</param>
    /// <param name="headlineInTitle">The platform already shows Headline as a title, so glance posts leave it out of the body.</param>
    public string FormatPost(int maxLength = 500, bool headlineInTitle = false)
    {
        if (IsGlance) return FormatGlance(maxLength, headlineInTitle);

        // Use headline if available, otherwise build from parts
        string header = !string.IsNullOrWhiteSpace(Headline)
            ? Headline
            : $"{Event} issued for {AreaDesc}";

        string issuedLine;
        string expiresLine = "";
        var expiresAt = Ends ?? Expires;

        if (DisplayTimeZone != null)
        {
            issuedLine = $"\nIssued: {TimeZoneInfo.ConvertTime(Sent, DisplayTimeZone):ddd MMM d h:mm tt}";
            if (expiresAt.HasValue)
                expiresLine = $"\nExpires: {TimeZoneInfo.ConvertTime(expiresAt.Value, DisplayTimeZone):ddd MMM d h:mm tt}";
        }
        else
        {
            issuedLine = $"\nIssued: {Sent.ToLocalTime():ddd MMM d h:mm tt zzz}";
            if (expiresAt.HasValue)
                expiresLine = $"\nExpires: {expiresAt.Value.ToLocalTime():ddd MMM d h:mm tt zzz}";
        }

        string issuedBy = !string.IsNullOrWhiteSpace(SenderName)
            ? $"\nIssued by: {SenderName}"
            : "";

        // Weather Story: a forecaster's title + caption with a graphic. Skip the Issued/Expires/
        // Issued-by lines (stories are "current until replaced") so short platforms keep the caption.
        if (IsWeatherStory)
        {
            string story = $"🗒️ {header}";
            if (!string.IsNullOrWhiteSpace(Instruction))
                story += $"\n\n{Instruction}";
            if (!string.IsNullOrWhiteSpace(DetailsUrl))
            {
                string withDetails = story + $"\n\nDetails: {DetailsUrl}";
                if (withDetails.Length <= maxLength)
                    story = withDetails;
            }
            return story.Length > maxLength ? story[..(maxLength - 3)] + "..." : story;
        }

        string prefix = IsHwo
            ? "📋 "
            : MessageType?.ToLower() switch
            {
                "cancel" => "✅ CANCELLED: ",
                "update" => "🔄 UPDATE: ",
                _        => "⚠️ "
            };

        string body = $"{prefix}{header}{issuedLine}{expiresLine}{issuedBy}";

        if (IsHwo)
        {
            // HWO has no separate "instruction" field — the full cleaned product text
            // is the entire payload of the post. Always include it; the truncation
            // step below handles platforms with a character limit.
            if (!string.IsNullOrWhiteSpace(HwoText))
                body += $"\n\n{HwoText}";
        }
        else
        {
            // Append instruction if it fits
            if (!string.IsNullOrWhiteSpace(Instruction))
            {
                string withInstruction = body + $"\n\n{Instruction}";
                if (withInstruction.Length <= maxLength)
                    body = withInstruction;
            }
        }

        // Append the details link, unless ERO/PWPF already baked it into Instruction.
        if (!string.IsNullOrWhiteSpace(DetailsUrl) && !body.Contains(DetailsUrl, StringComparison.Ordinal))
        {
            string withDetails = body + $"\n\nDetails: {DetailsUrl}";
            if (withDetails.Length <= maxLength)
                body = withDetails;
        }

        // Truncate with ellipsis if still over limit
        if (body.Length > maxLength)
            body = body[..(maxLength - 3)] + "...";

        return body;
    }

    /// <summary>
    /// Glance layout: headline, supporting text and time first, housekeeping after. Each later part is
    /// added only if it fits whole, so a short platform loses the housekeeping, never the numbers.
    /// </summary>
    private string FormatGlance(int maxLength, bool headlineInTitle)
    {
        string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, DisplayTimeZone ?? TimeZoneInfo.Local)
            .ToString("ddd h:mm tt", CultureInfo.InvariantCulture);

        string body = headlineInTitle ? "" : $"{(MessageType == "Cancel" ? "✅" : "⚠️")} {Headline}";
        void Append(string separator, string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string added = body.Length == 0 ? text : body + separator + text;
            if (added.Length <= maxLength) body = added;
        }

        Append("\n", Instruction);
        if ((Ends ?? Expires) is { } until)
            Append("\n", ValidFrom is { } from && from - Sent > TimeSpan.FromHours(1)
                ? $"Valid {Local(from)} to {Local(until)}"
                : $"Until {Local(until)}");
        Append("\n\n", DetailsUrl);
        Append("\n\n", $"{ProductName ?? Event}, issued {Local(Sent)}");
        if (IsSpcOutlook)
            Append("\n", "Images generated via Iowa State University (https://mesonet.agron.iastate.edu/)");

        return body.Length > maxLength ? body[..(maxLength - 3)] + "..." : body;
    }

}
