// Textual Inversion embeddings selector (mirrors the LoRAs section): scans ComfyUI\models\embeddings and prepends selected tokens to Positive or Negative prompt.
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImageForge;

public partial class MainWindow
{
    class EmbeddingRow
    {
        public Border Container;
        public TextBlock TitleText;
        public ComboBox Box;
        public Slider Slider;
        public TextBox ValueBox;
        public Button SideBtn;
        public Button RemoveBtn;
        public bool Negative;
    }

    readonly List<EmbeddingRow> embeddingRows = new();
    List<string> embeddings = new();

    void ApplySavedEmbeddings()
    {
        if (EmbeddingRowsPanel == null) return;
        EmbeddingRowsPanel.Children.Clear();
        embeddingRows.Clear();
        if (settings.SavedEmbeddings != null)
        {
            foreach (var e in settings.SavedEmbeddings)
                CreateEmbeddingRow(e.Name, e.Strength, e.Negative);
        }
        UpdateEmbeddingStatus();
    }

    void ReadEmbeddingSettings()
    {
        settings.SavedEmbeddings = embeddingRows
            .Where(r => r.Box?.SelectedItem is string s && s != "None")
            .Select(r => new EmbeddingItemSetting
            {
                Name = r.Box.SelectedItem as string,
                Strength = r.Slider?.Value ?? 1.0,
                Negative = r.Negative
            })
            .ToList();
    }

