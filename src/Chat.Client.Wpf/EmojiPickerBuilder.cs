// M7-04: the SHARED full-catalog emoji picker builder. Extracted
// from the M7-01 reaction picker (ConversationView.ShowFullPicker)
// so the reaction picker and the composer picker share ONE
// implementation: same Twemoji resources, same catalog, same
// category labels, same search, same tab layout, same thin
// scrollbars, same tile/image sizing, same visual styling.
//
// The selection callback is SEPARATED from the picker UI: the host
// supplies Action<EmojiCatalog.EmojiEntry>. The reaction context
// applies set/remove semantics; the composer context inserts the
// Unicode sequence into the draft. The picker itself never sends a
// reaction request.
//
// Crash-safety notes carried over from M7-01 (do not regress):
// - The item template is built in CODE (FrameworkElementFactory)
//   with the converter instance bound directly — a XamlReader-
//   parsed template cannot resolve {StaticResource} from the view's
//   resource dictionary and crashed template realization with
//   XamlParseException.
// - A fresh List + direct ItemsSource (no CollectionView grouping).
// - Orientation-specific thin scrollbar styles assigned on Loaded.
// - Virtualization + recycling keep scrolling instant without
//   materializing the whole catalog.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>The reusable full-catalog emoji picker: search box +
/// horizontal category tabs + 9-column emoji grid. Built into a
/// Border card the host places inside its own Popup.</summary>
public static class EmojiPickerBuilder
{
    /// <summary>Vietnamese tab labels for the catalog groups
    /// (M7-01 approved wording, shared by both picker contexts).</summary>
    public static readonly IReadOnlyDictionary<string, string> CategoryTabLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Smileys & Emotion"] = "Biểu cảm",
            ["People & Body"] = "Người & cử chỉ",
            ["Animals & Nature"] = "Thiên nhiên",
            ["Food & Drink"] = "Ăn uống",
            ["Travel & Places"] = "Du lịch",
            ["Activities"] = "Hoạt động",
            ["Objects"] = "Đồ vật",
            ["Symbols"] = "Ký hiệu",
            ["Flags"] = "Cờ",
        };

    /// <summary>Builds the full picker card and attaches it to
    /// <paramref name="popup"/>'s child card. Clicking an emoji
    /// invokes <paramref name="onEmojiSelected"/> and — per the
    /// composer contract — leaves the popup OPEN (the host decides
    /// otherwise; the reaction context closes it inside its own
    /// callback by setting popup.IsOpen = false).</summary>
    /// <param name="popup">The host popup (used to close on Escape
    /// and to keep a reference for the selection handler).</param>
    /// <param name="card">The popup's Border child; its content is
    /// replaced by the picker panel.</param>
    /// <param name="onEmojiSelected">Invoked with the chosen entry.
    /// MUST NOT throw; async hosts capture the popup themselves.</param>
    /// <param name="keepOpenOnSelect">true (composer): the popup
    /// stays open for consecutive selections. false (reaction): the
    /// host's callback closes it.</param>
    public static void Build(
        Popup popup,
        Border card,
        Action<EmojiCatalog.EmojiEntry> onEmojiSelected,
        bool keepOpenOnSelect)
    {
        // Keep the popup within the window: cap the picker height and
        // let the popup re-position itself at the same anchor.
        const double pickerWidth = 320;
        const double pickerHeight = 300;

        // M7-01 (clipping fix): tile vs. image are SEPARATE constants.
        const double emojiTileSize = 32.0;

        // 9 complete columns (floor((308 - 4) / 32) = 9).
        const int emojiColumnCount = 9;
        const double sharedGridWidth = emojiColumnCount * emojiTileSize;

        var searchBox = new TextBox
        {
            Margin = new Thickness(6, 6, 6, 4),
            Padding = new Thickness(4, 3, 4, 3),
            FontSize = 12,
        };

        searchBox.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            "Tìm emoji");

        // ---- Tab strip: scrollable row + its own horizontal
        // scrollbar (the overflow control) ---------------------------
        var tabsHost = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Width = sharedGridWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var tabsPanel = new StackPanel { Orientation = Orientation.Horizontal };

        tabsHost.Content = tabsPanel;

        // M7-01 (thin scrollbars): orientation-SPECIFIC styles applied
        // explicitly to the realized ScrollBar instances on Loaded.
        var pickerPanel = new StackPanel();
        var thinVertical = EmojiPickerScrollBarStyles.CreateVertical();
        var thinHorizontal = EmojiPickerScrollBarStyles.CreateHorizontal();

        void ApplyThinScrollBars(object sender, RoutedEventArgs args)
        {
            EmojiPickerScrollBarStyles.Apply(
                pickerPanel, thinVertical, thinHorizontal);
        }

        // ---- Emoji grid: ONLY the active category ------------------
        var categoryList = new ListBox
        {
            Margin = new Thickness(6, 0, 6, 6),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Width = pickerWidth - 12,
            Height = pickerHeight - 68,
        };

        VirtualizingPanel.SetIsVirtualizing(categoryList, true);
        VirtualizingPanel.SetVirtualizationMode(
            categoryList, VirtualizationMode.Recycling);
        categoryList.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty,
            ScrollBarVisibility.Disabled);

        categoryList.ItemTemplate = CreateEmojiItemTemplate();
        categoryList.ItemsPanel = ItemsPanelTemplateForGrid(emojiTileSize);

        // ---- State --------------------------------------------------
        string? activeCategory = CategoryTabLabels.Keys.First();
        string? categoryBeforeSearch = null;
        string filterText = string.Empty;

        var tabButtons = new Dictionary<string, Border>(
            StringComparer.Ordinal);

        void ApplyItemsSource()
        {
            IEnumerable<EmojiCatalog.EmojiEntry> entries;

            if (filterText.Length > 0)
            {
                // Search spans ALL categories, not just the active tab.
                entries = EmojiCatalog.Entries.Where(entry =>
                    entry.Name.Contains(filterText, StringComparison.OrdinalIgnoreCase)
                    || entry.Keywords.Contains(filterText, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                entries = EmojiCatalog.Entries.Where(
                    entry => string.Equals(
                        entry.Group, activeCategory, StringComparison.Ordinal));
            }

            // A fresh List + direct ItemsSource (no grouping view) —
            // the M7-01 crash pattern (CollectionView NRE /
            // StaticResource XamlParseException) cannot recur.
            categoryList.ItemsSource = entries.ToList();
            categoryList.ScrollIntoView(categoryList.Items.Count > 0
                ? categoryList.Items[0]
                : categoryList);
            categoryList.SelectedIndex = -1;

            // Switching tabs always restarts the grid at the top.
            if (categoryList.Items.Count > 0)
                categoryList.ScrollIntoView(categoryList.Items[0]);
            categoryList.UpdateLayout();
            if (categoryList.Items.Count > 0)
                categoryList.ScrollIntoView(categoryList.Items[0]);
        }

        void HighlightTab(string category)
        {
            foreach (KeyValuePair<string, Border> pair in tabButtons)
            {
                bool isActive = string.Equals(pair.Key, category, StringComparison.Ordinal);

                pair.Value.Background = isActive
                    ? new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F))
                    : Brushes.Transparent;
            }

            if (tabButtons.TryGetValue(category, out Border? button))
                button.BringIntoView();
        }

        // Build one tab per catalog group (EmojiCatalog.Groups order).
        foreach (string group in EmojiCatalog.Groups)
        {
            string label = CategoryTabLabels.TryGetValue(group, out string? vietnamese)
                ? vietnamese
                : group;

            var tab = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 2, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Top,
                Background = Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x5F, 0x6B, 0x7A)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                },
            };

            tab.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
                label);

            string captured = group;

            tab.MouseLeftButtonUp += (_, _) =>
            {
                filterText = string.Empty;
                searchBox.Text = string.Empty;
                activeCategory = captured;
                HighlightTab(captured);
                ApplyItemsSource();
            };

            tabButtons[group] = tab;
            tabsPanel.Children.Add(tab);
        }

        categoryList.MouseLeftButtonUp += (_, _) =>
        {
            if (categoryList.SelectedItem is not EmojiCatalog.EmojiEntry selected)
                return;

            // M7-04: the callback owns the outcome (reaction vs.
            // composer insertion). The picker NEVER sends a reaction
            // request itself. Consecutive selections stay open in
            // composer context.
            if (!keepOpenOnSelect)
                popup.IsOpen = false;

            onEmojiSelected(selected);
        };

        searchBox.TextChanged += (_, _) =>
        {
            string query = searchBox.Text.Trim();

            if (query.Length > 0)
            {
                if (filterText.Length == 0)
                    categoryBeforeSearch = activeCategory;

                filterText = query;
            }
            else
            {
                filterText = string.Empty;
                activeCategory = categoryBeforeSearch ?? activeCategory;
                categoryBeforeSearch = null;
                HighlightTab(activeCategory);
            }

            ApplyItemsSource();
        };

        pickerPanel.Children.Add(searchBox);
        pickerPanel.Children.Add(tabsHost);
        pickerPanel.Children.Add(categoryList);

        // Assign the thin styles once the internal ScrollBars exist
        // (first layout), and again whenever the popup re-opens —
        // template realization timing differs between the two.
        pickerPanel.Loaded += ApplyThinScrollBars;

        card.Child = pickerPanel;

        // Default tab: "Biểu cảm" (first catalog group), grid at top.
        HighlightTab(activeCategory);
        ApplyItemsSource();

        // Focus the search box so typing filters immediately; Escape
        // still reaches the card's KeyDown (bubbling from the box).
        searchBox.Focus();
    }

    /// <summary>The emoji item template — a 24 DIP color PNG per
    /// item, resolved through the shared converter (same source as
    /// the badge chips and the reaction picker). Built in CODE: a
    /// XamlReader-parsed template cannot resolve {StaticResource}
    /// keys and crashed template realization (M7-01 P0).</summary>
    private static DataTemplate CreateEmojiItemTemplate()
    {
        var imageFactory = new FrameworkElementFactory(
            typeof(Image));
        imageFactory.SetValue(Image.WidthProperty, 24.0);
        imageFactory.SetValue(Image.HeightProperty, 24.0);
        imageFactory.SetValue(Image.StretchProperty, Stretch.Uniform);
        imageFactory.SetValue(
            FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        imageFactory.SetValue(
            FrameworkElement.VerticalAlignmentProperty,
            VerticalAlignment.Center);
        imageFactory.SetBinding(
            Image.SourceProperty,
            new System.Windows.Data.Binding
            {
                Path = new System.Windows.PropertyPath("ReactionId"),
                Converter = new ReactionEmojiSourceConverter(),
                ConverterParameter = null,
            });

        return new DataTemplate { VisualTree = imageFactory };
    }

    /// <summary>The emoji items panel — a uniformly sized wrap grid
    /// (9 columns × 32 DIP tiles), parsed from a minimal XAML string
    /// (same as the M7-01 picker).</summary>
    private static ItemsPanelTemplate ItemsPanelTemplateForGrid(
        double tileSize)
    {
        string xaml =
            "<ItemsPanelTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>"
            + $"<WrapPanel ItemWidth='{tileSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}'"
            + $" ItemHeight='{tileSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}'/>"
            + "</ItemsPanelTemplate>";

        return (ItemsPanelTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }
}
