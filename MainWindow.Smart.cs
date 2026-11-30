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

    // true: write it as tags; false: as sentences; null: it's already the model's kind (or too short to tell)
    bool? SmartTarget(string words)
    {
        if (words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 4) return null;
        bool tags = IsTagPrompt(words);
        return TagModel ? (tags ? null : true) : (tags ? false : null);
    }

    // the prompt in the model's kind of words: as written when that's already so, when Smart prompts is off, or when the rewrite fails
    async Task<string> SmartPrompt(string prompt)
    {
        if (!SmartOn) return prompt;
        var loras = string.Join(" ", LoraTag.Matches(prompt).Select(m => m.Value));
        var words = LoraTag.Replace(prompt, "").Trim().Trim(',').Trim();
        if (SmartTarget(words) is not bool toTags) return prompt;
        var key = (toTags ? "tags|" : "sentences|") + words;
        if (!smartRewrites.TryGetValue(key, out var rewrite))
        {
            plainHelper = true;         // the plain helper: MOSS-Image's would write a caption of its own
            try
            {
                rewrite = await AskTextModel(words, toTags ? ToTagsSystem : ToSentencesSystem, null,
                    toTags ? "Smart prompts: writing your prompt as tags, which this model follows best…" : "Smart prompts: writing your tags as a description, which this model follows best…",
                    maxTokens: 350, temperature: 0.2);
            }
            finally { plainHelper = false; }
            if (string.IsNullOrWhiteSpace(rewrite)) return prompt;
            rewrite = rewrite.Trim().Trim('"');
            if (toTags) rewrite = string.Join(", ", UniqueTags(rewrite));
            smartRewrites[key] = rewrite;
        }
        lastSmart = rewrite;
        return loras == "" ? rewrite : rewrite + " " + loras;
    }

    // remembered with the other settings when they're saved (it's set while the window loads, before settings may exist)
    void Smart_Changed(object sender, RoutedEventArgs e) { if (settings != null) settings.SmartPrompts = SmartOn; }

    void Smart_ToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) =>
        SmartSwitch.ToolTip = "Rewrites a prompt that's in the wrong kind of words for the model, without changing the prompt box: sentences become tags for " +
            "SDXL, Pony, Illustrious and Anima models; tags become sentences for FLUX, Krea 2, Qwen-Image and MOSS-Image. Every detail is kept. " +
            "The local text model writes it, so the first picture of a new prompt takes a little longer; the same prompt is rewritten once." +
            (lastSmart == null ? "" : "\n\nLast rewrite: " + lastSmart);
}
