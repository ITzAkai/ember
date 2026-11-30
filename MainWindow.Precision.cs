// Precise prompts (on by default): the prompt tidied on its way to the model, never in the prompt box, against the mistakes that
// make a model skip what was asked. It takes no time: it's text, done before the picture starts.
// - People counted: a man and a woman with no 1boy/1girl tags get them (without them one person often goes missing or turns into the
//   other); a sentence prompt is told "Two people".
// - Order: quality tags, then the people count, then the rest as written: models weigh what comes first, and long prompts lose the end.
// - Repeats sent once.
// - No word both wanted and unwanted: a positive word that's also in the negative is taken out of the negative, where the two would
//   cancel out. Negatives that keep people adult are never taken out.
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    static readonly Regex QualityTag = new(@"^(masterpiece|best quality|high quality|amazing quality|very aesthetic|aesthetic|absurdres|highres|newest|very awa|score \d( up)?|year \d{4})$");
    static readonly Regex CountTag = new(@"^(\d\+?(girl|boy|other)s?|solo|solo focus|multiple (girls|boys|others)|couple)$");
    static readonly Regex BoyCount = new(@"^\d\+?boys?$"), GirlCount = new(@"^\d\+?girls?$");
    static readonly Regex OneMan = new(@"\b(man|boy|male|guy|husband|boyfriend)\b", RegexOptions.IgnoreCase);
    static readonly Regex OneWoman = new(@"\b(woman|girl|female|lady|wife|girlfriend)\b", RegexOptions.IgnoreCase);
    static readonly Regex Several = new(@"\b(men|women|boys|girls|people|persons|guys|ladies|crowd|group|both|pair|couple|two|three|four|several|many|threesome|foursome|orgy|\d+ ?(people|persons))\b|\b\d\+?(girl|boy|other)s\b|\b[2-9](girl|boy|other)s?\b", RegexOptions.IgnoreCase);
    static readonly Regex KeepNegative = new(@"\b(child|children|kids?|loli|shota|young|teen|teens|teenager|underage|minor|minors|toddler|infant)\b", RegexOptions.IgnoreCase);
    const string TwoPeople = "Two people: ";

    bool PreciseOn => PreciseSwitch?.IsChecked == true;

    string Precise(string prompt) => !PreciseOn || prompt.Trim() == "" ? prompt : TagModel && IsTagPrompt(prompt) ? PreciseTags(prompt) : PreciseSentence(prompt);

    static string PreciseTags(string prompt)
    {
        var tags = UniqueTags(prompt);
        var quality = tags.Where(t => QualityTag.IsMatch(TagKey(t))).ToList();
        var counts = tags.Where(t => CountTag.IsMatch(TagKey(t))).ToList();
        var rest = tags.Where(t => !quality.Contains(t) && !counts.Contains(t)).ToList();
        // one man and one woman, said in words or in count tags: both count tags, or the model may draw only one of them
        var text = string.Join(", ", rest);
        bool boy = counts.Any(c => BoyCount.IsMatch(TagKey(c))) || OneMan.IsMatch(text), girl = counts.Any(c => GirlCount.IsMatch(TagKey(c))) || OneWoman.IsMatch(text);
        if (boy && girl && !Several.IsMatch(string.Join(", ", tags)))
        {
            if (!counts.Any(c => BoyCount.IsMatch(TagKey(c)))) counts.Add("1boy");
            if (!counts.Any(c => GirlCount.IsMatch(TagKey(c)))) counts.Add("1girl");
            counts.RemoveAll(c => TagKey(c) is "solo" or "solo focus");        // two people aren't solo
        }
        return string.Join(", ", quality.Concat(counts).Concat(rest));
    }

    static string PreciseSentence(string prompt)
    {
        var pieces = Tags(prompt);
        var once = pieces.Length > 1 ? string.Join(", ", UniqueTags(prompt)) : prompt.Trim();
        if (pieces.Length > 1 && once.Length == string.Join(", ", pieces).Length) once = prompt.Trim();       // nothing repeated: as written
        if (OneMan.IsMatch(once) && OneWoman.IsMatch(once) && !Several.IsMatch(once) && !once.StartsWith(TwoPeople)) once = TwoPeople + once;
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
    static string StripPrecise(string prompt) => prompt.StartsWith(TwoPeople) ? prompt[TwoPeople.Length..] : prompt;

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Precise_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.PrecisePrompts = PreciseOn; }

    // --selftest part: counts added only for one man and one woman, the order, repeats, conflicts (keeping the adult-only negatives)
    static bool SelfTestPrecise()
    {
        return PreciseTags("1girl, man, sex, bedroom, masterpiece, 1girl") == "masterpiece, 1girl, 1boy, man, sex, bedroom"
            && PreciseTags("score_9, woman, man, solo, kissing") == "score_9, 1boy, 1girl, woman, man, kissing"
            && PreciseTags("2girls, 1boy, threesome") == "2girls, 1boy, threesome"
            && PreciseTags("1girl, red hair, smile") == "1girl, red hair, smile"
            && PreciseTags("men, woman, crowd") == "men, woman, crowd"
            && PreciseSentence("A man kisses a woman on a beach") == TwoPeople + "A man kisses a woman on a beach"
            && PreciseSentence("Two men and a woman at a table") == "Two men and a woman at a table"
            && PreciseSentence("A woman reading") == "A woman reading"
            && StripPrecise(TwoPeople + "A man and a woman") == "A man and a woman"
            && RemoveConflicts("nude, blurry, young, child, bad hands", "1girl, nude, young woman, blurry background") == "young, child, bad hands"
            && RemoveConflicts("worst quality, anime", "a fox") == "worst quality, anime";
    }
}
