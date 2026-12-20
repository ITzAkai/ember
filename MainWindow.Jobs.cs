// Jobs: everything sent to ComfyUI (images, edits, expansions, upscales) goes through here.
// ComfyUI keeps its own queue, so jobs are sent at once and run in order; the app just tracks each one by its prompt id.
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace ImageForge;

class Job
{
    public string Id;                               // ComfyUI's prompt id, once sent
    public string Verb = "Painting · step";         // progress wording: "Painting · step 3 of 8"
    public byte[] Before;                           // saved next to each result for before/after
    public bool Black;                              // a result came out all black (fp16 accumulation with some LoRAs)
    public readonly List<Shot> Slots = new();       // placeholders still waiting for a result
    public readonly List<string> Uploads = new();   // its files in ComfyUI\input, removed when done
    public DateTime Started = DateTime.Now;
    public int Number;                              // which of the pictures asked for together it is: 0, 1, …
    public bool Running;
    public long LogStart;                           // where ComfyUI's log stood when it was sent, to read what it said about this job
    public JsonObject Body;                         // what was sent, to send again at the front of the queue
    public BatchFiles Shared;                       // the uploads the pictures of one Generate share (one copy of the photo for all)
    public Func<Job, Task<JsonObject>> Next;        // a video made in parts: builds the next part once this one is done
    public bool Continued;                          // on its second part or later: keeps the time it began
    public string TimeKey;                          // a plain picture's model, size and steps: how long it took is kept for the estimate on Generate
    public Action<Shot> Arrived;                    // told of each result as it lands (a picture-then-video chain waits on it)
    public CancellationTokenSource Thinking;        // Smart prompts' local AI writing for it: cancelling the job stops the AI
}

// files several jobs use: removed when the last of them is done
class BatchFiles
{
    public List<string> Files = new();
    public int Users;
}

public partial class MainWindow
{
    readonly List<Job> jobs = new();
    bool busy => jobs.Count > 0;

    void Generate_Click(object sender, RoutedEventArgs e) => _ = Generate();

    // stops the image being made now; the queue carries on
    // (while nothing is running yet, the first picture is cancelled: an interrupt then would stop someone else's prompt)
    void Cancel_Click(object sender, RoutedEventArgs e) => _ = jobs.FirstOrDefault(j => j.Running) is { } r ? Stop(r) : jobs.Count > 0 ? CancelJob(jobs[0]) : Task.CompletedTask;

    // by its prompt id, so one that finishes meanwhile doesn't take the next one down instead
    async Task Stop(Job job)
    {
        Stage("Stopping…", "");
        try { await http.PostAsync("/interrupt", job?.Id == null ? null : Json(new JsonObject { ["prompt_id"] = job.Id })); } catch { }
    }

