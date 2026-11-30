// Smart prompts: a prompt in the other kind of words than the model reads is translated on its way there, instantly and by rules
// (no AI: a text model on a 6 GB card took minutes), never in the prompt box. Tag-trained models (SDXL, Pony, Illustrious, NoobAI,
// Anima) get a sentence prompt as tag phrases, without the little words that carry nothing for them; the sentence models (FLUX,
// Krea 2, Qwen-Image, MOSS-Image, Fibo) get tags as words: "1girl, 1boy" means little to them, "a woman and a man" a lot.
// Every word the user wrote that carries meaning stays (an AI rewrite once turned "the edge of the bed" into "on the bed").
// LoRA tags (<lora:…>) stay as they were; Precise prompts and Max realism then work on the result.
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    string lastSmart;           // the last translation, shown on the switch's tooltip
    bool fastHelper;            // a text model call that should use the 4B writer (Improve prompt and the like, when picked)

    bool SmartOn => SmartSwitch?.IsChecked == true;

    // the Qwen3-VL 4B to write with: an uncensored copy (heretic, abliterated) first, as the stock one tones down adult prompts
    string Writer4B => textEncoders.Where(t => PartKind("text_encoders", t) == "qwen3vl_4b")
        .OrderByDescending(t => Regex.IsMatch(t, "heretic|abliterat|uncensor", RegexOptions.IgnoreCase)).FirstOrDefault() ?? kreaTe;

    // the prompt in the model's kind of words: as written when it already is, or when Smart prompts is off
    Task<string> SmartPrompt(string prompt)
    {
        if (!SmartOn) return Task.FromResult(prompt);
        var loras = string.Join(" ", LoraTag.Matches(prompt).Select(m => m.Value));
        var words = LoraTag.Replace(prompt, "").Trim().Trim(',').Trim();
        if (words == "") return Task.FromResult(prompt);
        bool tags = IsTagPrompt(words);
        string result = TagModel && !tags ? SentencesToTags(words) : !TagModel && tags ? TagsToSentence(words) : null;
        if (result == null) return Task.FromResult(prompt);
        lastSmart = result;
        return Task.FromResult(loras == "" ? result : result + " " + loras);
    }

    // the little words a tag model gets nothing from: articles, "is/are", "there is"
    static readonly Regex Filler = new(@"\b(a|an|the|is|are|was|were|be|being|there|it's|its)\b", RegexOptions.IgnoreCase);

    // "A blonde woman is sitting on the edge of the bed. The man is handcuffed." -> "blonde woman sitting on edge of bed, man handcuffed"
    static string SentencesToTags(string text)
    {
        var pieces = Regex.Split(text, @"[.;!?\n]+|,|\b(?:while|whereas)\b", RegexOptions.IgnoreCase)
            .Select(p => Regex.Replace(Filler.Replace(p, " "), @"\s+", " ").Trim().Trim(',', ':'))
            .Where(p => p != "");
        return string.Join(", ", pieces);
    }

    // "1girl, 1boy, long_hair, kissing" -> "a woman and a man: long hair, kissing."
    static string TagsToSentence(string text)
    {
        var tags = UniqueTags(text);
        var quality = tags.Where(t => QualityTag.IsMatch(TagKey(t))).ToList();
        var people = new List<string>();
        var rest = new List<string>();
        foreach (var t in tags.Except(quality))
        {
            var m = Regex.Match(TagKey(t), @"^(\d)\+?(girl|boy|other)s?$");
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Value);
                string who = m.Groups[2].Value switch { "girl" => n == 1 ? "woman" : "women", "boy" => n == 1 ? "man" : "men", _ => n == 1 ? "other person" : "other people" };
                people.Add((n == 1 ? (who.StartsWith('o') ? "one" : "a") : NumberWords[Math.Min(n, 6)].ToLowerInvariant()) + " " + who);
            }
            else if (TagKey(t) is "solo") people.Add("one person alone");
            else rest.Add(t.Replace('_', ' '));
        }
        var who2 = people.Count switch { 0 => "", 1 => people[0], _ => string.Join(", ", people.Take(people.Count - 1)) + " and " + people[^1] };
        var body = string.Join(", ", rest);
        var sentence = who2 == "" ? body : body == "" ? who2 : who2 + ": " + body;
        if (sentence != "") sentence = char.ToUpper(sentence[0]) + sentence[1..] + ".";
        return quality.Count == 0 ? sentence : string.Join(", ", quality) + (sentence == "" ? "" : ". " + sentence);
    }

    // --selftest part: the translations keep every meaningful word, and only change the form
    static bool SelfTestSmart() =>
        SentencesToTags("A blonde woman is sitting on the edge of the bed. The man is handcuffed.") == "blonde woman sitting on edge of bed, man handcuffed"
        && SentencesToTags("a man kisses a woman, while rain falls") == "man kisses woman, rain falls"
        && TagsToSentence("1girl, 1boy, long_hair, kissing, beach") == "A woman and a man: long hair, kissing, beach."
        && TagsToSentence("masterpiece, 2girls, red hair") == "masterpiece. Two women: red hair."
        && TagsToSentence("red hair, smiling, beach") == "Red hair, smiling, beach.";

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Smart_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.SmartPromptsOn = SmartOn; }

    void Smart_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        SmartSwitch.ToolTip = "Instantly puts your prompt in the kind of words the model reads best, without changing the prompt box: sentences become tag phrases " +
            "for SDXL, Pony, Illustrious and Anima models; tags like 1girl become words (\"a woman\") for FLUX, Krea 2, Qwen-Image and MOSS-Image. " +
            "Every word you wrote stays; no AI, no waiting." + (lastSmart == null ? "" : "\n\nLast translation: " + lastSmart);
}
