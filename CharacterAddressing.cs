using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal sealed class CharacterAddressing
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    internal const string GreetingWords = "(?:hei|moi|terve|heippa|moikka|hyvää huomenta|hyvää päivää|hyvää iltaa)";
    private readonly Dictionary<string, string[]> characterIds;
    private readonly Regex leadingAddress;
    private readonly Regex trailingAddress;
    private readonly Regex questionFor;

    public CharacterAddressing(IEnumerable<Source> sources)
    {
        var characters = sources.Where(source => !string.IsNullOrWhiteSpace(source.Voice)).ToArray();
        var names = characters.SelectMany(source => new[] { source.Name, source.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] }.Distinct()
            .Select(name => (Name: name, source.Id))).ToArray();
        var forms = characters.SelectMany(source => (source.AddressForms ?? []).Select(name => (Name: name, source.Id))).ToArray();
        characterIds = names.Concat(forms).GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Id).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);

        string addressee = $"(?<name>{Alternation(names.Select(entry => entry.Name))})";
        string inflectedName = $"(?<name>{Alternation(forms.Select(entry => entry.Name))})";
        const string questionWord = @"(?:mitä|mikä|missä|mistä|mihin|miten|miksi|milloin|kuka|ketä|kenen|kumpi|kuinka|kerro|näytä|selitä|\p{L}+(?:ko|kö))\b";
        leadingAddress = new Regex($@"^\s*(?:{GreetingWords}(?:\s*,\s*|\s+))?{addressee}(?:(?:\s+(?:ja|sekä)\s+|\s*,\s*){addressee})*(?=\s*(?:[:,.!?]|$)|\s+{questionWord})", Options);
        trailingAddress = new Regex($@",\s*{addressee}\s*[.!?]*$", Options);
        questionFor = new Regex($@"^\s*(?:(?:kysymys|kysyn|kysy|voisitko kysyä|haluaisin kysyä)\s+{inflectedName}(?=\s*(?:[:,.!?]|$)|\s+{questionWord})|{inflectedName}\s*:)", Options);
    }

    public string[] FindRecipients(string question) => new[]
        {
            leadingAddress.Match(question), trailingAddress.Match(question), questionFor.Match(question)
        }
        .SelectMany(match => match.Groups["name"].Captures.Cast<Capture>())
        .SelectMany(capture => characterIds[capture.Value])
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static string Alternation(IEnumerable<string> names)
    {
        var alternatives = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(name => name.Length).Select(Regex.Escape).ToArray();
        return alternatives.Length == 0 ? "(?!)" : string.Join('|', alternatives);
    }
}
