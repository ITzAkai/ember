// Reference pictures (Create): a character or a place that new pictures keep exactly as it is.
// Qwen-Image 2.1's text encoder looks at each picture and splices it in as latents, so the face or the place carries over.
// With any other picture model, Qwen-Image makes the picture and the picked model then redraws it in its own style.
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageForge;

public partial class MainWindow
{
    const int MaxReferences = 3;
    class RefPicture { public byte[] Png; public BitmapSource Thumb; public Task<string> Looks; public string Seen; public string Words; }
    readonly List<RefPicture> references = new();

    const string LooksSystem = Private + "Another image model will redraw the main subject of this picture, so list what it must keep. If there is a person, " +
        "describe only that person, starting with who they are (man, woman, femboy, trans woman or trans man), judged from the body rather than the clothes or " +
        "hair: hair colour, length and style, eye colour, skin tone, face details, and every piece of clothing and accessory with its colour; " +
        "nothing around them (no setting, signs, lights or weather). Only if there is no person, describe the place: its main features, materials and colours. " +
        "No pose, lighting or art style. Reply with 10 to 30 short comma-separated tags only.";

    // the picture in words, for models other than Qwen-Image: their redraw gets them too, so hair, eyes and clothes hold at higher strengths.
    // Written once per picture, in the background.
    Task<string> LooksOf(RefPicture r)
    {
        if (r.Looks is { IsCompleted: true, Result: null }) r.Looks = null;      // the text model was busy or failed: try again
        return r.Looks ??= Looks(r);
    }

    async Task<string> Looks(RefPicture r)
    {
        var text = await AskTextModel("List what this looks like.", LooksSystem, r.Png, "Noting what the reference looks like…", maxTokens: 120);
        if (text == null) return null;
        r.Seen = text;
        ShowReferences();           // its tooltip shows the words
        return text;
    }

    // the Qwen-Image model that reads the pictures: the picked one, or the plain one first (it keeps faces best)
    string QwenForReferences => Qwen ? ModelBox.SelectedItem as string
        : imageModels.Where(m => separate.TryGetValue(m, out var s) && s.Family == "qwen_image" && !MissingParts("qwen_image")).OrderBy(m => m.Contains("noct", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

    bool UsingReferences => references.Count > 0 && CreateMode.IsChecked == true && QwenForReferences != null;

    void AddReference_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose a character or a place", Multiselect = true, Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff" };
        if (dlg.ShowDialog(this) == true) foreach (var f in dlg.FileNames) AddReference(f);
    }

    static string[] DroppedPictures(DragEventArgs e) => e.Data.GetData(DataFormats.FileDrop) is string[] files
        ? files.Where(f => PictureTypes.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray() : [];

    void Reference_DragOver(object sender, DragEventArgs e) { e.Effects = DroppedPictures(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    void Reference_Drop(object sender, DragEventArgs e) { foreach (var f in DroppedPictures(e)) AddReference(f); e.Handled = true; }

    void AddReference(string path)
    {
        if (references.Count >= MaxReferences) { Note($"Up to {MaxReferences} reference pictures.", true); return; }
        BitmapSource img;
        try { img = Oriented(path); } catch (Exception ex) { Note("Couldn't open that picture: " + ex.Message, true); return; }
        AddReference(img);
    }

    // the Paste button, or Ctrl+V while the reference area has focus: a copied file, a browser's picture or a screenshot
    void PasteReference_Click(object sender, RoutedEventArgs e) => PasteReference();

    void PasteReference()
    {
        try
        {
            if (ClipboardPicture() is { } p) AddReference(p.Image);
            else Note("Copy a picture first: Copy image in a browser, a screenshot, or a file in Explorer.", true);
        }
        catch (Exception ex) { Note("Couldn't paste that: " + ex.Message, true); }
    }

    void AddReference(BitmapSource img)
    {
        if (references.Count >= MaxReferences) { Note($"Up to {MaxReferences} reference pictures.", true); return; }
        double scale = Math.Min(1, 1280.0 / Math.Max(img.PixelWidth, img.PixelHeight));
        if (scale < 1) img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
        img.Freeze();
        var r = new RefPicture { Png = PngOf(img), Thumb = img };
        references.Add(r);
        ShowReferences();
        if (QwenForReferences == null) Note("Reference pictures need Qwen-Image 2.1: get it on the Models page.", true);
        else if (!Qwen)
        {
            Note($"Qwen-Image keeps who or what is in the picture, then {ModelRec.Label} redraws it in its own style.");
            // one at a time: the text model answers one request, and the others would come back empty
            if (ready && !busy && !references.Any(x => x != r && x.Looks is { IsCompleted: false })) _ = LooksOf(r);       // ready by the time it's used; while pictures are being made, Generate asks instead
        }
    }

    // Qwen-Image only: pick Qwen-Image 2.1 as the model while pictures are used (its LoRAs list instead), and back to the earlier model when off
    string modelBeforeQwenOnly;
    bool fillingQwenOnly;

    void ShowQwenOnly()
    {
        if (QwenOnlySwitch == null) return;
        bool show = references.Count > 0 && QwenForReferences != null && CreateMode.IsChecked == true && !VideoOn;
        QwenOnlySwitch.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        fillingQwenOnly = true;
        QwenOnlySwitch.IsChecked = Qwen;
        fillingQwenOnly = false;
    }

    void QwenOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (fillingQwenOnly || !IsLoaded) return;
        if (QwenOnlySwitch.IsChecked == true)
        {
            if (Qwen || QwenForReferences is not string qwen) return;
            modelBeforeQwenOnly = ModelBox.SelectedItem as string;
            ModelBox.SelectedItem = qwen;
        }
        else
        {
            var back = modelBeforeQwenOnly != null && ModelBox.Items.Contains(modelBeforeQwenOnly) ? modelBeforeQwenOnly
                : imageModels.FirstOrDefault(m => !(separate.TryGetValue(m, out var s) && s.Family == "qwen_image"));
            if (back != null && Qwen) ModelBox.SelectedItem = back;
            else fillingQwenOnly = true;
        }
        ShowReferences();
        fillingQwenOnly = false;
    }

    bool fillingRefStyle;

    // with a model other than Qwen-Image: how much that model redraws Qwen's picture
    void ShowRefStyle()
    {
        if (RefStylePanel == null) return;
        bool show = references.Count > 0 && !Qwen && QwenForReferences != null;
        RefStylePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        fillingRefStyle = true;
        RefStyleSlider.Value = settings.ReferenceStyle;
        fillingRefStyle = false;
        RefStyleLabel.Text = $"How much {ModelRec.Label} redraws it (lower keeps the face closer)";
        RefStyleValue.Text = settings.ReferenceStyle.ToString("0.00");
    }

    void RefStyle_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (fillingRefStyle || !IsLoaded) return;          // while the window loads, the slider snaps to its minimum: not a choice
        settings.ReferenceStyle = Math.Round(e.NewValue, 2);
        RefStyleValue.Text = settings.ReferenceStyle.ToString("0.00");
        settings.Save();
    }

    void ShowReferences()
    {
        ReferenceList.Children.Clear();
        for (int i = 0; i < references.Count; i++)
        {
            int index = i;
            var remove = new Button { Style = TryFindResource("IconBtn") as Style, Content = "", FontSize = 9, Width = 22, Height = 22,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 3, 0),
                Background = Brush("Surface"), ToolTip = "Remove this reference" };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove reference {i + 1}");
            remove.Click += (_, _) => { references.RemoveAt(index); ShowReferences(); };
            ReferenceList.Children.Add(new Grid
            {
                Width = 72, Height = 72, Margin = new Thickness(0, 0, 8, 8),
                ToolTip = references[i].Seen is { } seen ? "Seen as: " + seen : null,
                Children = { new Border { CornerRadius = new CornerRadius(8), Background = new ImageBrush(references[i].Thumb) { Stretch = Stretch.UniformToFill } }, remove },
            });
        }
        ReferenceList.Visibility = SaveCharacterBtn.Visibility = references.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddReferenceRow.Visibility = references.Count < MaxReferences ? Visibility.Visible : Visibility.Collapsed;
        ShowRefStyle();
        ShowQwenOnly();
    }

