using Jouluarvoitus;

using var stopping = new CancellationTokenSource();
try
{
    var story = Story.Load(Path.Combine(AppContext.BaseDirectory, "tarina.json"));
    if (args is ["--preview"])
    {
        Console.WriteLine(story.Introduction);
        Console.WriteLine();
        Console.WriteLine(story.FormatDoor(1));
        return 0;
    }

    string apiKey = Required("OPENAI_API_KEY");
    string model = Read("OPENAI_MODEL") ?? "gpt-4.1-mini";
    using var openAiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
    var matcher = new QuestionMatcher(openAiHttp, apiKey, model);
    if (args is ["--check-openai"])
        return await CheckOpenAiAsync(matcher);

    string token = Required("DISCORD_TOKEN");
    string guildId = DiscordId("DISCORD_GUILD_ID");
    string publicationChannelId = DiscordChannelId("DISCORD_PUBLICATION_CHANNEL_ID");
    string questionChannelId = DiscordChannelId("DISCORD_QUESTION_CHANNEL_ID");
    int year = ParseNumber("CALENDAR_YEAR", "2026", 2000, 9999);
    int? previewDay = Read("PREVIEW_DAY") is null ? null : ParseNumber("PREVIEW_DAY", "0", 0, 24);
    if (previewDay is int day) Console.WriteLine($"Esikatselu on käytössä. Kalenteripäivä: {day}.");
    string dataDirectory = Read("MYSTERY_DATA_DIR") ?? "data";
    string journalName = $"investigation-{guildId}-{year}{(previewDay.HasValue ? "-preview" : "")}.json";
    using var journal = new InvestigationJournal(Path.Combine(dataDirectory, journalName));

    Console.CancelKeyPress += (_, signal) => { signal.Cancel = true; stopping.Cancel(); };
    using var termination = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, context => { context.Cancel = true; stopping.Cancel(); });

    using var discordHttp = new HttpClient { BaseAddress = new("https://discord.com/api/v10/"), Timeout = TimeSpan.FromSeconds(12) };
    discordHttp.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://localhost/jouluarvoitus, 1.0)");
    var bot = new DiscordBot(discordHttp, token, guildId, publicationChannelId, questionChannelId,
        story, new Calendar(year, previewDay), matcher, journal);
    var gatewayUri = await bot.RegisterAsync(stopping.Token);
    var publications = previewDay.HasValue ? Task.CompletedTask : bot.RunDailyPublicationsAsync(stopping.Token);
    try { await new DiscordGateway(token, gatewayUri, bot.HandleAsync).RunAsync(stopping.Token); }
    finally
    {
        stopping.Cancel();
        await publications;
    }
    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return 0; }
catch (HttpRequestException error)
{
    Console.Error.WriteLine($"Discordin käynnistyspyyntö epäonnistui ({error.StatusCode?.ToString() ?? "verkkovirhe"}). Tarkista yhteys, botin tunnus ja palvelinoikeudet.");
    return 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string? Read(string key) => Environment.GetEnvironmentVariable(key)?.Trim() is { Length: > 0 } value ? value : null;
static string Required(string key) => Read(key) ?? throw new InvalidOperationException($"Ympäristömuuttuja {key} puuttuu.");
static string DiscordId(string key) => ulong.TryParse(Required(key), out var id) && id != 0
    ? id.ToString(System.Globalization.CultureInfo.InvariantCulture)
    : throw new InvalidOperationException($"{key} ei ole kelvollinen Discord-tunniste.");
static string DiscordChannelId(string key) => DiscordId(Read(key) is null && Read("DISCORD_CHANNEL_ID") is not null
    ? "DISCORD_CHANNEL_ID" : key);
static int ParseNumber(string key, string fallback, int min, int max) => int.TryParse(Read(key) ?? fallback, out int value) && value >= min && value <= max
    ? value : throw new InvalidOperationException($"Arvon {key} pitää olla välillä {min}–{max}.");

static async Task<int> CheckOpenAiAsync(QuestionMatcher matcher)
{
    var expected = new Clue("testi", "Minkä värinen huivi on?", "Huivi on sininen.");
    try
    {
        var selection = await matcher.FindCluesAsync("Minkä värinen huivi on?",
            [expected, new Clue("testi", "Missä lapaset ovat?", "Lapaset ovat laatikossa.")],
            new Dictionary<string, string> { ["testi"] = "Testi" }, CancellationToken.None);
        if (selection.Clues is [var match] && match == expected)
        {
            Console.WriteLine("OpenAI-yhteys ja kysymyksen luokittelu toimivat.");
            return 0;
        }
        Console.Error.WriteLine("OpenAI vastasi, mutta luokittelutesti ei valinnut odotettua vihjettä.");
    }
    catch (Exception error) { Console.Error.WriteLine(QuestionMatcher.DescribeFailure(error)); }
    return 1;
}
