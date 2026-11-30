// Picture then video: a video tab can carry a picture tab of its own (ModelProfile.PictureFirst, from a picture-then-video bundle).
// Generate there makes one picture with that tab's model, LoRAs and settings and the prompt on screen, comes back to the video tab as
// it was left (live edits too), and when the picture lands, starts the video on it. A start picture picked by hand is used as it is;
// one the chain set is made new on each Generate. If the screen has moved on by the time the picture lands, it waits there as the
// start picture instead of starting a video on something else.
using System.IO;

namespace ImageForge;

public partial class MainWindow
{
    bool chaining;              // a chain is making its picture: its own Generate calls go straight through
    bool startFromChain;        // the start picture is the chain's, not one picked by hand

    async Task PictureThenVideo(ModelProfile pictureFirst)
    {
        chaining = true;
        try
        {
            var videoTab = ActiveTab;
            var live = new ModelProfile { Name = videoTab.Name };
            CaptureTab(live);                                   // the video tab as it is now, unsaved edits included
            string prompt = PromptBox.Text, videoNegative = NegativeBox.Text;
            var picture = Clone(pictureFirst);
            picture.Name = videoTab.Name;                       // still this tab, as far as the tab bar goes
            picture.Prompt = prompt;                            // the prompt on screen makes the picture too (the picture tab's negative stays its own)
            if (!imageModels.Contains(picture.Model)) { Note($"The picture model {picture.Model} isn't installed: get it on the Bundles page.", true); return; }

            OpenTab(picture);
            Job job = null;
            var landed = new TaskCompletionSource<Shot>();
            await Generate(one: true, onJob: j => { job = j; j.Arrived = s => landed.TrySetResult(s); });

            OpenTab(videoTab);                                  // back to the video tab, then its live edits over it
            ApplyTab(live);
            PromptBox.Text = prompt;
            NegativeBox.Text = videoNegative;
            if (job == null) { Note("The picture couldn't be started, so no video.", true); return; }
            Note("Making the picture first; the video starts on it when it's done.");

            // the picture, or the job ending without one (an error, or cancelled)
            while (!landed.Task.IsCompleted)
            {
                await Task.WhenAny(landed.Task, Task.Delay(1500));
                if (!landed.Task.IsCompleted && !jobs.Contains(job)) { await Task.Delay(2000); landed.TrySetResult(null); }
            }
            var shot = await landed.Task;
            if (shot?.FilePath == null || shot.IsVideo || !File.Exists(shot.FilePath)) { Note("The picture wasn't made, so no video.", true); return; }

            SetStart(LoadImage(shot.FilePath, 0), Path.GetFileName(shot.FilePath));
            startFromChain = true;
            if (!VideoOn || ModelBox.SelectedItem as string != live.Model)
            {
                Note("The picture is ready and set as the start picture: open the video tab and press Generate to move it.");
                return;
            }
            await Generate();
        }
        finally { chaining = false; }
    }
}
