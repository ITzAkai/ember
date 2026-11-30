// LoRA sets: the LoRAs on screen saved under a name, to load again in one click. A set belongs to a kind of model (Anima, Krea 2,
// SDXL…), the same grouping the LoRA list itself uses, so it shows for every model of that kind and for no other.
using System.Windows;
using System.Windows.Controls;

namespace ImageForge;

public class LoraSet
{
    public string Name { get; set; }
    public string Family { get; set; }          // ModelFamily: "anima", "krea2", "sdxl"…
    public List<LoraItemSetting> Loras { get; set; } = new();
}

public partial class MainWindow
{
    string ModelFamilyLabel => FamilyLabel(ModelFamily) ?? (ModelFamily == "flux" ? "FLUX" : ModelFamily);

    void LoraSets_Click(object sender, RoutedEventArgs e)
    {
        var family = ModelFamily;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        MenuItem Item(string header, Action act, bool enabled = true)
        {
            var item = new MenuItem { Header = header, Tag = "", IsEnabled = enabled };
            item.Click += (_, _) => { menu.IsOpen = false; act(); };      // closed here too: an item picked by a screen reader leaves it open
            return item;
        }
        var sets = settings.LoraSets.Where(s => s.Family == family).OrderBy(s => s.Name).ToList();
        if (sets.Count == 0) menu.Items.Add(Item($"No {ModelFamilyLabel} sets yet", () => { }, false));
        foreach (var set in sets)
            menu.Items.Add(Item($"{set.Name}   ({set.Loras.Count} LoRA{(set.Loras.Count == 1 ? "" : "s")})", () => LoadLoraSet(set)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Save these LoRAs as a set…", SaveLoraSet, CurrentLoras().Count > 0));
        if (sets.Count > 0)
        {
            var remove = new MenuItem { Header = "Delete a set", Tag = "" };
            foreach (var set in sets) remove.Items.Add(Item(set.Name, () => DeleteLoraSet(set)));
            menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }

    void SaveLoraSet()
    {
        var current = CurrentLoras();
        if (current.Count == 0) return;
        if (Ask($"Name this {ModelFamilyLabel} LoRA set", "") is not string typed || typed.Trim() == "") return;
        var name = typed.Trim();
        settings.LoraSets.RemoveAll(s => s.Family == ModelFamily && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));   // same name: replaced
        settings.LoraSets.Add(new LoraSet { Name = name, Family = ModelFamily, Loras = current });
        settings.Save();
        Note($"Saved the LoRA set \"{name}\" ({current.Count} LoRA{(current.Count == 1 ? "" : "s")}). It's under Sets for every {ModelFamilyLabel} model.");
    }

    void LoadLoraSet(LoraSet set)
    {
        var have = LorasForModel.ToHashSet();
        var missing = set.Loras.Where(l => !have.Contains(l.Name)).Select(l => l.Name).ToList();
        LoraRowsPanel.Children.Clear();
        loraRows.Clear();
        foreach (var l in set.Loras.Where(l => have.Contains(l.Name))) CreateLoraRow(l.Name, l.Strength);
        UpdateLoraTitles();
        UpdateLoraChip();
        ShowLoraFitNote();
        SaveSettings();
        Note($"Loaded the LoRA set \"{set.Name}\"." + (missing.Count == 0 ? "" : $" Not installed any more, so left out: {string.Join(", ", missing)}."), missing.Count > 0);
    }

    void DeleteLoraSet(LoraSet set)
    {
        if (MessageBox.Show(this, $"Delete the LoRA set \"{set.Name}\"? The LoRAs themselves stay installed.", "Ember", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        settings.LoraSets.Remove(set);
        settings.Save();
        Note($"Deleted the LoRA set \"{set.Name}\".");
    }
}
