// Visual LoRA picker modal: shows preview pictures, Style/Tool/Pose/Char/Concept filter chips, search, trigger words, and descriptions.
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageForge;

public partial class MainWindow
{
    static readonly Dictionary<string, BitmapSource> pickerPictures = new();

    void OpenLoraPicker(LoraRow row)
    {
        var available = LorasForModel.ToList();
        var win = new Window
        {
            Title = "Pick a LoRA",
            Owner = this,
            Width = 1020,
            Height = 720,
            MinWidth = 680,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush("Bg"),
            Foreground = Brush("Ink")
        };

        string selectedCat = "All";
        string query = "";

        var root = new DockPanel { Margin = new Thickness(18) };

        // Header + Search + Filters
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };

        var closeBtn = new Button
        {
            Content = "Close",
            Style = TryFindResource("Ghost") as Style,
            Padding = new Thickness(12, 4, 12, 4),
            FontSize = 12
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        closeBtn.Click += (_, _) => win.Close();

        var noneBtn = new Button
        {
            Content = "Clear (None)",
            Style = TryFindResource("Ghost") as Style,
            Padding = new Thickness(12, 4, 12, 4),
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0)
        };
        DockPanel.SetDock(noneBtn, Dock.Right);
        noneBtn.Click += (_, _) =>
        {
            if (row.Box != null) PickLora(row.Box, "None");
            win.Close();
        };

        var titleBlock = new TextBlock
        {
            Text = $"Pick a LoRA · {ModelLineage ?? ModelFamily}",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var countText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush("Muted"),
            Margin = new Thickness(10, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal };
        titleLeft.Children.Add(titleBlock);
        titleLeft.Children.Add(countText);

        titleRow.Children.Add(closeBtn);
        titleRow.Children.Add(noneBtn);
        titleRow.Children.Add(titleLeft);

        var searchBox = new TextBox
        {
            Style = TryFindResource("Input") as Style,
            Height = 34,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Tag = "Search LoRAs by name, trigger word, or what it does…"
        };

        var chipRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        header.Children.Add(titleRow);
        header.Children.Add(searchBox);
        header.Children.Add(chipRow);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Grid inside ScrollViewer
        var wrap = new WrapPanel();
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = wrap
        };
        root.Children.Add(scroll);
        win.Content = root;

        var cats = new[] { "All", "Style", "Tool", "Pose", "Char", "Concept" };
        var catOf = available.ToDictionary(l => l, LoraCategory);

        void RenderChips()
        {
            chipRow.Children.Clear();
            foreach (var c in cats)
            {
                int n = c == "All" ? available.Count : available.Count(l => catOf.GetValueOrDefault(l) == c);
                if (c != "All" && n == 0) continue;
                var tb = new ToggleButton
                {
                    Style = TryFindResource("Chip") as Style,
                    Content = $"{c}  {n}",
                    IsChecked = selectedCat == c,
                    Margin = new Thickness(0, 0, 6, 4)
                };
                tb.Click += (_, _) =>
                {
                    selectedCat = c;
                    RenderChips();
                    RenderGrid();
                };
                chipRow.Children.Add(tb);
            }
        }

        async void LoadCardImage(Image img, string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            // Upgrade width=160 thumbnails to width=320 for crisp cards
            var hiUrl = url.Replace("/width=160/", "/width=320/");
            try
            {
                if (!pickerPictures.TryGetValue(hiUrl, out var bmp))
                {
                    var bytes = await web.GetByteArrayAsync(hiUrl);
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.StreamSource = new MemoryStream(bytes);
                    bi.DecodePixelWidth = 260;
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    bi.Freeze();
                    pickerPictures[hiUrl] = bmp = bi;
                }
                img.Source = bmp;
            }
            catch { }
        }

