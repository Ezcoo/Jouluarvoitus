using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed record Discovery(string Id, string Text, string? FactId = null, string? ClueId = null, bool Excerpt = false);
internal sealed record CountedQuestion(string InteractionId, string PlayerKey)
{
    private const long DiscordEpochMilliseconds = 1_420_070_400_000;

    // Discordin komennon tunniste kertoo lähetysajan myös ennen päiväkohtaisia kiintiöitä tallennetuille kysymyksille.
    [JsonIgnore]
    public DateOnly? QuotaDate { get; } = ulong.TryParse(InteractionId, out ulong id) && id != 0
        ? Calendar.QuestionQuotaDate(DateTimeOffset.FromUnixTimeMilliseconds((long)(id >> 22) + DiscordEpochMilliseconds))
        : null;
}
internal enum QuestionReservation { Accepted, InProgress, LimitReached, Duplicate, InvalidInteraction }

internal sealed class InvestigationJournal : IDisposable
{
    public const int QuestionLimit = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly object gate = new();
    private readonly string path;
    private readonly string repliesPath;
    private readonly string everydayPath;
    private readonly string questionsPath;
    private readonly string publicationsPath;
    private readonly string introductionsPath;
    private readonly FileStream lease;
    private Discovery[] entries;
    private readonly HashSet<string> replyFingerprints;
    private readonly Dictionary<string, Queue<string>> recentReplies = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SourceId, string TopicId), EverydayDetail> everydayDetails;
    private readonly Dictionary<string, CountedQuestion> countedQuestions;
    private readonly Dictionary<string, CountedQuestion> pendingQuestions = new(StringComparer.Ordinal);
    private readonly HashSet<int> publishedDays;
    private readonly HashSet<string> introductionChannels;
    private bool disposed;

    public InvestigationJournal(string path)
    {
        this.path = Path.GetFullPath(path);
        repliesPath = Path.ChangeExtension(this.path, ".replies.json");
        everydayPath = Path.ChangeExtension(this.path, ".everyday.json");
        questionsPath = Path.ChangeExtension(this.path, ".questions.json");
        publicationsPath = Path.ChangeExtension(this.path, ".published.json");
        introductionsPath = Path.ChangeExtension(this.path, ".introduction.json");
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        try
        {
            lease = File.Open(this.path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException($"Tutkintatiedostoa ei voitu avata kirjoitettavaksi ({this.path}). Tarkista, onko botti jo käynnissä.", error);
        }

        try
        {
            entries = Read<Discovery>(this.path, result => result.All(entry => entry is not null &&
                !string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(entry.Text) && entry.Text.Length <= 1100 &&
                (!entry.Excerpt || entry.FactId is not null) &&
                (entry.FactId is null && entry.ClueId is null ||
                 !string.IsNullOrWhiteSpace(entry.FactId) && !string.IsNullOrWhiteSpace(entry.ClueId))) &&
                result.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() == result.Length);
            replyFingerprints = Read<string>(repliesPath, result => result.All(value => value is { Length: 64 } && value.All(Uri.IsHexDigit)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            everydayDetails = Read<EverydayDetail>(everydayPath, result => result.All(detail => detail is not null && EverydayDetails.IsStoredDetail(detail)) &&
                result.Select(detail => (detail.SourceId, detail.TopicId)).Distinct().Count() == result.Length)
                .ToDictionary(detail => (detail.SourceId, detail.TopicId));
            countedQuestions = Read<CountedQuestion>(questionsPath, result => result.All(question => question is not null &&
                !string.IsNullOrWhiteSpace(question.InteractionId) && question.PlayerKey is { Length: 64 } && question.PlayerKey.All(Uri.IsHexDigit)) &&
                result.Select(question => question.InteractionId).Distinct(StringComparer.Ordinal).Count() == result.Length)
                .ToDictionary(question => question.InteractionId, StringComparer.Ordinal);
            publishedDays = Read<int>(publicationsPath, result => result.All(day => day is >= 1 and <= 24)).ToHashSet();
            introductionChannels = Read<string>(introductionsPath, result =>
                result.All(value => ulong.TryParse(value, out var id) && id != 0)).ToHashSet(StringComparer.Ordinal);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public Discovery[] Snapshot()
    {
        lock (gate) return [.. entries];
    }

    public QuestionReservation ReserveQuestion(string playerKey, string interactionId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (countedQuestions.ContainsKey(interactionId) || pendingQuestions.ContainsKey(interactionId))
                return QuestionReservation.Duplicate;
            var question = new CountedQuestion(interactionId, playerKey);
            if (question.QuotaDate is null) return QuestionReservation.InvalidInteraction;

            int used = countedQuestions.Values.Count(entry => entry.PlayerKey == playerKey && entry.QuotaDate == question.QuotaDate);
            if (used >= QuestionLimit) return QuestionReservation.LimitReached;

            int pending = pendingQuestions.Values.Count(entry => entry.PlayerKey == playerKey && entry.QuotaDate == question.QuotaDate);
            if (used + pending >= QuestionLimit) return QuestionReservation.InProgress;

            pendingQuestions.Add(interactionId, question);
            return QuestionReservation.Accepted;
        }
    }

    public void FinishQuestion(string interactionId, bool delivered)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!pendingQuestions.Remove(interactionId, out var question) || !delivered) return;

            countedQuestions.Add(interactionId, question);
            Write(questionsPath, countedQuestions.Values.ToArray());
        }
    }

    public bool WasPublished(int day)
    {
        lock (gate) return publishedDays.Contains(day);
    }

    public void RecordPublication(int day)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (publishedDays.Contains(day)) return;

            Write(publicationsPath, publishedDays.Append(day).Order().ToArray());
            publishedDays.Add(day);
        }
    }

    public bool WasIntroductionPublished(string channelId)
    {
        lock (gate) return introductionChannels.Contains(channelId);
    }

    public void RecordIntroductionPublication(string channelId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (introductionChannels.Contains(channelId)) return;

            Write(introductionsPath, introductionChannels.Append(channelId).ToArray());
            introductionChannels.Add(channelId);
        }
    }

    public void Record(IEnumerable<Discovery> discoveries)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var updated = entries.Concat(discoveries).DistinctBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
            if (updated.Length == entries.Length) return;

            Write(path, updated);
            entries = updated;
        }
    }

    public string[] RecentReplies(string sourceId)
    {
        lock (gate) return recentReplies.TryGetValue(sourceId, out var replies) ? [.. replies] : [];
    }

    public EverydayDetail[] SnapshotEverydayDetails()
    {
        lock (gate) return [.. everydayDetails.Values];
    }

    public EverydayDetail RecordEverydayDetail(EverydayDetail detail)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var key = (detail.SourceId, detail.TopicId);
            if (everydayDetails.TryGetValue(key, out var existing)) return existing;

            Write(everydayPath, [.. everydayDetails.Values, detail]);
            everydayDetails.Add(key, detail);
            return detail;
        }
    }

    public bool TryRecordCharacterReply(string sourceId, string text)
    {
        // Pelkkä välimerkin, kirjainkoon tai välilyönnin muutos ei tee vastauksesta uutta.
        string normalized = Regex.Replace(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant(), @"[^\p{L}\p{M}\p{N}]+", " ").Trim();
        if (normalized.Length == 0) return false;
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (replyFingerprints.Contains(fingerprint)) return false;

            Write(repliesPath, replyFingerprints.Append(fingerprint).ToArray());
            replyFingerprints.Add(fingerprint);
            if (!recentReplies.TryGetValue(sourceId, out var replies))
                recentReplies[sourceId] = replies = new Queue<string>();
            replies.Enqueue(text);
            if (replies.Count > 4) replies.Dequeue();
            return true;
        }
    }

    private static T[] Read<T>(string path, Func<T[], bool> isValid)
    {
        try
        {
            using var file = File.OpenRead(path);
            var result = JsonSerializer.Deserialize<T[]>(file, Json);
            if (result is null || !isValid(result))
                throw new JsonException("Virheellinen tallennustiedosto.");
            return result;
        }
        catch (FileNotFoundException) { return []; }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Tallennustiedostoa ei voitu lukea ({path}). Tarkista tiedosto tai palauta se varmuuskopiosta.", error);
        }
    }

    private static void Write<T>(string path, T[] entries)
    {
        string temporary = path + ".tmp";
        try
        {
            using (var file = File.Open(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entries, Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            lease.Dispose();
        }
    }
}
