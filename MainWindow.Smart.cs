// Smart prompts: the prompt rewritten on its way to the model, never in the prompt box, by a small local AI (Ollama): sentences
// become tags for the tag-trained models (SDXL, Pony, Illustrious, NoobAI, Anima), tags become sentences for the sentence models
// (FLUX, Krea 2, Qwen-Image, MOSS-Image, Fibo), and a short idea is filled out with setting, light and framing.
// Ollama holds its small model whole in graphics memory and writes in seconds (ComfyUI's own text model streams in piece by piece
// for every word: about 4 minutes on a 6 GB card); keep_alive 0 hands the memory back to the picture model right after.
// The switch runs the AI: on starts Ollama's server (no window), off and closing Ember stop it (one the user started stays).
// A rewrite must keep the user's details: every meaningful word survives, and no colour or person is added (an earlier rewrite
// turned "the edge of the bed" into "on the bed" and changed a hair colour). One that doesn't is asked again, naming the words;
// failing that, the rules-only translation goes instead, which can't change anything.
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    const string KeepDetails = " Copy every colour, number, position (such as edge of, behind, on top of, next to), body part, piece of clothing and action exactly as the user wrote it. " +
        "Never replace a colour or add one, never move a person or an object, never add or remove a person.";
    const string ToTagsSystem = "Convert the user's picture description into comma-separated Danbooru-style tags for an image model trained on tags. " +
        "Order: the number of people (1girl, 1boy, 2girls), then each person's appearance, hair, eyes, body and clothing, then their pose, action and expression, " +
        "then the setting and background, then lighting and framing, then style. Keep every detail the user gave and add nothing they didn't say." + KeepDetails +
        " Keep words starting with @ exactly as written. Reply with the tags only, separated by commas.";
    const string ToSentencesSystem = "Rewrite the user's comma-separated image tags as a clear, natural description for an image model that reads plain sentences. " +
        "Say how many people there are and who they are, what each one looks like and wears, what they are doing, where it is, the lighting and framing, then the style. " +
        "Keep every detail the user gave and add nothing they didn't say." + KeepDetails + " Keep words starting with @ exactly as written. " +
        "Reply with the description only, in one to four sentences.";
    // a short idea also gets what a good picture needs around it, never about the people in it
    const string ExpandShort = " The user's idea is short: also add the details a strong picture needs around it (setting details, lighting, framing, mood, image quality), " +
        "but add nothing about the people: no colours, hair, eyes, body or clothing they didn't write.";

    readonly Dictionary<string, string> smartRewrites = new();
    string lastSmart;           // the last rewrite, shown on the switch's tooltip
    bool fastHelper;            // a ComfyUI text model call that should use the 4B writer
    Process ourOllama;          // the Ollama server Ember started (and stops); null when it was already running or isn't installed
    bool smartNoted;

    bool SmartOn => SmartSwitch?.IsChecked == true;

    // the Qwen3-VL 4B to write with in ComfyUI (Improve prompt's fast choice): an uncensored copy first
    string Writer4B => textEncoders.Where(t => PartKind("text_encoders", t) == "qwen3vl_4b")
        .OrderByDescending(t => Regex.IsMatch(t, "heretic|abliterat|uncensor", RegexOptions.IgnoreCase)).FirstOrDefault() ?? kreaTe;

    // ---------------- the local AI ----------------
    static string OllamaExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");

    // Ollama's server alone (no window, no tray icon); true when it answers
    async Task<bool> StartOllama()
    {
        if ((await OllamaModels()).Count > 0) return true;                   // running already (perhaps the user's own)
        if (!File.Exists(OllamaExe)) return false;
        try { ourOllama = Process.Start(new ProcessStartInfo(OllamaExe, "serve") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }); }
        catch { return false; }
        for (int i = 0; i < 20; i++) { await Task.Delay(500); if ((await OllamaModels()).Count > 0) return true; }
        return false;
    }

    // the server Ember started, stopped (with the model runner it spawned); one the user started is left alone
    void StopOurOllama()
    {
        try { if (ourOllama is { HasExited: false }) ourOllama.Kill(entireProcessTree: true); } catch { }
        ourOllama = null;
    }

    // the model to write with: the one picked as the prompt helper, an uncensored one, then Qwen, then Llama
    async Task<string> SmartModel()
    {
        if (!await StartOllama()) return null;
        var models = await OllamaModels();
        if (settings.HelperModel?.StartsWith("Ollama: ") == true && models.Contains(settings.HelperModel["Ollama: ".Length..])) return settings.HelperModel["Ollama: ".Length..];
        // an uncensored one first (a standard one tones down or refuses adult prompts), its text-only build before one with picture reading
        return models.Where(m => Regex.IsMatch(m, "abliterat|uncensor|heretic", RegexOptions.IgnoreCase)).OrderByDescending(m => m.Contains("text", StringComparison.OrdinalIgnoreCase)).FirstOrDefault()
            ?? models.FirstOrDefault(m => m.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)) ?? models.FirstOrDefault(m => m.StartsWith("llama3", StringComparison.OrdinalIgnoreCase));
    }

    async Task<string> AskOllamaQuick(string model, string prompt, string system, double temperature, int maxTokens)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["system"] = system, ["prompt"] = prompt, ["stream"] = false, ["keep_alive"] = 0, ["think"] = false,     // Qwen 3.5: answer, don't reason first
            ["options"] = new JsonObject { ["temperature"] = temperature, ["num_predict"] = maxTokens },
        };
        using var r = await ollama.PostAsync($"{OllamaApi}/api/generate", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        r.EnsureSuccessStatusCode();
        var text = JsonNode.Parse(await r.Content.ReadAsStringAsync())?["response"]?.ToString() ?? "";
        return Regex.Replace(text, @"<think>.*?</think>", "", RegexOptions.Singleline).Trim().Trim('"');
    }

    // ---------------- the rewrite ----------------
    // what to do with these words: write them as tags or sentences, and whether to fill out a short idea; null: leave as written
    (bool Tags, bool Expand)? SmartTarget(string words)
    {
        int count = Tags(words).Where(t => !QualityTag.IsMatch(TagKey(t))).Sum(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (count == 0) return null;
        bool expand = count <= 12;
        bool tags = IsTagPrompt(words);
        if (TagModel ? !tags || expand : tags || expand) return (TagModel, expand);
        return null;
    }

    async Task<string> SmartPrompt(string prompt)
    {
        if (!SmartOn) return prompt;
        var loras = string.Join(" ", LoraTag.Matches(prompt).Select(m => m.Value));
        var words = LoraTag.Replace(prompt, "").Trim().Trim(',').Trim();
        if (SmartTarget(words) is not var (toTags, expand)) return prompt;
        var key = (toTags ? "tags|" : "sentences|") + (expand ? "full|" : "") + words;
        if (!smartRewrites.TryGetValue(key, out var rewrite))
        {
            rewrite = null;
            if (await SmartModel() is string model)
            {
                var system = (toTags ? ToTagsSystem : ToSentencesSystem) + (expand ? ExpandShort : "");
                for (int attempt = 0; attempt < 2 && rewrite == null; attempt++)
                {
                    string answer;
                    try { answer = await AskOllamaQuick(model, words, system, attempt == 0 ? (expand ? 0.4 : 0.1) : 0.0, toTags ? 180 : 220); }
                    catch { break; }
                    answer = answer.Trim().Trim('"');
                    if (toTags) answer = string.Join(", ", UniqueTags(answer));
                    if (Faithful(words, answer)) rewrite = answer;
                    // asked once more, naming what it dropped or added
                    else system += $" These words must appear in your answer: {string.Join(", ", MissingWords(words, answer))}. Use no colour that isn't in the user's words.";
                }
            }
            else if (!smartNoted) { smartNoted = true; Note("Smart prompts needs Ollama and a model for its AI rewrites: switch it off and on to see how to get them. Until then it only translates tags and sentences."); }
            // no AI, or its rewrites changed the user's details: the rules-only translation, which keeps every word
            rewrite ??= TagModel && !IsTagPrompt(words) ? SentencesToTags(words) : !TagModel && IsTagPrompt(words) ? TagsToSentence(words) : words;
            smartRewrites[key] = rewrite;
        }
        lastSmart = rewrite;
        return loras == "" ? rewrite : rewrite + " " + loras;
    }

    // ---------------- keeping the user's details ----------------
    // small linking words that don't carry a detail
    static readonly HashSet<string> LinkWords = new(["the", "and", "with", "her", "his", "she", "him", "they", "them", "their", "are", "was", "were", "has", "have", "had",
        "for", "from", "into", "onto", "over", "under", "near", "this", "that", "very", "while", "who", "its", "there", "then", "but", "not", "which", "being", "been",
        "some", "any", "one", "all", "each", "out", "off", "about", "also", "just", "can", "will", "would", "should", "make", "made", "picture", "image", "photo", "showing", "shows"]);
    static readonly Regex ColourWord = new(@"\b(blonde?|brunette|redhead|ginger|auburn|black|brown|white|silver|grey|gray|golden|gold|red|pink|blue|green|purple|violet|orange|yellow|teal|cyan|platinum)\b", RegexOptions.IgnoreCase);
    static readonly Regex PersonWord = new(@"\b(man|men|woman|women|girl|girls|boy|boys|\dgirls?|\dboys?)\b", RegexOptions.IgnoreCase);

    // the user's meaningful words the rewrite lost (word forms may change: "handcuffed" -> "handcuffs", "blonde" -> "blond", so five letters are looked for)
    static List<string> MissingWords(string original, string rewrite)
    {
        var have = rewrite.ToLowerInvariant();
        return Regex.Matches(original.ToLowerInvariant(), @"[a-z][a-z'-]{2,}").Select(m => m.Value.Trim('\'', '-'))
            .Where(w => w.Length >= 3 && !LinkWords.Contains(w) && !have.Contains(w.Length > 5 ? w[..5] : w)).Distinct().ToList();
    }

    // every detail kept, and no colour or kind of person the user didn't write
    static bool Faithful(string original, string rewrite)
    {
        if (string.IsNullOrWhiteSpace(rewrite) || MissingWords(original, rewrite).Count > 0) return false;
        var colours = ColourWord.Matches(original).Select(m => m.Value.ToLowerInvariant().TrimEnd('e')).ToHashSet();
        if (ColourWord.Matches(rewrite).Any(m => !colours.Contains(m.Value.ToLowerInvariant().TrimEnd('e')))) return false;
        var people = PersonWord.Matches(original).Select(m => PersonKind(m.Value)).ToHashSet();
        return PersonWord.Matches(rewrite).All(m => people.Contains(PersonKind(m.Value)));
    }

    static string PersonKind(string w) => Regex.IsMatch(w, "wom|girl", RegexOptions.IgnoreCase) ? "f" : "m";

    // ---------------- the rules-only translation (no AI: it can't change anything) ----------------
    static readonly Regex Filler = new(@"\b(a|an|the|is|are|was|were|be|being|there|it's|its)\b", RegexOptions.IgnoreCase);

    // "A blonde woman is sitting on the edge of the bed. The man is handcuffed." -> "blonde woman sitting on edge of bed, man handcuffed"
    static string SentencesToTags(string text)
    {
        var pieces = Regex.Split(text, @"[.;!?\n]+|,|\b(?:while|whereas)\b", RegexOptions.IgnoreCase)
            .Select(p => Regex.Replace(Filler.Replace(p, " "), @"\s+", " ").Trim().Trim(',', ':'))
            .Where(p => p != "");
        return string.Join(", ", pieces);
    }

    // "1girl, 1boy, long_hair, kissing" -> "A woman and a man: long hair, kissing."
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

    // --selftest part: the guard keeps details (words, colours, people), and the rules-only translations keep every word
    static bool SelfTestSmart() =>
        Faithful("a blonde woman sitting on the edge of the bed, man is handcuffed", "1boy, 1girl, blonde hair, woman, sitting, edge of bed, man, handcuffs")
        && !Faithful("a blonde woman sitting on the edge of the bed", "1girl, brown hair, woman, sitting on bed")
        && !Faithful("a woman on a beach at sunset", "a brunette woman on a sandy beach at sunset, warm light")
        && !Faithful("a woman on a beach", "a woman and a man on a beach")
        && Faithful("a woman on a beach at sunset", "A woman standing on a beach at sunset, warm golden-hour light, wide shot") == false     // "golden" is a colour she didn't write
        && Faithful("a woman on a beach at sunset", "A woman standing on a beach at sunset, warm light, wide shot")
        && MissingWords("woman with red lipstick", "a woman smiling").SequenceEqual(new[] { "red", "lipstick" })
        && SentencesToTags("A blonde woman is sitting on the edge of the bed. The man is handcuffed.") == "blonde woman sitting on edge of bed, man handcuffed"
        && TagsToSentence("1girl, 1boy, long_hair, kissing, beach") == "A woman and a man: long hair, kissing, beach."
        && TagsToSentence("masterpiece, 2girls, red hair") == "masterpiece. Two women: red hair.";

    // ---------------- the switch ----------------
    bool closingHooked;
    const string OllamaPage = "https://ollama.com/download";
    const string BigWriter = "hf.co/HauhauCS/Qwen3.5-9B-Uncensored-HauhauCS-Aggressive:Q4_K_M";     // uncensored, the smartest that runs here: 5.2 GB
    const string SmallWriter = "huihui_ai/qwen2.5-abliterate:3b";                                    // uncensored, the fastest: about 2 GB
    static string PullLines => $"   ollama pull {BigWriter}\n      (uncensored, smartest, 5.2 GB)\n   ollama pull {SmallWriter}\n      (uncensored, fastest, 2 GB)";

    // on starts the local AI, off stops the one Ember started; remembered with the other settings.
    // Switched on by hand, it also says what's missing and how to get it (a copy given to a friend may have no Ollama yet)
    void Smart_Changed(object sender, RoutedEventArgs e)
    {
        if (settings != null) settings.SmartPromptsOn = SmartOn;
        if (!closingHooked) { closingHooked = true; Closed += (_, _) => StopOurOllama(); }
        if (!SmartOn) StopOurOllama();
        else if (IsLoaded) _ = CheckSmartReady();
        else _ = StartOllama();
    }

    async Task<bool> OllamaAnswers()
    {
        try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await ollama.GetStringAsync($"{OllamaApi}/api/version", cts.Token); return true; }
        catch { return false; }
    }

    async Task CheckSmartReady()
    {
        if (!File.Exists(OllamaExe) && !await OllamaAnswers())
        {
            if (MessageBox.Show(this, "Smart prompts uses Ollama, a free program that runs a small AI on your own computer (nothing goes online). It isn't installed.\n\n" +
                    $"1. Download and install Ollama: {OllamaPage}\n2. Open PowerShell and run one of these:\n{PullLines}\n3. Switch Smart prompts off and on again.\n\n" +
                    "Until then Smart prompts only translates tags and sentences by rules.\n\nOpen the Ollama download page now? The first command is copied for you.",
                    "Smart prompts needs Ollama", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo(OllamaPage) { UseShellExecute = true }); } catch { }
                try { Clipboard.SetText($"ollama pull {BigWriter}"); } catch { }
            }
            return;
        }
        Note("Starting the local AI for Smart prompts…");
        if (!await StartOllama()) { Note("Ollama is installed but didn't start. Open Ollama once, then switch Smart prompts off and on again.", true); return; }
        var model = await SmartModel();
        if (model == null)
        {
            try { Clipboard.SetText($"ollama pull {BigWriter}"); } catch { }
            MessageBox.Show(this, $"Ollama is running but has no model to write with. Open PowerShell and run one of these:\n{PullLines}\n\n" +
                "Then switch Smart prompts off and on again. The first command is already copied: paste it with Ctrl+V.",
                "Smart prompts needs a model", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!Regex.IsMatch(model, "abliterat|uncensor|heretic", RegexOptions.IgnoreCase))
        {
            try { Clipboard.SetText($"ollama pull {BigWriter}"); } catch { }
            MessageBox.Show(this, $"Smart prompts will use {model}, a standard model: it may tone down or refuse adult prompts (then your prompt goes as written).\n\n" +
                $"For an uncensored one, open PowerShell and run one of these:\n{PullLines}\n\nThe first command is already copied: paste it with Ctrl+V.",
                "Smart prompts: a standard model", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Note($"Smart prompts is ready: {model} writes the rewrites, on this computer.");
    }

    void Smart_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        SmartSwitch.ToolTip = "Rewrites your prompt for the model with a small local AI (Ollama), without changing the prompt box: sentences become tags for SDXL, Pony, " +
            "Illustrious and Anima models; tags become sentences for FLUX, Krea 2, Qwen-Image and MOSS-Image; a short idea gets setting, light and framing. " +
            "Your details are checked: a rewrite that drops a word or adds a colour or a person isn't used. On starts the AI, off stops it." +
            (lastSmart == null ? "" : "\n\nLast rewrite: " + lastSmart);
}