    async void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        try { await http.PostAsync("/queue", new StringContent("{\"clear\": true}", Encoding.UTF8, "application/json")); } catch { }
        foreach (var j in jobs.Where(j => !j.Running).ToList()) Finish(j, null, quiet: true);
    }

    static StringContent Json(JsonNode n) => new(n.ToJsonString(), Encoding.UTF8, "application/json");

    // right-click on a picture still waiting or being made: cancel just that one, or let it go next
    void Card_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Shot { Pending: true } s) return;
        e.Handled = true;                                    // the picture menu has nothing to act on yet
        if (jobs.FirstOrDefault(j => j.Slots.Contains(s)) is not { } job) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        var cancel = new MenuItem { Header = job.Running ? "Stop this picture" : "Cancel this picture", Tag = "" };
        cancel.Click += (_, _) => { menu.IsOpen = false; _ = CancelJob(job); };     // closed here too: an item picked by a screen reader leaves it open
        menu.Items.Add(cancel);
        if (!job.Running && job.Id != null && jobs.FirstOrDefault(j => !j.Running && j.Id != null) != job)
        {
            var next = new MenuItem { Header = "Make it next", Tag = "" };
            next.Click += (_, _) => { menu.IsOpen = false; _ = MakeNext(job); };
            menu.Items.Add(next);
        }
        menu.IsOpen = true;
    }

    async Task CancelJob(Job job)
    {
        if (!job.Running && job.Id != null) try { await http.PostAsync("/queue", Json(new JsonObject { ["delete"] = new JsonArray(job.Id) })); } catch { }
        if (job.Running) { await Stop(job); return; }                // ComfyUI then reports it interrupted
        Finish(job, "Cancelled.");                                    // a job still being built is dropped before it's sent
    }

    // ComfyUI can't reorder its queue: the waiting prompt comes out and goes in again at the front
    async Task MakeNext(Job job)
    {
        try
        {
            await http.PostAsync("/queue", Json(new JsonObject { ["delete"] = new JsonArray(job.Id) }));
            var q = await http.GetStringAsync("/queue");
            if (job.Running || !jobs.Contains(job) || q.Contains(job.Id)) return;      // it started (or ended) meanwhile
            var body = (JsonObject)job.Body.DeepClone();
            body["front"] = true;
            using var r = await http.PostAsync("/prompt", Json(body));
            var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
            if (!r.IsSuccessStatusCode || j?["error"] != null) throw new Exception(j?["error"]?["message"]?.GetValue<string>() ?? $"HTTP {(int)r.StatusCode}");
            job.Id = j["prompt_id"].GetValue<string>();
            if (!jobs.Remove(job)) { try { await http.PostAsync("/queue", Json(new JsonObject { ["delete"] = new JsonArray(job.Id) })); } catch { } return; }   // cancelled meanwhile
            jobs.Insert(jobs.Count(x => x.Running), job);
            Note("It's next.");
        }
        catch (Exception e) { Finish(job, "Couldn't move it: " + e.Message); }
    }

    // the same prompt and seed on a few models, one picture each; every model uses its own saved settings
    void CompareModels_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        var picks = imageModels.Where(m => m != ModelBox.SelectedItem as string)
            .Select(m => new MenuItem { Header = m, Tag = "", IsCheckable = true, StaysOpenOnClick = true, DataContext = m }).ToList();
        foreach (var p in picks) menu.Items.Add(p);
        menu.Items.Add(new Separator());
        var go = new MenuItem { Header = "Make one picture on each", Tag = "", FontWeight = FontWeights.SemiBold };
        go.Click += (_, _) => { menu.IsOpen = false; _ = CompareModels(picks.Where(p => p.IsChecked).Select(p => (string)p.DataContext).ToList()); };
        menu.Items.Add(go);
        menu.IsOpen = true;
    }

    async Task CompareModels(List<string> others)
    {
        if (others.Count == 0) { Note("Tick the models to compare with first.", true); return; }
        if (VideoOn || EditMode.IsChecked == true) { Note("Compare is for new pictures: switch to Create first.", true); return; }
        var first = (string)ModelBox.SelectedItem;
        bool random = RandomSeed.IsChecked == true;
        if (random || !long.TryParse(SeedBox.Text, out _)) SeedBox.Text = Random.Shared.NextInt64(0, 1L << 48).ToString();
        RandomSeed.IsChecked = false;
        try
        {
            // one after another: each picture's graph is built before the next model is picked
            foreach (var m in others.Prepend(first)) { PickModel(m); await Generate(one: true); }
        }
        finally { PickModel(first); RandomSeed.IsChecked = random; }
        Note($"Seed {SeedBox.Text} on {others.Count + 1} models: open a picture to see which model made it.");
    }

    async Task Generate(bool newSeed = false, double? expand = null, bool one = false, Action<Job> onJob = null)
    {
        if (!ready) return;
        if (string.IsNullOrWhiteSpace(PromptBox.Text)) { Note("Write a prompt first.", true); PromptTab.IsChecked = true; PromptBox.Focus(); return; }
        var words = PromptBox.Text + "\n" + CoupleText;           // everything typed that goes into the picture, the two-people boxes too
        Remember(PromptBox.Text.Trim());
        if (ModelBox.SelectedItem == null) { Note(VideoOn ? "No video model yet: get Wan 2.1 on the Models page." : "No model selected.", true); return; }
        // a video tab that makes its own start picture first (a picture-then-video bundle), unless a picture was picked by hand
        if (VideoOn && expand == null && !chaining && ActiveTab?.PictureFirst is { } pictureFirst && (startPicture == null || startFromChain)) { await PictureThenVideo(pictureFirst); return; }
        bool edit = EditMode.IsChecked == true;
        if (edit && photo == null) { Note("Choose a photo to edit first.", true); return; }
        if (edit && CropLayer.Visibility == Visibility.Visible) { Note("Apply or cancel the crop first.", true); return; }
        // a workflow: the same blocks for every word in it, and it must be able to run here
        if (!edit && expand == null && UsingWorkflow)
        {
            if (WorkflowBlocked(PromptBox.Text, NegativeBox.Text) is string why) { Note(why, true); return; }
            if (WorkflowProblem() is string problem) { Note(problem, true); return; }
        }
        if (!edit && UsingCouple && CouplePeople.Any(p => p == ""))
        { Note("Describe each person, remove the empty box, or turn off People described apart.", true); return; }
        long seed = newSeed || RandomSeed.IsChecked == true || !long.TryParse(SeedBox.Text, out var typed) ? Random.Shared.NextInt64(0, 1L << 48) : typed;
        SeedBox.Text = seed.ToString();
        SaveSettings();
        if (VideoOn && expand == null) { await MakeVideo(seed); return; }
        int count = expand != null || one ? 1 : int.Parse(Picked(CountGroup));      // an expansion is one picture, not variations
        // the words as checked above go into every picture, even if the boxes are edited while the later ones wait their turn
        string prompt = PromptBox.Text, negative = NegativeBox.Text;
        if (!edit && expand == null) ApplySelectedEmbeddings(ref prompt, ref negative);
        var people = CouplePeople;                  // the people boxes, left to right, as they were when Generate was pressed
        bool runWorkflow = !edit && expand == null && UsingWorkflow;
        await Enqueue(count, async job =>
        {
            if (runWorkflow) return new JsonObject { ["prompt"] = WorkflowGraph(seed + job.Number, prompt, negative), ["client_id"] = clientId };
            // new pictures in the model's own kind of words
            // Smart prompts: the prompt and its negative in one opening of the local AI
            if (!edit && expand == null && SmartOn && !SmartLocked(prompt))
                (prompt, negative) = await WithLocalAi(job, async _ => { var p = await SmartPrompt(prompt, job); return (p, await SmartNegative(p, negative, job)); });
            string image = null, keep = null;
            bool masked = false, small = false;
            double? denoise = null;
            // expanding with Fibo 2.0 Edit when installed: told to fill the grey border, it sees the whole photo and continues it.
            // Tested on a zoom-out of a woman in a park: MOSS-Image painted the coat on where the legs go, with seams at the photo's
            // edges; Fibo continued the jeans, the path and the trees, in 33 s instead of 112 s
            bool fiboExpand = expand != null && FiboReady && !UsingInpaintModel;
            if (expand is double aspect)
            {
                (var canvas, job.Before) = ExpandCanvas(aspect, grey: fiboExpand);
                image = await Upload(canvas, job);
                keep = await Upload(PngOf(photo), job);          // laid back over the result unchanged (KeepPhoto)
                // the new area is painted from scratch; with the soft join and Differential Diffusion (see Soften) Krea 2 at full
                // strength continued the scene naturally, where 0.9 left blurry strips of the carried-out edge colours
                (masked, denoise) = (true, 1.0);
            }
            else if (edit)
            {
                var mask = MaskAlpha();
                image = await Upload(EditPng(mask), job);
                job.Before = EditPng(null);
                masked = mask != null;
                small = masked && MaskBoxShare(mask, photo.PixelWidth, photo.PixelHeight) < 0.5;
            }
            // a painted edit made by Fibo 2.0, which also takes the characters and the pose picture as pictures of their own
            bool fibo = expand == null && edit && masked && FiboEditing;
            string[] refs = null, looks = [];
            if (expand == null && (UsingReferences || fibo && FiboRefs))
            {
                refs = new string[references.Count];
                for (int i = 0; i < refs.Length; i++) refs[i] = await Upload(references[i].Png, job);
                if (!Qwen && !fibo) { var l = new List<string>(); foreach (var r in references) l.Add(await LooksOf(r)); looks = l.ToArray(); }   // one at a time (see AddReference)
            }
            bool newPicture = !edit && expand == null;
            var style = newPicture && UsingStylePicture ? await Upload(stylePicture.Png, job) : null;
            var pose = newPicture && UsingPosePicture ? await Upload(Moss ? posePicture.Png : PosePng(), job)    // MOSS pads the depth map instead (UseMossPose)
                : fibo && FiboPose ? await Upload(poseMapPng, job) : null;        // only the stick figure: no one's likeness goes in
            bool couple = newPicture && UsingCouple;
            // picture n gets seed + n, so the seed saved with each one makes that same picture again
            // painted edits and expansions go plain, without LoRAs and style: made for whole pictures, they take over a small redraw
            // (tested on Krea 2 with a LoRA set: "a red door" came out as a face; without them, a red door)
            // MOSS-Image with a pose: the reference character goes in as its description only. Drawn first by Qwen-Image, the picture would be
            // redrawn at 0.35, and the pose is set in the first steps, which then never run. (Tested: Qwen-Image itself takes no pose from a
            // mannequin, its stick figure or depth map, nor swaps a character into a posed picture.)
            if (pose != null && newPicture && Moss) refs = null;
            var g = Graph(seed + job.Number, image, masked, denoise, plain: masked, count: 1, refs: refs, looks: string.Join(", ", looks.Where(t => !string.IsNullOrEmpty(t))),
                prompt: pose != null && newPicture && Moss && posePicture?.Words is string poseWords ? prompt.TrimEnd() + " " + poseWords : prompt, negative: negative);
            // painted edits: Fibo 2.0 Edit Turbo when installed (made for it, 4 steps), then Qwen-Image 2.1 (both follow the description);
            // otherwise, and for expansions without Fibo, the picked model, or the inpainting model when the setting is on. Expand's soft
            // join reaches 16 px into the photo, so the join is painted too; KeepPhoto then lays the photo back unchanged.
            if (fibo) UseFiboEdit(g, prompt, photo.PixelWidth, photo.PixelHeight, refs, pose, whole: refs is { Length: > 0 } || pose != null || !small);
            else if (fiboExpand && expand is double grown)
            {
                // the prompt stays out: in Edit photo it's usually the last edit's words (a description of the scene changed nothing)
                var (W, H, _) = ExpandLayout(grown);
                UseFiboEdit(g, ExpandWords, W, H, whole: true);
            }
            else if (expand == null && edit && masked && !UsingInpaintModel && QwenEditModel is string qwenEdit) UseQwenEdit(g, qwenEdit, prompt);
            else
            {
                // expanding with an SDXL model: always its family's inpainting model when installed. Tested on a photo: an Illustrious
                // merge painted a forest of its own around it (in one run, the photo showed as a glowing box); the inpainting model
                // continued the park itself. Krea 2 continued it well, so other families keep the picked model.
                if (masked && (UsingInpaintModel || expand != null && Sdxl && inpaintModel != null && baseCheckpoint != null)) UseInpaintModel(g);
                if (small && nodeNames.Contains("InpaintCropImproved")) UseCropAndStitch(g);
                else if (masked) Soften(g, 8, 6);
            }
            if (expand is double shape && keep != null) KeepPhoto(g, keep, shape);
            if (!g.ContainsKey("q_model")) ApplyBoosters(g, newPicture);     // the picked model's boosters don't fit Qwen-Image
            if (style != null) UseStylePicture(g, style);
            if (pose != null && newPicture) UsePosePicture(g, pose);
            if (couple) UseCouple(g, people);
            return new JsonObject { ["prompt"] = g, ["client_id"] = clientId };
        }, vary: (body, from, to) => Reseed(body, seed + from.Number, seed + to.Number), timeKey: edit || expand != null || runWorkflow ? null : TimeKey, created: onJob);
    }

    // the same graph with another picture's seed: every sampler that took the seed (main, refine, hi-res, faces, references) gets the new one
    static JsonObject Reseed(JsonObject body, long from, long to)
    {
        foreach (var (_, node) in (JsonObject)body["prompt"])
            if (node?["inputs"] is JsonObject inputs)
                foreach (var key in new[] { "seed", "noise_seed" })
                    if (inputs[key] is JsonValue v && v.TryGetValue<long>(out var s) && s == from) inputs[key] = to;
        return body;
    }

    // a job per picture, so each waits its own turn in ComfyUI's queue and is stopped, cancelled or moved on its own.
    // Placeholders straight away, then each job is built (and uploaded) and handed to ComfyUI, in order.
    // vary: when given, only the first job is built (from the screen as it is now); the others are copies of it made by vary(copy, first, job),
    // so changing the model, sliders or LoRAs while they wait can't reach them
    async Task Enqueue(int images, Func<Job, Task<JsonObject>> build, string verb = "Painting · step", string label = null,
        Func<JsonObject, Job, Job, JsonObject> vary = null, string timeKey = null, Action<Job> created = null)
    {
        JsonObject template = null;
        Job first = null;
        var queued = new List<Job>();
        Note("");
        for (int i = 0; i < images; i++)
        {
            var job = new Job { Verb = verb, Number = i, TimeKey = timeKey };
            try { job.LogStart = File.Exists(ServerLog) ? new FileInfo(ServerLog).Length : 0; } catch { }
            var slot = new Shot { Pending = true, Progress = busy ? "Queued" : label ?? "Starting" };
            job.Slots.Add(slot);
            shots.Insert(0, slot);
            if (i == 0 && canvasLive == null) ShowLiveOnCanvas(slot);         // the first picture of this Generate shows live, unless one is already running there
            jobs.Add(job);
            queued.Add(job);
            if (i == 0) created?.Invoke(job);
        }
        AllView.IsChecked = true;                    // new images land in "All"
        GalleryScroll.ScrollToTop();
        StripScroll.ScrollToLeftEnd();
        UpdateBusy();
        foreach (var job in queued)
        {
            if (!jobs.Contains(job)) continue;       // cancelled, or the queue cleared, before it was built
            try
            {
                JsonObject body;
                if (template != null) { body = vary((JsonObject)template.DeepClone(), first, job); job.Before = first.Before; }
                else
                {
                    body = await build(job);
                    if (vary != null && queued.Count(jobs.Contains) > 1)
                    {
                        (template, first) = ((JsonObject)body.DeepClone(), job);
                        var shared = new BatchFiles { Users = queued.Count(jobs.Contains) };
                        shared.Files.AddRange(job.Uploads);
                        job.Uploads.Clear();
                        foreach (var q in queued.Where(jobs.Contains)) q.Shared = shared;
                    }
                }
                // sharp live previews (TAESD) where they cost nothing measurable: Qwen's and Krea 2's slow steps hide the decode;
                // on anime models it's about 6% slower, on SDXL about 19%, so those keep the quick preview unless the setting asks
                if (body["extra_data"] is not JsonObject extra) body["extra_data"] = extra = new JsonObject();
                extra["preview_method"] ??= Qwen || Krea || settings.SharpPreviewAll ? "taesd" : "auto";
                if (body["prompt"] is JsonObject sent) lastGraph = (JsonObject)sent.DeepClone();
                if (!jobs.Contains(job)) { foreach (var f in job.Uploads) try { File.Delete(f); } catch { } continue; }    // cancelled while being built
                job.Body = body;
                using var r = await http.PostAsync("/prompt", Json(body));
                var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
                if (!r.IsSuccessStatusCode || j?["error"] != null) throw new Exception(j?["error"]?["message"]?.GetValue<string>() ?? $"HTTP {(int)r.StatusCode}");
                job.Id = j["prompt_id"].GetValue<string>();
                if (!jobs.Contains(job)) try { await http.PostAsync("/queue", Json(new JsonObject { ["delete"] = new JsonArray(job.Id) })); } catch { }   // cancelled while it was being sent
            }
            catch (Exception e) { Finish(job, "Couldn't start: " + e.Message); }
        }
    }

    // the next part of a video made in parts, sent to the front of the queue so the parts run one after another.
    // The old prompt id goes first, so ComfyUI's second "finished" message for the last part can't end the job.
    async Task Continue(Job job, Func<Job, Task<JsonObject>> next)
    {
        (job.Next, job.Id, job.Running, job.Continued) = (null, null, false, true);
        try
        {
            var body = await next(job);
            if (!jobs.Contains(job)) return;                 // cancelled while it was being built
            if (body["extra_data"] is not JsonObject extra) body["extra_data"] = extra = new JsonObject();
            extra["preview_method"] ??= "auto";
            body["front"] = true;
            job.Body = body;
            using var r = await http.PostAsync("/prompt", Json(body));
            var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
            if (!r.IsSuccessStatusCode || j?["error"] != null) throw new Exception(j?["error"]?["message"]?.GetValue<string>() ?? $"HTTP {(int)r.StatusCode}");
            job.Id = j["prompt_id"].GetValue<string>();
            if (!jobs.Contains(job)) try { await http.PostAsync("/queue", Json(new JsonObject { ["delete"] = new JsonArray(job.Id) })); } catch { }
        }
        catch (Exception e) { Finish(job, "Couldn't go on: " + e.Message); }
    }

    // into ComfyUI's input/forge folder under a fresh name, so queued jobs never overwrite each other's photo
    async Task<string> Upload(byte[] png, Job job)
    {
        var stored = await Upload(png, $"forge_{Guid.NewGuid():N}.png");
        job.Uploads.Add(Path.Combine(Root, "ComfyUI", "input", stored.Replace('/', Path.DirectorySeparatorChar)));
        return stored;
    }

    void Finish(Job job, string error, bool quiet = false)
    {
        if (error == null && job.Next is { } next && jobs.Contains(job)) { _ = Continue(job, next); return; }
        if (!jobs.Remove(job)) return;
        try { job.Thinking?.Cancel(); } catch { }                    // cancelled while the local AI wrote its prompt: the AI stops and closes
        if (LivePanel.DataContext is Shot watched && job.Slots.Contains(watched)) CloseLive();   // the picture being watched won't come
        if (error == null && server != null && loraRows.Any(r => r.Box?.SelectedItem is string s && s != "None")) CheckLoraLog(job.LogStart);
        foreach (var slot in job.Slots) shots.Remove(slot);           // nothing came for these
        foreach (var f in job.Uploads) try { File.Delete(f); } catch { }
        if (job.Shared is { } shared && --shared.Users == 0) foreach (var f in shared.Files) try { File.Delete(f); } catch { }
        if (error == null && !job.Black && job.TimeKey != null) { settings.Took[job.TimeKey] = (DateTime.Now - job.Started).TotalSeconds; ShowGenerateText(); }
        if (!quiet)
        {
            if (error == null && job.Black) { Note("The picture came out black: fp16 accumulation can do that with some LoRAs. Switch it off under Settings > Performance.", true); Flash(); }
            else if (error == null) { Note($"Finished in {(DateTime.Now - job.Started).TotalSeconds:0} s."); Flash(); }
            else if (error == "Cancelled.") Note(error);
            else { Note(error, true); Taskbar.ProgressState = TaskbarItemProgressState.Error; Taskbar.ProgressValue = 1; Flash(); }
        }
        UpdateBusy(keepErrorOnTaskbar: error != null && error != "Cancelled.");
    }

    void UpdateBusy(bool keepErrorOnTaskbar = false)
    {
        CancelBtn.Visibility = ProgressArea.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        int waiting = jobs.Count(j => !j.Running) - (jobs.Any(j => j.Running) ? 0 : 1);
        QueueRow.Visibility = waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueText.Text = waiting == 1 ? "1 more waiting" : $"{waiting} more waiting";
        if (busy) SetState("Generating", Brush("Accent"));        // (the note stays: a failed or cancelled picture's message must not vanish)
        else
        {
            Bar.Value = 0;
            if (!keepErrorOnTaskbar) Taskbar.ProgressState = TaskbarItemProgressState.None;
            SetState("Ready", Brush("Ok"));
        }
        if (busy && !jobs.Any(j => j.Running)) { Stage("Starting…", ""); Taskbar.ProgressState = TaskbarItemProgressState.Indeterminate; }
    }

    // ---------------- upscale ----------------
    string upscaleModel;                // photo upscaler in ComfyUI\models\upscale_models
    string animeUpscaleModel;           // anime upscaler (e.g. RealESRGAN_x4plus_anime_6B.pth)
    string ActiveUpscaler => AnimeModel && animeUpscaleModel != null ? animeUpscaleModel : (upscaleModel ?? animeUpscaleModel);

    void Upscale_Click(object sender, RoutedEventArgs e)
    {
        if (viewing == null) return;
        if (ActiveUpscaler == null) { ViewerNote.Text = "No upscale model in ComfyUI\\models\\upscale_models."; return; }
        var s = viewing;
        var size = ViewerImage.Source is BitmapSource b ? (b.PixelWidth, b.PixelHeight) : (1024, 1024);
        var menu = new ContextMenu { PlacementTarget = UpscaleBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var f in new[] { 2, 4 })
        {
            var item = new MenuItem { Header = $"{f}×   ({size.Item1 * f} × {size.Item2 * f})", Tag = "" };
            item.Click += (_, _) => _ = Upscale(s, f);
            menu.Items.Add(item);
        }
        bool canDetail = nodeNames.Contains("UltimateSDUpscale");
        var detail = new MenuItem
        {
            Header = canDetail ? $"2× with added detail   ({size.Item1 * 2} × {size.Item2 * 2})" : "2× with added detail: needs Ultimate SD Upscale (Settings > Plugins)",
            Tag = "", IsEnabled = canDetail && !VideoOn && ModelBox.SelectedItem != null,
            ToolTip = $"Enlarges, then redraws the picture in tiles with {ModelBox.SelectedItem} at low strength: sharper skin, hair and texture. Takes a few minutes.",
        };
        detail.Click += (_, _) => _ = DetailUpscale(s);
        menu.Items.Add(detail);
        bool seedVr = SeedVrReady;
        foreach (var f in new[] { 2, 4 })
        {
            var item = new MenuItem
            {
                Header = seedVr ? $"{f}× with SeedVR2, sharpest   ({size.Item1 * f} × {size.Item2 * f})" : $"{f}× with SeedVR2: get SeedVR2 in Models",
                Tag = "", IsEnabled = seedVr,
                ToolTip = "Rebuilds fine detail (skin, hair, fabric, lettering) instead of smoothing it, without changing the picture." + (f == 4 ? " 4× of a big picture needs a lot of memory." : ""),
            };
            item.Click += (_, _) => _ = SeedVrUpscale(s, f);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    const string SeedVrModel = "seedvr2_3b_int8_convrot.safetensors", SeedVrVae = "seedvr2_ema_vae_fp16.safetensors";
    bool SeedVrReady => nodeNames.Contains("SeedVR2Conditioning") && File.Exists(Path.Combine(ModelsDir, "diffusion_models", SeedVrModel))
        && File.Exists(Path.Combine(ModelsDir, "vae", SeedVrVae));

    // ComfyUI's own SeedVR2 nodes, wired as in its template utility_seedvr2_3b_int8_upscale_image: one step, the picture as the guide
    async Task SeedVrUpscale(Shot s, int factor)
    {
        if (!ready) { ViewerNote.Text = "ComfyUI isn't ready yet."; return; }
        CloseViewer();
        await Enqueue(1, async job =>
        {
            var source = await File.ReadAllBytesAsync(s.FilePath);
            job.Before = source;
            var image = await Upload(source, job);
            var g = new JsonObject
            {
                ["20"] = Node("LoadImage", new() { ["image"] = image }),
                ["30"] = Node("JoinImageWithAlpha", new() { ["image"] = Link("20", 0), ["alpha"] = Link("20", 1) }),
                ["31"] = Node("ResizeImageMaskNode", new()
                {
                    ["input"] = Link("30", 0), ["resize_type"] = "scale by multiplier", ["resize_type.multiplier"] = (double)factor, ["scale_method"] = "lanczos",
                }),
                ["32"] = Node("SeedVR2Preprocess", new() { ["resized_images"] = Link("31", 0) }),
                ["33"] = Node("VAELoader", new() { ["vae_name"] = SeedVrVae }),
                ["34"] = Node("UNETLoader", new() { ["unet_name"] = SeedVrModel, ["weight_dtype"] = "default" }),
                ["35"] = Node("VAEEncodeTiled", new() { ["pixels"] = Link("32", 0), ["vae"] = Link("33", 0), ["tile_size"] = 512, ["overlap"] = 128, ["temporal_size"] = 4096, ["temporal_overlap"] = 8 }),
                ["36"] = Node("SeedVR2Conditioning", new() { ["model"] = Link("34", 0), ["vae_conditioning"] = Link("35", 0) }),
                ["37"] = Node("KSampler", new()
                {
                    ["model"] = Link("34", 0), ["positive"] = Link("36", 0), ["negative"] = Link("36", 1), ["latent_image"] = Link("35", 0),
                    ["seed"] = Random.Shared.NextInt64(0, 1L << 48), ["steps"] = 1, ["cfg"] = 1.0, ["sampler_name"] = "euler", ["scheduler"] = "simple", ["denoise"] = 1.0,
                }),
                ["38"] = Node("VAEDecodeTiled", new() { ["samples"] = Link("37", 0), ["vae"] = Link("33", 0), ["tile_size"] = 512, ["overlap"] = 128, ["temporal_size"] = 4096, ["temporal_overlap"] = 8 }),
                ["39"] = Node("SeedVR2PostProcessing", new() { ["images"] = Link("38", 0), ["original_resized_images"] = Link("31", 0), ["color_correction_method"] = "none" }),
                ["9"] = Node("SaveImage", new() { ["filename_prefix"] = "forge/up", ["images"] = Link("39", 0) }),
            };
            var meta = (s.Meta ?? new Meta(null, null, null, null, null, null, null, null)) with { Upscaled = $"{factor}× with SeedVR2 from {Path.GetFileName(s.FilePath)}" };
            return new JsonObject
            {
                ["prompt"] = g, ["client_id"] = clientId,
                ["extra_data"] = new JsonObject { ["extra_pnginfo"] = new JsonObject { ["forge"] = JsonSerializer.SerializeToNode(meta) } },
            };
        }, "Upscaling with SeedVR2", "Upscaling");
    }

    // Ultimate SD Upscale: Real-ESRGAN to 2×, then the selected model redraws it tile by tile at low strength, with the picture's own prompt
    async Task DetailUpscale(Shot s)
    {
        if (!ready) { ViewerNote.Text = "ComfyUI isn't ready yet."; return; }
        var prompt = s.Meta?.Prompt ?? PromptBox.Text.Trim();
        CloseViewer();
        long seed = Random.Shared.NextInt64(0, 1L << 48);
        await Enqueue(1, async job =>
        {
            var source = await File.ReadAllBytesAsync(s.FilePath);
            job.Before = source;
            var image = await Upload(source, job);
            var g = Graph(seed, count: 1);                  // the model, its LoRAs and the prompt encoders, as for a new picture
            var k = g["3"]["inputs"].AsObject();
            if (g["6"]?["inputs"]?["text"] != null) g["6"]["inputs"]["text"] = prompt;
            var vae = g["8"]["inputs"]["vae"].DeepClone();
            g["20"] = Node("LoadImage", new() { ["image"] = image });
            g["21"] = Node("UpscaleModelLoader", new() { ["model_name"] = ActiveUpscaler });
            g["22"] = Node("UltimateSDUpscale", new()
            {
                ["image"] = Link("20", 0), ["model"] = k["model"].DeepClone(), ["positive"] = k["positive"].DeepClone(), ["negative"] = k["negative"].DeepClone(),
                ["vae"] = vae, ["upscale_by"] = 2.0, ["seed"] = seed, ["steps"] = Math.Max(4, Steps / 2), ["cfg"] = k["cfg"].DeepClone(),
                ["sampler_name"] = k["sampler_name"].DeepClone(), ["scheduler"] = k["scheduler"].DeepClone(), ["denoise"] = 0.25,
                ["upscale_model"] = Link("21", 0), ["mode_type"] = "Linear", ["tile_width"] = 1024, ["tile_height"] = 1024, ["mask_blur"] = 8, ["tile_padding"] = 32,
                ["seam_fix_mode"] = "None", ["seam_fix_denoise"] = 1.0, ["seam_fix_width"] = 64, ["seam_fix_mask_blur"] = 8, ["seam_fix_padding"] = 16,
                ["force_uniform_tiles"] = true, ["tiled_decode"] = false, ["batch_size"] = 1,
            });
            foreach (var id in new[] { "3", "5", "8" }) g.Remove(id);
            g["9"] = Node("SaveImage", new() { ["filename_prefix"] = "forge/up", ["images"] = Link("22", 0) });
            var meta = (s.Meta ?? new Meta(null, null, null, null, null, null, null, null)) with { Upscaled = $"2× with added detail from {Path.GetFileName(s.FilePath)}" };
            return new JsonObject
            {
                ["prompt"] = g, ["client_id"] = clientId,
                ["extra_data"] = new JsonObject { ["extra_pnginfo"] = new JsonObject { ["forge"] = JsonSerializer.SerializeToNode(meta) } },
            };
        }, "Adding detail · tile", "Upscaling");
    }

    // Real-ESRGAN always makes 4×; for 2× it is scaled back down with Lanczos, which is sharper than upscaling 2× directly
    async Task Upscale(Shot s, int factor)
    {
        if (!ready) { ViewerNote.Text = "ComfyUI isn't ready yet."; return; }
        CloseViewer();
        await Enqueue(1, async job =>
        {
            var source = await File.ReadAllBytesAsync(s.FilePath);
            job.Before = source;                                // before/after: the image it came from
            var image = await Upload(source, job);
            var g = new JsonObject
            {
                ["20"] = Node("LoadImage", new() { ["image"] = image }),
                ["21"] = Node("UpscaleModelLoader", new() { ["model_name"] = ActiveUpscaler }),
                ["22"] = Node("ImageUpscaleWithModel", new() { ["upscale_model"] = Link("21", 0), ["image"] = Link("20", 0) }),
                ["9"] = Node("SaveImage", new() { ["filename_prefix"] = "forge/up", ["images"] = Link(factor == 4 ? "22" : "23", 0) }),
            };
            if (factor == 2) g["23"] = Node("ImageScaleBy", new() { ["image"] = Link("22", 0), ["upscale_method"] = "lanczos", ["scale_by"] = 0.5 });
            var meta = (s.Meta ?? new Meta(null, null, null, null, null, null, null, null)) with { Upscaled = $"{factor}× from {Path.GetFileName(s.FilePath)}" };
            return new JsonObject
            {
                ["prompt"] = g, ["client_id"] = clientId,
                ["extra_data"] = new JsonObject { ["extra_pnginfo"] = new JsonObject { ["forge"] = JsonSerializer.SerializeToNode(meta) } },
            };
        }, "Upscaling · tile", "Upscaling");
    }

    // ---------------- live progress ----------------
    // ComfyUI's websocket; reconnects if ComfyUI restarts
    async Task Listen()
    {
        while (!closing)
        {
            using var ws = new ClientWebSocket();
            try
            {
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}/ws?clientId={clientId}"), CancellationToken.None);
                if (!busy) SetState("Ready", Brush("Ok"));
                RestartPanel.Visibility = Visibility.Collapsed;
                var buf = new byte[1 << 16];
                while (ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do { res = await ws.ReceiveAsync(buf, CancellationToken.None); ms.Write(buf, 0, res.Count); } while (!res.EndOfMessage);
                    if (res.MessageType == WebSocketMessageType.Text) try { OnMessage(Encoding.UTF8.GetString(ms.ToArray())); } catch { /* one odd message, not a lost connection */ }
                    else if (res.MessageType == WebSocketMessageType.Binary) OnPreview(ms.ToArray());
                }
            }
            catch { }
            if (closing) return;
            if (!installingPlugins && !startingServer) Offline(null);      // installing and restarting stop ComfyUI on purpose
            foreach (var j in jobs.ToList()) Finish(j, "Lost the connection to ComfyUI.");
            await Task.Delay(2000);
        }
    }

    // ComfyUI's live preview of the picture being made (event 1: a 4-byte image type, then a JPEG or PNG), shown on the job's card
    void OnPreview(byte[] data)
    {
        if (data.Length < 9 || System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data) != 1) return;
        if (jobs.FirstOrDefault(j => j.Running)?.Slots.FirstOrDefault() is not { } slot) return;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(data, 8, data.Length - 8);
            img.EndInit();
            img.Freeze();
            slot.Preview = img;
        }
        catch { /* a frame that doesn't decode: the next one will */ }
    }

    void OnMessage(string text)
    {
        var m = JsonNode.Parse(text);
        var type = m?["type"]?.GetValue<string>();
        var data = m?["data"];
        var id = data?["prompt_id"]?.GetValue<string>();
        var job = id == null ? null : jobs.FirstOrDefault(j => j.Id == id);
        if (job == null) return;
        switch (type)
        {
            case "execution_start":
                job.Running = true;
                if (!job.Continued) job.Started = DateTime.Now;
                UpdateBusy();
                break;
            case "executing" when data["node"] is JsonNode node:
                job.Running = true;
                if (Stages.TryGetValue(node.GetValue<string>(), out var stage))
                {
                    Stage(stage, "");
                    foreach (var s in job.Slots) s.Progress = stage;
                }
                stepFrom = -1;
                break;
            case "progress":
                int v = data["value"].GetValue<int>(), max = data["max"].GetValue<int>();
                if (max <= 0) break;
                Bar.Maximum = max; Bar.Value = Math.Min(v, max);
                if (stepFrom < 0 || v <= stepFrom) { stepFrom = v; stepTime = DateTime.Now; }
                double left = v > stepFrom ? (DateTime.Now - stepTime).TotalSeconds / (v - stepFrom) * (max - v) : -1;
                Stage($"{job.Verb} {v} of {max}", left >= 0 ? $"about {Math.Ceiling(left)} s left" : "");
                foreach (var s in job.Slots) { s.Progress = $"{v * 100 / max}%"; s.ProgressValue = (double)v / max; }
                Taskbar.ProgressState = TaskbarItemProgressState.Normal;
                Taskbar.ProgressValue = (double)v / max;
                break;
            case "executed" when (data["output"]?["images"]) is JsonArray imgs:
                foreach (var im in imgs)
                    if (im["type"]?.GetValue<string>() == "output")
                        Arrive(Path.Combine(Output, im["subfolder"]?.GetValue<string>() ?? "", im["filename"].GetValue<string>()), job);
                break;
            case "executing":           // node null: the whole prompt is finished
            case "execution_success":
                Finish(job, null); break;
            case "execution_error":
                Finish(job, "Error: " + (data["exception_message"]?.GetValue<string>() ?? "see comfy_server.log")); break;
            case "execution_interrupted":
                Finish(job, "Cancelled."); break;
        }
    }

    // a finished picture goes on the canvas (ShowOnCanvas never switches views, so the gallery isn't pulled away from)
    void ShowNewest(Shot finished = null)
    {
        GalleryScroll.ScrollToTop(); StripScroll.ScrollToLeftEnd();
        if (finished != null && !finished.Secret) ShowOnCanvas(finished);
    }

    // every pixel near black, as a picture is when the maths overflowed
    static bool IsBlack(BitmapSource img)
    {
        var px = new FormatConvertedBitmap(img, System.Windows.Media.PixelFormats.Bgr32, null, 0);
        var buf = new byte[px.PixelWidth * px.PixelHeight * 4];
        px.CopyPixels(buf, px.PixelWidth * 4, 0);
        for (int i = 0; i < buf.Length; i++) if (i % 4 != 3 && buf[i] >= 8) return false;   // the 4th byte is padding
        return true;
    }

    // a finished image takes the place of its job's next placeholder
    void Arrive(string path, Job job)
    {
        if (shots.FirstOrDefault(s => s.FilePath == path) is { } same)
        {
            if (File.GetLastWriteTimeUtc(path) <= same.Made) { job.Arrived?.Invoke(same); return; }     // a cached result ComfyUI reports again: already shown
            shots.Remove(same);                                          // a new picture under a reused name (after deletes)
        }
        if (job.Before != null)
            try { Directory.CreateDirectory(Path.GetDirectoryName(OriginalOf(path))); File.WriteAllBytes(OriginalOf(path), job.Before); }
            catch { /* before/after is a nicety */ }
        var shot = MakeShot(path);
        if (shot == null) return;
        job.Arrived?.Invoke(shot);
        if (settings.Fp16Accumulation && shot.Thumb is BitmapSource t && IsBlack(t)) job.Black = true;
        shot.Selecting = selectMode;
        if (job.Slots.Count > 0)
        {
            var slot = job.Slots[0];
            job.Slots.RemoveAt(0);
            int i = shots.IndexOf(slot);
            if (LivePanel.DataContext == slot) { CloseLive(); OpenViewer(shot); }      // watching it being made: show the result
            if (i >= 0) { shots[i] = shot; ShowNewest(shot); return; }
        }
        shots.Insert(0, shot);
        ShowNewest(shot);
    }
}
