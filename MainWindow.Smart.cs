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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageForge;

public partial class MainWindow
{
    // the rules every rewrite follows: the picture asked for, made easier for the model to follow, never a different one
    const string KeepDetails = " Rules: your job is to make the image model follow the user's picture more precisely, never to change it. " +
        "Keep the main theme, the setting and the mood the user chose. Copy every colour, hair colour and hairstyle, number, position and pose " +
        "(such as edge of, behind, on top of, next to, kneeling, lying on her back), body part, piece of clothing and action exactly as the user wrote it, " +
        "and keep who does what to whom. Never replace a colour or add one, never move a person or an object, never change a pose, " +
        "never add or remove a person. Everyone is an adult.";
    const string ToTagsSystem = "Convert the user's picture description into comma-separated Danbooru-style tags for an image model trained on tags. " +
        "Order: the number of people (1girl, 1boy, 2girls), then each person's appearance, hair, eyes, body and clothing, then their pose, action and expression, " +
        "then the setting and background, then lighting and framing, then style. Keep every detail the user gave and add nothing they didn't say." + KeepDetails +
        " Keep words starting with @ exactly as written. Reply with the tags only, separated by commas.";
    const string ToSentencesSystem = "Rewrite the user's comma-separated image tags as a clear, natural description for an image model that reads plain sentences. " +
        "Say how many people there are and who they are, what each one looks like and wears, what they are doing, where it is, then the lighting, framing and style the user gave (invent none). " +
        "Keep every detail the user gave and add nothing they didn't say." + KeepDetails + " Keep words starting with @ exactly as written. " +
        "Reply with the description only, in one to four sentences.";
    // sentences for a sentence model: each person's details told together, so the model can't hand them to someone else
    const string ClarifySystem = "Rewrite the user's picture description for an image model that reads plain sentences, so it can't mix up who is who. " +
        "Say how many people there are, then give each person their own sentence holding everything about that person: looks, hair, clothing, pose, " +
        "what they are doing and what is done to them (if the man is handcuffed, say the man's wrists are handcuffed). Then the setting, then the lighting, framing and style the user gave: invent no style, framing or camera they didn't ask for. " +
        "Keep every detail the user gave and add nothing they didn't say." + KeepDetails + " Keep words starting with @ exactly as written. " +
        "Reply with the description only.";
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

