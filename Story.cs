using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed record Source(string Id, string Name, string Description, string? Voice = null, string[]? AddressForms = null);
internal sealed record Clue(string Source, string Topic, string Text, string[][]? SearchTerms = null, bool RequiresSearch = false,
    string? Id = null, string? BasicQuestion = null, string? StoryUse = null, DetailRule[]? Details = null)
{
    public string DiscoveryId => Id ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Source}\n{Topic}")));
}
internal sealed record Door(int Day, string Title, string Text, Clue[] Clues);
internal sealed record EvidenceFact(string Id, string Text, string[] From, string Kind = "havainto", string? When = null);
internal sealed record EvidenceSection(string Title, EvidenceFact[] Facts);
internal sealed record DetailRule(string Id, string AnchorFact, string Topic, string Guidance, string Template, string Pattern)
{
    public Regex ValuePattern() => new(@"\A(?:" + Pattern + @")\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
}
internal sealed record DetailCandidate(Clue Clue, DetailRule Rule, EvidenceFact Anchor)
{
    public string MemoryId => $"event:{Clue.DiscoveryId}:{Rule.Id}";
}
internal sealed record Story(string Title, string Intro, Source[] Sources, Door[] Doors, EvidenceSection[]? Evidence = null)
{
    public static Story Load(string path)
    {
        var story = JsonSerializer.Deserialize<Story>(File.ReadAllText(path), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Tarinatiedosto on tyhjä.");
        if (story.Doors.Length != 24 || !story.Doors.Select(door => door.Day).SequenceEqual(Enumerable.Range(1, 24)))
            throw new InvalidDataException("Tarinatiedostossa pitää olla luukut 1–24 järjestyksessä.");

        var ids = story.Sources.Select(source => source.Id).ToHashSet();
        var characterIds = story.Sources.Where(source => !string.IsNullOrWhiteSpace(source.Voice)).Select(source => source.Id).ToHashSet();
        var clues = story.Doors.SelectMany(door => door.Clues).ToArray();
        if (ids.Count != story.Sources.Length || ids.Count is < 1 or > 25 || !ids.Contains("arkisto") ||
            story.Sources.Any(source => string.IsNullOrWhiteSpace(source.Name) || source.AddressForms?.Any(string.IsNullOrWhiteSpace) == true) ||
            clues.Select(clue => clue.DiscoveryId).Distinct(StringComparer.Ordinal).Count() != clues.Length ||
            clues.Any(clue => !ids.Contains(clue.Source) || (clue.Id is not null && string.IsNullOrWhiteSpace(clue.Id)) ||
                (clue.RequiresSearch && clue.SearchTerms is null) || clue.SearchTerms is { Length: 0 } ||
                clue.SearchTerms?.Any(group => group.Length == 0 || group.Any(term => Normalize(term).Length == 0)) == true))
            throw new InvalidDataException("Tarkista tarinatiedoston lähteet ja vihjeiden lähdeviitteet.");

        var basics = clues.Where(clue => clue.BasicQuestion is not null).ToArray();
        if (basics.Any(clue => !characterIds.Contains(clue.Source) || !BasicInterview.IsSupported(clue.BasicQuestion!)) ||
            basics.Select(clue => (clue.Source, clue.BasicQuestion)).Distinct().Count() != basics.Length)
            throw new InvalidDataException("Tarkista hahmojen peruskysymysten tunnisteet.");

        if (story.Introduction.Length > 2000 || story.Doors.Any(door => story.FormatDoor(door.Day).Length > 2000) ||
            clues.Any(clue => clue.Text.Length > 900) ||
            story.Sources.Any(source => source.Name.Length is < 1 or > 100 || source.Id.Length is < 1 or > 100))
            throw new InvalidDataException("Tarinatiedoston teksti ylittää Discordin enimmäispituuden.");

        var clueIds = clues.Select(clue => clue.DiscoveryId).ToHashSet(StringComparer.Ordinal);
        var evidence = (story.Evidence ?? []).SelectMany(section => section.Facts).ToArray();
        if (evidence.Select(fact => fact.Id).Distinct(StringComparer.Ordinal).Count() != evidence.Length ||
            story.Evidence?.Any(section => string.IsNullOrWhiteSpace(section.Title) || section.Facts.Length == 0 ||
            section.Facts.Any(fact => string.IsNullOrWhiteSpace(fact.Id) || string.IsNullOrWhiteSpace(fact.Text) || fact.Text.Length > 900 || fact.From.Length == 0 ||
                fact.From.Any(id => !clueIds.Contains(id)))) == true)
            throw new InvalidDataException("Tarkista havaintojen aiheotsikot, tekstit ja vihjeviitteet.");

        var evidenceById = evidence.ToDictionary(fact => fact.Id, StringComparer.Ordinal);
        foreach (var clue in clues.Where(clue => clue.Details is not null))
        {
            var details = clue.Details!;
            if (details.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Contains(':') ||
                !EverydayDetails.IsEventTopic(rule.Topic) || string.IsNullOrWhiteSpace(rule.Guidance) ||
                string.IsNullOrWhiteSpace(rule.Template) || !rule.Template.Contains("{0}", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(rule.Pattern) || string.IsNullOrWhiteSpace(rule.AnchorFact) ||
                !evidenceById.TryGetValue(rule.AnchorFact, out var fact) || !fact.From.Contains(clue.DiscoveryId)) ||
                details.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != details.Length)
                throw new InvalidDataException($"Tarkista vihjeen {clue.DiscoveryId} täydennyssäännöt.");
            foreach (var rule in details) _ = rule.ValuePattern();
        }

        return story;
    }

    public EvidenceFact[] FactsFor(Clue clue) => (Evidence ?? []).SelectMany(section => section.Facts)
        .Where(fact => fact.From.Contains(clue.DiscoveryId, StringComparer.Ordinal)).ToArray();

    public Clue[] WithoutRepeatedFacts(IEnumerable<Clue> clues, IReadOnlyDictionary<string, EvidenceFact[]>? availableFacts = null)
    {
        var candidates = clues.Select(clue => (Clue: clue, Facts: availableFacts?.GetValueOrDefault(clue.DiscoveryId) ?? FactsFor(clue))).ToArray();
        var covered = new HashSet<EvidenceFact>();
        return candidates.Where((candidate, index) =>
        {
            if (candidate.Facts.Length > 0 && (candidate.Facts.All(covered.Contains) ||
                candidates.Skip(index + 1).Any(later => later.Facts.Length > candidate.Facts.Length && candidate.Facts.All(later.Facts.Contains))))
                return false;
            covered.UnionWith(candidate.Facts);
            return true;
        }).Select(candidate => candidate.Clue).ToArray();
    }

    public string Introduction => $"**{Title}**\n{Intro}\n\n" +
        string.Join('\n', Sources.Select(source => $"- **{source.Name}** · {source.Description}")) +
        $"\n\nPäivän luukku julkaistaan julkaisukanavalla klo {Calendar.DailyPublicationHour}.00 Suomen aikaa. Kysy omin sanoin komennolla `/mysteeri kysy`. Voit halutessasi valita hahmon tai paikan. " +
        $"Tarkalla kysymyksellä voit löytää vihjeen etuajassa. Jokaisella pelaajalla on {InvestigationJournal.QuestionLimit} onnistunutta kysymystä päivässä. Kiintiö vaihtuu klo {Calendar.QuestionResetHour}.00 Suomen aikaa. Pitäkää itse kirjaa löydöistänne.";

    public string FormatDoor(int day)
    {
        var door = Doors[day - 1];
        string text = door.Day == 24 ? $"||{door.Text}||" : door.Text;
        return $"**Luukku {door.Day} · {door.Title}**\n{text}";
    }

    public Clue[] AvailableClues(string? sourceId, int openThrough, string question, IReadOnlySet<string>? known = null,
        string? paraphrase = null)
    {
        if (openThrough < 1) return [];
        string normalizedQuestion = Normalize(question);
        string? alternative = paraphrase is null ? null : Normalize(paraphrase);
        return Doors.SelectMany(door => door.Clues.Where(clue => (sourceId is null || clue.Source == sourceId) &&
            ((door.Day <= openThrough && !clue.RequiresSearch) || known?.Contains(clue.DiscoveryId) == true ||
                MatchesNormalizedQuestion(clue, normalizedQuestion, alternative))))
            .ToArray();
    }

    private static bool MatchesNormalizedQuestion(Clue clue, string question, string? paraphrase) =>
        clue.SearchTerms?.All(group => group.Any(term => question.Contains(Normalize(term), StringComparison.Ordinal) ||
            (paraphrase is not null && !term.Any(char.IsDigit) && paraphrase.Contains(Normalize(term), StringComparison.Ordinal)))) == true;

    private static string Normalize(string value) => new(value.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}

internal sealed class Calendar(int year, int? previewDay)
{
    internal const int QuestionResetHour = 5;
    internal const int DailyPublicationHour = 19;
    private static readonly TimeZoneInfo Helsinki = TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");

    internal static DateOnly QuestionQuotaDate(DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Helsinki).DateTime.AddHours(-QuestionResetHour));

    public int? IntroductionPublicationYear(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Helsinki);
        return !previewDay.HasValue && local.Year == year && local.Month == 12 && local.Day <= 24 ? year : null;
    }

    public DateOnly? PublicationDate(DateTimeOffset now)
    {
        if (previewDay.HasValue) return null;
        var local = TimeZoneInfo.ConvertTime(now, Helsinki);
        return local.Year == year && local.Month == 12 && local.Day <= 24 && local.Hour >= DailyPublicationHour
            ? DateOnly.FromDateTime(local.DateTime) : null;
    }

    public int OpenThrough(DateTimeOffset now)
    {
        if (previewDay is int day) return day;
        var local = TimeZoneInfo.ConvertTime(now, Helsinki);
        if (local.Year < year || (local.Year == year && local.Month < 12)) return 0;
        return local.Year > year ? 24 : Math.Min(local.Day, 24);
    }
}
