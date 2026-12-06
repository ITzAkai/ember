// Max realism: photo-look words added to the prompt when the picture is made, never written into the prompt box.
// They only describe the look (skin, light, film), never a subject, setting, framing or body, so they don't change who or what is
// in the picture: lens and close-up words crop to one person, and body words pull every person toward one look.
// They go after the user's words, which keep the weight that comes first, and only the ones the prompt doesn't have yet.
// Tag-trained models (SDXL, Pony, Illustrious, NoobAI, Anima) get tags; the others (FLUX, Krea 2, Qwen-Image, MOSS-Image, Fibo,
// Wan, MiniMax H3) read sentences, so they get one. No "8k" or "hyperrealistic": stacked quality words make skin smoother, not more real.
// Anime-trained models told "photo" and forbidden their own drawn look fight themselves, and it shows as melting, smeared bodies:
// they get the look's details only, and no negatives against drawing (as styles do, see StylePreset.NegativeFor).
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    // weighted: unweighted at the end of a long prompt they barely showed (the realism words come last, after the user's)
    static readonly string[] RealismTags = { "(photorealistic:1.5)", "(realistic:1.4)", "(raw photo:1.2)", "(realistic skin texture:1.2)", "skin pores", "natural lighting", "film grain" };
    static readonly string[] RealismTagsNegative = { "anime", "cartoon", "illustration", "drawing", "painting", "2d", "cel shading", "cgi", "3d render", "plastic skin", "airbrushed", "smooth skin", "doll", "semi-realistic" };
    static readonly string[] PonyRealismNegative = { "source_anime", "source_cartoon", "source_pony", "source_furry" };
    // anime models: realistic anime, not a photo (a hard push to photo melts them): real shading on the drawing, glossy and wet surfaces
    // that catch light, skin with depth, and fine detail everywhere
    static readonly string[] AnimeRealismTags = { "(realistic:1.3)", "(2.5d:1.2)", "(realistic shading:1.3)", "(shiny skin:1.2)", "specular highlights", "realistic wet reflections",
        "subsurface scattering", "(detailed skin texture:1.2)", "ray tracing", "volumetric lighting", "(intricate details:1.2)", "depth of field" };
    static readonly string[] AnimeRealismNegative = { "flat color", "flat shading", "plastic skin", "airbrushed", "lowres", "simple shading" };
    // sentence models also get a short opener: what comes first sets the medium (three words don't crowd out who's in the picture)
    const string RealismOpener = "Ultra-realistic RAW photograph: ";
    const string RealismSentence = "Photorealistic photograph with true-to-life skin, visible pores and fine texture, natural light with real shadows and subtle film grain, not airbrushed, no illustration, CGI or plastic look.";
    static readonly string[] RealismSentenceNegative = { "illustration", "anime", "cartoon", "painting", "cgi", "3d render", "plastic skin", "waxy skin", "airbrushed", "smooth skin", "doll" };
    const string AnimeRealismSentence = "Rendered as realistic anime with real shading: glossy skin with specular highlights, convincing wet reflections, subsurface light in the skin, " +
        "ray-traced lighting with volumetric light and deep, intricate detail.";

    // the strongest lever there is: a realism LoRA made for this kind of model, when one is installed and none of them is on yet.
    // Looked up by name (the user's own files), first match wins; the strength is each one's maker's middle.
    static readonly (string Family, string Match, double Strength)[] RealismLoraPicks =
    {
        ("moss_image", "realismenhancer", 0.7), ("moss_image", "lenovo", 0.5), ("moss_image", "realism_slider", 1.5),
        ("anima", "anima_in_real", 0.5), ("anima", "niji_semi_realism_v5", 0.6), ("anima", "realskin", 0.8),
        ("sdxl", "ilxl_realism_slider", 2.0), ("sdxl", "niji_semi_realism_f_n_r", 0.6),
        ("krea2", "krea2-realism", 0.5), ("qwen_image", "realism", 0.6),
    };

    List<(string Name, double Strength)> RealismLoras(List<(string Name, double Strength)> active)
    {
        if (!RealismOn) return [];
        var fit = LorasForModel.ToList();
        foreach (var (family, match, strength) in RealismLoraPicks.Where(p => p.Family == ModelFamily))
        {
            if (active.Any(a => a.Name.Contains(match, StringComparison.OrdinalIgnoreCase))) return [];       // one of them is already on
            if (fit.FirstOrDefault(l => l.Contains(match, StringComparison.OrdinalIgnoreCase)) is string lora) return [(lora, strength)];
        }
        return [];
    }

    static readonly string[][] RealismTagSets = { RealismTags, AnimeRealismTags };
    static readonly string[] RealismSentences = { RealismSentence, AnimeRealismSentence };
    static readonly HashSet<string> RealismTagKeys = RealismTags.Concat(AnimeRealismTags).Select(TagKey).ToHashSet();
    static readonly HashSet<string> RealismNegativeKeys = RealismTagsNegative.Concat(PonyRealismNegative).Concat(AnimeRealismNegative).Concat(RealismSentenceNegative).Select(TagKey).ToHashSet();

    bool RealismOn => RealismSwitch?.IsChecked == true;
    bool TagModel => !VideoOn && (Sdxl || Anima);

    // Real life visuals: the owner's own wording, added last (after Max realism's words when both are on)
    const string RealLifeText = "not ai, strong real skin texture relief, high-ISO digital CMOS sensor grain, low quality iPhone 5 camera, imperfect white balance, zero filters, raw unedited camera-roll snapshot,light brightness slightly low, real low light in background, real life atmosphere, Raw unedited candid extreme rear-view iPhone shot, no flash, raw photo no light from phone, no bloom, no blur, real noise, grain of real life photo, real life, natural body, natural skin color, natural real life";
    bool RealLifeOn => RealLifeSwitch?.IsChecked == true;

    static string AddRealLife(string prompt, bool tags)
    {
        prompt = prompt.TrimEnd();
        if (prompt.EndsWith(RealLifeText)) return prompt;
        if (prompt == "") return RealLifeText;
        return prompt + (tags ? (prompt.EndsWith(',') ? " " : ", ") : prompt[^1] is '.' or '!' or '?' or ':' ? " " : ". ") + RealLifeText;
    }

    // a saved picture's prompt -> without the Real life visuals tail, and whether it had it
    static (string Prompt, bool On) StripRealLife(string prompt)
    {
        if (prompt == null || !prompt.EndsWith(RealLifeText)) return (prompt, false);
        return (prompt[..^RealLifeText.Length].TrimEnd().TrimEnd(',').TrimEnd(), true);
    }

    void RealLife_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.RealLifeVisuals = RealLifeOn; }

    string WithRealism(string prompt) => RealLifeOn ? AddRealLife(WithRealismOnly(prompt), TagModel) : WithRealismOnly(prompt);

    string WithRealismOnly(string prompt) => !RealismOn ? prompt
        : TagModel ? AddRealismTags(prompt, AnimeModel ? AnimeRealismTags : RealismTags)
        : AnimeModel ? AddRealismSentence(prompt, AnimeRealismSentence) : AddRealismSentence(prompt, RealismSentence, RealismOpener);

    // what Max realism adds for the model on screen, for its tooltip
    string RealismWordsNow => TagModel ? string.Join(", ", AnimeModel ? AnimeRealismTags : RealismTags)
        : AnimeModel ? AnimeRealismSentence : $"\"{RealismOpener.Trim()}\" in front, and: {RealismSentence}";

    void Realism_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        RealismSwitch.ToolTip = "Adds photo-look words when the picture is made, without changing the prompt box; words already in your prompt aren't added twice. " +
            "Gentler on anime models, where a hard push to photo melts bodies. On a model that's already photo-real it changes less.\n\nFor this model it adds: " + RealismWordsNow +
            $"\nNegative: {string.Join(", ", AnimeModel ? AnimeRealismNegative : !TagModel ? RealismSentenceNegative : RealismTagsNegative)}";

    // the realism negatives this negative prompt doesn't have yet, "" when there are none (or it's off)
    string RealismNegativeFor(string negative) => !RealismOn ? ""
        : AddMissing("", AnimeModel ? AnimeRealismNegative : !TagModel ? RealismSentenceNegative
            : RealismTagsNegative.Concat(ModelRec.Label == "Pony" ? PonyRealismNegative : []), negative);

    // "Photo", "(photo:1.2)" and "photo " are the same tag to a model; "film_grain" and "film grain" too
    static string TagKey(string tag) => Regex.Replace(Regex.Replace(tag.Trim().ToLowerInvariant(), @"^\((.*):[\d.]+\)$", "$1"), @"[_\s]+", " ");

    // the prompt's tags: split at commas outside brackets, so "(red hair, blue eyes:1.2)" and "<lora:a,b>" stay one piece
    static string[] Tags(string text)
    {
        var parts = new List<string>();
        var cur = new StringBuilder();
        int depth = 0;
        foreach (var c in text)
        {
            if (c is '(' or '[' or '{' or '<') depth++;
            else if (c is ')' or ']' or '}' or '>') depth = Math.Max(0, depth - 1);
            if (c == ',' && depth == 0) { parts.Add(cur.ToString()); cur.Clear(); } else cur.Append(c);
        }
        parts.Add(cur.ToString());
        return parts.Select(t => t.Trim()).Where(t => t != "").ToArray();
    }

    // the given tags that `have` doesn't already hold, joined on to `to`
    static string AddMissing(string to, IEnumerable<string> tags, string have)
    {
        var held = Tags(have).Select(TagKey).ToHashSet();
        var add = tags.Where(t => held.Add(TagKey(t))).ToList();
        if (add.Count == 0) return to;
        return (to.TrimEnd().TrimEnd(',') is { Length: > 0 } start ? start + ", " : "") + string.Join(", ", add);
    }

    static string AddRealismTags(string prompt, string[] tags) => AddMissing(prompt.TrimEnd(), tags, prompt);

    static string AddRealismSentence(string prompt, string sentence, string opener = null)
    {
        prompt = prompt.TrimEnd();
        if (prompt.Contains(sentence, StringComparison.OrdinalIgnoreCase)) return prompt;
        if (opener != null && !prompt.StartsWith(opener)) prompt = opener + prompt;
        if (prompt == "" || prompt == opener) return (opener ?? "") + sentence;
        return prompt + (prompt[^1] is '.' or '!' or '?' or ':' ? " " : ". ") + sentence;
    }

    static string StripOpener(string prompt) => prompt.StartsWith(RealismOpener) ? prompt[RealismOpener.Length..] : prompt;

    // trailing realism negatives off a negative prompt (the ones a style holds too go, which leaves the user's own)
    static string StripRealismNegative(string negative)
    {
        if (negative == null) return null;
        var tags = Tags(negative).ToList();
        int tail = tags.Count;
        while (tail > 0 && RealismNegativeKeys.Contains(TagKey(tags[tail - 1]))) tail--;
        return string.Join(", ", tags.Take(tail));
    }

    // a saved picture's prompt -> the user's own words, and whether Max realism was on (no style). It was when the prompt ends in
    // the realism sentence, or in realism tags and holds a whole set of them (what AddRealismTags leaves)
    // (a sentence prompt keeps the full stop put before the realism sentence: "rain" and "rain." look the same once joined)
    static (string Prompt, string Negative, bool On) StripRealism(string prompt, string negative)
    {
        foreach (var s in RealismSentences)
            if (prompt.EndsWith(s)) return (StripOpener(prompt[..^s.Length].TrimEnd()), StripRealismNegative(negative), true);
        var tags = Tags(prompt).ToList();
        foreach (var set in RealismTagSets)
        {
            var keys = set.Select(TagKey).ToHashSet();
            int tail = tags.Count;
            while (tail > 0 && keys.Contains(TagKey(tags[tail - 1]))) tail--;
            if (tail < tags.Count && keys.All(k => tags.Any(t => TagKey(t) == k)))
                return (string.Join(", ", tags.Take(tail)), StripRealismNegative(negative), true);
        }
        return (prompt, negative, false);
    }

    // "Use prompt": style and Max realism both taken off. Realism went on after the style, and skipped words the style already had
    // (Photo ends in "realistic"), so each cut of the realism tail is tried until the rest unwraps as a styled prompt
    static (string Prompt, string Negative, StylePreset Style, bool Realism) UnwrapAll(string prompt, string negative)
    {
        var heads = new List<string>();
        foreach (var s in RealismSentences)
            if (prompt.EndsWith(s)) { var h = StripOpener(prompt[..^s.Length].TrimEnd()); heads.Add(h); if (h.EndsWith('.')) heads.Add(h[..^1]); }
        var tags = Tags(prompt);
        for (int k = tags.Length - 1; k > 0 && RealismTagKeys.Contains(TagKey(tags[k])); k--) heads.Add(string.Join(", ", tags.Take(k)));
        var plainNegative = StripRealismNegative(negative);
        foreach (var h in heads)
            if (StylePreset.Unwrap(h, plainNegative) is var u && u.Style.Key != "none") return (u.Prompt, u.Negative, u.Style, true);
        var styled = StylePreset.Unwrap(prompt, negative);
        if (styled.Style.Key != "none") return (styled.Prompt, styled.Negative, styled.Style, false);
        var (p, n, on) = StripRealism(prompt, negative);
        return (p, n, StylePreset.All[0], on);
    }

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Realism_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.MaxRealism = RealismOn; }

    // --selftest part: the words go after the prompt, skip what it already has, keep bracketed groups whole, and come back off
    // again exactly, with and without a style
    static bool SelfTestRealism()
    {
        var all = string.Join(", ", RealismTags);
        var tags = AddRealismTags("1boy, 1girl, kissing", RealismTags);
        var some = AddRealismTags("1girl, Photorealistic, film_grain", RealismTags);
        var anime = AddRealismTags("1boy, 1girl, kissing", AnimeRealismTags);
        var sentence = AddRealismSentence("Two people dancing in the rain", RealismSentence, RealismOpener);
        var dotted = AddRealismSentence("A fox.", AnimeRealismSentence);
        var photo = StylePreset.All.First(s => s.Key == "photo");
        var cine = StylePreset.All.First(s => s.Key == "cinematic");
        var photoNeg = "blurry, " + photo.Negative;
        var cineNeg = "blurry, " + cine.Negative;
        return tags == "1boy, 1girl, kissing, " + all
            && some == "1girl, Photorealistic, film_grain, (realistic:1.4), (raw photo:1.2), (realistic skin texture:1.2), skin pores, natural lighting"
            && AddRealismTags(tags, RealismTags) == tags && AddRealismSentence(sentence, RealismSentence) == sentence
            && Tags("(red hair, blue eyes:1.2), smile, <lora:a,b:1>").Length == 3
            && sentence == RealismOpener + "Two people dancing in the rain. " + RealismSentence
            && AddRealismSentence(sentence, RealismSentence, RealismOpener) == sentence
            && dotted == "A fox. " + AnimeRealismSentence
            && AddMissing("blurry", RealismTagsNegative, "blurry, Anime") == "blurry, " + string.Join(", ", RealismTagsNegative.Skip(1))
            && StripRealism(tags, "blurry, " + string.Join(", ", RealismTagsNegative)) is ("1boy, 1girl, kissing", "blurry", true)
            && StripRealism(anime, "blurry, " + string.Join(", ", AnimeRealismNegative)) is ("1boy, 1girl, kissing", "blurry", true)
            && StripRealism(sentence, string.Join(", ", RealismSentenceNegative)) is ("Two people dancing in the rain.", "", true)
            && StripRealism(dotted, null) is ("A fox.", null, true)
            && StripRealism("a fox, film grain", "blurry, anime") is ("a fox, film grain", "blurry, anime", false)
            && StripRealLife(AddRealLife("a fox", true)) is ("a fox", true) && StripRealLife(AddRealLife("A fox.", false)) is ("A fox.", true)
            && AddRealLife(AddRealLife("a fox", true), true) == AddRealLife("a fox", true) && StripRealLife("a fox") is ("a fox", false)
            && UnwrapAll(AddRealismTags(photo.Apply("a fox"), RealismTags), AddMissing(photoNeg, RealismTagsNegative, photoNeg)) is ("a fox", "blurry", var s1, true) && s1 == photo
            && UnwrapAll(AddRealismSentence(cine.Apply("a fox"), RealismSentence, RealismOpener), AddMissing(cineNeg, RealismSentenceNegative, cineNeg)) is ("a fox", "blurry", var s2, true) && s2 == cine
            && UnwrapAll(photo.Apply("a fox"), photoNeg) is ("a fox", "blurry", var s3, false) && s3 == photo
            && UnwrapAll("a fox", "blurry") is ("a fox", "blurry", var s4, false) && s4.Key == "none";
    }
}