    // ---------------- saved characters: reference pictures (and what they look like) kept under a name, to use again ----------------
    static string CharactersDir => Path.Combine(Path.GetDirectoryName(Settings.FilePath), "characters");

    void SaveCharacter_Click(object sender, RoutedEventArgs e)
    {
        if (references.Count == 0 || Ask("Save as character", "") is not string typed) return;
        // Windows drops trailing dots and spaces ("Anna." would overwrite "Anna"), and "." or ".." would point at the folders above
        var name = string.Concat(typed.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');
        var dir = Path.GetFullPath(Path.Combine(CharactersDir, name));
        if (name == "" || !string.Equals(Path.GetDirectoryName(dir), Path.GetFullPath(CharactersDir), StringComparison.OrdinalIgnoreCase))
        { Note("Give the character a name made of letters or numbers.", true); return; }
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);         // the same name again: these pictures replace the old ones
            Directory.CreateDirectory(dir);
            for (int i = 0; i < references.Count; i++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{i + 1}.png"), references[i].Png);
                if (references[i].Seen is string seen) File.WriteAllText(Path.Combine(dir, $"{i + 1}.txt"), seen);
            }
            Note($"Saved as \"{name}\": it's under Saved characters from now on.");
        }
        catch (Exception ex) { Note("Couldn't save it: " + ex.Message, true); }
    }

    void Characters_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        var names = Directory.Exists(CharactersDir) ? Directory.GetDirectories(CharactersDir).Select(Path.GetFileName).Order().ToList() : [];
        foreach (var n in names)
        {
            var item = new MenuItem { Header = n, Tag = "" };
            item.Click += (_, _) => { menu.IsOpen = false; LoadCharacter(n); };
            menu.Items.Add(item);
        }
        if (names.Count == 0) menu.Items.Add(new MenuItem { Header = "None yet: add pictures, then Save as character", Tag = "", IsEnabled = false });
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "Open the characters folder (rename or delete them there)", Tag = "" };
        open.Click += (_, _) => { menu.IsOpen = false; Directory.CreateDirectory(CharactersDir); System.Diagnostics.Process.Start("explorer.exe", CharactersDir); };
        menu.Items.Add(open);
        menu.IsOpen = true;
    }

    void LoadCharacter(string name)
    {
        references.Clear();
        foreach (var png in Directory.GetFiles(Path.Combine(CharactersDir, name), "*.png").Order().Take(MaxReferences))
        {
            try
            {
                var txt = Path.ChangeExtension(png, ".txt");
                var seen = File.Exists(txt) ? File.ReadAllText(txt) : null;
                references.Add(new RefPicture { Png = File.ReadAllBytes(png), Thumb = LoadImage(png, 200), Seen = seen, Looks = seen == null ? null : Task.FromResult(seen) });
            }
            catch { }
        }
        ShowReferences();
        Note(references.Count > 0 ? $"Using \"{name}\"." : $"\"{name}\" has no pictures left.", references.Count == 0);
    }

    // the encoder sees the pictures; the words tell it to keep who and what is in them
    void UseReferences(JsonObject g, string[] uploaded, JsonArray clip, JsonArray vae, string prompt)
    {
        if (!Qwen) { UseReferencesThroughQwen(g, uploaded, vae, prompt); return; }
        var encode = new JsonObject
        {
            ["clip"] = clip.DeepClone(), ["vae"] = vae.DeepClone(), ["resolution"] = 1024,
            // the encoder labels the pictures <image1>, <image2>…, so the words can point at them
            ["prompt"] = KeepPrompt(uploaded.Length, prompt),
            ["negative_prompt"] = g["7"]["inputs"]["text"].GetValue<string>(),
        };
        for (int i = 0; i < uploaded.Length; i++)
        {
            g[$"ref{i + 1}"] = Node("LoadImage", new() { ["image"] = uploaded[i] });
            encode[$"images.image_{i + 1}"] = Link($"ref{i + 1}", 0);
        }
        g["6"] = Node("TextEncodeQwenImage21", encode);
        g.Remove("7");
        var k = (JsonObject)g["3"]["inputs"];
        k["positive"] = Link("6", 0);
        k["negative"] = Link("6", 1);
    }

    static string KeepPrompt(int n, string prompt) =>
        $"Keep the same person, face, hair and features, or the same place, exactly as in {(n == 1 ? "image 1" : string.Join(", ", Enumerable.Range(1, n - 1).Select(i => $"image {i}")) + $" and image {n}")}. {prompt}";

    // another model: Qwen-Image makes the picture from the references, then this model's own sampler (its LoRAs, prompt and settings)
    // redraws it at the reference style strength. Calibrated with WAI and Nova Anime AM: 0.35 keeps the character in the model's own
    // style; from about 0.45 eye colour and clothes start to drift.
    void UseReferencesThroughQwen(JsonObject g, string[] uploaded, JsonArray vae, string prompt)
    {
        var qwen = QwenForReferences;
        var r = RecFor(qwen);
        g["qref_model"] = UnetNode(separate[qwen].Unet);
        g["qref_clip"] = Node("CLIPLoader", new() { ["clip_name"] = TeFor("qwen_image", qwen), ["type"] = "qwen_image" });
        g["qref_vae"] = Node("VAELoader", new() { ["vae_name"] = VaeFor("qwen_image", qwen) });
        var encode = new JsonObject
        {
            ["clip"] = Link("qref_clip", 0), ["vae"] = Link("qref_vae", 0), ["resolution"] = 1024, ["negative_prompt"] = "", ["prompt"] = KeepPrompt(uploaded.Length, prompt),
        };
        for (int i = 0; i < uploaded.Length; i++)
        {
            g[$"ref{i + 1}"] = Node("LoadImage", new() { ["image"] = uploaded[i] });
            encode[$"images.image_{i + 1}"] = Link($"ref{i + 1}", 0);
        }
        g["qref_text"] = Node("TextEncodeQwenImage21", encode);
        var k = (JsonObject)g["3"]["inputs"];
        g["qref_sample"] = Node("KSampler", new()
        {
            ["model"] = Link("qref_model", 0), ["positive"] = Link("qref_text", 0), ["negative"] = Link("qref_text", 1), ["latent_image"] = k["latent_image"].DeepClone(),
            ["seed"] = k["seed"].DeepClone(), ["steps"] = r.Steps[1], ["cfg"] = r.Cfg, ["sampler_name"] = r.Sampler, ["scheduler"] = r.Scheduler, ["denoise"] = 1.0,
        });
        g["qref_decode"] = Node("VAEDecode", new() { ["samples"] = Link("qref_sample", 0), ["vae"] = Link("qref_vae", 0) });
        g["qref_encode"] = Node("VAEEncode", new() { ["pixels"] = Link("qref_decode", 0), ["vae"] = vae.DeepClone() });
        k["latent_image"] = Link("qref_encode", 0);
        k["denoise"] = settings.ReferenceStyle;
    }

    // ---------------- two people, described apart (Attention Couple, SDXL and Anima) ----------------
    // The prompt above describes the scene; each box is one person, on the left and right half. The models with an LLM text encoder
    // (Krea 2, Qwen-Image) already keep people apart from the prompt alone.
    bool CoupleModel => Sdxl || Anima;
    bool CoupleReady => nodeNames.Contains("AttentionCouplePPM") && nodeNames.Contains("LatentToMaskBB");
    bool UsingCouple => CoupleSwitch.IsChecked == true && CreateMode.IsChecked == true && !VideoOn && CoupleModel && CoupleReady;
    string CoupleText => UsingCouple ? string.Join("\n", CouplePeople) : "";

    // the people boxes on screen, left to right: two, or up to four
    TextBox[] PersonBoxes => [CoupleLeftBox, CoupleRightBox, CouplePerson3Box, CouplePerson4Box];
    List<string> CouplePeople => PersonBoxes.Where(b => b.Visibility == Visibility.Visible).Select(b => b.Text.Trim()).ToList();

    void AddPerson_Click(object sender, RoutedEventArgs e)
    {
        if (PersonBoxes.FirstOrDefault(b => b.Visibility != Visibility.Visible) is { } next) { next.Visibility = Visibility.Visible; next.Focus(); }
        ShowPersonButtons();
    }

    void RemovePerson_Click(object sender, RoutedEventArgs e)
    {
        if (PersonBoxes.Skip(2).LastOrDefault(b => b.Visibility == Visibility.Visible) is { } last) { last.Text = ""; last.Visibility = Visibility.Collapsed; }
        ShowPersonButtons();
    }

    void ShowPersonButtons()
    {
        int shown = PersonBoxes.Count(b => b.Visibility == Visibility.Visible);
        AddPersonBtn.Visibility = shown < 4 ? Visibility.Visible : Visibility.Collapsed;
        RemovePersonBtn.Visibility = shown > 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Couple_Changed(object sender, RoutedEventArgs e) => ShowCouple();

    void ShowCouple()
    {
        if (CoupleSection == null) return;
        CoupleSwitch.IsEnabled = CoupleModel && CoupleReady;
        CoupleBoxes.Visibility = UsingCouple ? Visibility.Visible : Visibility.Collapsed;
        CoupleNote.Text = !CoupleReady ? "Needs Attention Couple (Settings > Plugins)."
            : !CoupleModel ? "For SDXL and Anima models; this one tells people apart from the prompt alone."
            : UsingCouple ? "Describe the scene above, and each person here, left to right: their looks, clothes and what they do (handcuffed, holding…) stay their own."
            : "Keeps 2 to 4 people from mixing up: one description each, so a detail stays on the person it's written for.";
    }

    // whole picture at 0.6 with each person's strip at 0.4 (the plugin's own example), strips of equal width left to right; after the
    // boosters, so Hi-res and Fix faces redraw without the split. The plugin takes any number of people: cond_1/mask_1, cond_2/mask_2…
    void UseCouple(JsonObject g, List<string> people)
    {
        var k = (JsonObject)g["3"]["inputs"];
        var clip = g["6"]["inputs"]["clip"];
        JsonObject Area(double x, double w, double value) => Node("LatentToMaskBB", new()
            { ["latent"] = k["latent_image"].DeepClone(), ["x"] = x, ["y"] = 0.0, ["w"] = w, ["h"] = 1.0, ["value"] = value });
        g["couple_all"] = Area(0, 1, 0.6);
        var couple = new JsonObject { ["model"] = k["model"].DeepClone(), ["base_cond"] = k["positive"].DeepClone(), ["base_mask"] = Link("couple_all", 0) };
        double w = 1.0 / people.Count;
        for (int i = 0; i < people.Count; i++)
        {
            g[$"couple_area_{i + 1}"] = Area(i * w, w, 0.4);
            g[$"couple_text_{i + 1}"] = Node("CLIPTextEncode", new() { ["text"] = people[i], ["clip"] = clip.DeepClone() });
            couple[$"cond_{i + 1}"] = Link($"couple_text_{i + 1}", 0);
            couple[$"mask_{i + 1}"] = Link($"couple_area_{i + 1}", 0);
        }
        g["couple"] = new JsonObject { ["class_type"] = "AttentionCouplePPM", ["inputs"] = couple };
        k["model"] = Link("couple", 0);
    }

    // ---------------- style picture (IPAdapter Plus, SDXL): new pictures take on a picture's look ----------------
    RefPicture stylePicture;
    bool fillingStyle;
    static Plugin IpAdapter => Recommended.First(p => p.Folder == "ComfyUI_IPAdapter_plus");
    bool StyleModelsThere => IpAdapter.Models.All(m => File.Exists(Path.Combine(ModelsDir, m.Folder, m.File)));
    bool StyleReady => nodeNames.Contains("IPAdapterAdvanced") && StyleModelsThere;
    bool UsingStylePicture => stylePicture != null && CreateMode.IsChecked == true && !VideoOn && Sdxl && StyleReady;

    void ShowStylePicture()
    {
        if (StylePicSection == null) return;
        bool plugin = nodeNames.Contains("IPAdapterAdvanced"), ready = plugin && StyleModelsThere;
        StylePicSection.Visibility = Sdxl && CreateMode.IsChecked == true && !VideoOn ? Visibility.Visible : Visibility.Collapsed;
        StylePicThumb.Visibility = StylePicStrength.Visibility = stylePicture != null ? Visibility.Visible : Visibility.Collapsed;
        if (stylePicture != null) StylePicImage.Background = new ImageBrush(stylePicture.Thumb) { Stretch = Stretch.UniformToFill };
        StylePicAddRow.Visibility = stylePicture == null && ready ? Visibility.Visible : Visibility.Collapsed;
        StylePicGetBtn.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        StylePicGetBtn.Content = plugin ? $"Get its models ({Size(IpAdapter.Models.Sum(m => m.Bytes))})" : "Install IPAdapter Plus…";
        StylePicNote.Text = !plugin ? "Give new pictures the look of another picture: needs IPAdapter Plus (Settings > Plugins)."
            : !ready ? "IPAdapter Plus needs its two model files once."
            : "New pictures take on its colours, brushwork and light; the prompt still decides what's in them. Above about 0.6 it starts copying what's in the picture too.";
        fillingStyle = true;
        StylePicSlider.Value = settings.StyleStrength;
        fillingStyle = false;
        StylePicValue.Text = settings.StyleStrength.ToString("0.00");
    }

    void SetStylePicture(BitmapSource img)
    {
        double scale = Math.Min(1, 1024.0 / Math.Max(img.PixelWidth, img.PixelHeight));
        if (scale < 1) img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
        img.Freeze();
        stylePicture = new RefPicture { Png = PngOf(img), Thumb = img };
        ShowStylePicture();
    }

    void StylePicAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose a style picture", Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff" };
        if (dlg.ShowDialog(this) != true) return;
        try { SetStylePicture(Oriented(dlg.FileName)); } catch (Exception ex) { Note("Couldn't open that picture: " + ex.Message, true); }
    }

    void StylePicPaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ClipboardPicture() is { } p) SetStylePicture(p.Image);
            else Note("Copy a picture first: Copy image in a browser, a screenshot, or a file in Explorer.", true);
        }
        catch (Exception ex) { Note("Couldn't paste that: " + ex.Message, true); }
    }

    void StylePic_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!StyleReady || DroppedPictures(e).FirstOrDefault() is not string f) return;
        try { SetStylePicture(Oriented(f)); } catch (Exception ex) { Note("Couldn't open that picture: " + ex.Message, true); }
    }

    void StylePicRemove_Click(object sender, RoutedEventArgs e) { stylePicture = null; ShowStylePicture(); }

    void StylePicSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (fillingStyle || !IsLoaded) return;
        settings.StyleStrength = Math.Round(e.NewValue, 2);
        StylePicValue.Text = settings.StyleStrength.ToString("0.00");
        settings.Save();
    }

    async void StylePicGet_Click(object sender, RoutedEventArgs e)
    {
        if (!nodeNames.Contains("IPAdapterAdvanced")) { ChoosePlugins_Click(null, null); return; }
        StylePicGetBtn.IsEnabled = false;
        try { await GetPluginModels(IpAdapter, null); Note("The style models are ready."); }
        catch (Exception ex) { Note("Couldn't get them: " + ex.Message, true); }
        finally { StylePicGetBtn.IsEnabled = true; ShowStylePicture(); }
    }

    // ---------------- pose picture: the people in new pictures take the pose of the people in this picture ----------------
    // SDXL: xinsir's OpenPose ControlNet. Krea 2: thedeoxen's pose LoRA through ostris's edit nodes. Both from the same DWPose stick figure.
    // MOSS-Image: darask0's colour/depth control (community, Apache 2.0) through ComfyUI's own MOSSImageControl, from a depth map made by
    // Depth Anything V2 Small (Apache 2.0) in Pose control. A depth map keeps the body's shape as well as its pose.
    static readonly PluginModel MossPoseLora = new("https://huggingface.co/darask0/MOSS-Image-color-depth-control/resolve/main/moss-control.safetensors",
        "loras", "moss-control.safetensors", "e5c0c3efd05e4269207a39de6005798f14c90c6687c89c54eaffe4b76c43a763", 313_063_368);
    static readonly PluginModel DepthFinder = new("https://huggingface.co/depth-anything/Depth-Anything-V2-Small/resolve/main/depth_anything_v2_vits.pth",
        @"ckpts\depth-anything\Depth-Anything-V2-Small", "depth_anything_v2_vits.pth", "715fade13be8f229f8a70cc02066f656f2423a59effd0579197bbf57860e1378", 99_218_434, InPack: true);
    RefPicture posePicture;
    bool fillingPose;
    static Plugin PosePlugin => Recommended.First(p => p.Folder == "comfyui_controlnet_aux");
    static Plugin KreaPosePlugin => Recommended.First(p => p.Folder == "ComfyUI-Krea2-Ostris-Edit");
    string PoseModelFile => PosePlugin.Models.First(m => m.Folder == "controlnet").File;
    string KreaPoseLora => KreaPosePlugin.Models[0].File;
    bool PoseFinderThere => StateOf(PosePlugin).Path is string dir
        && (Moss ? new[] { DepthFinder } : PosePlugin.Models.Where(m => m.InPack).ToArray()).All(m => File.Exists(Path.Combine(dir, m.Folder, m.File)));
    bool PoseFamily => Sdxl || Krea || Moss;
    // the plugin (nodes) each family needs, and whether its files are there
    bool PosePluginsThere => Moss ? nodeNames.Contains("DepthAnythingV2Preprocessor") && nodeNames.Contains("MOSSImageControl")
        : nodeNames.Contains("DWPreprocessor") && (!Krea || nodeNames.Contains("Krea2OstrisEditModelPatch"));
    bool PoseFilesThere => PoseFinderThere && (Moss ? File.Exists(Path.Combine(ModelsDir, "loras", MossPoseLora.File)) : Krea ? File.Exists(Path.Combine(ModelsDir, "loras", KreaPoseLora)) : File.Exists(Path.Combine(ModelsDir, "controlnet", PoseModelFile)));
    bool PoseReady => PoseFamily && PosePluginsThere && PoseFilesThere;
    bool UsingPosePicture => posePicture != null && CreateMode.IsChecked == true && !VideoOn && PoseReady;

    void ShowPosePicture()
    {
        if (PosePicSection == null) return;
        bool plugin = PosePluginsThere, ready = plugin && PoseFilesThere;
        PosePicSection.Visibility = PoseFamily && CreateMode.IsChecked == true && !VideoOn || FiboEditing ? Visibility.Visible : Visibility.Collapsed;
        PosePicThumb.Visibility = PosePicStrength.Visibility = posePicture != null ? Visibility.Visible : Visibility.Collapsed;
        if (posePicture != null) PosePicImage.Background = new ImageBrush(posePicture.Thumb) { Stretch = Stretch.UniformToFill };
        PosePicAddRow.Visibility = posePicture == null && ready ? Visibility.Visible : Visibility.Collapsed;
        MannequinBtn.Visibility = Moss ? Visibility.Visible : Visibility.Collapsed;       // the other pose finders see no one in a mannequin
        PosePicGetBtn.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        PosePicGetBtn.Content = plugin ? $"Get its files ({Size(PoseFilesToGet.Sum(m => m.Model.Bytes))})" : Krea && nodeNames.Contains("DWPreprocessor") ? "Install Krea 2 pose…" : "Install pose control…";
        PoseMapImage.Visibility = posePicture != null && poseMap != null ? Visibility.Visible : Visibility.Collapsed;
        if (poseMap != null) PoseMapImage.Background = new ImageBrush(poseMap) { Stretch = Stretch.Uniform };
        PosePicNote.Text = !plugin ? (Krea ? "Copy the pose of the people in a picture: needs Pose control and Krea 2 pose (Settings > Plugins)."
                : "Copy the pose of the people in a picture: needs Pose control (Settings > Plugins).")
            : !ready ? "Pose control needs its pose finder and pose model once."
            : posePicture != null && poseFound != null ? poseFound
            : Moss ? "New pictures take its pose; the prompt decides the body. With a reference picture, the character comes from its description."
            : "Only the pose carries over: the prompt still decides who they are and how they look.";
        fillingPose = true;
        PosePicSlider.Value = settings.PoseStrength;
        fillingPose = false;
        PosePicValue.Text = settings.PoseStrength.ToString("0.00");
    }

    // a pose picture copied or screenshotted from a web page often has flat white or black bars around the photo: the depth map keeps them
    // and the picture is drawn with the same bars (measured on a landscape picture: the same photo with bars gave bands in 5 of 6 pictures,
    // without them in 0 of 3; 28 of the user's 38 landscape pose pictures had them). Edge rows and columns all of one pure white or black are
    // cut off. Not the built-in mannequins: their plain white background frames the figure on purpose.
    static BitmapSource TrimBars(BitmapSource img)
    {
        var src = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        src.CopyPixels(px, stride, 0);
        int Gray(int x, int y) { int i = y * stride + x * 4; return (px[i] + px[i + 1] + px[i + 2]) / 3; }
        // a bar line: pure white or black at its start, and every pixel within 6 of that (JPEG noise)
        bool Flat(int fromX, int fromY, int dx, int dy, int n)
        {
            int v = Gray(fromX, fromY);
            if (v is > 10 and < 245) return false;
            for (int k = 1; k < n; k++) if (Math.Abs(Gray(fromX + dx * k, fromY + dy * k) - v) > 6) return false;
            return true;
        }
        int top = 0, bottom = h, left = 0, right = w;
        while (top < bottom && Flat(0, top, 1, 0, w)) top++;
        while (bottom > top && Flat(0, bottom - 1, 1, 0, w)) bottom--;
        if (bottom - top < h * 0.3) return img;          // all one colour, or nearly: nothing to keep
        while (left < right && Flat(left, top, 0, 1, bottom - top)) left++;
        while (right > left && Flat(right - 1, top, 0, 1, bottom - top)) right--;
        // nothing worth cutting (under 1%), or nothing much left (all one colour): as it was
        if (top + h - bottom < h / 100 && left + w - right < w / 100 || bottom - top < h * 0.3 || right - left < w * 0.3) return img;
        var cut = new CroppedBitmap(src, new Int32Rect(left, top, right - left, bottom - top));
        cut.Freeze();
        return cut;
    }

    // --selftest part: bars around a photo are cut off; a picture without bars, or all one colour, stays as it is
    static bool SelfTestPoseBars()
    {
        var rnd = new Random(1);
        BitmapSource Make(int w, int h, Func<int, int, int> at)
        {
            var px = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) { int i = (y * w + x) * 4; px[i] = px[i + 1] = px[i + 2] = (byte)at(x, y); px[i + 3] = 255; }
            return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        }
        int Photo() => rnd.Next(40, 200);
        var pillar = TrimBars(Make(300, 100, (x, y) => x < 100 || x >= 200 ? 255 : Photo()));
        var letter = TrimBars(Make(100, 300, (x, y) => y < 100 || y >= 200 ? 0 : Photo()));
        var plain = TrimBars(Make(120, 80, (x, y) => Photo()));
        var blank = TrimBars(Make(100, 100, (x, y) => 255));
        return pillar.PixelWidth == 100 && pillar.PixelHeight == 100 && letter.PixelWidth == 100 && letter.PixelHeight == 100
            && plain.PixelWidth == 120 && plain.PixelHeight == 80 && blank.PixelWidth == 100;
    }

    void SetPosePicture(BitmapSource img, string words = null)
    {
        if (words == null) img = TrimBars(img);
        double scale = Math.Min(1, 1280.0 / Math.Max(img.PixelWidth, img.PixelHeight));
        if (scale < 1) img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
        img.Freeze();
        posePicture = new RefPicture { Png = PngOf(img), Thumb = img, Words = words };
        (poseMap, poseMapPng, poseFound) = (null, null, null);
        ShowPosePicture();
        _ = FindPose(posePicture);
    }

    ImageSource poseMap;            // the stick figure the pose finder saw in posePicture, once found
    byte[] poseMapPng;              // the same as a PNG: what Fibo 2.0 edits get, so no one's face or body goes in, only the pose
    string poseFound;               // what it says about it

    // the pose finder on the picture alone, as soon as it's added: a misread pose shows before a picture is spent on it.
    // Its own small prompt, outside the job queue (it waits its turn behind pictures being made); nothing reaches the gallery.
    async Task FindPose(RefPicture pic)
    {
        if (!PoseReady || pic == null) return;
        poseFound = "Finding the pose in it…";
        ShowPosePicture();
        string stored = null;
        try
        {
            stored = await Upload(pic.Png, $"forge_pose_{Guid.NewGuid():N}.png");
            var g = new JsonObject
            {
                ["1"] = Node("LoadImage", new() { ["image"] = stored }),
                ["2"] = Moss ? Node("DepthAnythingV2Preprocessor", new() { ["image"] = Link("1", 0), ["ckpt_name"] = DepthFinder.File, ["resolution"] = 512 })
                : Node("DWPreprocessor", new()
                {
                    ["image"] = Link("1", 0), ["detect_hand"] = "enable", ["detect_body"] = "enable", ["detect_face"] = "enable", ["resolution"] = 512,
                    // drawn the way the model will get it: thick sticks for SDXL's xinsir ControlNet, plain ones for Krea 2's pose LoRA
                    ["bbox_detector"] = "yolox_l.onnx", ["pose_estimator"] = "dw-ll_ucoco_384.onnx", ["scale_stick_for_xinsr_cn"] = Krea ? "disable" : "enable",
                }),
                ["3"] = Node("PreviewImage", new() { ["images"] = Link("2", 0) }),
            };
            using var r = await http.PostAsync("/prompt", Json(new JsonObject { ["prompt"] = g, ["client_id"] = clientId }));
            var id = JsonNode.Parse(await r.Content.ReadAsStringAsync())?["prompt_id"]?.GetValue<string>() ?? throw new Exception("ComfyUI didn't take it");
            JsonNode found = null;
            for (int i = 0; i < 600 && found == null; i++)
            {
                await Task.Delay(1000);
                if (posePicture != pic) return;                       // changed or removed meanwhile
                var h = JsonNode.Parse(await http.GetStringAsync($"/history/{id}"))?[id];
                if (h == null) continue;                              // still waiting or running
                if (h["status"]?["status_str"]?.GetValue<string>() == "error") throw new Exception("the pose finder failed");
                found = h["outputs"]?["3"]?["images"]?[0] ?? throw new Exception("no result");
            }
            if (found == null) throw new Exception("it took too long");
            var bytes = await http.GetByteArrayAsync($"/view?filename={Uri.EscapeDataString(found["filename"].GetValue<string>())}" +
                $"&subfolder={Uri.EscapeDataString(found["subfolder"]?.GetValue<string>() ?? "")}&type={found["type"]?.GetValue<string>() ?? "temp"}");
            var map = new BitmapImage();
            map.BeginInit(); map.CacheOption = BitmapCacheOption.OnLoad; map.StreamSource = new MemoryStream(bytes); map.EndInit(); map.Freeze();
            if (posePicture != pic) return;
            bool nobody = !Moss && AllDark(map);
            poseMap = nobody ? null : map;
            poseMapPng = nobody || Moss ? null : bytes;          // a depth map shows the body, so it never goes on to Fibo 2.0 edits
            poseFound = Moss ? "The depth shape on the right is what new pictures follow, softened so the prompt decides the body."
                : nobody ? "No person found in this picture, so new pictures won't follow a pose. Try a clearer one where the whole body shows."
                : "The found pose is on the right: new pictures copy that stick figure. If it doesn't match the picture, try a clearer, full-body one.";
        }
        catch (Exception ex) { if (posePicture == pic) (poseMap, poseMapPng, poseFound) = (null, null, $"Couldn't show the pose ({ex.Message}); the picture is still used."); }
        finally
        {
            if (stored != null) try { File.Delete(Path.Combine(Root, "ComfyUI", "input", stored.Replace('/', Path.DirectorySeparatorChar))); } catch { }
            if (posePicture == pic) ShowPosePicture();
        }
    }

    // the pose finder draws on black: nothing brighter means it found no one
    static bool AllDark(BitmapSource b)
    {
        var c = new FormatConvertedBitmap(b, PixelFormats.Bgr32, null, 0);
        var px = new byte[c.PixelWidth * c.PixelHeight * 4];
        c.CopyPixels(px, c.PixelWidth * 4, 0);
        for (int i = 0; i < px.Length; i += 4)          // blue, green, red; the 4th byte is unused (often 255)
            if (px[i] > 40 || px[i + 1] > 40 || px[i + 2] > 40) return false;
        return true;
    }

    void PosePicAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose a pose picture", Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff" };
        if (dlg.ShowDialog(this) != true) return;
        try { SetPosePicture(Oriented(dlg.FileName)); } catch (Exception ex) { Note("Couldn't open that picture: " + ex.Message, true); }
    }

    void PosePicPaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ClipboardPicture() is { } p) SetPosePicture(p.Image);
            else Note("Copy a picture first: Copy image in a browser, a screenshot, or a file in Explorer.", true);
        }
        catch (Exception ex) { Note("Couldn't paste that: " + ex.Message, true); }
    }

    void PosePic_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!PoseReady || DroppedPictures(e).FirstOrDefault() is not string f) return;
        try { SetPosePicture(Oriented(f)); } catch (Exception ex) { Note("Couldn't open that picture: " + ex.Message, true); }
    }

    void PosePicRemove_Click(object sender, RoutedEventArgs e) { (posePicture, poseMap, poseMapPng, poseFound) = (null, null, null, null); ShowPosePicture(); }

    // ComfyUI fits the pose map to the new picture by cutting out its middle, which loses arms and swords on a picture of another
    // shape; black bars to the new picture's shape keep the whole pose
    byte[] PosePng()
    {
        var (w, h) = PictureSize();
        var img = posePicture.Thumb;
        int iw = img.PixelWidth, ih = img.PixelHeight;
        double want = (double)w / h, have = (double)iw / ih;
        if (Math.Abs(want / have - 1) < 0.02) return posePicture.Png;
        int pw = have < want ? (int)Math.Round(ih * want) : iw, ph = have < want ? ih : (int)Math.Round(iw / want);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, pw, ph));
            dc.DrawImage(img, new Rect((pw - iw) / 2.0, (ph - ih) / 2.0, iw, ih));
        }
        var rt = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rt.Render(v);
        return PngOf(rt);
    }

    void PosePicSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (fillingPose || !IsLoaded) return;
        settings.PoseStrength = Math.Round(e.NewValue, 2);
        PosePicValue.Text = settings.PoseStrength.ToString("0.00");
        settings.Save();
    }

    // the missing files this model's pose needs: the pose finder, and the SDXL pose model or the Krea 2 pose LoRA
    List<(Plugin Plugin, PluginModel Model)> PoseFilesToGet
    {
        get
        {
            var want = new List<(Plugin, PluginModel)>();
            var dir = StateOf(PosePlugin).Path;
            if (Moss)
            {
                if (dir == null || !File.Exists(Path.Combine(dir, DepthFinder.Folder, DepthFinder.File))) want.Add((PosePlugin, DepthFinder));
                if (!File.Exists(Path.Combine(ModelsDir, MossPoseLora.Folder, MossPoseLora.File))) want.Add((PosePlugin, MossPoseLora));
                return want;
            }
            foreach (var m in PosePlugin.Models.Where(m => m.InPack && (dir == null || !File.Exists(Path.Combine(dir, m.Folder, m.File))))) want.Add((PosePlugin, m));
            var model = Krea ? (KreaPosePlugin, KreaPosePlugin.Models[0]) : (PosePlugin, PosePlugin.Models.First(m => m.Folder == "controlnet"));
            if (!File.Exists(Path.Combine(ModelsDir, model.Item2.Folder, model.Item2.File))) want.Add(model);
            return want;
        }
    }

    async void PosePicGet_Click(object sender, RoutedEventArgs e)
    {
        if (!PosePluginsThere || StateOf(PosePlugin).Path is not string dir) { ChoosePlugins_Click(null, null); return; }
        PosePicGetBtn.IsEnabled = false;
        try
        {
            // each plugin fetches its own (it skips what's already there): the finder with Pose control, the LoRA with Krea 2 pose
            if (Moss) await GetPluginModels(PosePlugin with { Models = [DepthFinder, MossPoseLora] }, dir);
            else foreach (var p in PoseFilesToGet.Select(f => f.Plugin).Distinct())
                await GetPluginModels(p, p == PosePlugin ? dir : StateOf(p).Path);
            Note("Pose control is ready.");
        }
        catch (Exception ex) { Note("Couldn't get them: " + ex.Message, true); }
        finally { PosePicGetBtn.IsEnabled = true; ShowPosePicture(); }
    }

    // DWPose finds the people's body, hands and face as a stick figure (drawn the way xinsir's pose model was trained), and the
    // ControlNet holds the new picture to it; both the prompt and the negative get it
    void UsePosePicture(JsonObject g, string uploaded)
    {
        if (Krea) { UseKreaPose(g, uploaded); return; }
        if (Moss) { UseMossPose(g, uploaded); return; }
        var k = (JsonObject)g["3"]["inputs"];
        g["pose_pic"] = Node("LoadImage", new() { ["image"] = uploaded });
        g["pose_find"] = Node("DWPreprocessor", new()
        {
            ["image"] = Link("pose_pic", 0), ["detect_hand"] = "enable", ["detect_body"] = "enable", ["detect_face"] = "enable", ["resolution"] = 1024,
            ["bbox_detector"] = "yolox_l.onnx", ["pose_estimator"] = "dw-ll_ucoco_384.onnx", ["scale_stick_for_xinsr_cn"] = "enable",
        });
        g["pose_model"] = Node("ControlNetLoader", new() { ["control_net_name"] = PoseModelFile });
        g["pose"] = Node("ControlNetApplyAdvanced", new()
        {
            ["positive"] = k["positive"].DeepClone(), ["negative"] = k["negative"].DeepClone(), ["control_net"] = Link("pose_model", 0),
            ["image"] = Link("pose_find", 0), ["strength"] = settings.PoseStrength, ["start_percent"] = 0.0, ["end_percent"] = 1.0,
        });
        k["positive"] = Link("pose", 0);
        k["negative"] = Link("pose", 1);
    }

    // MOSS-Image: the depth map, blurred as far as ImageBlur goes and held for the first 20% of the steps: that fixes the pose and leaves
    // the body to the prompt. Tested on the kneeling mannequin with "a curvy, full-figured woman": blur 12 to 30% gave the mannequin's thin
    // body and a beige band at its hips; blur 31 to 20% gave the pose and the curves; to 12% the legs drifted from the pose.
    // The Pose strength slider is the control's strength.
    void UseMossPose(JsonObject g, string uploaded)
    {
        var k = (JsonObject)g["3"]["inputs"];
        if (double.Parse(k["denoise"].ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) < 1) return;       // a redraw of another picture: its first steps, where the pose is set, don't run
        var (w, h) = PictureSize();
        g["pose_pic"] = Node("LoadImage", new() { ["image"] = uploaded });
        g["pose_find"] = Node("DepthAnythingV2Preprocessor", new() { ["image"] = Link("pose_pic", 0), ["ckpt_name"] = DepthFinder.File, ["resolution"] = 1024 });
        g["pose_soft"] = Node("ImageBlur", new() { ["image"] = Link("pose_find", 0), ["blur_radius"] = 31, ["sigma"] = 10.0 });
        // padded to the picture's shape after the depth is found, in black (far away): black bars on the picture itself were read as
        // near walls (tested: arms up came out as one hand to the head; the same seed with the depth map padded raised both arms)
        g["pose_scale"] = Node("ResizeAndPadImage", new() { ["image"] = Link("pose_soft", 0), ["target_width"] = w, ["target_height"] = h, ["padding_color"] = "black", ["interpolation"] = "lanczos" });
        g["pose_lora"] = Node("LoraLoaderModelOnly", new() { ["model"] = k["model"].DeepClone(), ["lora_name"] = MossPoseLora.File, ["strength_model"] = 1.0 });
        g["pose"] = Node("MOSSImageControl", new()
        {
            ["positive"] = k["positive"].DeepClone(), ["negative"] = k["negative"].DeepClone(), ["vae"] = g["8"]["inputs"]["vae"].DeepClone(),
            ["depth_map"] = Link("pose_scale", 0), ["strength"] = settings.PoseStrength, ["start_percent"] = 0.0, ["end_percent"] = 0.2,
        });
        k["model"] = Link("pose_lora", 0);
        k["positive"] = Link("pose", 0);
        k["negative"] = Link("pose", 1);
    }

    // the built-in poses: a plain mannequin (made with MOSS-Image for Ember), so no one's likeness goes in and they go with any prompt.
    // Words: added to the prompt, since a faceless depth shape doesn't say which way the body faces. Tested: without them the stool pose
    // came out seen from behind and the lying one as a woman standing; with them both right (holding the depth map longer didn't help).
    static readonly (string File, string Label, string Words)[] Mannequins = [
        ("standing", "Standing", "The person stands facing the camera, arms relaxed at the sides."),
        ("hands-on-hips", "Hands on hips", "The person stands facing the camera with both hands on the hips, feet apart."),
        ("walking", "Walking", "The person walks towards the camera mid-stride."),
        ("sitting-chair", "Sitting on a stool", "The person sits on a stool facing the camera, hands on the knees."),
        ("sitting-floor", "Sitting, hugging the knees", "The person sits on the ground facing the camera, hugging the knees to the chest."),
        ("kneeling", "Kneeling, hands behind the head", "The person kneels upright facing the camera, both hands behind the head."),
        ("arms-up", "Arms up", "The person stands facing the camera with both arms stretched straight up."),
        ("lying", "Lying on one side", "The person lies on one side on the ground, head propped on one hand, seen from the front.")];

    void Mannequin_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var (file, label, words) in Mannequins)
        {
            var img = new BitmapImage(new Uri($"pack://application:,,,/poses/{file}.jpg"));
            var item = new MenuItem { Header = label, Icon = new Image { Source = img, Height = 36, Width = 36, Stretch = Stretch.Uniform } };
            item.Click += (_, _) => SetPosePicture(img, words: words);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    // Krea 2, as in the pose LoRA's own workflow: the stick figure goes in as Picture 1 of ostris's edit text encoder (for the prompt and
    // the negative, both as reference latents at index_timestep_zero), and the model gets the edit patch, then the pose LoRA.
    // The Pose strength slider is the LoRA's strength (its author: 0.8–1.0; lower if the pose looks stiff).
    void UseKreaPose(JsonObject g, string uploaded)
    {
        var k = (JsonObject)g["3"]["inputs"];
        g["pose_pic"] = Node("LoadImage", new() { ["image"] = uploaded });
        g["pose_find"] = Node("DWPreprocessor", new()
        {
            ["image"] = Link("pose_pic", 0), ["detect_hand"] = "enable", ["detect_body"] = "enable", ["detect_face"] = "enable", ["resolution"] = 512,
            ["bbox_detector"] = "yolox_l.onnx", ["pose_estimator"] = "dw-ll_ucoco_384.onnx", ["scale_stick_for_xinsr_cn"] = "disable",
        });
        // the stick figure at exactly the new picture's size: the edit patch lays the reference on the same grid from 0, so a different
        // size would shift the pose (PosePng already padded it to the picture's shape)
        var (w, h) = PictureSize();
        g["pose_scale"] = Node("ImageScale", new() { ["image"] = Link("pose_find", 0), ["upscale_method"] = "lanczos", ["width"] = w, ["height"] = h, ["crop"] = "disabled" });
        // new encoders beside "6" and "7", which stay plain text: Hi-res fix and Fix faces redraw with the plain model, and the saved
        // picture keeps its prompt (read from the first CLIPTextEncode)
        foreach (var (src, enc, id) in new[] { ("6", "pose_enc_pos", "pose_pos"), ("7", "pose_enc_neg", "pose_neg") })
        {
            var t = (JsonObject)g[src]["inputs"];
            g[enc] = Node("TextEncodeKrea2OstrisEdit", new()
            {
                ["clip"] = t["clip"].DeepClone(), ["prompt"] = t["text"].DeepClone(), ["vae"] = Link("45", 0), ["image1"] = Link("pose_scale", 0),
            });
            g[id] = Node("FluxKontextMultiReferenceLatentMethod", new() { ["conditioning"] = Link(enc, 0), ["reference_latents_method"] = "index_timestep_zero" });
        }
        g["pose_patch"] = Node("Krea2OstrisEditModelPatch", new() { ["model"] = k["model"].DeepClone(), ["kv_cache"] = true });
        g["pose"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("pose_patch", 0), ["lora_name"] = KreaPoseLora, ["strength_model"] = settings.PoseStrength });
        k["model"] = Link("pose", 0);
        k["positive"] = Link("pose_pos", 0);
        k["negative"] = Link("pose_neg", 0);
    }

    // "style transfer" puts the picture into the layers that carry look rather than content (PLUS: ViT-H image encoder)
    void UseStylePicture(JsonObject g, string uploaded)
    {
        var k = (JsonObject)g["3"]["inputs"];
        g["style_pic"] = Node("LoadImage", new() { ["image"] = uploaded });
        g["style_loader"] = Node("IPAdapterUnifiedLoader", new() { ["model"] = k["model"].DeepClone(), ["preset"] = "PLUS (high strength)" });
        g["style"] = Node("IPAdapterAdvanced", new()
        {
            ["model"] = Link("style_loader", 0), ["ipadapter"] = Link("style_loader", 1), ["image"] = Link("style_pic", 0), ["weight"] = settings.StyleStrength,
            ["weight_type"] = "style transfer", ["combine_embeds"] = "concat", ["start_at"] = 0.0, ["end_at"] = 1.0, ["embeds_scaling"] = "V only",
        });
        k["model"] = Link("style", 0);
    }
}
