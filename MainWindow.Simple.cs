// Simple and Advanced: the panel shows what most pictures need (prompt, style, size, quality, model, LoRAs) until the Advanced switch
// is on; then Steps and CFG, More settings, Extras and the ComfyUI editor show too. Hiding changes nothing about the picture: what's
// set in a hidden part (a tab's steps, a booster, a reference) still applies, exactly as before.
// Each part hidden here has a wrapper of its own or no other code that shows or hides it, so the two never fight.
using System.Windows;

namespace ImageForge;

public partial class MainWindow
{
    bool AdvancedOn => AdvancedModeSwitch?.IsChecked == true;

    void AdvancedMode_Changed(object sender, RoutedEventArgs e) => ShowAdvanced();

    void ShowAdvanced()
    {
        if (AdvancedExtras == null || AdvancedPose == null || StepsCfgGrid == null || AdvancedToggle == null || ExpertRailBtn == null) return;      // still loading
        var v = AdvancedOn ? Visibility.Visible : Visibility.Collapsed;
        AdvancedExtras.Visibility = AdvancedPose.Visibility = StepsCfgGrid.Visibility = AdvancedToggle.Visibility = ExpertRailBtn.Visibility = v;
        if (!AdvancedOn) AdvancedToggle.IsChecked = false;          // an open More settings drawer closes with it
        if (settings != null) settings.AdvancedMode = AdvancedOn;
    }
}