        Border MakeCard(string lora)
        {
            var info = loraInfo.GetValueOrDefault(lora);
            var cat = catOf.GetValueOrDefault(lora) ?? "Concept";
            var fit = LoraFit(lora);
            var displayName = !string.IsNullOrWhiteSpace(info?.Name) ? info.Name : Path.GetFileNameWithoutExtension(lora);
            var desc = (info?.Description ?? "").Trim();
            var trig = info?.Trigger is { Length: > 0 } t ? string.Join(", ", t) : "";
            var picUrl = info?.Picture ?? info?.SafePicture;
            bool isSelected = row.Box?.SelectedItem as string == lora;

            var card = new Border
            {
                Width = 228,
                Background = Brush(isSelected ? "Raised2" : "Raised"),
                BorderBrush = Brush(isSelected ? "Accent" : "Line"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 10, 10),
                Cursor = Cursors.Hand,
                ClipToBounds = true
            };

            var sp = new StackPanel();

            // Thumbnail box
            var img = new Image
            {
                Width = 228,
                Height = 160,
                Stretch = Stretch.UniformToFill
            };
            var imgHost = new Grid
            {
                Width = 228,
                Height = 160,
                Background = Brush("Field")
            };
            imgHost.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(picUrl) ? "No preview" : "Loading…",
                FontSize = 11,
                Foreground = Brush("Faint"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            imgHost.Children.Add(img);

            // Overlay category badge
            var catPill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(205, 16, 18, 26)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(7),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = fit != null ? $"⚠ {cat}" : cat,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brush(cat == "Style" ? "Accent" : cat == "Tool" ? "Ok" : "Ink")
                }
            };
            imgHost.Children.Add(catPill);

            if (!string.IsNullOrEmpty(picUrl)) LoadCardImage(img, picUrl);
            sp.Children.Add(imgHost);

            var body = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };

            var nameBlock = new TextBlock
            {
                Text = displayName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"{displayName}\n{lora}"
            };
            body.Children.Add(nameBlock);

            var metaLine = string.Join(" · ", new[]
            {
                info?.BaseModel,
                info?.Strength is { Length: > 0 } st ? $"str {StrengthText(st)}" : null
            }.Where(x => !string.IsNullOrEmpty(x)));
            if (!string.IsNullOrEmpty(metaLine))
            {
                body.Children.Add(new TextBlock
                {
                    Text = metaLine,
                    FontSize = 10.5,
                    Foreground = Brush("Faint"),
                    Margin = new Thickness(0, 2, 0, 3),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }

            if (!string.IsNullOrEmpty(desc))
            {
                body.Children.Add(new TextBlock
                {
                    Text = desc.Length > 95 ? desc[..92].TrimEnd() + "…" : desc,
                    FontSize = 11,
                    Foreground = Brush("Muted"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 32,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = new TextBlock { Text = desc, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 }
                });
            }

            if (!string.IsNullOrEmpty(trig))
            {
                body.Children.Add(new TextBlock
                {
                    Text = trig,
                    FontSize = 10.5,
                    Foreground = Brush("Accent"),
                    Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = $"Trigger: {trig}"
                });
            }

            sp.Children.Add(body);
            card.Child = sp;

            card.MouseEnter += (_, _) => { if (!isSelected) card.BorderBrush = Brush("Accent"); };
            card.MouseLeave += (_, _) => { if (!isSelected) card.BorderBrush = Brush("Line"); };
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (row.Box != null) PickLora(row.Box, lora);
                win.Close();
            };

            return card;
        }

        void RenderGrid()
        {
            var q = query.Trim();
            var filtered = available.Where(l =>
            {
                if (selectedCat != "All" && catOf.GetValueOrDefault(l) != selectedCat) return false;
                if (q.Length > 0)
                {
                    var extra = LoraSearchText(l);
                    if (!l.Contains(q, StringComparison.OrdinalIgnoreCase) && extra?.Contains(q, StringComparison.OrdinalIgnoreCase) != true)
                        return false;
                }
                return true;
            }).ToList();

            countText.Text = $"{filtered.Count} of {available.Count}";
            wrap.Children.Clear();
            foreach (var l in filtered)
                wrap.Children.Add(MakeCard(l));
            scroll.ScrollToTop();
        }

        searchBox.TextChanged += (_, _) => { query = searchBox.Text; RenderGrid(); };
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };

        RenderChips();
        RenderGrid();
        win.Loaded += (_, _) => searchBox.Focus();
        win.ShowDialog();
    }
}
