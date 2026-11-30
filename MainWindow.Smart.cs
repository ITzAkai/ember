// Smart prompts (on by default): a prompt in the wrong kind of words for the model is rewritten into its own before the picture is
// made, by the local text model, never in the prompt box. Tag-trained models (SDXL, Pony, Illustrious, NoobAI, Anima) follow
// "1girl, red hair, smiling" far better than a paragraph; the sentence models (FLUX, Krea 2, Qwen-Image, MOSS-Image, Fibo) the
// other way round. A prompt already in the model's kind goes as written, and each rewrite is kept, so the same prompt pays once.
// LoRA tags (<lora:…>) stay as they were; the rest of Precise prompts and Max realism then work on the rewrite.
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    const string ToTagsSystem = "Convert the user's picture description into comma-separated Danbooru-style tags for an image model trained on tags. " +
        "Order: the number of people (1girl, 1boy, 2girls), then each person's appearance, hair, eyes, body and clothing, then their pose, action and expression, " +
        "then the setting and background, then lighting and framing, then style. Keep every detail the user gave and add nothing they didn't say. " +
        "Keep words starting with @ exactly as written. Reply with the tags only, separated by commas.";
    const string ToSentencesSystem = "Rewrite the user's comma-separated image tags as a clear, natural description for an image model that reads plain sentences. " +
        "Say how many people there are and who they are, what each one looks like and wears, what they are doing, where it is, the lighting and framing, then the style. " +
        "Keep every detail the user gave and add nothing they didn't say. Keep words starting with @ exactly as written. " +
        "Reply with the description only, in one to four sentences.";

    readonly Dictionary<string, string> smartRewrites = new();
    string lastSmart;           // the last rewrite, shown on the switch's tooltip

    bool SmartOn => SmartSwitch?.IsChecked == true;
    bool fastHelper;            // the text model call is Smart prompts': the 4B writer, and SmartLimit to finish in
    // how long a picture waits for its rewrite before it goes as written: on a 6 GB card a rewrite took about 4 minutes
    static readonly TimeSpan SmartLimit = TimeSpan.FromSeconds(30);

    // the Qwen3-VL 4B to write with: an uncensored copy (heretic, abliterated) first, as the stock one tones down adult prompts
    string Writer4B => textEncoders.Where(t => PartKind("text_encoders", t) == "qwen3vl_4b")
        .OrderByDescending(t => System.Text.RegularExpressions.Regex.IsMatch(t, "heretic|abliterat|uncensor", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).FirstOrDefault() ?? kreaTe;

    // a short idea also gets what a good picture needs around it; who's in it and what they do stay exactly as asked
    const string ExpandShort = " The user's idea is short: also add the details a strong picture needs that fit it (setting details, lighting, framing, mood, image quality), " +
        "without changing or adding people, what they look like or what they are doing.";

    // what Smart prompts does with these words: write them as tags or as sentences, and whether to fill out a short idea; null: leave as written
    (bool Tags, bool Expand)? SmartTarget(string words)
    {
        int count = Tags(words).Where(t => !QualityTag.IsMatch(TagKey(t))).Sum(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (count == 0) return null;
        bool expand = count <= 12;
        bool tags = IsTagPrompt(words);
        if (TagModel ? !tags || expand : tags || expand) return (TagModel, expand);
        return null;
    }

    // the prompt in the model's kind of words: as written when that's already so, when Smart prompts is off, or when the rewrite fails
    async Task<string> SmartPrompt(string prompt)
    {
        if (!SmartOn) return prompt;
        var loras = string.Join(" ", LoraTag.Matches(prompt).Select(m => m.Value));
        var words = LoraTag.Replace(prompt, "").Trim().Trim(',').Trim();
        if (SmartTarget(words) is not var (toTags, expand)) return prompt;
        var key = (toTags ? "tags|" : "sentences|") + (expand ? "full|" : "") + words;
        if (!smartRewrites.TryGetValue(key, out var rewrite))
        {
            plainHelper = true;         // the plain helper: MOSS-Image's would write a caption of its own
            fastHelper = true;          // and the 4B, which leaves room for the picture model
            try
            {
                // the "as written" systems also turn tags into tags (or sentences into sentences): only filling out is new then
                var system = (toTags ? ToTagsSystem : ToSentencesSystem).Replace("Convert the user's picture description into", "Write the user's picture idea as")
                    .Replace("Rewrite the user's comma-separated image tags as", "Write the user's picture idea as") + (expand ? ExpandShort : "");
                rewrite = await AskTextModel(words, system, null,
                    expand ? "Smart prompts: filling out your idea for this model…" : toTags ? "Smart prompts: writing your prompt as tags, which this model follows best…"
                        : "Smart prompts: writing your tags as a description, which this model follows best…",
                    maxTokens: toTags ? 140 : 180, temperature: expand ? 0.5 : 0.2);      // short: each word costs time on a small card
            }
            finally { plainHelper = false; fastHelper = false; }
            if (string.IsNullOrWhiteSpace(rewrite)) { smartRewrites[key] = words; return prompt; }       // too slow or failed: this prompt goes as written from now on
            rewrite = rewrite.Trim().Trim('"');
            if (toTags) rewrite = string.Join(", ", UniqueTags(rewrite));
            smartRewrites[key] = rewrite;
        }
        lastSmart = rewrite;
        return loras == "" ? rewrite : rewrite + " " + loras;
    }

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Smart_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.SmartPromptsOn = SmartOn; }

    void Smart_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        SmartSwitch.ToolTip = "Rewrites a prompt that's in the wrong kind of words for the model, without changing the prompt box: sentences become tags for " +
            "SDXL, Pony, Illustrious and Anima models; tags become sentences for FLUX, Krea 2, Qwen-Image and MOSS-Image. Every detail is kept. " +
            "A short idea (12 words or fewer) is also filled out with setting, lighting and framing; who's in it and what they do stay as you wrote. " +
            "The local text model writes it: on a 6 GB card that takes 1 to 4 minutes before the picture starts (the same prompt is rewritten only once). Off by default for that reason." +
            (lastSmart == null ? "" : "\n\nLast rewrite: " + lastSmart);
}
