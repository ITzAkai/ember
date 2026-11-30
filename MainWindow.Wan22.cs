// Wan 2.2 14B picture-to-video: two models take turns, the "high noise" one for the first half of the steps (layout and motion) and
// the "low noise" one for the rest (detail), as in ComfyUI's own Wan 2.2 template. A High file whose Low partner is installed
// ("…HighV11…" and "…LowV11…", "…HighNoise…" and "…LowNoise…") is listed once, as the pair; the Low file isn't listed on its own.
// Both read the picture through WanImageToVideo and use the Wan 2.1 VAE (Wan 2.2's own VAE is the 5B model's).
// Without these, a Wan 2.2 file ran alone through Wan 2.1's picture-to-video, which gave washed-out, wrong motion.
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ImageForge;

public partial class MainWindow
{
    readonly Dictionary<string, string> wan22Low = new();        // a listed High model -> its Low partner

    bool Wan22 => VideoOn && ModelBox.SelectedItem is string m && wan22Low.ContainsKey(m);

    // the Low partner's name: High swapped for Low in the same case ("HighNoise" -> "LowNoise", "high" -> "low")
    static string Wan22LowName(string high) =>
        Regex.IsMatch(Path.GetFileName(high), "high", RegexOptions.IgnoreCase)
            ? Path.Combine(Path.GetDirectoryName(high) ?? "", Regex.Replace(Path.GetFileName(high), "high", m => m.Value switch { "HIGH" => "LOW", "High" => "Low", _ => "low" }, RegexOptions.IgnoreCase))
            : null;

    // pairs the picture-to-video models and takes the Low halves out of the list
    void FindWan22Pairs(List<string> videos)
    {
        wan22Low.Clear();
        foreach (var high in videos.ToList())
        {
            if (!separate.TryGetValue(high, out var h) || h.Family != "wan_i2v" || Wan22LowName(h.Unet) is not string lowName) continue;
            var low = videos.FirstOrDefault(v => v != high && separate.TryGetValue(v, out var l) && l.Family == "wan_i2v" && string.Equals(l.Unet, lowName, StringComparison.OrdinalIgnoreCase));
            if (low == null) continue;
            wan22Low[high] = separate[low].Unet;
            videos.Remove(low);
        }
    }

    string Wan21Vae => vaeFiles.FirstOrDefault(v => PlainName(v).Contains("wan21vae")) ?? VaeFor("wan");

