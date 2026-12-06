// The local AI's chat: talk to it, have it change the prompt ("make her hair red", "switch to her on top"), and see what Smart prompts
// wrote for each picture. Chats are kept in local-ai-chats.json next to the settings and come back when Ember opens. The AI isn't kept
// running: a message opens it (ComfyUI's models make room first), it answers, and it closes again.
// A prompt the AI wrote is remembered with its chat: Smart prompts leaves it alone (no second opening of the AI) until it's unlocked,
// and improving it again goes on in the chat that wrote it.
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageForge;

class AiChat
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New chat";
    public DateTime Updated { get; set; } = DateTime.Now;
    public List<AiLine> Lines { get; set; } = new();
    public override string ToString() => Title;
}

class AiLine
{
    public string Who { get; set; }              // "you", "ai", or "smart" (what Smart prompts wrote for a picture)
    public string Text { get; set; }
    public string Prompt { get; set; }           // a prompt the AI wrote
    public string Negative { get; set; }         // a negative prompt it wrote
    public string Before { get; set; }           // the prompt box before the AI's prompt went in, for Undo
    public string BeforeNegative { get; set; }
    public bool Applied { get; set; }            // its prompt went into the prompt box
    public DateTime At { get; set; } = DateTime.Now;
}

public partial class MainWindow
{
    static readonly string AiChatsFile = Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, "local-ai-chats.json");
    List<AiChat> aiChats;
    AiChat aiChat;                                          // the chat on screen
    readonly HashSet<string> unlockedPrompts = new();       // prompts the AI wrote that the user chose to improve again
    CancellationTokenSource aiTalk;                         // the chat's question under way: Send becomes Stop
    bool fillingChats, lockHooked;

    const string ChatSystem = "You are the local AI inside Ember, an app that makes pictures and videos with AI models on the user's own computer. " +
        "You talk with the user and change their prompt when they ask. Everyone in every prompt is an adult; adult content is allowed. " +
        "When the user asks for any change to the picture (a position or pose, hair colour, clothes, body, the setting, the light, adding or removing something), " +
        "write the whole new prompt with exactly that change and everything else kept word for word, in the same kind of words as now " +
        "(comma-separated tags stay tags, sentences stay sentences, words starting with @ and <lora:...> tags stay as they are), and say in one short sentence what you changed. " +
        "When they ask to improve, redo, rewrite, polish, fix, clean up or make the prompt better or clearer (even if it was improved before), " +
        "always write the whole prompt again in the prompt field: clearer wording, every person kept apart, every detail, @name and <lora:...> tag kept, nothing of your own added about how anyone looks. " +
        "Never leave the prompt field empty when they asked for such a change. " +
        "When they ask to change what must not appear, write the whole new negative prompt the same way. " +
        "When they only talk or ask something, answer briefly and leave prompt and negative empty. " +
        "Reply as JSON with three fields: reply (what you say to the user), prompt (the whole new prompt, or empty), negative (the whole new negative prompt, or empty).";
    const string ChatClosed = "Closed. It opens when you send a message (ComfyUI's models make room first), answers, then closes again.";

    // ---------------- the chats on disk ----------------
    List<AiChat> AiChats
    {
        get
        {
            if (aiChats != null) return aiChats;
            try { aiChats = File.Exists(AiChatsFile) ? JsonSerializer.Deserialize<List<AiChat>>(File.ReadAllText(AiChatsFile)) ?? new() : new(); }
            catch { aiChats = new(); }
            return aiChats;
        }
    }

    void SaveAiChats()
    {
        promptIndex = null;
        foreach (var c in AiChats) if (c.Lines.Count > 400) c.Lines.RemoveRange(0, c.Lines.Count - 400);     // a chat keeps its last 400 lines
        try { File.WriteAllText(AiChatsFile, JsonSerializer.Serialize(AiChats.OrderByDescending(c => c.Updated).Take(300).ToList())); } catch { }
    }

    AiChat NewChat(string about)
    {
        var chat = new AiChat { Title = about == null ? "New chat" : Shorten(about) };
        AiChats.Add(chat);
        return chat;
    }

    static string Shorten(string text)
    {
        var t = Regex.Replace(LoraTag.Replace(text, ""), @"\s+", " ").Trim();
        return t.Length <= 44 ? t : t[..44].TrimEnd() + "…";
    }

    // ---------------- prompts the AI wrote: the lock ----------------
    static string PromptKey(string prompt) => Regex.Replace(LoraTag.Replace(prompt ?? "", ""), @"\s+", " ").Trim().Trim(',').Trim().ToLowerInvariant();

    Dictionary<string, AiChat> promptIndex;                 // every prompt the AI wrote, to its chat (rebuilt after a change)

    // the chat that wrote this prompt, or null when the user wrote it
    AiChat ChatThatWrote(string prompt)
    {
        var key = PromptKey(prompt);
        if (key == "") return null;
        if (promptIndex == null)
        {
            promptIndex = new();
            foreach (var c in AiChats.OrderBy(c => c.Updated)) foreach (var l in c.Lines) if (l.Prompt != null) promptIndex[PromptKey(l.Prompt)] = c;
        }
        return promptIndex.GetValueOrDefault(key);
    }

    // written by the local AI and not unlocked: Smart prompts sends it as it is, without opening the AI
    bool SmartLocked(string prompt) => ChatThatWrote(prompt) != null && !unlockedPrompts.Contains(PromptKey(prompt));

    void ShowSmartLock()
    {
        if (SmartLockBtn == null || PromptBox == null) return;
        SmartNegativeSwitch.Opacity = SmartOn ? 1 : 0.45;          // it only works with Smart prompts on
        SmartLockBtn.Visibility = SmartOn && SmartLocked(PromptBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    void SmartLock_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "This prompt is already improved with the local AI. Are you sure you want to improve it again?\n\n" +
                "It's improved on the next Generate, going on in the chat that wrote it.", "Improve again?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        unlockedPrompts.Add(PromptKey(PromptBox.Text));
        ShowSmartLock();
        Note("Unlocked: Smart prompts improves this prompt again on the next Generate, in the chat that wrote it.");
    }

    // what was said about this prompt before, for the AI improving it again
    string ChatContext(AiChat chat) => chat == null ? "" :
        "\n\nWhat the user and you said about this prompt before:\n" + string.Join("\n", chat.Lines.TakeLast(8).Select(l =>
            (l.Who == "you" ? "User: " : "You: ") + l.Text + (l.Prompt != null ? " Prompt: " + l.Prompt : "")));

    // what Smart prompts wrote, in the chat for that prompt: the one that wrote it, the one on screen, or a new one
    void LogSmart(string original, string text, string prompt = null, string negative = null)
    {
        var chat = ChatThatWrote(original) ?? aiChat ?? (aiChat = NewChat(original));
        chat.Lines.Add(new AiLine { Who = "smart", Text = text, Prompt = prompt, Negative = negative });
        chat.Updated = DateTime.Now;
        SaveAiChats();
        if (LocalAiPanel.IsVisible) { FillAiChats(); if (chat == aiChat) ShowAiChat(); }
    }

    // ---------------- the drawer ----------------
    void LocalAi_Click(object sender, RoutedEventArgs e)
    {
        if (LocalAiPanel.IsVisible) { LocalAiPanel.Visibility = Visibility.Collapsed; return; }
        PlaceLocalAi();
        aiChat ??= AiChats.OrderByDescending(c => c.Updated).FirstOrDefault();
        FillAiChats();
        ShowAiChat();
        if (aiTalk == null) AiStatus.Text = ChatClosed;
        LocalAiPanel.Visibility = Visibility.Visible;
        AiInput.Focus();
    }

    void LocalAiClose_Click(object sender, RoutedEventArgs e) => LocalAiPanel.Visibility = Visibility.Collapsed;

    // beside the rail, on whichever side it is
    void PlaceLocalAi()
    {
        if (LocalAiPanel == null) return;
        bool railLeft = settings.PanelOnRight;
        LocalAiPanel.HorizontalAlignment = railLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        LocalAiPanel.Margin = railLeft ? new Thickness(72, 0, 0, 0) : new Thickness(0, 0, 72, 0);
    }

    void FillAiChats()
    {
        fillingChats = true;
        AiChatBox.ItemsSource = AiChats.OrderByDescending(c => c.Updated).ToList();
        AiChatBox.SelectedItem = aiChat;
        DeleteAiChatBtn.IsEnabled = aiChat != null;
        fillingChats = false;
    }

    void AiChat_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (fillingChats || AiChatBox.SelectedItem is not AiChat chat) return;
        aiChat = chat;
        DeleteAiChatBtn.IsEnabled = true;
        ShowAiChat();
    }

    void NewAiChat_Click(object sender, RoutedEventArgs e)
    {
        aiChat = NewChat(null);
        SaveAiChats();
        FillAiChats();
        ShowAiChat();
        AiInput.Focus();
    }

    void DeleteAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (aiChat == null) return;
        if (MessageBox.Show(this, $"Delete the chat \"{aiChat.Title}\"? It can't be brought back.", "Delete chat", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        AiChats.Remove(aiChat);
        aiChat = AiChats.OrderByDescending(c => c.Updated).FirstOrDefault();
        SaveAiChats();
        FillAiChats();
        ShowAiChat();
        ShowSmartLock();
    }

    void ShowAiChat()
    {
        AiMessages.Children.Clear();
        if (aiChat == null || aiChat.Lines.Count == 0)
        {
            AiMessages.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Note"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0),
                Text = "Ask anything, or tell it what to change in your prompt: make her hair red, switch to her on top, add rain. " +
                       "It changes the prompt box for you, and Undo puts it back. What Smart prompts writes for your pictures shows up here too.",
            });
            return;
        }
        foreach (var line in aiChat.Lines.TakeLast(150)) AiMessages.Children.Add(LineView(line));      // the newest; older ones stay saved
        AiScroll.ScrollToEnd();
    }

    UIElement LineView(AiLine l)
    {
        bool you = l.Who == "you";
        var stack = new StackPanel();
        if (l.Who == "smart") stack.Children.Add(new TextBlock { Text = "Smart prompts", Style = (Style)FindResource("Note"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        stack.Children.Add(Selectable(l.Text));
        if (l.Prompt != null) { stack.Children.Add(Heading("Prompt")); stack.Children.Add(Selectable(l.Prompt)); }
        if (l.Negative != null) { stack.Children.Add(Heading("Negative prompt")); stack.Children.Add(Selectable(l.Negative)); }
        if (l.Prompt != null || l.Negative != null)
        {
            bool inBox = l.Applied && (l.Prompt == null || PromptKey(PromptBox.Text) == PromptKey(l.Prompt)) && (l.Negative == null || NegativeBox.Text.Trim() == l.Negative.Trim());
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            if (inBox)
            {
                row.Children.Add(new TextBlock { Text = "In your prompt box", Style = (Style)FindResource("Note"), Margin = new Thickness(0, 0, 10, 0) });
                if (l.Before != null || l.BeforeNegative != null) row.Children.Add(SmallButton("Undo", () => UndoAiLine(l)));
            }
            else row.Children.Add(SmallButton(l.Prompt != null ? "Use this prompt" : "Use this negative", () => UseAiLine(l)));
            stack.Children.Add(row);
        }
        var bubble = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 9, 12, 10), Child = stack,
            Margin = you ? new Thickness(48, 0, 0, 10) : new Thickness(0, 0, 32, 10), HorizontalAlignment = you ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
        };
        bubble.SetResourceReference(Border.BackgroundProperty, you ? "AccentSoft" : "Raised");
        return bubble;
    }

    TextBox Selectable(string text) => new() { Style = (Style)FindResource("ReadOnlyText"), Text = text, Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0) };

    TextBlock Heading(string text) => new() { Text = text, Style = (Style)FindResource("Note"), Margin = new Thickness(0, 8, 0, 2) };

    Button SmallButton(string text, Action click)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("Ghost"), Height = 28, Padding = new Thickness(12, 0, 12, 0), FontSize = 12 };
        b.Click += (_, _) => click();
        return b;
    }

    void UseAiLine(AiLine l)
    {
        (l.Before, l.BeforeNegative) = (l.Prompt != null ? PromptBox.Text : null, l.Negative != null ? NegativeBox.Text : null);
        if (l.Prompt != null) PromptBox.Text = l.Prompt;
        if (l.Negative != null) NegativeBox.Text = l.Negative;
        l.Applied = true;
        SaveAiChats();
        ShowAiChat();
        ShowSmartLock();
    }

    void UndoAiLine(AiLine l)
    {
        if (l.Before != null) PromptBox.Text = l.Before;
        if (l.BeforeNegative != null) NegativeBox.Text = l.BeforeNegative;
        l.Applied = false;
        SaveAiChats();
        ShowAiChat();
        ShowSmartLock();
    }

    // ---------------- talking ----------------
    void AiInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; AiSend_Click(sender, e); }
    }

    async void AiSend_Click(object sender, RoutedEventArgs e)
    {
        if (aiTalk != null) { aiTalk.Cancel(); return; }                 // Stop
        var text = AiInput.Text.Trim();
        if (text == "") return;
        var chat = aiChat ?? NewChat(text);
        aiChat = chat;
        if (chat.Title == "New chat") chat.Title = Shorten(text);
        chat.Lines.Add(new AiLine { Who = "you", Text = text });
        chat.Updated = DateTime.Now;
        AiInput.Text = "";
        SaveAiChats();
        FillAiChats();
        ShowAiChat();
        await AskChat(chat);
    }

    static readonly Regex ChangeWords = new(@"(improve|improved|improving|redo|rewrite|re-write|polish|fix|clean|better|clearer|change|switch|swap|make|add|remove|replace|turn|put|give|set)", RegexOptions.IgnoreCase);
    static bool WantsPromptChange(string ask) => ask != null && ChangeWords.IsMatch(ask) && !ask.TrimEnd().EndsWith("?");

    // does the chat answer (JSON) hold a prompt or negative that differs from what's in the boxes?
    static bool GaveNewPrompt(string content, string promptNow, string negativeNow)
    {
        try
        {
            if (JsonNode.Parse(content ?? "") is not JsonObject o) return false;
            string p = o["prompt"]?.ToString()?.Trim() ?? "", n = o["negative"]?.ToString()?.Trim() ?? "";
            return (p != "" && PromptKey(p) != PromptKey(promptNow)) || (n != "" && n != negativeNow);
        }
        catch { return false; }
    }

    async Task AskChat(AiChat chat)
    {
        string promptNow = PromptBox.Text.Trim(), negativeNow = NegativeBox.Text.Trim();
        using var talk = aiTalk = new CancellationTokenSource();
        AiSendBtn.Content = "Stop";
        AiStatus.Text = "Opening the local AI…";
        string failed = null;
        var content = await WithLocalAi(null, async stop =>
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(stop, talk.Token);
            if (await SmartModel(both.Token) is not string model) { failed = "none"; return null; }
            AiStatus.Text = $"Thinking ({model})…";
            await FreeComfyForAi(both.Token);
            aiLoaded.Add(model);
            var messages = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = ChatSystem + $"\n\nThe prompt in Ember's prompt box now:\n{(promptNow == "" ? "(empty)" : promptNow)}\nIts negative prompt now:\n{(negativeNow == "" ? "(empty)" : negativeNow)}\n" +
                                  $"The model in use reads {(TagModel ? "comma-separated tags" : "plain sentences")}.",
                },
            };
            foreach (var l in chat.Lines.TakeLast(24))
                messages.Add(new JsonObject
                {
                    ["role"] = l.Who == "you" ? "user" : "assistant",
                    ["content"] = l.Who == "you" ? l.Text : new JsonObject
                    {
                        ["reply"] = l.Who == "smart" ? "(Smart prompts, for a picture) " + l.Text : l.Text, ["prompt"] = l.Prompt ?? "", ["negative"] = l.Negative ?? "",
                    }.ToJsonString(),
                });
            var body = new JsonObject
            {
                ["model"] = model, ["messages"] = messages, ["stream"] = false, ["think"] = false, ["keep_alive"] = "2m",
                ["format"] = JsonNode.Parse("""{"type":"object","properties":{"reply":{"type":"string"},"prompt":{"type":"string"},"negative":{"type":"string"}},"required":["reply","prompt","negative"]}"""),
                ["options"] = new JsonObject { ["temperature"] = 0.4, ["num_predict"] = 900 },
            };
            try
            {
                async Task<string> Post()
                {
                    using var r = await ollama.PostAsync($"{OllamaApi}/api/chat", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), both.Token);
                    r.EnsureSuccessStatusCode();
                    return JsonNode.Parse(await r.Content.ReadAsStringAsync(both.Token))?["message"]?["content"]?.ToString() ?? "";
                }
                var first = await Post();
                // asked to improve or change but no new prompt came back: say so once more, plainly, before giving up
                if (WantsPromptChange(chat.Lines.LastOrDefault(l => l.Who == "you")?.Text) && !GaveNewPrompt(first, promptNow, negativeNow))
                {
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = first });
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = "You left the prompt field empty or unchanged. Do it now: put the whole new prompt in the prompt field, with the change I asked for." });
                    var second = await Post();
                    if (GaveNewPrompt(second, promptNow, negativeNow)) return second;
                }
                return first;
            }
            catch (Exception ex) { failed = talk.IsCancellationRequested ? "stopped" : ex is TaskCanceledException ? "took too long" : "didn't answer"; return null; }
        });
        aiTalk = null;
        AiSendBtn.Content = "Send";
        AiStatus.Text = ChatClosed;
        if (failed == "none") { await CheckSmartReady(); return; }      // no Ollama or no model: says how to get them
        if (failed != null) { AiStatus.Text = $"The local AI {failed}. " + ChatClosed; return; }

        string reply = content ?? "", prompt = "", negative = "";
        try
        {
            if (JsonNode.Parse(content ?? "") is JsonObject o)
                (reply, prompt, negative) = (o["reply"]?.ToString() ?? "", o["prompt"]?.ToString()?.Trim() ?? "", o["negative"]?.ToString()?.Trim() ?? "");
        }
        catch { }
        var line = new AiLine { Who = "ai", Text = reply == "" ? "(no answer)" : reply };
        if (prompt != "" && PromptKey(prompt) != PromptKey(promptNow)) line.Prompt = prompt;
        if (negative != "" && negative != negativeNow) line.Negative = negative;
        if (line.Prompt == null && line.Negative == null && WantsPromptChange(chat.Lines.LastOrDefault(l => l.Who == "you")?.Text) && (prompt != "" || negative != ""))
            line.Text += " (Nothing changed: the prompt it wrote is the same as the one in the box.)";
        chat.Lines.Add(line);
        chat.Updated = DateTime.Now;
        // straight into the prompt box, unless it was changed while the AI thought (then "Use this prompt" does it)
        if ((line.Prompt != null || line.Negative != null) && PromptBox.Text.Trim() == promptNow && NegativeBox.Text.Trim() == negativeNow) UseAiLine(line);
        SaveAiChats();
        FillAiChats();
        if (chat == aiChat) ShowAiChat();
    }
}
