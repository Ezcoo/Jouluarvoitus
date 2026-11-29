using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed class DiscordBot(
    HttpClient http, string token, string guildId, string channelId,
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

    public async Task<Uri> RegisterAsync(CancellationToken cancellation)
    {
        var application = await SendAsync(HttpMethod.Get, "applications/@me", null, cancellation, authenticate: true);
        var appId = application.GetProperty("id").GetString();
        var command = new
        {
            name = CommandName, type = 1, description = "Tutki joulureen katoamista",
            options = new object[]
            {
                new { type = 1, name = "aloitus", description = "Lue lähtötilanne ja katso tutkinnan kohteet" },
                new
                {
                    type = 1, name = "luukku", description = "Lue päivän tai aiemman päivän aineisto",
                    options = new[] { new { type = 4, name = "päivä", description = "Luukun numero (oletuksena uusin)", min_value = 1, max_value = 24 } }
                },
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

    private async Task HandleCommandAsync(JsonElement interaction, CancellationToken cancellation)
    {
        if (interaction.GetProperty("type").GetInt32() != 2) return;
        var data = interaction.GetProperty("data");
        if (data.GetProperty("name").GetString() != CommandName) return;

        var interactionToken = interaction.GetProperty("token").GetString();
        var callback = $"interactions/{interaction.GetProperty("id").GetString()}/{interactionToken}/callback";
        string? actualChannel = interaction.TryGetProperty("channel_id", out var id) ? id.GetString() :
            interaction.TryGetProperty("channel", out var channel) ? channel.GetProperty("id").GetString() : null;
        if (!interaction.TryGetProperty("guild_id", out var guild) || guild.GetString() != guildId || actualChannel != channelId)
        {
            await ReplyAsync(callback, $"Mysteerin pelikanava on <#{channelId}>.", cancellation, ephemeral: true);
            return;
        }

        var command = data.GetProperty("options")[0];
        var options = command.TryGetProperty("options", out var entries)
            ? entries.EnumerateArray().ToDictionary(entry => entry.GetProperty("name").GetString()!, entry => entry.GetProperty("value"))
            : new Dictionary<string, JsonElement>();
        int day = calendar.OpenThrough(DateTimeOffset.UtcNow);
        switch (command.GetProperty("name").GetString())
        {
            case "aloitus":
                await ReplyAsync(callback, story.Introduction, cancellation);
                break;
            case "luukku":
                int requestedDay = options.TryGetValue("päivä", out var chosenDay) ? chosenDay.GetInt32() : Math.Max(day, 1);
                await ReplyAsync(callback, story.OpenDoor(requestedDay, day), cancellation);
                break;
            case "kysy":
                var sourceId = options.TryGetValue("lähde", out var chosenSource) ? chosenSource.GetString() : null;
                var question = options["kysymys"].GetString()!.Trim();
                if (question.Length == 0 || (sourceId is not null && !story.Sources.Any(source => source.Id == sourceId)))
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
                await AnswerQuestionAsync(callback, interaction, question, sourceId ?? addressed.SingleOrDefault(), day, cancellation);
                break;
            default:
                await ReplyAsync(callback, "Valitse `/mysteeri aloitus`, `/mysteeri luukku` tai `/mysteeri kysy`.", cancellation, ephemeral: true);
                break;
        }
    }

    private async Task AnswerQuestionAsync(string callback, JsonElement interaction, string question, string? sourceId, int day, CancellationToken cancellation)
    {
        string questionHeader = "**Kysymys:** " + PlainDiscordText(question) + "\n\n";

        if (day == 0)
        {
            await ReplyAsync(callback, questionHeader + "Kuulustelut alkavat 1. joulukuuta. Lähtötilanteen saat komennolla `/mysteeri aloitus`.", cancellation);
            return;
        }

        var discoveries = journal.Snapshot();
        var known = discoveries.Where(entry => entry.FactId is null).Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var knownFactIds = discoveries.Where(entry => entry.FactId is not null).Select(entry => entry.FactId!)
            .Concat((story.Evidence ?? []).SelectMany(section => section.Facts).Where(fact => fact.From.Any(known.Contains)).Select(fact => fact.Id))
            .ToHashSet(StringComparer.Ordinal);
        var clues = story.AvailableClues(sourceId, day, question, known).ToList();
        var availableFacts = clues.ToDictionary(clue => clue.DiscoveryId, story.FactsFor, StringComparer.Ordinal);
        var partial = discoveries.Where(entry => entry.ClueId is not null).ToLookup(entry => entry.ClueId, StringComparer.Ordinal);
        foreach (var clue in story.Doors.SelectMany(door => door.Clues))
        {
            string id = clue.DiscoveryId;
            if (availableFacts.ContainsKey(id) || !partial.Contains(id) || (sourceId is not null && clue.Source != sourceId)) continue;

            var foundIds = partial[id].Select(entry => entry.FactId).ToHashSet(StringComparer.Ordinal);
            var foundFacts = story.FactsFor(clue).Where(fact => foundIds.Contains(fact.Id)).ToArray();
            if (foundFacts.Length == 0) continue;
            availableFacts.Add(id, foundFacts);
            clues.Add(clue with { Id = id, Topic = string.Join(" ", foundFacts.Select(fact => fact.Text)), Text = "" });
        }
        var selectedSource = sourceId is null ? null : story.Sources.Single(source => source.Id == sourceId);
        string? questionType = selectedSource is { Voice: not null } ? BasicInterview.Identify(question, selectedSource) : null;
        var direct = questionType is null ? null : clues.SingleOrDefault(clue => clue.BasicQuestion == questionType);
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
                : $"**{sourceNames[sourceId]}**\nTällä lähteellä ei ole kysymykseen vastausta. Kokeile samaa kysymystä jättämällä `lähde` tyhjäksi, niin etsin muualtakin.";
        if (clues.Count == 0 && !greetingOnly && everydaySources.Length == 0)
        {
            await ReplyAsync(callback, questionHeader + noAnswer, cancellation);
            return;
        }
        if (!questionSlots.Wait(0))
        {
            await ReplyAsync(callback, questionHeader + "Kirjaamo käsittelee parhaillaan muita kysymyksiä. Kokeile hetken päästä uudelleen.", cancellation, ephemeral: true);
            return;
        }

        try
        {
            await SendAsync(HttpMethod.Post, callback, new { type = 5 }, cancellation);
            string answer;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                string? addressedCharacter = selectedSource?.Voice is not null ? selectedSource.Name : null;
                Clue[] matched = [];
                StoryCompletion? completion = null;
                if (!greetingOnly)
                {
                    matched = story.WithoutRepeatedFacts(await matcher.FindCluesAsync(question, clues.ToArray(), sourceNames, deadline.Token,
                        addressedCharacter, availableFacts), availableFacts);
                    if (matched.Length == 0 && direct is not null) matched = [direct];

                    var eligibleClues = selectedSource is null ? matched.AsEnumerable() : clues;
                    completion = await CompleteStoryDetailAsync(question, eligibleClues, availableFacts, deadline.Token);
                    if (matched.Length == 0 && completion is null)
                    {
                        var expanded = await FindParaphrasedCluesAsync(question, sourceId, day, known, clues, availableFacts, deadline.Token);
                        if (expanded.Length > 0)
                        {
                            matched = story.WithoutRepeatedFacts(await matcher.FindCluesAsync(question, expanded, sourceNames, deadline.Token,
                                addressedCharacter, availableFacts), availableFacts);
                            completion = await CompleteStoryDetailAsync(question, expanded, availableFacts, deadline.Token);
                        }
                    }
                    if (completion is { } extra && !matched.Contains(extra.Candidate.Clue))
                        matched = [extra.Candidate.Clue, .. matched.Take(1)];
                }
                var parts = matched.Length == 0 && !greetingOnly ? [] :
                    await ComposeAnswerAsync(question, selectedSource, matched, availableFacts, knownFactIds, known, completion, deadline.Token);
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
                    Console.WriteLine("Vihje löytyi, mutta siitä ei saatu kysymykseen tuettua vastausta.");
                answer = parts.Length == 0 ? noAnswer : RecordAnswer(parts, DiscordMessageLimit - questionHeader.Length);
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
        StoryCompletion? completion,
        CancellationToken cancellation)
    {
        if (selectedSource is not null)
            return await ComposeSourceAsync(question, selectedSource, matched.Where(clue => clue.Source == selectedSource.Id).ToArray(),
                availableFacts, knownFacts, knownClues, completion, cancellation);

        var parts = await Task.WhenAll(matched.GroupBy(clue => clue.Source).Select(group =>
            ComposeSourceAsync(question, story.Sources.Single(source => source.Id == group.Key), group.ToArray(),
                availableFacts, knownFacts, knownClues, completion, cancellation)));
        return parts.SelectMany(group => group).ToArray();
    }

    private async Task<AnswerPart[]> ComposeSourceAsync(string question, Source source, Clue[] clues,
        IReadOnlyDictionary<string, EvidenceFact[]> availableFacts, IReadOnlySet<string> knownFacts, IReadOnlySet<string> knownClues,
        StoryCompletion? completion,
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

        var reply = await WriteAnswerAsync(question, source, facts, greetingOnly: clues.Length == 0, cancellation);
        if (reply is null) return [];
        var revealed = reply.Revealed.Where(item => !item.Invented).ToList();
        if (detailAnchor is not null && reply.Revealed.Any(item => item.Invented) && !revealed.Contains(detailAnchor))
            revealed.Add(detailAnchor);
        return [new AnswerPart(source.Id, reply.Text, revealed.Select(SaveFact).ToArray(), reply.Partial)];
    }

    private async Task<CharacterReply?> WriteAnswerAsync(string question, Source source, ReplyFact[] facts,
        bool greetingOnly, CancellationToken cancellation)
    {
        bool character = !string.IsNullOrWhiteSpace(source.Voice);
        var avoid = character ? journal.RecentReplies(source.Id).ToList() : [];
        ReplyFact[] supported = [];
        bool partial = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            for (int attempt = 0; attempt < (character ? 3 : 1); attempt++)
            {
                var reply = await matcher.WriteReplyAsync(question, source, facts, avoid, deadline.Token, greetingOnly);
                if (reply is null) break;
                supported = reply.Revealed;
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
        if (supported.Length == 0)
            supported = facts.Where(item => item.Invented).ToArray();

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
            string text = PlainDiscordText(item.Fact?.Text ?? item.Clue.Text);
            if (text.Length == 0 || fallback.Length + 1 + text.Length > 1000) continue;
            fallback += "\n" + text;
            shown.Add(item);
        }
        if (shown.Count == 0) return null;
        Console.WriteLine("Näytettiin vahvistettu tieto repliikin sijaan.");
        return new CharacterReply(fallback, [.. shown], partial);
    }

    private string RecordAnswer(AnswerPart[] parts, int availableLength)
    {
        string answer = string.Join("\n\n", parts.GroupBy(part => part.Source).Select(group =>
            $"**{sourceNames[group.Key]}**\n" + string.Join("\n\n", group.Select(part => part.Text))));
        string first = $"**{sourceNames[parts[0].Source]}**\n{parts[0].Text}";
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

    private static bool IsGreeting(string question, Source source)
    {
        string firstName = source.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        string name = $"(?:{Regex.Escape(source.Name)}|{Regex.Escape(firstName)})";
        const string greeting = CharacterAddressing.GreetingWords;
        return Regex.IsMatch(question, $@"^(?:{greeting}(?:[,\s]+{name})?|{name}[:,\s]+{greeting})[\s!.?]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private Discovery SaveClue(Clue clue) => new(clue.DiscoveryId, $"**{sourceNames[clue.Source]}**\n{clue.Text}");

    private Discovery SaveFact(ReplyFact item) => item.Fact is not { } fact
        ? SaveClue(item.Clue)
        : new($"fact:{fact.Id}:{item.Clue.DiscoveryId}", $"**{sourceNames[item.Clue.Source]}**\n{fact.Text}", fact.Id, item.Clue.DiscoveryId);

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