    async Task MakeWan22Video(long seed)
    {
        var start = startPicture;
        if (start == null) { Note("Choose the start picture first (above Video shape): Wan 2.2 moves a picture.", true); return; }
        var from = startName;
        var model = (string)ModelBox.SelectedItem;
        string high = separate[model].Unet, low = wan22Low[model];
        var size = Picked(VideoSizeGroup).Split('x');
        int frames = Math.Min(81, int.Parse(Picked(LengthGroup))), steps = Math.Max(2, Steps);      // 16 a second: 5 s at most
        var rawPrompt = CurrentStyle.Apply(Precise(PromptBox.Text.Trim()));
        var activeLoras = AllActiveLoras(rawPrompt, out rawPrompt);
        var prompt = WithRealism(WithCamera(rawPrompt));
        var negative = string.Join(", ", new[] { NegativeBox.Text.Trim(), CurrentStyle.Negative }.Where(t => t != ""));
        negative = WithoutConflicts(string.Join(", ", new[] { negative, RealismNegativeFor(negative) }.Where(t => t != "")), prompt);
        double cfg = CfgSlider.Value;
        string sampler = (string)SamplerBox.SelectedItem, scheduler = (string)SchedulerBox.SelectedItem;
        var typed = PromptBox.Text.Trim();
        await Enqueue(1, async job =>
        {
            // Smart prompts: the motion fitted to the pose in the start picture, and the negative
            (prompt, negative) = await SmartVideo(job, typed, start, prompt, negative);
            var name = $"vid_{DateTime.Now:yyMMdd_HHmmss_fff}";
            var g = new JsonObject
            {
                ["4"] = UnetNode(high),
                ["4l"] = UnetNode(low),
                ["44"] = Node("CLIPLoader", new() { ["clip_name"] = TeFor("wan"), ["type"] = "wan" }),
                ["45"] = Node("VAELoader", new() { ["vae_name"] = Wan21Vae }),
                ["46"] = Node("ModelSamplingSD3", new() { ["model"] = Link("4", 0), ["shift"] = 8.0 }),
                ["46l"] = Node("ModelSamplingSD3", new() { ["model"] = Link("4l", 0), ["shift"] = 8.0 }),
            };
            JsonArray mh = Link("46", 0), ml = Link("46l", 0);
            // a LoRA named for one half ("…-high", "…_low") goes on that half only; any other goes on both
            int n = 1;
            foreach (var (lora, strength) in activeLoras)
            {
                bool forHigh = !Regex.IsMatch(lora, @"(^|[-_ .])low([-_ .]|$)", RegexOptions.IgnoreCase), forLow = !Regex.IsMatch(lora, @"(^|[-_ .])high([-_ .]|$)", RegexOptions.IgnoreCase);
                if (forHigh) { g[$"lorah{n}"] = Node("LoraLoaderModelOnly", new() { ["model"] = mh, ["lora_name"] = lora, ["strength_model"] = strength }); mh = Link($"lorah{n}", 0); }
                if (forLow) { g[$"loral{n}"] = Node("LoraLoaderModelOnly", new() { ["model"] = ml, ["lora_name"] = lora, ["strength_model"] = strength }); ml = Link($"loral{n}", 0); }
                n++;
            }
            g["6"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Link("44", 0) });
            g["7"] = Node("CLIPTextEncode", new() { ["text"] = negative == "" ? WanNegative : negative + ", " + WanNegative, ["clip"] = Link("44", 0) });
            g["10"] = Node("LoadImage", new() { ["image"] = await Upload(start, job) });
            g["50"] = Node("WanImageToVideo", new()
            {
                ["positive"] = Link("6", 0), ["negative"] = Link("7", 0), ["vae"] = Link("45", 0), ["width"] = int.Parse(size[0]), ["height"] = int.Parse(size[1]),
                ["length"] = frames, ["batch_size"] = 1, ["start_image"] = Link("10", 0),
            });
            int half = steps / 2;
            g["3h"] = Node("KSamplerAdvanced", new()
            {
                ["add_noise"] = "enable", ["noise_seed"] = seed, ["steps"] = steps, ["cfg"] = cfg, ["sampler_name"] = sampler, ["scheduler"] = scheduler,
                ["start_at_step"] = 0, ["end_at_step"] = half, ["return_with_leftover_noise"] = "enable",
                ["model"] = mh, ["positive"] = Link("50", 0), ["negative"] = Link("50", 1), ["latent_image"] = Link("50", 2),
            });
            g["3"] = Node("KSamplerAdvanced", new()
            {
                ["add_noise"] = "disable", ["noise_seed"] = seed, ["steps"] = steps, ["cfg"] = cfg, ["sampler_name"] = sampler, ["scheduler"] = scheduler,
                ["start_at_step"] = half, ["end_at_step"] = 10000, ["return_with_leftover_noise"] = "disable",
                ["model"] = ml, ["positive"] = Link("50", 0), ["negative"] = Link("50", 1), ["latent_image"] = Link("3h", 0),
            });
            g["8"] = Node("VAEDecode", new() { ["samples"] = Link("3", 0), ["vae"] = Link("45", 0) });
            g["40"] = Node("CreateVideo", new() { ["images"] = Link("8", 0), ["fps"] = 16.0 });
            g["41"] = Node("SaveVideo", new() { ["video"] = Link("40", 0), ["filename_prefix"] = $"forge/clips/{name}", ["format"] = "auto", ["format.codec"] = "auto" });
            g["47"] = Node("ImageFromBatch", new() { ["image"] = Link("8", 0), ["batch_index"] = frames / 2, ["length"] = 1 });
            g["9"] = Node("SaveImage", new() { ["filename_prefix"] = $"forge/{name}", ["images"] = Link("47", 0) });
            var meta = new Meta(prompt, negative, seed, steps, cfg, sampler, scheduler, model, From: $"Started from {from}");
            return new JsonObject
            {
                ["prompt"] = g, ["client_id"] = clientId,
                ["extra_data"] = new JsonObject { ["extra_pnginfo"] = new JsonObject { ["forge"] = JsonSerializer.SerializeToNode(meta) }, ["preview_method"] = "auto" },
            };
        }, "Filming · step", "Starting");
    }

    // --selftest part: a Wan GGUF's family from its binary tensor entry (as in the DaSiWa files: n_dims 5, sizes 2,2,1,36,5120)
    static bool SelfTestGgufWan()
    {
        var file = Path.Combine(Path.GetTempPath(), "imageforge-selftest-wan.gguf");
        try
        {
            using (var w = new BinaryWriter(File.Create(file)))
            {
                w.Write("GGUF"u8.ToArray()); w.Write(3u); w.Write(1L); w.Write(0L);
                var name = "patch_embedding.weight"u8.ToArray();
                w.Write((long)name.Length); w.Write(name); w.Write(5u);
                foreach (long d in new long[] { 2, 2, 1, 36, 5120 }) w.Write(d);
                w.Write(new byte[64]);
            }
            return FamilyOfFile(file) == "wan_i2v";
        }
        catch { return false; }
        finally { try { File.Delete(file); } catch { } }
    }

    // --selftest part: High and Low pair by name in any case; a file without "high" has no partner
    static bool SelfTestWan22() => SelfTestGgufWan() &&
        Wan22LowName("DasiwaWAN22I2V14BLightspeed_snatchkissHighV11_full_q4KM.gguf") == "DasiwaWAN22I2V14BLightspeed_snatchkissLowV11_full_q4KM.gguf"
        && Wan22LowName("Wan_2.2_I2V_SVI_2_PRO_HighNoise_8steps_fp8.safetensors") == "Wan_2.2_I2V_SVI_2_PRO_LowNoise_8steps_fp8.safetensors"
        && Wan22LowName("sub\\wan2.2_i2v_high_noise_14B_fp8.safetensors") == "sub\\wan2.2_i2v_low_noise_14B_fp8.safetensors"
        && Wan22LowName("wan2.1_fun_inp_1.3B.safetensors") == null;
}
