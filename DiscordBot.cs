using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed class DiscordBot(
    HttpClient http, string token, string guildId, string publicationChannelId, string questionChannelId,
    Story story, Calendar calendar, QuestionMatcher matcher, InvestigationJournal journal)
{
    private const string CommandName = "mysteeri";
    private const int DiscordMessageLimit = 2000;
    private static readonly Source WorldBackground = new("korvatunturin-arki", "Korvatunturi", "Kylän yleinen arki ja jouluperinteet.");
    private readonly SemaphoreSlim questionSlots = new(4);
    private readonly SemaphoreSlim everydayGate = new(1);
    private readonly IReadOnlyDictionary<string, string> sourceNames = story.Sources.Append(WorldBackground)
        .ToDictionary(source => source.Id, source => source.Name);
    private readonly CharacterAddressing addressing = new(story.Sources);
    private DateOnly? deliveredPublication;
    private bool deliveredIntroduction;

    public async Task<Uri> RegisterAsync(CancellationToken cancellation)
    {
        var application = await SendAsync(HttpMethod.Get, "applications/@me", null, cancellation, authenticate: true);
        var appId = application.GetProperty("id").GetString();
        var command = new
        {
            name = CommandName, type = 1, description = "Tutki joulureen katoamista",
            options = new[]
            {
                new
                {
                    type = 1, name = "kysy", description = "Kysy mysteeristä omin sanoin",
                    options = new object[]
                    {
                        new { type = 3, name = "kysymys", description = "Kirjoita kysymyksesi", required = true, min_length = 1, max_length = 350 },
                        new
                        {
                            type = 3, name = "lähde", description = "Rajaa kysymys halutessasi yhteen todistajaan tai paikkaan",
                            choices = story.Sources.Select(source => new { name = source.Name, value = source.Id })
                        }
                    }
                }
            }
        };
        await SendAsync(HttpMethod.Post, $"applications/{appId}/guilds/{guildId}/commands", command, cancellation, authenticate: true);
        var gateway = await SendAsync(HttpMethod.Get, "gateway/bot", null, cancellation, authenticate: true);
        return new Uri(gateway.GetProperty("url").GetString()!);
    }

    public async Task HandleAsync(JsonElement interaction, CancellationToken cancellation)
    {
        try
        {
            await HandleCommandAsync(interaction, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Älä kirjaa vuorovaikutustunnuksia, avaimia tai kysymystekstiä.
            Console.Error.WriteLine($"Discord-komennon käsittely epäonnistui ({error.GetType().Name}).");
        }
    }

    public async Task RunDailyPublicationsAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    await PublishIntroductionAsync(now, cancellation);
                    await PublishDailyClueAsync(now, cancellation);
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    Console.Error.WriteLine($"Alkutiedon tai luukun julkaisu epäonnistui ({error.GetType().Name}). Yritetään uudelleen.");
                }

                long milliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await Task.Delay(TimeSpan.FromMilliseconds(60_000 - milliseconds % 60_000), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    internal async Task PublishIntroductionAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        if (calendar.IntroductionPublicationYear(now) is not { } year || journal.WasIntroductionPublished(publicationChannelId)) return;

        if (!deliveredIntroduction)
        {
            await PublishMessageAsync(IntroductionForPlayers(), FormattableString.Invariant($"aloitus:{year}"), cancellation);
            deliveredIntroduction = true;
        }

        journal.RecordIntroductionPublication(publicationChannelId);
        Console.WriteLine("Mysteerin alkutieto julkaistiin julkaisukanavalle.");
    }

    internal async Task PublishDailyClueAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        if (calendar.PublicationDate(now) is not { } date || journal.WasPublished(date.Day)) return;

        if (deliveredPublication != date)
        {
            await PublishMessageAsync(story.FormatDoor(date.Day), FormattableString.Invariant($"{date:yyyyMMdd}"), cancellation);
            deliveredPublication = date;
        }

        journal.RecordPublication(date.Day);
        Console.WriteLine($"Luukku {date.Day} julkaistiin julkaisukanavalle.");
    }

    private Task<JsonElement> PublishMessageAsync(string content, string publicationKey, CancellationToken cancellation)
    {
        string nonceKey = $"{publicationChannelId}:{publicationKey}";
        string nonce = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonceKey)).AsSpan(0, 12));
        return SendAsync(HttpMethod.Post, $"channels/{publicationChannelId}/messages", new
        {
            content,
            nonce,
            enforce_nonce = true,
            allowed_mentions = new { parse = Array.Empty<string>() }
        }, cancellation, authenticate: true);
    }

    private string IntroductionForPlayers()
    {
        string content = story.Introduction;
        if (publicationChannelId == questionChannelId) return content;

        string directions = $"\n\nKyselykanava on <#{questionChannelId}>.";
        return content.Length + directions.Length <= DiscordMessageLimit ? content + directions : content;
    }

    private async Task HandleCommandAsync(JsonElement interaction, CancellationToken cancellation)
    {
        if (interaction.GetProperty("type").GetInt32() != 2) return;
        var data = interaction.GetProperty("data");
        if (data.GetProperty("name").GetString() != CommandName) return;

        var interactionToken = interaction.GetProperty("token").GetString();
        var callback = $"interactions/{interaction.GetProperty("id").GetString()}/{interactionToken}/callback";
        string? actualChannel = interaction.TryGetProperty("channel_id", out var id) ? id.GetString() :
            interaction.TryGetProperty("channel", out var channel) ? channel.GetProperty("id").GetString() : null;
        if (!data.TryGetProperty("options", out var commands) || commands.GetArrayLength() == 0 ||
            commands[0].GetProperty("name").GetString() != "kysy")
        {
            await ReplyAsync(callback, $"Alkutieto ja luukut julkaistaan automaattisesti kanavalla <#{publicationChannelId}>.",
                cancellation, ephemeral: true);
            return;
        }
        if (!interaction.TryGetProperty("guild_id", out var guild) || guild.GetString() != guildId || actualChannel != questionChannelId)
        {
            await ReplyAsync(callback, $"Kysymykset esitetään kyselykanavalla <#{questionChannelId}>.", cancellation, ephemeral: true);
            return;
        }

        var command = commands[0];
        var options = command.TryGetProperty("options", out var entries)
            ? entries.EnumerateArray().ToDictionary(entry => entry.GetProperty("name").GetString()!, entry => entry.GetProperty("value"))
            : new Dictionary<string, JsonElement>();
        var sourceId = options.TryGetValue("lähde", out var chosenSource) ? chosenSource.GetString() : null;
        string? question = options.TryGetValue("kysymys", out var entry) ? entry.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(question) || (sourceId is not null && !story.Sources.Any(source => source.Id == sourceId)))
        {
            await ReplyAsync(callback, "Kirjoita kysymys. Voit halutessasi rajata sen yhteen lähteeseen.", cancellation, ephemeral: true);
            return;
        }
        var addressed = addressing.FindRecipients(question);
        if (sourceId is not null && addressed.Length > 0 && !addressed.Contains(sourceId))
        {
            await ReplyAsync(callback, "Valittu lähde ja kysymyksessä puhuteltu hahmo eroavat. Valitse sama hahmo tai jätä `lähde` tyhjäksi.", cancellation, ephemeral: true);
            return;
        }
        if (sourceId is null && addressed.Length > 1)
        {
            await ReplyAsync(callback, "Kysymyksessä on useampi puhuteltu hahmo. Valitse `lähde`-kentästä, kenen haluat vastaavan.", cancellation, ephemeral: true);
            return;
        }
        int day = calendar.OpenThrough(DateTimeOffset.UtcNow);
        await AnswerQuestionAsync(callback, interaction, question, sourceId ?? addressed.SingleOrDefault(), day, cancellation);
    }

    private async Task AnswerQuestionAsync(string callback, JsonElement interaction, string question, string? sourceId, int day, CancellationToken cancellation)
    {
        string questionHeader = $"**Kysymys:** {PlainDiscordText(question)}\n";
        if (sourceId is not null)
            questionHeader += $"**Lähde:** {PlainDiscordText(sourceNames[sourceId])}\n";
        questionHeader += "\n";

        if (day == 0)
        {
            await ReplyAsync(callback, questionHeader + $"Kuulustelut alkavat 1. joulukuuta. Alkutieto julkaistaan kanavalla <#{publicationChannelId}>.", cancellation);
            return;
        }

        if (!interaction.TryGetProperty("member", out var member) || !member.TryGetProperty("user", out var user) ||
            !user.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } userId)
        {
            await ReplyAsync(callback, questionHeader + "Pelaajaa ei voitu tunnistaa. Yritä kysyä uudelleen.", cancellation, ephemeral: true);
            return;
        }

        string interactionId = interaction.GetProperty("id").GetString()!;
        string playerKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{guildId}:{userId}")));
        switch (journal.ReserveQuestion(playerKey, interactionId))
        {
            case QuestionReservation.Duplicate:
                return;
            case QuestionReservation.LimitReached:
                await ReplyAsync(callback, questionHeader + $"Olet saanut nykyisellä kiintiöllä jo {InvestigationJournal.QuestionLimit} vastausta. Uusi kiintiö aukeaa klo {Calendar.QuestionResetHour}.00 Suomen aikaa. Voit edelleen lukea luukut ja osallistua yhteiseen tutkintaan.",
                    cancellation, ephemeral: true);
                return;
            case QuestionReservation.InvalidInteraction:
                await ReplyAsync(callback, questionHeader + "Kysymyksen lähetysaikaa ei voitu tunnistaa. Yritä kysyä uudelleen.", cancellation, ephemeral: true);
                return;
            case QuestionReservation.InProgress:
                await ReplyAsync(callback, questionHeader + "Odota, että botti vastaa aiempiin kysymyksiisi, ja kokeile sitten uudelleen.",
                    cancellation, ephemeral: true);
                return;
        }

        bool delivered = false;
        try { delivered = await AnswerReservedQuestionAsync(callback, interaction, question, questionHeader, sourceId, day, cancellation); }
        finally { journal.FinishQuestion(interactionId, delivered); }
    }

    private async Task<bool> AnswerReservedQuestionAsync(string callback, JsonElement interaction, string question, string questionHeader,
        string? sourceId, int day, CancellationToken cancellation)
    {
        var discoveries = journal.Snapshot();
        var known = discoveries.Where(entry => entry.FactId is null).Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var knownFactIds = discoveries.Where(entry => entry.FactId is not null).Select(entry => entry.Excerpt ? entry.Id : entry.FactId!)
            .Concat((story.Evidence ?? []).SelectMany(section => section.Facts).Where(fact => fact.From.Any(known.Contains)).Select(fact => fact.Id))
            .ToHashSet(StringComparer.Ordinal);
        var clues = story.AvailableClues(sourceId, day, question, known).ToList();
        var availableFacts = clues.ToDictionary(clue => clue.DiscoveryId, story.FactsFor, StringComparer.Ordinal);
        var partial = discoveries.Where(entry => entry.ClueId is not null).ToLookup(entry => entry.ClueId, StringComparer.Ordinal);
        foreach (var clue in story.Doors.SelectMany(door => door.Clues))
        {
            string id = clue.DiscoveryId;
            if (availableFacts.ContainsKey(id) || !partial.Contains(id) || (sourceId is not null && clue.Source != sourceId)) continue;

            var authored = story.FactsFor(clue);
            var foundIds = partial[id].Where(entry => !entry.Excerpt).Select(entry => entry.FactId).ToHashSet(StringComparer.Ordinal);
            var foundFacts = authored.Where(fact => foundIds.Contains(fact.Id)).ToList();
            foreach (var excerpt in partial[id].Where(entry => entry.Excerpt && !foundIds.Contains(entry.FactId)))
            {
                var original = authored.FirstOrDefault(fact => fact.Id == excerpt.FactId);
                string? originalText = original?.Text ?? (authored.Length == 0 && excerpt.FactId == id ? clue.Text : null);
                if (originalText?.Contains(excerpt.Text, StringComparison.Ordinal) == true)
                    foundFacts.Add(new EvidenceFact(excerpt.Id, excerpt.Text, [id], original?.Kind ?? "havainto", original?.When));
            }
            if (foundFacts.Count == 0) continue;
            availableFacts.Add(id, [.. foundFacts]);
            clues.Add(clue with { Id = id, Topic = string.Join(" ", foundFacts.Select(fact => fact.Text)), Text = "" });
        }
        var selectedSource = sourceId is null ? null : story.Sources.Single(source => source.Id == sourceId);
        string? questionType = selectedSource is { Voice: not null } ? BasicInterview.Identify(question, selectedSource) : null;
        var direct = questionType is null ? null : clues.SingleOrDefault(clue => clue.BasicQuestion == questionType);
        var exact = clues.Select(clue => (Clue: clue, Facts: availableFacts[clue.DiscoveryId]))
            .Where(item => item.Facts.Length == 1 && !Regex.IsMatch(item.Facts[0].Text.TrimEnd(), @"[.!?]\s+\p{L}") &&
                IsAuthoredQuestion(question, item.Clue, story.Sources.Single(source => source.Id == item.Clue.Source))).Take(2).ToArray();
        bool greetingOnly = selectedSource is { Voice: not null } && IsGreeting(question, selectedSource);
        Source[] everydaySources = (greetingOnly, selectedSource) switch
        {
            (true, _) or (_, { Id: "arkisto" }) => [],
            (_, { } source) => [source],
            _ => [.. story.Sources.Where(source => source.Id != "arkisto"), WorldBackground]
        };
        string noAnswer = sourceId is null
            ? "En löytänyt tähän vastausta tutkinta-aineistosta. Kokeile nimetä henkilö, paikka tai esine."
            : !string.IsNullOrWhiteSpace(selectedSource?.Voice)
                ? "*Kuulustelusta ei saatu tarkempaa tietoa.*"
                : "Tällä lähteellä ei ole kysymykseen vastausta. Kokeile samaa kysymystä jättämällä `lähde` tyhjäksi, niin etsin muualtakin.";
        if (clues.Count == 0 && !greetingOnly && everydaySources.Length == 0)
        {
            await ReplyAsync(callback, questionHeader + noAnswer, cancellation);
            return false;
        }
        if (!questionSlots.Wait(0))
        {
            await ReplyAsync(callback, questionHeader + "Kirjaamo käsittelee parhaillaan muita kysymyksiä. Kokeile hetken päästä uudelleen.", cancellation, ephemeral: true);
            return false;
        }

        try
        {
            await SendAsync(HttpMethod.Post, callback, new { type = 5 }, cancellation);
            string answer;
            bool answered = false;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                string? addressedCharacter = selectedSource?.Voice is not null ? selectedSource.Name : null;
                Clue[] matched = [];
                ReplyFact[] excerpts = [];
                StoryCompletion? completion = null;
                if (!greetingOnly)
                {
                    var selection = await matcher.FindCluesAsync(question, clues.ToArray(), sourceNames, deadline.Token, addressedCharacter, availableFacts);
                    matched = story.WithoutRepeatedFacts(selection.Clues, availableFacts);
                    excerpts = selection.Excerpts;
                    if (matched.Length == 0 && direct is not null) matched = [direct];
                    if (exact is [var authorized])
                    {
                        if (matched.Length == 0) matched = [authorized.Clue];
                        if (matched.Contains(authorized.Clue) && !excerpts.Any(item => item.Clue == authorized.Clue))
                            excerpts = [.. excerpts, new ReplyFact(authorized.Clue, authorized.Facts[0], knownFactIds.Contains(authorized.Facts[0].Id))];
                    }

                    var eligibleClues = selectedSource is null ? matched.AsEnumerable() : clues;
                    completion = await CompleteStoryDetailAsync(question, eligibleClues, availableFacts, deadline.Token);
                    if (matched.Length == 0 && completion is null)
                    {
                        var expanded = await FindParaphrasedCluesAsync(question, sourceId, day, known, clues, availableFacts, deadline.Token);
                        if (expanded.Length > 0)
                        {
                            selection = await matcher.FindCluesAsync(question, expanded, sourceNames, deadline.Token, addressedCharacter, availableFacts);
                            matched = story.WithoutRepeatedFacts(selection.Clues, availableFacts);
                            excerpts = selection.Excerpts;
                            completion = await CompleteStoryDetailAsync(question, expanded, availableFacts, deadline.Token);
                        }
                    }
                    if (completion is { } extra && !matched.Contains(extra.Candidate.Clue))
                        matched = [extra.Candidate.Clue, .. matched.Take(1)];
                }
                var parts = matched.Length == 0 && !greetingOnly ? [] :
                    await ComposeAnswerAsync(question, selectedSource, matched, availableFacts, knownFactIds, known, completion, excerpts, deadline.Token);
                if (parts.Length == 0 && everydaySources.Length > 0)
                    parts = await AnswerEverydayQuestionAsync(question, everydaySources, deadline.Token);
                else if (parts.Any(part => part.Partial) && everydaySources.Length > 0)
                {
                    try
                    {
                        var supplemental = await AnswerEverydayQuestionAsync(question, everydaySources, deadline.Token,
                            parts.Select(part => part.Text).ToArray());
                        parts = [.. parts, .. supplemental];
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested)
                    {
                        Console.Error.WriteLine($"Arkisen osavastauksen muodostus epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                if (parts.Length == 0 && matched.Length > 0)
                    Console.WriteLine("Haussa löytyi aiheeseen liittyvä vihje ilman kysymykseen vastaavaa tietoa.");
                answer = parts.Length == 0 ? noAnswer : RecordAnswer(parts, sourceId, DiscordMessageLimit - questionHeader.Length);
                answered = parts.Length > 0;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Kysymyksen luokittelu epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
                answer = "Kuulustelu keskeytyi tekniseen häiriöön. Kokeile hetken päästä uudelleen.";
            }

            var applicationId = interaction.GetProperty("application_id").GetString();
            var interactionToken = interaction.GetProperty("token").GetString();
            await SendAsync(HttpMethod.Patch, $"webhooks/{applicationId}/{interactionToken}/messages/@original", new
            {
                content = questionHeader + answer, allowed_mentions = new { parse = Array.Empty<string>() }
            }, cancellation);
            return answered;
        }
        finally { questionSlots.Release(); }
    }

    private sealed record AnswerPart(string Source, string Text, Discovery[] Revealed, bool Partial = false);
    private sealed record StoryCompletion(DetailCandidate Candidate, EverydayDetail Detail, bool AlreadyKnown);

    private async Task<Clue[]> FindParaphrasedCluesAsync(string question, string? sourceId, int day, IReadOnlySet<string> known,
        List<Clue> available, Dictionary<string, EvidenceFact[]> facts, CancellationToken cancellation)
    {
        var fullIds = available.Where(clue => clue.Text.Length > 0).Select(clue => clue.DiscoveryId).ToHashSet(StringComparer.Ordinal);
        if (!story.Doors.SelectMany(door => door.Clues).Any(clue => clue.SearchTerms is not null &&
            (sourceId is null || clue.Source == sourceId) && !fullIds.Contains(clue.DiscoveryId))) return [];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        string? paraphrase;
        try { paraphrase = await matcher.RephraseSearchAsync(question, deadline.Token); }
        catch (Exception error) when (!cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Vihjehaun uusi sanamuoto epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
            return [];
        }
        if (paraphrase is null) return [];

        var expanded = story.AvailableClues(sourceId, day, question, known, paraphrase)
            .Where(clue => !fullIds.Contains(clue.DiscoveryId)).ToArray();
        foreach (var clue in expanded) facts[clue.DiscoveryId] = story.FactsFor(clue);
        return expanded;
    }

    private async Task<StoryCompletion?> CompleteStoryDetailAsync(
        string question, IEnumerable<Clue> clues, IReadOnlyDictionary<string, EvidenceFact[]> availableFacts, CancellationToken cancellation)
    {
        var candidates = clues.SelectMany(clue => (clue.Details ?? []).Join(availableFacts[clue.DiscoveryId],
            rule => rule.AnchorFact, fact => fact.Id, (rule, fact) => new DetailCandidate(clue, rule, fact))).ToArray();
        if (candidates.Length == 0) return null;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await everydayGate.WaitAsync(deadline.Token);
            try
            {
                var memoryIds = candidates.Select(candidate => candidate.MemoryId).ToHashSet(StringComparer.Ordinal);
                var remembered = journal.SnapshotEverydayDetails().Where(item => memoryIds.Contains(item.TopicId))
                    .ToDictionary(item => item.TopicId, StringComparer.Ordinal);
                var selected = await matcher.CompleteStoryDetailAsync(question, candidates, sourceNames, remembered, deadline.Token);
                if (selected is null) return null;
                var candidate = selected.Candidate;
                if (remembered.TryGetValue(candidate.MemoryId, out var existing)) return new StoryCompletion(candidate, existing, true);

                if (!EverydayDetails.IsEventValue(selected.Value) || !candidate.Rule.ValuePattern().IsMatch(selected.Value))
                {
                    Console.WriteLine("Ehdotettu yksityiskohta ei täyttänyt tarinan ehtoja.");
                    return null;
                }
                string text = candidate.Rule.Template.Replace("{0}", selected.Value, StringComparison.Ordinal);
                if (!EverydayDetails.IsEventFact(text)) return null;

                deadline.Token.ThrowIfCancellationRequested();
                var detail = journal.RecordEverydayDetail(new EverydayDetail(candidate.Clue.Source, candidate.MemoryId, text, candidate.Rule.Topic));
                return new StoryCompletion(candidate, detail, false);
            }
            finally { everydayGate.Release(); }
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Tarinan yksityiskohdan täydentäminen epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
            return null;
        }
    }

    private async Task<AnswerPart[]> AnswerEverydayQuestionAsync(string question, Source[] sources,
        CancellationToken cancellation, string[]? answered = null)
    {
        await everydayGate.WaitAsync(cancellation);
        EverydayQuestion? everyday;
        EverydayDetail? detail = null;
        try
        {
            var sourceIds = sources.Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
            var remembered = journal.SnapshotEverydayDetails()
                .Where(item => sourceIds.Contains(item.SourceId) && !EverydayDetails.IsEventDetail(item) && EverydayDetails.HasTopic(item)).ToArray();
            everyday = await matcher.IdentifyEverydayQuestionAsync(question, sources, remembered, cancellation, answered);
            if (everyday is null) return [];

            if (everyday.Existing is { } existing) detail = existing;
            else if (!everyday.SmallTalk)
            {
                string? fact = await matcher.InventEverydayFactAsync(everyday, remembered, cancellation);
                if (fact is null) return [];
                cancellation.ThrowIfCancellationRequested();
                detail = journal.RecordEverydayDetail(EverydayDetails.Create(everyday.Source, everyday.Topic, fact));
            }
        }
        finally { everydayGate.Release(); }

        var source = everyday.Source;
        ReplyFact[] facts = [];
        if (detail is not null)
        {
            var clue = new Clue(source.Id, everyday.Topic, EverydayDetails.Describe(detail, source), StoryUse: "background");
            facts = [new ReplyFact(clue, null, everyday.Existing is not null, Invented: true)];
        }
        var reply = await WriteAnswerAsync(question, source, facts, greetingOnly: everyday.SmallTalk, cancellation);
        return reply is null ? [] : [new AnswerPart(source.Id, reply.Text, [])];
    }

    private async Task<AnswerPart[]> ComposeAnswerAsync(string question, Source? selectedSource, Clue[] matched,
        IReadOnlyDictionary<string, EvidenceFact[]> availableFacts, IReadOnlySet<string> knownFacts, IReadOnlySet<string> knownClues,
        StoryCompletion? completion, ReplyFact[] excerpts,
        CancellationToken cancellation)
    {
        if (selectedSource is not null)
            return await ComposeSourceAsync(question, selectedSource, matched.Where(clue => clue.Source == selectedSource.Id).ToArray(),
                availableFacts, knownFacts, knownClues, completion, excerpts, cancellation);

        var parts = await Task.WhenAll(matched.GroupBy(clue => clue.Source).Select(group =>
            ComposeSourceAsync(question, story.Sources.Single(source => source.Id == group.Key), group.ToArray(),
                availableFacts, knownFacts, knownClues, completion, excerpts, cancellation)));
        return parts.SelectMany(group => group).ToArray();
    }

    private async Task<AnswerPart[]> ComposeSourceAsync(string question, Source source, Clue[] clues,
        IReadOnlyDictionary<string, EvidenceFact[]> availableFacts, IReadOnlySet<string> knownFacts, IReadOnlySet<string> knownClues,
        StoryCompletion? completion, ReplyFact[] excerpts,
        CancellationToken cancellation)
    {
        var facts = clues.SelectMany(clue =>
        {
            var evidence = availableFacts[clue.DiscoveryId];
            var fullText = new ReplyFact(clue, null, knownClues.Contains(clue.DiscoveryId));
            if (evidence.Length == 0) return [fullText];

            var structured = evidence.Select(fact => new ReplyFact(clue, fact, knownFacts.Contains(fact.Id)));
            return source.Voice is null && clue.Text.Length > 0 && evidence.All(fact => fact.Text != clue.Text)
                ? structured.Append(fullText) : structured;
        }).DistinctBy(item => (IsStructured: item.Fact is not null, Id: item.Fact?.Id ?? item.Clue.DiscoveryId)).ToArray();

        ReplyFact? detailAnchor = null;
        if (completion is { } extra && extra.Candidate.Clue.Source == source.Id)
        {
            var addition = new Clue(source.Id, extra.Candidate.Rule.Topic, extra.Detail.Value, StoryUse: "background");
            var fact = new EvidenceFact(extra.Detail.TopicId, extra.Detail.Value, [], "sallittu tapahtuman yksityiskohta");
            facts = [.. facts, new ReplyFact(addition, fact, extra.AlreadyKnown, Invented: true)];
            detailAnchor = new ReplyFact(extra.Candidate.Clue, extra.Candidate.Anchor, knownFacts.Contains(extra.Candidate.Anchor.Id));
        }

        var directExcerpts = excerpts.Where(item => clues.Contains(item.Clue)).ToArray();
        var reply = await WriteAnswerAsync(question, source, facts, greetingOnly: clues.Length == 0, cancellation, directExcerpts);
        if (reply is null) return [];
        var revealed = reply.Revealed.Where(item => !item.Invented && item.Fact?.Id.StartsWith("excerpt:", StringComparison.Ordinal) != true).ToList();
        if (detailAnchor is not null && (reply.Support ?? reply.Revealed).Any(item => item.Invented) && !revealed.Contains(detailAnchor))
            revealed.Add(detailAnchor);
        return [new AnswerPart(source.Id, reply.Text, revealed.Select(SaveFact).ToArray(), reply.Partial)];
    }

    private async Task<CharacterReply?> WriteAnswerAsync(string question, Source source, ReplyFact[] facts,
        bool greetingOnly, CancellationToken cancellation, ReplyFact[]? excerpts = null)
    {
        bool character = !string.IsNullOrWhiteSpace(source.Voice);
        var avoid = character ? journal.RecentReplies(source.Id).ToList() : [];
        ReplyFact[] shownInReply = [];
        bool partial = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            for (int attempt = 0; attempt < (character ? 3 : 1); attempt++)
            {
                var reply = await matcher.WriteReplyAsync(question, source, facts, avoid, deadline.Token, greetingOnly);
                if (reply is null) break;
                shownInReply = reply.Revealed;
                partial = reply.Partial;
                if (reply.Text.Length == 0) break;
                string text = PlainDiscordText(reply.Text);
                if (!character || journal.TryRecordCharacterReply(source.Id, text))
                    return reply with { Text = text };
                if (!avoid.Contains(text, StringComparer.Ordinal)) avoid.Add(text);
            }
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested || error is OperationCanceledException)
        {
            Console.Error.WriteLine($"Vastauksen muotoilu tai toistotarkistus epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
        }

        if (greetingOnly || facts.Length == 0) return null;
        var supported = facts.Where(item => item.Invented).Concat(excerpts ?? []).Concat(shownInReply)
            .DistinctBy(item => (item.Clue.DiscoveryId, item.Fact?.Id)).ToArray();

        if (supported.Length == 0)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                supported = await matcher.FindAnswerFactsAsync(question, source, facts, cancellation);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Vahvistetun osavastauksen haku epäonnistui. {QuestionMatcher.DescribeFailure(error)}");
                return null;
            }
        }

        string fallback = "*Lähteen aineistosta*";
        var shown = new List<ReplyFact>();
        foreach (var item in supported)
        {
            string text = PlainDiscordText(item.Text);
            if (text.Length == 0 || fallback.Length + 1 + text.Length > 1000) continue;
            fallback += "\n" + text;
            shown.Add(item);
        }
        if (shown.Count == 0) return null;
        Console.WriteLine("Näytettiin vahvistettu tieto repliikin sijaan.");
        return new CharacterReply(fallback, [.. shown], partial);
    }

    private string RecordAnswer(AnswerPart[] parts, string? displayedSource, int availableLength)
    {
        string Heading(string sourceId) => sourceId == displayedSource ? "" : $"**{PlainDiscordText(sourceNames[sourceId])}**\n";
        string answer = string.Join("\n\n", parts.GroupBy(part => part.Source).Select(group =>
            Heading(group.Key) + string.Join("\n\n", group.Select(part => part.Text))));
        string first = Heading(parts[0].Source) + parts[0].Text;
        if (answer.Length > availableLength)
        {
            parts = [parts[0]];
            answer = first;
        }

        try { journal.Record(parts.SelectMany(part => part.Revealed)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            const string warning = "\n\n**Botti ei saanut tallennettua vihjettä. Kysy uudelleen myöhemmin.**";
            Console.Error.WriteLine($"Vihjeen tallennus epäonnistui ({error.GetType().Name}).");
            return (answer.Length + warning.Length <= availableLength ? answer : first) + warning;
        }
        return answer;
    }

    private static string PlainDiscordText(string text) => Regex.Replace(text.ReplaceLineEndings(" "), @"[\\`*_~|<>\[\]]", @"\$0");

    private static bool IsAuthoredQuestion(string question, Clue clue, Source source)
    {
        string text = BasicInterview.WithoutAddress(question, source);
        return Regex.Matches(clue.Topic, @"(?:^|(?<=[.!?])\s+)([^?]+)\?")
            .Any(match => string.Equals(BasicInterview.WithoutAddress(match.Groups[1].Value.Trim(), source), text, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGreeting(string question, Source source)
    {
        string firstName = source.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        string name = $"(?:{Regex.Escape(source.Name)}|{Regex.Escape(firstName)})";
        const string greeting = CharacterAddressing.GreetingWords;
        return Regex.IsMatch(question, $@"^(?:{greeting}(?:[,\s]+{name})?|{name}[:,\s]+{greeting})[\s!.?]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private Discovery SaveClue(Clue clue) => new(clue.DiscoveryId, $"**{sourceNames[clue.Source]}**\n{clue.Text}");

    private Discovery SaveFact(ReplyFact item)
    {
        string clueId = item.Clue.DiscoveryId;
        if (item.Excerpt is { } excerpt)
        {
            string factId = item.Fact?.Id ?? clueId;
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(excerpt)));
            return new($"excerpt:{hash}:{factId}:{clueId}", excerpt, factId, clueId, Excerpt: true);
        }
        return item.Fact is not { } fact ? SaveClue(item.Clue)
            : new($"fact:{fact.Id}:{clueId}", $"**{sourceNames[item.Clue.Source]}**\n{fact.Text}", fact.Id, clueId);
    }

    private Task<JsonElement> ReplyAsync(string callback, string text, CancellationToken cancellation, bool ephemeral = false) =>
        SendAsync(HttpMethod.Post, callback, new { type = 4, data = Message(text, ephemeral) }, cancellation);

    private static object Message(string text, bool ephemeral = false) => new
    {
        content = text, allowed_mentions = new { parse = Array.Empty<string>() }, flags = ephemeral ? 64 : 0
    };

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellation, bool authenticate = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (authenticate) request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        // Vain rekisteröinnin GET-kutsut tarvitsevat vastauksen rungon.
        return method == HttpMethod.Get ? await response.Content.ReadFromJsonAsync<JsonElement>(cancellation) : default;
    }
}
