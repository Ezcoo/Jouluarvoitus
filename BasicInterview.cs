using System.Text.RegularExpressions;

namespace Jouluarvoitus;

internal static class BasicInterview
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly (string Topic, Regex Pattern)[] Questions =
    [
        Rule("where", @"(?:missä olit|missä liikuit|missä vietit iltasi|missä olit töissä)(?: katoamisyönä| sinä yönä| katoamishetkellä| katoamisen aikaan|,? kun reki katosi)?"),
        Rule("saw", @"(?:mitä näit|mitä huomasit|mitä havaitsit|näitkö jotain|näitkö mitään)(?: katoamisyönä| sinä yönä| hallilla| hallissa| katoamisen aikaan|,? kun reki katosi)?"),
        Rule("next", @"(?:mitä teit seuraavaksi|mitä teit sen jälkeen|mitä sitten teit|mitä teit katoamisen jälkeen|mitä teit,? kun kuulit katoamisesta)"),
        Rule("heard", @"(?:(?:milloin|miten|keneltä) kuulit(?: reen)? katoamisesta|miten sait tiedon katoamisesta|kuka kertoi sinulle katoamisesta)"),
        Rule("help", @"(?:miten voit auttaa|mitä voimme kysyä sinulta|mitä minun kannattaa kysyä sinulta|mistä voisit kertoa|miten voit auttaa tutkinnassa)"),
        Rule("access", @"(?:pääsetkö halliin|voitko mennä halliin|onko sinulla pääsy halliin|onko sinulla avain halliin|saatko käydä hallissa)")
    ];

    public static bool IsSupported(string topic) => Questions.Any(entry => entry.Topic == topic);

    public static string? Identify(string question, Source source) =>
        Questions.FirstOrDefault(entry => entry.Pattern.IsMatch(WithoutAddress(question, source))).Topic;

    public static string WithoutAddress(string question, Source source)
    {
        string name = $"(?:{Regex.Escape(source.Name)}|{Regex.Escape(source.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])})";
        string text = Regex.Replace(question, $@"^(?:{CharacterAddressing.GreetingWords}[,\s]+)?{name}(?:[:,\s]+)", "", Options);
        text = Regex.Replace(text, $@",\s*{name}[.!?]*$", "", Options).Trim().TrimEnd('.', '!', '?').TrimEnd();
        return Regex.Replace(text, @"\s+", " ");
    }

    private static (string, Regex) Rule(string topic, string pattern) => (topic, new Regex($"^(?:{pattern})$", Options));
}
