// Simple and Advanced: the panel shows what most pictures need (prompt, style, size, quality, model, LoRAs) until the Advanced switch
// is on; then Steps and CFG, More settings, Extras and the ComfyUI editor show too. Hiding changes nothing about the picture: what's
// set in a hidden part (a tab's steps, a booster, a reference) still applies, exactly as before.
// Each part hidden here has a wrapper of its own or no other code that shows or hides it, so the two never fight.
using System.Windows;
using System.Windows.Controls;

namespace ImageForge;

public partial class MainWindow
{
    bool AdvancedOn => AdvancedModeSwitch?.IsChecked == true;

    // which side the settings panel and the menu rail are on (Settings > Layout); the rail's ember bar faces the picture either way
    void ApplyPanelSide()
    {
        bool right = settings.PanelOnRight;
        Grid.SetColumn(PanelHost, right ? 2 : 0);
        Grid.SetColumn(RailHost, right ? 0 : 2);
        LeftColumn.Width = new GridLength(right ? 72 : 360);
        RightColumn.Width = new GridLength(right ? 360 : 72);
        PanelHost.BorderThickness = right ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        RailHost.BorderThickness = right ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
        Application.Current.Resources["RailBarSide"] = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (PanelRightSwitch != null) PanelRightSwitch.IsChecked = right;
        PlaceLocalAi();
    }

    // the swap button at the top of the panel: the same as Settings > Layout, one click
    void SwapSides_Click(object sender, RoutedEventArgs e)
    {
        settings.PanelOnRight = !settings.PanelOnRight;
        settings.Save();
        ApplyPanelSide();
    }

    void PanelSide_Click(object sender, RoutedEventArgs e)
    {
        settings.PanelOnRight = PanelRightSwitch.IsChecked == true;
        settings.Save();
        ApplyPanelSide();
    }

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
