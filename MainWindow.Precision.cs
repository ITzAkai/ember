// Precise prompts (on by default): the prompt tidied on its way to the model, never in the prompt box, against the mistakes that
// make a model skip what was asked. It takes no time: it's text, done before the picture starts.
// - People counted: "a man and two women" gets 1boy, 2girls (without count tags a person often goes missing or turns into another);
//   a sentence prompt is told "Three people". Only when every person is counted: "people", "a crowd" or a bare "women" stay as written.
// - The quality tags the model was trained with when the prompt has none: Pony's score tags, Illustrious/NoobAI's and Anima's
//   masterpiece tags. Without them those models follow the prompt more loosely.
// - Order: quality tags, then the people count, then the rest as written: models weigh what comes first, and long prompts lose the end.
// - Repeats sent once.
// - No word both wanted and unwanted: a positive word that's also in the negative is taken out of the negative, where the two would
//   cancel out. Negatives that keep people adult are never taken out.
// (Pony's clip skip 2, which it was trained with, is set in Graph whether this is on or not.)
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    static readonly Regex QualityTag = new(@"^(masterpiece|best quality|high quality|amazing quality|very aesthetic|aesthetic|absurdres|highres|newest|very awa|score \d( up)?|year \d{4})$");
    static readonly Regex CountTag = new(@"^(\d\+?(girl|boy|other)s?|solo|solo focus|multiple (girls|boys|others)|couple)$");
    static readonly Regex BoyCount = new(@"^(\d)\+?boys?$"), GirlCount = new(@"^(\d)\+?girls?$");
    const string Male = "man|men|boy|boys|guy|guys|male|males|husband|boyfriend", Female = "woman|women|girl|girls|lady|ladies|female|females|wife|girlfriend";
    // "a man", "two tall women", "3 girls": a number, up to two words, then the person
    static readonly Regex Counted = new($@"\b(a|an|one|single|two|three|four|five|six|[1-6])\s+(?:[\w-]+\s+){{0,2}}?({Male}|{Female})\b", RegexOptions.IgnoreCase);
    static readonly Regex OneMan = new(@"\b(man|boy|male|guy|husband|boyfriend)\b", RegexOptions.IgnoreCase);
    static readonly Regex OneWoman = new(@"\b(woman|girl|female|lady|wife|girlfriend)\b", RegexOptions.IgnoreCase);
    static readonly Regex Plural = new(@"\b(men|boys|guys|males|women|girls|ladies|females)\b", RegexOptions.IgnoreCase);
    // counts that can't be read off the words: who they are isn't said, or how many
    static readonly Regex Uncounted = new(@"\b(people|persons|crowd|group|several|many|couple|pair|both|another|other|others|second|third|threesome|foursome|orgy|gangbang|multiple)\b", RegexOptions.IgnoreCase);
    static readonly Regex KeepNegative = new(@"\b(child|children|kids?|loli|shota|young|teen|teens|teenager|underage|minor|minors|toddler|infant)\b", RegexOptions.IgnoreCase);
    static readonly string[] NumberWords = { "", "One", "Two", "Three", "Four", "Five", "Six" };
    static readonly string[] PonyQuality = { "score_9", "score_8_up", "score_7_up" };
    static readonly string[] IllustriousQuality = { "masterpiece", "best quality", "amazing quality" };
    static readonly string[] AnimaQuality = { "masterpiece", "best quality" };

    bool PreciseOn => PreciseSwitch?.IsChecked == true;
    bool Pony => Sdxl && ModelRec.Label == "Pony";

    // what this model was trained to see first; plain SDXL and the sentence models have none
    string[] TrainedQuality => Pony ? PonyQuality : Anima ? AnimaQuality : Sdxl && AnimeModel ? IllustriousQuality : [];

    string Precise(string prompt) => !PreciseOn || prompt.Trim() == "" ? prompt
        : TagModel && IsTagPrompt(prompt) ? PreciseTags(prompt, TrainedQuality, ActiveTriggers()) : WithTriggers(PreciseSentence(prompt), ActiveTriggers());

    // the trigger words of the LoRAs switched on, when they're the LoRA's own made-up word: most LoRAs barely work without theirs.
    // Only distinctive ones ("l3n0v0", "@SemiR3realism", "addmicrodetails", "s1_dram"): ordinary trigger phrases ("completely nude woman")
    // would change what's in the picture, so they stay the user's choice. Two at most from each LoRA.
    List<string> ActiveTriggers()
    {
        var fit = LorasForModel.ToHashSet();
        return CurrentLoras().Where(l => fit.Contains(l.Name) && l.Strength > 0)
            .SelectMany(l => (loraInfo.GetValueOrDefault(l.Name)?.Trigger ?? []).Where(DistinctiveTrigger).Take(2)).Distinct().ToList();
    }

    static bool DistinctiveTrigger(string t)
    {
        t = t.Trim().TrimEnd(',');
        return t.Length >= 4 && !t.Contains(' ') && !CountTag.IsMatch(TagKey(t)) && !QualityTag.IsMatch(TagKey(t))
            && (t.Contains('@') || t.Contains('_') || t.Any(char.IsDigit) || t.Skip(1).Any(char.IsUpper) || t.Length >= 10);
    }

    // a sentence prompt: the triggers it doesn't have yet, in front (after a "Two people:" opener)
    static string WithTriggers(string prompt, List<string> triggers)
    {
        var missing = triggers.Where(t => !prompt.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0) return prompt;
        var opener = Regex.Match(prompt, @"^(Two|Three|Four|Five|Six) people: ").Value;
        return opener + string.Join(", ", missing) + ". " + prompt[opener.Length..];
    }

    // how many men and women the words name, or null when that can't be told
    static (int Men, int Women)? CountPeople(string text)
    {
        if (Uncounted.IsMatch(text)) return null;
        int men = 0, women = 0;
        foreach (Match m in Counted.Matches(text))
        {
            var w = m.Groups[1].Value.ToLowerInvariant();
            int n = w is "a" or "an" or "one" or "single" ? 1 : int.TryParse(w, out var d) ? d : Array.IndexOf(NumberWords, char.ToUpper(w[0]) + w[1..]);
            if (Regex.IsMatch(m.Groups[2].Value, $"^({Male})$", RegexOptions.IgnoreCase)) men += n; else women += n;
        }
        var rest = Counted.Replace(text, " ");
        if (Plural.IsMatch(rest)) return null;              // "women" with no number: how many isn't said
        if (men == 0 && OneMan.IsMatch(rest)) men = 1;
        if (women == 0 && OneWoman.IsMatch(rest)) women = 1;
        return (Math.Min(men, 6), Math.Min(women, 6));
    }

    static string PreciseTags(string prompt, string[] trainedQuality, List<string> triggers = null)
    {
        var tags = UniqueTags(prompt);
        var quality = tags.Where(t => QualityTag.IsMatch(TagKey(t))).ToList();
        var counts = tags.Where(t => CountTag.IsMatch(TagKey(t))).ToList();
        var rest = tags.Where(t => !quality.Contains(t) && !counts.Contains(t)).ToList();
        if (quality.Count == 0) quality.AddRange(trainedQuality);
        // everyone named gets a count tag (a count tag already there wins for its kind), or the model may draw fewer of them
        var tagged = (Men: counts.Select(c => BoyCount.Match(TagKey(c))).FirstOrDefault(m => m.Success), Women: counts.Select(c => GirlCount.Match(TagKey(c))).FirstOrDefault(m => m.Success));
        if (CountPeople(string.Join(", ", rest)) is var (men, women))
        {
            if (tagged.Men != null) men = int.Parse(tagged.Men.Groups[1].Value);
            if (tagged.Women != null) women = int.Parse(tagged.Women.Groups[1].Value);
            if (men + women >= 2)
            {
                if (tagged.Men == null && men > 0) counts.Add(men == 1 ? "1boy" : $"{men}boys");
                if (tagged.Women == null && women > 0) counts.Add(women == 1 ? "1girl" : $"{women}girls");
                counts.RemoveAll(c => TagKey(c) is "solo" or "solo focus");        // more than one person isn't solo
            }
        }
        // LoRA triggers right after the people count, where they weigh most; ones the user already wrote move up there too
        var keys = (triggers ?? []).Select(TagKey).ToHashSet();
        var triggerTags = (triggers ?? []).Select(t => rest.FirstOrDefault(r => TagKey(r) == TagKey(t)) ?? t).ToList();
        rest.RemoveAll(r => keys.Contains(TagKey(r)));
        return string.Join(", ", quality.Concat(counts).Concat(triggerTags).Concat(rest));
    }

    static string PreciseSentence(string prompt)
    {
        var pieces = Tags(prompt);
        var once = pieces.Length > 1 ? string.Join(", ", UniqueTags(prompt)) : prompt.Trim();
        if (pieces.Length > 1 && once.Length == string.Join(", ", pieces).Length) once = prompt.Trim();       // nothing repeated: as written
        if (StripPrecise(once) == once && CountPeople(once) is var (men, women) && men + women is >= 2 and <= 6)
            once = $"{NumberWords[men + women]} people: " + once;
        return once;
    }

    // the negative without what the prompt asks for (whole words or tags), except the negatives that keep people adult
    string WithoutConflicts(string negative, string positive) => !PreciseOn ? negative : RemoveConflicts(negative, positive);

    static string RemoveConflicts(string negative, string positive)
    {
        if (string.IsNullOrWhiteSpace(negative)) return negative;
        var wanted = " " + Regex.Replace(positive.ToLowerInvariant(), @"[_\s]+", " ") + " ";
        bool Conflicts(string tag)
        {
            var k = TagKey(tag);
            return k.Length > 1 && !KeepNegative.IsMatch(k) && Regex.IsMatch(wanted, $@"(?<![\w]){Regex.Escape(k)}(?![\w])");
        }
        var kept = Tags(negative).Where(t => !Conflicts(t)).ToList();
        return kept.Count == Tags(negative).Length ? negative : string.Join(", ", kept);
    }

    // "Use prompt": the count line Precise prompts put in front of a sentence prompt comes off again
    static string StripPrecise(string prompt) => Regex.Replace(prompt, @"^(Two|Three|Four|Five|Six) people: ", "");

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Precise_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.PrecisePrompts = PreciseOn; }

    // --selftest part: counts added only for one man and one woman, the order, repeats, conflicts (keeping the adult-only negatives)
    static bool SelfTestPrecise()
    {
        return PreciseTags("1girl, man, sex, bedroom, masterpiece, 1girl", []) == "masterpiece, 1girl, 1boy, man, sex, bedroom"
            && PreciseTags("score_9, woman, man, solo, kissing", PonyQuality) == "score_9, 1boy, 1girl, woman, man, kissing"
            && PreciseTags("woman, man, kissing", PonyQuality) == "score_9, score_8_up, score_7_up, 1boy, 1girl, woman, man, kissing"
            && PreciseTags("a man, two women, bed", AnimaQuality) == "masterpiece, best quality, 1boy, 2girls, a man, two women, bed"
            && PreciseTags("2girls, 1boy, threesome", []) == "2girls, 1boy, threesome"
            && PreciseTags("2girls, man, kissing", []) == "2girls, 1boy, man, kissing"
            && PreciseTags("1girl, red hair, smile", IllustriousQuality) == "masterpiece, best quality, amazing quality, 1girl, red hair, smile"
            && PreciseTags("men, woman, beach", []) == "men, woman, beach"
            && PreciseTags("woman, another woman, man", []) == "woman, another woman, man"
            && PreciseSentence("A man kisses a woman on a beach") == "Two people: A man kisses a woman on a beach"
            && PreciseSentence("A man and two tall women at a table") == "Three people: A man and two tall women at a table"
            && PreciseSentence("Two women and some men at a table") == "Two women and some men at a table"
            && PreciseSentence("A woman reading") == "A woman reading"
            && PreciseSentence("A crowd of people, a man waving") == "A crowd of people, a man waving"
            && StripPrecise("Three people: A man and two women") == "A man and two women"
            && PreciseTags("woman, man, beach, l3n0v0", AnimaQuality, ["l3n0v0", "@SemiR3realism"]) == "masterpiece, best quality, 1boy, 1girl, l3n0v0, @SemiR3realism, woman, man, beach"
            && WithTriggers("Two people: A man and a woman", ["l3n0v0"]) == "Two people: l3n0v0. A man and a woman"
            && WithTriggers("A woman, l3n0v0 style", ["l3n0v0"]) == "A woman, l3n0v0 style"
            && DistinctiveTrigger("l3n0v0") && DistinctiveTrigger("@SemiR3realism") && DistinctiveTrigger("addmicrodetails") && DistinctiveTrigger("s1_dram")
            && !DistinctiveTrigger("completely nude woman") && !DistinctiveTrigger("nipples") && !DistinctiveTrigger("1girl") && !DistinctiveTrigger("masterpiece")
            && RemoveConflicts("nude, blurry, young, child, bad hands", "1girl, nude, young woman, blurry background") == "young, child, bad hands"
            && RemoveConflicts("worst quality, anime", "a fox") == "worst quality, anime";
    }
}
