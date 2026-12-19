using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Chat.Client.Wpf;

/// <summary>
/// M7-01 (scrollbar regression fix): orientation-specific thin
/// ScrollBar styles for the full emoji picker.
///
/// The previous single style set <c>Width=4</c> on EVERY ScrollBar
/// and hard-coded a vertical Track (<c>IsDirectionReversed='True'</c>,
/// no Orientation trigger). That broke the horizontal tab-strip
/// scrollbar twice: it was squeezed to a 4 DIP WIDE sliver instead of
/// a 4 DIP TALL bar, and its Track stayed vertical so the thumb could
/// not render or drag horizontally.
///
/// These styles are applied EXPLICITLY to the realized ScrollBar
/// instances (see <see cref="Apply"/>) because an implicit keyed style
/// cannot distinguish the horizontal scrollbar of the tab strip from
/// the vertical scrollbar of the emoji grid.
/// </summary>
public static class EmojiPickerScrollBarStyles
{
    /// <summary>Creates the VERTICAL thin style: 4 DIP wide, vertical
    /// Track, for the emoji grid's scrollbar.</summary>
    public static Style CreateVertical() => Parse(VerticalXaml);

    /// <summary>Creates the HORIZONTAL thin style: 4 DIP tall,
    /// horizontal Track, for the category tab strip's scrollbar.</summary>
    public static Style CreateHorizontal() => Parse(HorizontalXaml);

    /// <summary>Walks the visual tree below <paramref name="root"/>
    /// and assigns the matching orientation style to every ScrollBar.
    /// Called from the host controls' Loaded event (templates — and
    /// therefore the ScrollViewers' internal ScrollBars — are
    /// realized by then).</summary>
    public static void Apply(DependencyObject root, Style vertical, Style horizontal)
    {
        Walk(root, vertical, horizontal);
    }

    private static void Walk(DependencyObject node, Style vertical, Style horizontal)
    {
        if (node is ScrollBar bar)
        {
            bar.Style = bar.Orientation == Orientation.Horizontal
                ? horizontal
                : vertical;
        }

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
            Walk(VisualTreeHelper.GetChild(node, i), vertical, horizontal);
    }

    private static Style Parse(string xaml) =>
        (Style)System.Windows.Markup.XamlReader.Parse(xaml);

    // Shared thumb: rounded, subtle gray, darker on hover/drag.
    private const string ThumbXaml =
        "<Track.Thumb>"
        + "<Thumb>"
        + " <Thumb.Template>"
        + "  <ControlTemplate TargetType='{x:Type Thumb}'>"
        + "   <Border x:Name='ThumbBorder' CornerRadius='2' Background='#C4C9D0'/>"
        + "   <ControlTemplate.Triggers>"
        + "    <Trigger Property='IsMouseOver' Value='True'>"
        + "     <Setter TargetName='ThumbBorder' Property='Background' Value='#9AA2AC'/>"
        + "    </Trigger>"
        + "    <Trigger Property='IsDragging' Value='True'>"
        + "     <Setter TargetName='ThumbBorder' Property='Background' Value='#8A929C'/>"
        + "    </Trigger>"
        + "   </ControlTemplate.Triggers>"
        + "  </ControlTemplate>"
        + " </Thumb.Template>"
        + "</Thumb>"
        + "</Track.Thumb>";

    private const string VerticalXaml =
        "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
        + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'"
        + " TargetType='{x:Type ScrollBar}'>"
        + " <Setter Property='Background' Value='Transparent'/>"
        + " <Setter Property='Width' Value='4'/>"
        + " <Setter Property='MinWidth' Value='4'/>"
        + " <Setter Property='Template'>"
        + "  <Setter.Value>"
        + "   <ControlTemplate TargetType='{x:Type ScrollBar}'>"
        + "    <Grid Background='Transparent'>"
        + "     <Track x:Name='PART_Track' IsDirectionReversed='True' Orientation='Vertical'>"
        + "      <Track.DecreaseRepeatButton>"
        + "       <RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False'/>"
        + "      </Track.DecreaseRepeatButton>"
        + "      <Track.IncreaseRepeatButton>"
        + "       <RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False'/>"
        + "      </Track.IncreaseRepeatButton>"
        + ThumbXaml
        + "     </Track>"
        + "    </Grid>"
        + "   </ControlTemplate>"
        + "  </Setter.Value>"
        + " </Setter>"
        + "</Style>";

    private const string HorizontalXaml =
        "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
        + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'"
        + " TargetType='{x:Type ScrollBar}'>"
        + " <Setter Property='Background' Value='Transparent'/>"
        + " <Setter Property='Height' Value='4'/>"
        + " <Setter Property='MinHeight' Value='4'/>"
        + " <Setter Property='Template'>"
        + "  <Setter.Value>"
        + "   <ControlTemplate TargetType='{x:Type ScrollBar}'>"
        + "    <Grid Background='Transparent'>"
        + "     <Track x:Name='PART_Track' IsDirectionReversed='False' Orientation='Horizontal'>"
        + "      <Track.DecreaseRepeatButton>"
        + "       <RepeatButton Command='ScrollBar.PageLeftCommand' Opacity='0' Focusable='False'/>"
        + "      </Track.DecreaseRepeatButton>"
        + "      <Track.IncreaseRepeatButton>"
        + "       <RepeatButton Command='ScrollBar.PageRightCommand' Opacity='0' Focusable='False'/>"
        + "      </Track.IncreaseRepeatButton>"
        + ThumbXaml
        + "     </Track>"
        + "    </Grid>"
        + "   </ControlTemplate>"
        + "  </Setter.Value>"
        + " </Setter>"
        + "</Style>";
}