    void LoadEmbeddings()
    {
        var dir = Path.Combine(ModelsDir, "embeddings");
        var found = new List<string>();
        try
        {
            if (Directory.Exists(dir))
            {
                found = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                    .Where(f =>
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        return ext is ".safetensors" or ".pt" or ".bin" or ".pth";
                    })
                    .Select(f => Path.GetRelativePath(dir, f))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch { }

        embeddings = found;
        var items = new[] { "None" }.Concat(embeddings).ToList();
        foreach (var r in embeddingRows.Where(r => r.Box != null))
        {
            var current = r.Box.SelectedItem as string ?? "None";
            if (!items.Contains(current) && current != "None") items.Add(current);
            r.Box.ItemsSource = items;
            r.Box.SelectedItem = items.Contains(current) ? current : "None";
        }
        UpdateEmbeddingCompatibility();
        UpdateEmbeddingStatus();
    }

    void UpdateEmbeddingCompatibility()
    {
        if (EmbeddingSection == null || EmbeddingNote == null) return;
        bool supports = Sdxl;
        EmbeddingSection.IsEnabled = supports;
        if (!supports)
        {
            EmbeddingNote.Text = "Embeddings work with SDXL / Illustrious / Pony / NoobAI checkpoints (not MOSS, Flux, or Qwen).";
            EmbeddingNote.Visibility = Visibility.Visible;
        }
        else if (embeddings.Count == 0)
        {
            EmbeddingNote.Text = "No embeddings found yet. Put .pt or .safetensors files in ComfyUI\\models\\embeddings and restart ComfyUI.";
            EmbeddingNote.Visibility = Visibility.Visible;
        }
        else
        {
            EmbeddingNote.Visibility = Visibility.Collapsed;
        }
    }

    void AddEmbeddingRow_Click(object sender, RoutedEventArgs e)
    {
        if (embeddings.Count == 0) LoadEmbeddings();
        CreateEmbeddingRow("None", 1.0, false);
        UpdateEmbeddingStatus();
    }

    EmbeddingRow CreateEmbeddingRow(string embeddingName = "None", double strength = 1.0, bool negative = false)
    {
        var row = new EmbeddingRow { Negative = negative };
        var card = new Border
        {
            Background = Brush("Raised"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("Line")
        };

        var sp = new StackPanel();
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        var removeBtn = new Button
        {
            Content = "✕",
            Style = TryFindResource("Ghost") as Style,
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 11,
            ToolTip = "Remove this embedding",
            Margin = new Thickness(6, 0, 0, 0)
        };
        DockPanel.SetDock(removeBtn, Dock.Right);

        var valBox = new TextBox
        {
            Text = strength.ToString("0.00", CultureInfo.InvariantCulture),
            Width = 42,
            Height = 22,
            FontSize = 11,
            Padding = new Thickness(2, 1, 2, 1),
            TextAlignment = TextAlignment.Right,
            Background = Brush("Field"),
            Foreground = Brush("Ink"),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("Line"),
            ToolTip = "Embedding weight (0.10 to 2.00)",
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(valBox, Dock.Right);

        var sideBtn = new Button
        {
            Content = negative ? "Neg" : "Pos",
            Style = TryFindResource("Ghost") as Style,
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 11,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "Click to toggle Positive / Negative prompt"
        };
        DockPanel.SetDock(sideBtn, Dock.Right);

        var titleBlock = new TextBlock
        {
            Text = $"Embedding {embeddingRows.Count + 1}",
            Style = TryFindResource("Note") as Style,
            Foreground = Brush("Soft"),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };

        topDock.Children.Add(removeBtn);
        topDock.Children.Add(valBox);
        topDock.Children.Add(sideBtn);
        topDock.Children.Add(titleBlock);

        var combo = new ComboBox
        {
            Margin = new Thickness(0, 0, 0, 6)
        };
        var items = new[] { "None" }.Concat(embeddings).ToList();
        if (!string.IsNullOrEmpty(embeddingName) && embeddingName != "None" && !items.Contains(embeddingName))
            items.Add(embeddingName);
        combo.ItemsSource = items;
        combo.SelectedItem = items.Contains(embeddingName) ? embeddingName : "None";

        var slider = new Slider
        {
            Minimum = 0.1,
            Maximum = 2.0,
            Value = Math.Clamp(strength, 0.1, 2.0),
            TickFrequency = 0.05,
            IsMoveToPointEnabled = true,
            Margin = new Thickness(0, 0, 0, 2)
        };

        bool updatingVal = false;
        slider.ValueChanged += (_, _) =>
        {
            if (updatingVal) return;
            updatingVal = true;
            valBox.Text = slider.Value.ToString("0.00", CultureInfo.InvariantCulture);
            updatingVal = false;
            UpdateEmbeddingStatus();
        };

        valBox.TextChanged += (_, _) =>
        {
            if (updatingVal) return;
            if (double.TryParse(valBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            {
                updatingVal = true;
                slider.Value = Math.Clamp(v, slider.Minimum, slider.Maximum);
                updatingVal = false;
                UpdateEmbeddingStatus();
            }
        };

        sideBtn.Click += (_, _) =>
        {
            row.Negative = !row.Negative;
            sideBtn.Content = row.Negative ? "Neg" : "Pos";
            UpdateEmbeddingStatus();
            if (ready) SaveSettings();
        };

        combo.SelectionChanged += (_, _) =>
        {
            UpdateEmbeddingStatus();
            if (ready) SaveSettings();
        };

        removeBtn.Click += (_, _) =>
        {
            EmbeddingRowsPanel.Children.Remove(row.Container);
            embeddingRows.Remove(row);
            UpdateEmbeddingStatus();
            if (ready) SaveSettings();
        };

        sp.Children.Add(topDock);
        sp.Children.Add(combo);
        sp.Children.Add(slider);
        card.Child = sp;

        row.Container = card;
        row.TitleText = titleBlock;
        row.Box = combo;
        row.Slider = slider;
        row.ValueBox = valBox;
        row.SideBtn = sideBtn;
        row.RemoveBtn = removeBtn;

        embeddingRows.Add(row);
        EmbeddingRowsPanel.Children.Add(card);
        UpdateEmbeddingStatus();
        return row;
    }

    void UpdateEmbeddingStatus()
    {
        for (int i = 0; i < embeddingRows.Count; i++)
            if (embeddingRows[i].TitleText != null)
                embeddingRows[i].TitleText.Text = $"Embedding {i + 1}";

        if (EmbeddingRowText == null || EmbeddingDot == null) return;
        int active = embeddingRows.Count(r => r.Box?.SelectedItem is string s && s != "None");
        EmbeddingRowText.Text = active > 0 ? $"{active} on" : "None";
        EmbeddingDot.Fill = active > 0 ? Brush("Ok") : Brush("Muted");
    }

    void ApplySelectedEmbeddings(ref string prompt, ref string negative)
    {
        if (!Sdxl) return;
        var posTags = new List<string>();
        var negTags = new List<string>();

        foreach (var r in embeddingRows)
        {
            if (r.Box?.SelectedItem is not string name || name == "None") continue;
            var stem = Path.GetFileNameWithoutExtension(name);
            var rawToken = $"embedding:{stem}";
            var weight = r.Slider?.Value ?? 1.0;
            var tag = Math.Abs(weight - 1.0) < 0.01
                ? rawToken
                : $"({rawToken}:{weight.ToString("0.00", CultureInfo.InvariantCulture)})";

            if (r.Negative)
            {
                if (!negative.Contains(rawToken, StringComparison.OrdinalIgnoreCase))
                    negTags.Add(tag);
            }
            else
            {
                if (!prompt.Contains(rawToken, StringComparison.OrdinalIgnoreCase))
                    posTags.Add(tag);
            }
        }

        if (posTags.Count > 0)
            prompt = string.IsNullOrWhiteSpace(prompt) ? string.Join(", ", posTags) : string.Join(", ", posTags) + ", " + prompt;
        if (negTags.Count > 0)
            negative = string.IsNullOrWhiteSpace(negative) ? string.Join(", ", negTags) : string.Join(", ", negTags) + ", " + negative;
    }
}
