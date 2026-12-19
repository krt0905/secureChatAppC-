// M7-01 (scrollbar regression fix): headless layout diagnostic for
// the orientation-specific thin ScrollBar styles used by the full
// emoji picker. Instantiates the REAL styles (same XAML strings the
// picker uses), performs real WPF layout on ScrollViewer hosts, and
// asserts:
//   1. Vertical scrollbar ActualWidth == 4 DIP.
//   2. Horizontal scrollbar ActualHeight == 4 DIP.
//   3. Horizontal scrollbar has a nonzero usable track width.
//   4. Track orientation matches the scrollbar orientation.
//   5. The horizontal scrollbar becomes visible when content
//      overflows (tab strip wider than the viewport).
//   6. The horizontal scrollbar can reach the final category
//      (max scroll offset > 0 and horizontalOffset can reach it).
//
// This is a manual diagnostic (not a unit test): it requires a
// Windows session able to create WPF visuals, but no GUI interaction.
// Run: dotnet run --project Tests/ManualDiagnostics/PickerScrollBarLayoutCheck
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
            typeof(Application).TypeHandle);

        int failures = 0;

        void Check(bool condition, string label)
        {
            if (condition)
            {
                Console.WriteLine("PASS: " + label);
            }
            else
            {
                failures++;
                Console.WriteLine("FAIL: " + label);
            }
        }

        try
        {
            // The real styles, parsed from the same XAML the picker uses.
            var vertical = Chat.Client.Wpf.EmojiPickerScrollBarStyles.CreateVertical();
            var horizontal = Chat.Client.Wpf.EmojiPickerScrollBarStyles.CreateHorizontal();
            Console.WriteLine("OK: both orientation styles parsed");

            // --- Host 1: vertical scenario (emoji grid) -------------
            // A ScrollViewer taller than wide with tall content forces
            // a vertical scrollbar.
            var verticalHost = new ScrollViewer
            {
                Width = 300,
                Height = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new Border { Height = 800 },
            };

            // --- Host 2: horizontal scenario (tab strip) ------------
            // A wide StackPanel inside a narrow ScrollViewer forces a
            // horizontal scrollbar — same shape as the picker's tabs.
            var wideTabs = new StackPanel { Orientation = Orientation.Horizontal };
            for (int i = 0; i < 12; i++)
                wideTabs.Children.Add(new Border
                {
                    Width = 60,
                    Height = 24,
                    Margin = new Thickness(0, 0, 2, 0),
                });

            var horizontalHost = new ScrollViewer
            {
                Width = 288,
                Height = 40,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = wideTabs,
            };

            var root = new StackPanel();
            root.Children.Add(verticalHost);
            root.Children.Add(horizontalHost);

            var window = new Window
            {
                Width = 400,
                Height = 400,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = root,
            };

            window.Show();

            // Pump the dispatcher until layout has run and Loaded fired.
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                new Action(() =>
                {
                    // Assign the styles AFTER template realization,
                    // exactly like EmojiPickerScrollBarStyles.Apply.
                    Chat.Client.Wpf.EmojiPickerScrollBarStyles.Apply(
                        root, vertical, horizontal);
                    root.UpdateLayout();
                    frame.Continue = false;
                }),
                System.Windows.Threading.DispatcherPriority.Loaded);

            System.Windows.Threading.Dispatcher.PushFrame(frame);

            // Collect the realized scrollbars PER HOST: the vertical
            // host also owns a (disabled, collapsed) horizontal bar,
            // so a whole-tree search would find the wrong one first.
            ScrollBar? vBar = FindScrollBar(verticalHost, Orientation.Vertical);
            ScrollBar? hBar = FindScrollBar(horizontalHost, Orientation.Horizontal);

            Check(vBar is not null, "vertical scrollbar realized in tree");
            Check(hBar is not null, "horizontal scrollbar realized in tree");

            if (vBar is not null)
            {
                Console.WriteLine($"  vertical ActualWidth = {vBar.ActualWidth:0.##}");
                Check(Math.Abs(vBar.ActualWidth - 4) < 0.5,
                    "vertical scrollbar ActualWidth is 4 DIP");
                Check(TrackOrientationMatches(vBar, Orientation.Vertical),
                    "vertical Track orientation matches scrollbar orientation");
            }

            if (hBar is not null)
            {
                Console.WriteLine($"  horizontal ActualHeight = {hBar.ActualHeight:0.##}");
                Check(Math.Abs(hBar.ActualHeight - 4) < 0.5,
                    "horizontal scrollbar ActualHeight is 4 DIP");
                Check(TrackOrientationMatches(hBar, Orientation.Horizontal),
                    "horizontal Track orientation matches scrollbar orientation");

                // Usable track width: the Thumb must have a positive
                // width inside the Track.
                var track = FindTrack(hBar);
                Check(track is not null && track.Thumb is not null
                        && track.Thumb.ActualWidth > 0,
                    "horizontal scrollbar has nonzero usable track width");

                // Visibility on overflow + reachability of the end.
                Console.WriteLine(
                    $"  horizontal visibility = {hBar.Visibility}, " +
                    $"scrollableWidth = {horizontalHost.ScrollableWidth:0.##}");
                Check(hBar.Visibility == Visibility.Visible,
                    "horizontal scrollbar visible when tabs overflow");
                Check(horizontalHost.ScrollableWidth > 0,
                    "tab strip has measurable horizontal overflow");

                // Drag/scroll to the very end: the last tab must be
                // reachable (offset == max).
                horizontalHost.ScrollToHorizontalOffset(
                    horizontalHost.ScrollableWidth);
                root.UpdateLayout();
                Console.WriteLine(
                    $"  horizontalOffset = {horizontalHost.HorizontalOffset:0.##} " +
                    $"of {horizontalHost.ScrollableWidth:0.##}");
                Check(horizontalHost.HorizontalOffset >= horizontalHost.ScrollableWidth - 0.5,
                    "horizontal scrollbar can reach the final category");
            }

            window.Close();
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL (harness): " + ex.GetType().Name + ": " + ex.Message);
            if (ex.InnerException is not null)
                Console.WriteLine("  inner: " + ex.InnerException.Message);
        }

        Console.WriteLine(failures == 0
            ? "LAYOUT DIAGNOSTIC PASSED"
            : failures + " CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static ScrollBar? FindScrollBar(DependencyObject node, Orientation orientation)
    {
        if (node is ScrollBar bar && bar.Orientation == orientation)
            return bar;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollBar(VisualTreeHelper.GetChild(node, i), orientation);
            if (found is not null)
                return found;
        }

        return null;
    }

    private static Track? FindTrack(DependencyObject node)
    {
        if (node is Track track)
            return track;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var found = FindTrack(VisualTreeHelper.GetChild(node, i));
            if (found is not null)
                return found;
        }

        return null;
    }

    private static bool TrackOrientationMatches(ScrollBar bar, Orientation expected)
    {
        var track = FindTrack(bar);
        return track is not null && track.Orientation == expected;
    }
}
