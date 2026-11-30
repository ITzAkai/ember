// Organize: the prompt put in the order models follow best (who, what they look like, what they do, where, light, style) with
// repeats taken out, by the same local text model as Improve prompt. Unlike Improve it adds nothing: a tag prompt comes back as
// exactly the user's tags, reordered (anything the model dropped goes back on, anything it made up comes off), and LoRA tags
// (<lora:…>) stay as they were.
using System.Text.RegularExpressions;
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    const string OrganizeTagsSystem = "You tidy prompts for an AI image model that reads comma-separated tags. Reorder the user's tags into this order: " +
        "quality tags (masterpiece, best quality, score_ tags), then the number of people (1girl, 1boy, 2girls), then each person's appearance " +
        "(hair, eyes, body, clothing) kept together with that person, then what they are doing (pose, action, expression), then the setting and background, " +
        "then lighting and camera, then style and artist tags (those starting with @). Use only the user's tags: do not add, invent, reword or drop any, " +
        "and keep each exactly as written, including brackets and weights. Write each tag once. Reply with the tags only, separated by commas.";
    const string OrganizeSentenceSystem = "You tidy prompts for an AI image model that reads plain sentences. Rewrite the user's prompt as clear sentences " +
        "in this order: who is in the picture and how many, what each one looks like, what they are doing, where it is, the lighting and camera, then the style. " +
        "Keep every detail the user gave and say each one once; do not add anything new. Keep words starting with @ exactly as written. Reply with the prompt only.";

    static readonly Regex LoraTag = new(@"<lora:[^>]*>", RegexOptions.IgnoreCase);

    // a tag prompt: short comma-separated pieces, as SDXL-type and Anima models are trained on
    static bool IsTagPrompt(string prompt)
    {
        var tags = Tags(prompt);
        return tags.Length >= 3 && tags.Average(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length) <= 4;
    }

    // the user's tags once each, in the first order they came
    static List<string> UniqueTags(string prompt)
    {
        var seen = new HashSet<string>();
        return Tags(prompt).Where(t => seen.Add(TagKey(t))).ToList();
    }

    // the model's order, holding exactly the user's tags: made-up ones dropped, missed ones put back at the end
    static string KeepOnlyUsersTags(string answer, List<string> users)
    {
        var byKey = users.GroupBy(TagKey).ToDictionary(g => g.Key, g => g.First());
        var used = new HashSet<string>();
        var ordered = Tags(answer).Select(TagKey).Where(k => byKey.ContainsKey(k) && used.Add(k)).Select(k => byKey[k]).ToList();
        ordered.AddRange(users.Where(t => !used.Contains(TagKey(t))));
        return string.Join(", ", ordered);
    }

    async void Organize_Click(object sender, RoutedEventArgs e)
    {
        var original = PromptBox.Text.Trim();
        if (original == "") { Note("Type a prompt first, then press Organize."); return; }
        var loras = string.Join(" ", LoraTag.Matches(original).Select(m => m.Value));
        var words = LoraTag.Replace(original, "").Trim().Trim(',').Trim();
        bool tags = !VideoOn && (Sdxl || Anima) && IsTagPrompt(words);
        var users = tags ? UniqueTags(words) : null;
        OrganizeText.Text = "\uE895";        // the sync icon while it works
        // a low temperature: this is sorting, not writing; and the plain helper, as MOSS-Image's swaps in instructions to write a caption
        plainHelper = true;
        string text;
        try { text = await AskTextModel(tags ? string.Join(", ", users) : words, tags ? OrganizeTagsSystem : OrganizeSentenceSystem, null,
            "Putting your prompt in order…", maxTokens: 400, temperature: 0.2); }
        finally { plainHelper = false; }
        OrganizeText.Text = "\uE8CB";
        if (text == null) return;
        if (PromptBox.Text.Trim() != original) { Note("The prompt changed while organizing, so it was left as it is."); return; }
        var result = (tags ? KeepOnlyUsersTags(text, users) : text.Trim()) + (loras == "" ? "" : " " + loras);
        Remember(original);
        PromptBox.Text = result;
        SaveSettings();
        Note("Prompt organized" + (tags && users.Count < Tags(words).Length ? $", {Tags(words).Length - users.Count} repeat{(Tags(words).Length - users.Count == 1 ? "" : "s")} taken out" : "") +
             ". Your original is in Recent prompts (clock button).");
    }

    // --selftest part: repeats come out (in any spelling of the same tag), the model's order is kept, invented tags come off,
    // dropped ones go back on, and sentences aren't mistaken for tags
    static bool SelfTestOrganize()
    {
        var users = UniqueTags("1girl, red hair, smile, Red_Hair, masterpiece, 1girl");
        return users.SequenceEqual(new[] { "1girl", "red hair", "smile", "masterpiece" })
            && KeepOnlyUsersTags("masterpiece, 1girl, beautiful, red hair", users) == "masterpiece, 1girl, red hair, smile"
            && IsTagPrompt("1girl, red hair, smile, beach") && !IsTagPrompt("A woman with red hair smiles on a sunny beach, waves behind her, late afternoon light");
    }
}
