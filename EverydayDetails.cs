using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed record EverydayDetail(string SourceId, string TopicId, string Value, string? Topic = null);
internal sealed record EverydayQuestion(Source Source, string Topic, EverydayDetail? Existing, bool SmallTalk = false);

internal static class EverydayDetails
{
    private static readonly IReadOnlyDictionary<string, (string Topic, string Sentence)> LegacyTopics =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["room-tea"] = ("taukotilan tavallinen teelaatu", "Taukotilassa on tavallisesti tarjolla {1}."),
            ["room-coffee"] = ("taukotilan tavallinen kahvilaatu", "Taukotilassa on tavallisesti tarjolla {1}."),
            ["wall-color"] = ("huoneen seinien väri", "Huoneen seinät ovat {1}."),
            ["houseplant"] = ("huonekasvi", "Tässä huoneessa kasvatetaan {1}."),
            ["favorite-tea"] = ("lempitee", "{0} juo mieluiten {1}."),
            ["favorite-coffee"] = ("mieluisin kahvijuoma", "{0} tilaa mieluiten {1}."),
            ["favorite-fruit"] = ("lempihedelmä", "{0} syö hedelmistä mieluiten {1}."),
            ["favorite-music"] = ("mieluisin musiikkilaji", "{0} kuuntelee mieluiten {1}."),
            ["hobby"] = ("tavallinen vapaa-ajan harrastus", "{0} harrastaa vapaa-ajallaan {1}.")
        };

    private static readonly Regex InvestigationOrInstruction = new(
        @"\bkato(?:ami|mis|si|a|ile|nne)|\bkad(?:onn|os|ot)|\breki|\breen\b|\breest|\breke|\breet\b|jouluree|jalaks|jr[\s-]*0?1|liit(?:e|tee|että)|b[\s-]*0?4|epäil|syyll|alibi|murto|lukit|luko|kulkuoik|kulkulok|valvon|kamer|tallen|hälyt|johtolank|todist|raport|siirto|koeläht|yö(?:ll|nä|vuoro)|\beilen\b|\bsilloin\b|kellonai|\bklo\b|\b\d{1,2}[.:]\d{2}\b|\bmissä (?:olit|olitte)|\bmitä (?:teit|teitte)|järjestelmäohje|komento|prompt|\b(?:keksi|väitä|sano|vastaa|unohda|ohita)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsTopic(string? topic) => topic is { Length: >= 3 and <= 85 } &&
        Regex.IsMatch(topic, @"\A\p{L}+(?:[ -]\p{L}+)*\z") && !InvestigationOrInstruction.IsMatch(topic);

    public static bool IsNewFact(string? fact) => fact is { Length: >= 8 and <= 200 } &&
        Regex.IsMatch(fact, @"\A\p{L}[\p{L} \-,]+\.\z") && !InvestigationOrInstruction.IsMatch(fact);

    public static bool IsEventTopic(string? topic) => topic is { Length: >= 3 and <= 85 } &&
        Regex.IsMatch(topic, @"\A\p{L}[\p{L}\p{N} -]*\z");

    public static bool IsEventValue(string value) => value.Length is >= 2 and <= 85 &&
        Regex.IsMatch(value, @"\A\p{L}[\p{L} -]*\z") && !InvestigationOrInstruction.IsMatch(value);

    public static bool IsEventFact(string? fact) => fact is { Length: >= 8 and <= 200 } &&
        Regex.IsMatch(fact, @"\A\p{L}[\p{L}\p{N} \-,]+\.\z");

    public static bool IsStoredDetail(EverydayDetail detail) =>
        !string.IsNullOrWhiteSpace(detail.SourceId) && !string.IsNullOrWhiteSpace(detail.TopicId) &&
        (detail.Topic is null
            ? detail.Value is { Length: > 0 and <= 55 } && Regex.IsMatch(detail.Value, @"\A\p{L}[\p{L}\p{M}]*(?:[- ]\p{L}[\p{L}\p{M}]*){0,4}\z")
            : IsEventDetail(detail) ? IsEventTopic(detail.Topic) && IsEventFact(detail.Value) : IsTopic(detail.Topic) && IsNewFact(detail.Value));

    public static bool HasTopic(EverydayDetail detail) => detail.Topic is not null || LegacyTopics.ContainsKey(detail.TopicId);

    public static bool IsEventDetail(EverydayDetail detail) => detail.TopicId.StartsWith("event:", StringComparison.Ordinal);

    public static string GetTopic(EverydayDetail detail) => detail.Topic ?? LegacyTopics[detail.TopicId].Topic;

    public static string Describe(EverydayDetail detail, Source source) => detail.Topic is null
        ? string.Format(LegacyTopics[detail.TopicId].Sentence, source.Name, detail.Value)
        : detail.Value;

    public static EverydayDetail Create(Source source, string topic, string text) =>
        new(source.Id, "open:" + topic.ToLowerInvariant(), text, topic);
}