    // Ollama's server alone (no window, no tray icon); true when it answers, even with no model yet
    async Task<bool> StartOllama(CancellationToken stop = default)
    {
        if (await OllamaAnswers()) return true;                   // running already (Ember's, or the user's own)
        if (!File.Exists(OllamaExe)) return false;
        try { ourOllama = Process.Start(new ProcessStartInfo(OllamaExe, "serve") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }); }
        catch { return false; }
        for (int i = 0; i < 40; i++)
        {
            try { await Task.Delay(250, stop); } catch { return false; }
            if (await OllamaAnswers()) return true;
        }
        return false;
    }

    // the server Ember started, stopped (with the model runner it spawned, so its memory comes back); one the user started is left alone
    void StopOurOllama()
    {
        try { if (ourOllama is { HasExited: false }) { ourOllama.Kill(entireProcessTree: true); ourOllama.WaitForExit(3000); } } catch { }
        ourOllama = null;
    }

    int aiUsers;                                        // rewrites under way: the server closes when the last one ends
    readonly HashSet<string> aiLoaded = new();          // models asked this time, unloaded from a server the user started
    bool comfyFreed;                                    // ComfyUI's models already sent off for this opening

    // the local AI for one rewrite (or several in a row, nested: the prompt and its negative share one opening, one model load):
    // opened (and waited for), used, then closed again, so the picture or video gets all the memory. Cancelling the job stops it mid-answer.
    async Task<T> WithLocalAi<T>(Job job, Func<CancellationToken, Task<T>> work)
    {
        var outer = job?.Thinking;
        using var cts = outer == null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(outer.Token);
        if (job != null && outer == null) job.Thinking = cts;
        aiUsers++;
        try { return await work(cts.Token); }
        finally
        {
            if (job != null && outer == null) job.Thinking = null;
            if (--aiUsers == 0)
            {
                if (ourOllama != null) StopOurOllama();
                else foreach (var m in aiLoaded) try { await ollama.PostAsync($"{OllamaApi}/api/generate", new StringContent(new JsonObject { ["model"] = m, ["keep_alive"] = 0 }.ToJsonString(), Encoding.UTF8, "application/json")); } catch { }
                aiLoaded.Clear();
                comfyFreed = false;
            }
        }
    }

    // ComfyUI idle: the models it holds leave the graphics card and memory just before the AI loads, so it loads and answers faster.
    // ComfyUI stays running and connected and loads its model again for the next picture. Not while it's making something.
    async Task FreeComfyForAi(CancellationToken stop)
    {
        if (comfyFreed || jobs.Any(j => j.Id != null)) return;
        comfyFreed = true;
        try { await http.PostAsync("/free", Json(new JsonObject { ["unload_models"] = true, ["free_memory"] = true }), stop); await Task.Delay(700, stop); } catch { }
    }

    // a job's placeholder saying what the local AI is doing; null restores it
    static void AiStage(Job job, ref string was, string stage)
    {
        if (job?.Slots.FirstOrDefault() is not { } slot) return;
        if (stage != null) { was ??= slot.Progress; slot.Progress = "Smart prompts: " + stage; }
        else if (slot.Progress?.StartsWith("Smart prompts: ") == true) slot.Progress = was;
    }

    // the model to write with: the one picked as the prompt helper, an uncensored one, then Qwen, then Llama
    async Task<string> SmartModel(CancellationToken stop = default)
    {
        if (!await StartOllama(stop)) return null;
        var models = await OllamaModels();
        if (settings.HelperModel?.StartsWith("Ollama: ") == true && models.Contains(settings.HelperModel["Ollama: ".Length..])) return settings.HelperModel["Ollama: ".Length..];
        // an uncensored one first (a standard one tones down or refuses adult prompts), its text-only build before one with picture reading
        return models.Where(m => Regex.IsMatch(m, "abliterat|uncensor|heretic", RegexOptions.IgnoreCase)).OrderByDescending(m => m.Contains("text", StringComparison.OrdinalIgnoreCase)).FirstOrDefault()
            ?? models.FirstOrDefault(m => m.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)) ?? models.FirstOrDefault(m => m.StartsWith("llama3", StringComparison.OrdinalIgnoreCase));
    }

    // the model stays loaded between the tries of one rewrite (WithLocalAi unloads it after); with no stop token it unloads at once
    async Task<string> AskOllamaQuick(string model, string prompt, string system, double temperature, int maxTokens, string picture = null, CancellationToken stop = default)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["system"] = system, ["prompt"] = prompt, ["stream"] = false, ["think"] = false,     // Qwen 3.5: answer, don't reason first
            ["keep_alive"] = stop.CanBeCanceled ? "2m" : 0,
            ["options"] = new JsonObject { ["temperature"] = temperature, ["num_predict"] = maxTokens },
        };
        if (picture != null) body["images"] = new JsonArray(picture);
        if (stop.CanBeCanceled) { await FreeComfyForAi(stop); aiLoaded.Add(model); }
        using var r = await ollama.PostAsync($"{OllamaApi}/api/generate", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), stop);
        r.EnsureSuccessStatusCode();
        var text = JsonNode.Parse(await r.Content.ReadAsStringAsync(stop))?["response"]?.ToString() ?? "";
        return Regex.Replace(text, @"<think>.*?</think>", "", RegexOptions.Singleline).Trim().Trim('"');
    }

    // ---------------- the rewrite ----------------
    // what to do with these words: write them as tags or sentences, and whether to fill out a short idea; null: leave as written
    // Every prompt goes to the AI: one already in the model's kind of words is put in order (tags) or written so each person's details
    // sit with that person (sentences: "the man is handcuffed" stays on the man)
    (bool Tags, bool Expand)? SmartTarget(string words)
    {
        int count = Tags(words).Where(t => !QualityTag.IsMatch(TagKey(t))).Sum(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        return count == 0 ? null : (TagModel, count <= 12);
    }

    async Task<string> SmartPrompt(string prompt, Job job = null)
    {
        if (!SmartOn || SmartLocked(prompt)) return prompt;           // a prompt the local AI wrote goes as it is, unless unlocked
        var loras = string.Join(" ", LoraTag.Matches(prompt).Select(m => m.Value));
        var words = LoraTag.Replace(prompt, "").Trim().Trim(',').Trim();
        if (SmartTarget(words) is not var (toTags, expand)) return prompt;
        var key = (toTags ? "tags|" : "sentences|") + (expand ? "full|" : "") + words;
        if (!smartRewrites.TryGetValue(key, out var rewrite))
        {
            bool answered = false;          // the AI gave its answers: remembered, so the same words aren't asked again
            string was = null;
            AiStage(job, ref was, "opening the local AI…");
            rewrite = await WithLocalAi(job, async stop =>
            {
                if (await SmartModel(stop) is not string model)
                {
                    if (!smartNoted && !stop.IsCancellationRequested) { smartNoted = true; Note("Smart prompts needs Ollama and a model for its AI rewrites: switch it off and on to see how to get them. Until then it only translates tags and sentences."); }
                    return null;
                }
                AiStage(job, ref was, "writing the prompt…");
                var system = (toTags ? ToTagsSystem : IsTagPrompt(words) ? ToSentencesSystem : ClarifySystem) + (expand ? ExpandShort : "") + ChatContext(ChatThatWrote(prompt));
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    string answer;
                    try { answer = await AskOllamaQuick(model, words, system, attempt == 0 ? (expand ? 0.4 : 0.1) : 0.0, Math.Max(toTags ? 180 : 220, words.Length / 2), stop: stop); }
                    catch { return null; }
                    answer = answer.Trim().Trim('"');
                    if (toTags) answer = string.Join(", ", UniqueTags(answer));
                    // tags already, nothing to fill out: the AI may only put them in order, never add or drop one
                    if (toTags && !expand && IsTagPrompt(words)) answer = KeepOnlyUsersTags(answer, UniqueTags(words));
                    if (Faithful(words, answer)) { answered = true; return answer; }
                    // asked once more, naming what it dropped or added
                    system += $" These words must appear in your answer: {string.Join(", ", MissingWords(words, answer))}. Use no colour that isn't in the user's words.";
                }
                answered = true;
                return null;
            });
            AiStage(job, ref was, null);
            if (job != null && !jobs.Contains(job)) return prompt;          // cancelled while the AI wrote
            // no AI, or its rewrites changed the user's details: the rules-only translation, which keeps every word
            rewrite ??= TagModel && !IsTagPrompt(words) ? SentencesToTags(words) : !TagModel && IsTagPrompt(words) ? TagsToSentence(words) : words;
            if (answered) smartRewrites[key] = rewrite;
            if (answered && PromptKey(rewrite) != PromptKey(words))
                LogSmart(prompt, toTags ? "Wrote your prompt as tags for the model, with your details kept." : "Wrote your prompt as clear sentences for the model, with your details kept.", loras == "" ? rewrite : rewrite + " " + loras);
        }
        lastSmart = rewrite;
        return loras == "" ? rewrite : rewrite + " " + loras;
    }

    // ---------------- the negative: what would spoil the user's picture ----------------
    const string NegativeSystem = "You write the negative prompt for an image model: a short comma-separated list of what must NOT appear, so the model draws exactly the user's picture. " +
        "Give at most 20 different phrases, then stop. First what would contradict the description: if the user named a hair colour, other hair colours; " +
        "if they named the number of people, more people (for 1girl: 2girls, multiple girls); if they named a hair length, the other length. " +
        "Then the usual flaws: extra limbs, extra fingers, deformed hands, merged bodies, bad anatomy, distorted face, blurry, watermark, text. " +
        "Never list anything the description asks for or anything taken from it, never put 'no' in front of a phrase, and add nothing else. " +
        "Everyone is an adult. Reply with the list only.";
    const string VideoNegativeExtra = " It is a video: also list flicker, frozen motion, morphing, sudden cuts.";

    bool SmartNegativeOn => SmartOn && SmartNegativeSwitch?.IsChecked == true;

    void SmartNegative_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.SmartNegativeOn = SmartNegativeSwitch.IsChecked == true; }

    // the AI's list, cut to what can't fight the prompt: no colour the prompt uses, and no phrase whose words are all in the prompt
    // (a negative works by idea, not by who: "kneeling woman" would push away both the kneeling and the woman)
    // a colour's family, so "brunette" in the prompt also keeps "brown hair" out of the negative
    static string ColourFamily(string colour) => colour.ToLowerInvariant() switch
    {
        "blond" or "blonde" or "golden" or "gold" or "yellow" or "platinum" => "blond",
        "brunette" or "brown" => "brown",
        "redhead" or "ginger" or "auburn" or "red" => "red",
        "grey" or "gray" or "silver" => "grey",
        "violet" or "purple" => "purple",
        "teal" or "cyan" => "cyan",
        var c => c,
    };

    static readonly Regex HairTone = new(@"\b(dark|light|pale|bright|fair|dyed|colou?red|multicolou?red|two-tone)[\s_-]+hair\b", RegexOptions.IgnoreCase);
    static readonly Regex HairColour = new(@"\b(blonde?|brunette|redhead|ginger|auburn|platinum)\b|\b(black|brown|white|silver|grey|gray|golden|red|pink|blue|green|purple|violet|orange|yellow|teal|cyan)[\s_-]+hair", RegexOptions.IgnoreCase);

    // the AI's list, cut to what can't fight the prompt: no colour at all unless the prompt names a hair colour (other hair colours
    // would steer a hair the user left to the model or a LoRA), never a colour of the prompt's own family, and no phrase whose words
    // are all in the prompt (a negative works by idea, not by who: "kneeling woman" would push away both the kneeling and the woman)
    // how many women and men the prompt has: count tags, counted words ("two women"), or at least one for a plain word or pronoun
    static (int Men, int Women) PeopleIn(string positive)
    {
        int Tagged(string kind) => Regex.Matches(positive, $@"\b(\d+)\s*{kind}s?\b", RegexOptions.IgnoreCase).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
        int men = Tagged("boy"), women = Tagged("girl");
        if (CountPeople(positive) is var (m, w)) (men, women) = (Math.Max(men, m), Math.Max(women, w));
        if (women == 0 && Regex.IsMatch(positive, @"\b(women|girls|ladies)\b", RegexOptions.IgnoreCase)) women = 2;
        if (men == 0 && Regex.IsMatch(positive, @"\b(men|boys|guys)\b", RegexOptions.IgnoreCase)) men = 2;
        if (women == 0 && Regex.IsMatch(positive, @"\b(she|her|herself|woman|girl|female|lady|wife|girlfriend)\b", RegexOptions.IgnoreCase)) women = 1;
        if (men == 0 && Regex.IsMatch(positive, @"\b(he|him|his|himself|man|boy|male|guy|husband|boyfriend)\b", RegexOptions.IgnoreCase)) men = 1;
        return (men, women);
    }

    static readonly string[][] HairAspects =
    [
        ["short", "medium", "long", "bob", "shoulder", "pixie", "bald"],
        ["curly", "wavy", "straight", "messy", "braid", "braided", "ponytail", "twintails", "bun", "afro"],
    ];

    static string CleanNegative(string answer, string positive)
    {
        var have = positive.ToLowerInvariant();
        var families = ColourWord.Matches(positive).Select(m => ColourFamily(m.Value)).ToHashSet();
        bool hairGiven = HairColour.IsMatch(positive);
        var (men, women) = PeopleIn(positive);
        bool Fights(string tag)
        {
            var k = TagKey(tag);
            if (k.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5 || Regex.IsMatch(k, @"^(no|without|not) ")) return true;      // "no beard" names a beard
            // people: more than the prompt has guards it; as many or fewer (or any word for a kind it has) would remove someone
            var count = Regex.Match(k, @"^(\d+)\s*(girl|boy)s?$");
            if (count.Success) { int n = int.Parse(count.Groups[1].Value); if (n > 3 || n <= (count.Groups[2].Value == "girl" ? women : men)) return true; }
            else if (Regex.Match(k, @"^multiple (girl|boy)s$") is { Success: true } many) { if ((many.Groups[1].Value == "girl" ? women : men) >= 2) return true; }
            else if ((women > 0 && Regex.IsMatch(k, @"\b(girls?|wom[ae]n|females?|lady|ladies)\b")) || (men > 0 && Regex.IsMatch(k, @"\b(boys?|m[ae]n|males?|guys?)\b"))) return true;
            if (k is "solo" or "solo focus" && men + women <= 1) return true;
            if (Regex.IsMatch(k, @"^\d+\s*others?$|group") || (k.Contains("hair") && Regex.IsMatch(k, @"\b((fe)?males?|m[ae]n|wom[ae]n|girls?|boys?)\b"))) return true;
            // hair: a length or style only against one the prompt names (it would steer a hair left to the model or a LoRA)
            if (k.Contains("hair") && HairAspects.Any(a => a.Any(x => Regex.IsMatch(k, $@"\b{x}\b")) && !a.Any(x => Regex.IsMatch(have, $@"\b{x}\b")))) return true;
            if (!hairGiven && HairTone.IsMatch(k)) return true;
            var colours = ColourWord.Matches(k).Select(m => ColourFamily(m.Value)).ToList();
            if (colours.Count > 0 && (!hairGiven || colours.Any(families.Contains))) return true;
            var words = Regex.Matches(k, @"[a-z][a-z'-]{2,}").Select(m => m.Value).Where(w => !LinkWords.Contains(w)).ToList();
            return words.Count == 0 || words.All(w => have.Contains(w.Length > 5 ? w[..5] : w));
        }
        return string.Join(", ", Tags(answer).Select(t => t.Trim().Trim('.', '-', '*').Trim()).Where(t => t != "" && !Fights(t)).DistinctBy(TagKey).Take(25));
    }

    // the user's negative with the AI's guard after it (each phrase once)
    async Task<string> SmartNegative(string positive, string negative, Job job)
    {
        if (!SmartNegativeOn) return negative;
        var words = LoraTag.Replace(positive, "").Trim();
        if (words == "") return negative;
        var key = (VideoOn ? "negvideo|" : "neg|") + words;
        if (!smartRewrites.TryGetValue(key, out var guard))
        {
            bool answered = false;
            string was = null;
            AiStage(job, ref was, "opening the local AI…");
            guard = await WithLocalAi(job, async stop =>
            {
                if (await SmartModel(stop) is not string model) return null;
                AiStage(job, ref was, "writing the negative prompt…");
                try { var a = await AskOllamaQuick(model, words, NegativeSystem + (VideoOn ? VideoNegativeExtra : ""), 0.2, 160, stop: stop); answered = true; return a; }
                catch { return null; }
            });
            AiStage(job, ref was, null);
            if (job != null && !jobs.Contains(job)) return negative;
            guard = guard == null ? "" : CleanNegative(guard, words);
            if (answered) smartRewrites[key] = guard;
            if (answered && guard != "") LogSmart(positive, "Added a negative prompt that guards your picture: " + guard);
        }
        if (string.IsNullOrEmpty(guard)) return negative;
        if (string.IsNullOrWhiteSpace(negative)) return guard;
        var mine = Tags(negative).Select(TagKey).ToHashSet();
        var added = Tags(guard).Where(t => !mine.Contains(TagKey(t))).ToList();
        return added.Count == 0 ? negative : negative.TrimEnd().TrimEnd(',') + ", " + string.Join(", ", added);
    }

    // ---------------- a video from a picture: the motion fitted to the pose in it ----------------
    // The local AI looks at the start picture (who is where, how they lie or sit, what touches what) and writes the video prompt so the
    // action plays out from that exact position. It keeps the user's words and adds no colour or person. When its rewrite can't pass
    // that check, the user's words go as written with only the AI's motion sentences that add nothing else after them.
    const string FitVideoSystem = "You write the prompt for an image-to-video model. The picture is the video's first frame: the video starts exactly on it and moves on from there. " +
        "First look closely at the picture: how many people there are, where each one is, their exact pose and position, which way each one faces, " +
        "where their hands, arms, legs, hips and heads are, and what touches what. " +
        "Then rewrite the user's prompt as a video prompt in which the action the user asked for plays out from that exact position, the way it naturally moves: " +
        "which body parts move, in which direction, how far, how fast and in what rhythm, and how the bodies react (weight shifting, breathing, hair and skin moving, expressions). " +
        "If the action doesn't fit the pose as it is, describe the smallest natural movement from this pose into it. " +
        "Keep every word of the user's prompt, their looks, clothes, colours, body parts, actions, positions and numbers too, and build the motion around them. " +
        "Add nothing of your own about how anyone looks: no colour, hair, eyes, skin or clothing the user didn't write. " +
        "Never add or remove a person or an object, and say nothing about the camera. Keep words starting with @ exactly as written. " +
        "Reply with the video prompt only, in the present tense: two to five sentences, more only when the user's prompt is long.";

    readonly Dictionary<string, bool> seesPictures = new();
    bool videoNoted;

    // an Ollama model that can see pictures: the prompt helper's, an uncensored one, then any
    async Task<string> SmartVisionModel(CancellationToken stop = default)
    {
        if (!await StartOllama(stop)) return null;
        var helper = settings.HelperModel?.StartsWith("Ollama: ") == true ? settings.HelperModel["Ollama: ".Length..] : null;
        foreach (var m in (await OllamaModels()).OrderByDescending(m => m == helper)
                     .ThenByDescending(m => Regex.IsMatch(m, "abliterat|uncensor|heretic", RegexOptions.IgnoreCase)).ThenByDescending(m => m.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)))
            if (await SeesPictures(m)) return m;
        return null;
    }

    async Task<bool> SeesPictures(string model)
    {
        if (seesPictures.TryGetValue(model, out var yes)) return yes;
        try
        {
            using var r = await ollama.PostAsync($"{OllamaApi}/api/show", new StringContent(new JsonObject { ["model"] = model }.ToJsonString(), Encoding.UTF8, "application/json"));
            yes = (JsonNode.Parse(await r.Content.ReadAsStringAsync())?["capabilities"] as JsonArray)?.Any(c => c?.ToString() == "vision") == true;
        }
        catch { return false; }
        return seesPictures[model] = yes;
    }

    // the user's words as the AI gets them: no LoRA tags, no quality tags, and tags as a sentence (a picture-then-video bundle
    // films the picture tab's tag prompt)
    static string VideoWords(string typed)
    {
        var words = LoraTag.Replace(typed, "").Trim().Trim(',').Trim();
        return IsTagPrompt(words) ? TagsToSentence(string.Join(", ", Tags(words).Where(t => !QualityTag.IsMatch(TagKey(t))))) : words;
    }

    // the user's words exactly, then the AI's sentences that add no colour or person: what's kept of a rewrite that dropped a detail
    static string WordsWithMotion(string words, string answer)
    {
        var motion = Regex.Split(answer, @"(?<=[.!?])\s+").Select(s => s.Trim()).Where(s => s != "" && Faithful(words, words + " " + s, seen: true)).ToList();
        return motion.Count == 0 ? null : words.TrimEnd().TrimEnd('.') + ". " + string.Join(" ", motion);
    }

    // the start picture small (the pose reads as well at 672 px, and the AI answers several times faster)
    static string PictureForAi(byte[] png, int longSide = 672)
    {
        using var s = new MemoryStream(png);
        BitmapSource frame = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        double k = Math.Min(1, (double)longSide / Math.Max(frame.PixelWidth, frame.PixelHeight));
        if (k < 1) frame = new TransformedBitmap(frame, new ScaleTransform(k, k));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var o = new MemoryStream();
        encoder.Save(o);
        return Convert.ToBase64String(o.ToArray());
    }

    // the user's words fitted to the start picture, or null to film the prompt as written
    async Task<string> SmartVideoPrompt(Job job, string typed, byte[] start)
    {
        if (!SmartOn || start == null) return null;
        var words = VideoWords(typed);
        if (words == "") return null;
        var key = "video|" + Convert.ToHexString(SHA256.HashData(start))[..16] + "|" + words;
        if (smartRewrites.TryGetValue(key, out var known)) return lastSmart = known;
        string was = null, failed = null;
        bool answered = false;
        AiStage(job, ref was, "opening the local AI…");
        var rewrite = await WithLocalAi(job, async stop =>
        {
            if (await SmartVisionModel(stop) is not string model)
            {
                if (!videoNoted && !stop.IsCancellationRequested) { videoNoted = true; Note($"To fit the motion to the start picture, Smart prompts needs a model that can see pictures. In PowerShell run:  ollama pull {BigWriter}"); }
                return null;
            }
            AiStage(job, ref was, "looking at the start picture…");
            var picture = PictureForAi(start);
            var system = FitVideoSystem;
            string last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { last = (await AskOllamaQuick(model, "The user's prompt: " + words, system, attempt == 0 ? 0.3 : 0.0, 400, picture, stop)).Trim().Trim('"'); }
                catch (Exception e) when (!stop.IsCancellationRequested) { failed = e is TaskCanceledException ? "took too long" : "didn't answer"; return null; }
                catch { return null; }
                answered = true;
                if (Faithful(words, last, seen: true)) return last;
                var missing = MissingWords(words, last);
                system += (missing.Count > 0 ? $" These words must appear in your answer: {string.Join(", ", missing)}." : "") + " Add no colour and no person the user didn't write.";
            }
            return WordsWithMotion(words, last);
        });
        AiStage(job, ref was, null);
        if (!jobs.Contains(job)) return null;                  // cancelled while the AI looked
        if (failed != null) Note($"Smart prompts: the local AI {failed}, so the video uses your prompt as written.");
        else if (answered && rewrite == null) Note("Smart prompts: the AI's motion changed your details, so the video uses your prompt as written.");
        if (answered) smartRewrites[key] = rewrite;
        if (rewrite != null) LogSmart(typed, "Looked at the start picture and fitted the video's motion to the pose, with your words kept.", rewrite);
        return rewrite == null ? null : lastSmart = rewrite;
    }

    // a video's prompt (fitted to its start picture) and its negative through Smart prompts, in one opening of the local AI
    async Task<(string Prompt, string Negative)> SmartVideo(Job job, string typed, byte[] start, string prompt, string negative) =>
        !SmartOn || SmartLocked(typed) ? (prompt, negative) : await WithLocalAi(job, async _ =>
        {
            var seen = await SmartVideoPrompt(job, typed, start);
            if (seen != null) prompt = VideoPromptFrom(seen);
            return (prompt, WithoutConflicts(await SmartNegative(seen ?? VideoWords(typed), negative, job), prompt));
        });

    // the video prompt built from the fitted words, the way the video makers build it from the prompt box
    string VideoPromptFrom(string words) => WithRealism(WithCamera(LoraTag.Replace(CurrentStyle.Apply(Precise(words)), "").Trim()));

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

    // every detail kept, and no colour or kind of person the user didn't write.
    // seen: written while looking at the video's start picture, so "she" and "him" count as the woman and the man, and words that
    // name nobody ("they kiss") may name the people the picture shows
    static bool Faithful(string original, string rewrite, bool seen = false)
    {
        if (string.IsNullOrWhiteSpace(rewrite) || MissingWords(original, rewrite).Count > 0) return false;
        var colours = ColourWord.Matches(original).Select(m => m.Value.ToLowerInvariant().TrimEnd('e')).ToHashSet();
        if (ColourWord.Matches(rewrite).Any(m => !colours.Contains(m.Value.ToLowerInvariant().TrimEnd('e')))) return false;
        var people = PersonWord.Matches(original).Select(m => PersonKind(m.Value)).ToHashSet();
        if (seen)
        {
            if (Regex.IsMatch(original, @"\b(she|her|hers|herself)\b", RegexOptions.IgnoreCase)) people.Add("f");
            if (Regex.IsMatch(original, @"\b(he|him|his|himself)\b", RegexOptions.IgnoreCase)) people.Add("m");
            if (people.Count == 0) return true;
        }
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
        && TagsToSentence("masterpiece, 2girls, red hair") == "masterpiece. Two women: red hair."
        // a video from a picture: "she"/"him" are the woman and the man, words naming nobody may name the people shown, colours stay out
        && Faithful("she rides him slowly", "The woman sits astride the man and rides him slowly, rocking her hips forward and back.", seen: true)
        && !Faithful("she kisses her neck", "The woman kisses the man's neck softly.", seen: true)
        && Faithful("they kiss", "A woman and a man kiss softly, leaning closer.", seen: true)
        && !Faithful("they kiss", "A blonde woman and a man kiss.", seen: true)
        && !Faithful("they kiss", "A woman and a man kiss.")
        && VideoWords("masterpiece, best quality, 1girl, 1boy, kissing <lora:x:0.8>") == "A woman and a man: kissing."
        && VideoWords("a woman dancing <lora:x:1>") == "a woman dancing"
        // the AI's negative can't fight the prompt: not her own hair colour, not a pose she's in
        && CleanNegative("brown hair, blonde hair, kneeling woman, extra fingers, blurry", "a blonde woman kneeling on the bed") == "brown hair, extra fingers, blurry"
        // no hair colour written: no colour goes in (the LoRA or the model picks the hair); brunette keeps brown out
        && CleanNegative("brown hair, black hair, dark hair, no beard, 2girls, 40girls, extra fingers", "1girl, long hair, smiling") == "2girls, extra fingers"
        && CleanNegative("brown hair, black hair, blonde hair, blurry", "a brunette woman reading") == "black hair, blonde hair, blurry"
        // the AI's real answers: never a kind of person the prompt has, more of them only; a hair length only against the one written
        && CleanNegative("short hair, curly hair, black hair, 2girls, multiple girls, 1boy, child, woman, female, male hair, female hair, 1group, extra limbs",
            "1girl, long hair, smiling, park, sunny day") == "short hair, 2girls, multiple girls, 1boy, child, extra limbs"
        && CleanNegative("1girl, 2girls, 3girls, man, long hair, brown hair, bad anatomy", "Two women with short black hair dancing") == "3girls, man, long hair, brown hair, bad anatomy";

    // ---------------- the switch ----------------
    bool closingHooked;
    const string OllamaPage = "https://ollama.com/download";
    const string BigWriter = "hf.co/HauhauCS/Qwen3.5-9B-Uncensored-HauhauCS-Aggressive:Q4_K_M";     // uncensored, the smartest that runs here: 5.2 GB
    const string SmallWriter = "huihui_ai/qwen2.5-abliterate:3b";                                    // uncensored, the fastest: about 2 GB
    static string PullLines => $"   ollama pull {BigWriter}\n      (uncensored, smartest, sees pictures, 6.1 GB)\n   ollama pull {SmallWriter}\n      (uncensored, fastest, 2 GB)";

    // remembered with the other settings. The local AI isn't kept running: each rewrite opens it and closes it after.
    // Switched on by hand, it says what's missing and how to get it (a copy given to a friend may have no Ollama yet); off stops a rewrite under way
    void Smart_Changed(object sender, RoutedEventArgs e)
    {
        if (settings != null) settings.SmartPromptsOn = SmartOn;
        if (!closingHooked) { closingHooked = true; Closed += (_, _) => StopOurOllama(); }
        ShowSmartLock();
        if (!SmartOn)
        {
            foreach (var j in jobs) try { j.Thinking?.Cancel(); } catch { }
            if (aiUsers == 0) StopOurOllama();
        }
        else if (IsLoaded) _ = CheckSmartReady();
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
        Note("Checking the local AI for Smart prompts…");
        // opened just to look at its models, and closed again
        var (up, model, eyes) = await WithLocalAi(null, async stop =>
            await StartOllama(stop) ? (true, await SmartModel(stop), await SmartVisionModel(stop)) : (false, (string)null, (string)null));
        if (!up) { Note("Ollama is installed but didn't start. Open Ollama once, then switch Smart prompts off and on again.", true); return; }
        if (model == null)
        {
            try { Clipboard.SetText($"ollama pull {BigWriter}"); } catch { }
            MessageBox.Show(this, $"Ollama is installed but has no model to write with. Open PowerShell and run one of these:\n{PullLines}\n\n" +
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
        Note(eyes != null
            ? $"Smart prompts is ready: {model} writes your prompts and {eyes} fits a video's motion to its start picture. The AI opens only while it writes, then closes."
            : $"Smart prompts is ready: {model} writes your prompts, opening only while it writes. To fit a video's motion to its start picture too, run in PowerShell:  ollama pull {BigWriter}");
    }

    void Smart_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        SmartSwitch.ToolTip = "Rewrites every prompt for the model with a small local AI (Ollama), without changing the prompt box: sentences become tags for SDXL, Pony, " +
            "Illustrious and Anima models; tags become sentences for FLUX, Krea 2, Qwen-Image and MOSS-Image, with each person's details kept on that person; " +
            "a short idea gets setting, light and framing. For a video from a picture it looks at the picture and fits the motion to the pose. " +
            "Your details are checked: a rewrite that drops a word or adds a colour or a person isn't used. The AI opens only while it writes, then closes; " +
            "cancelling the picture stops it. The same prompt again reuses its last rewrite at once." +
            (lastSmart == null ? "" : "\n\nLast rewrite: " + lastSmart);
}
