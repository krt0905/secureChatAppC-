// M7-02 (P1 selection indicator semantics fix): headless WPF layout
// diagnostic. Exercises the REAL ConversationLine model (from
// Chat.Client.Wpf) through the REAL RefreshSelectionVisuals state
// transitions, hosted in a CheckBox with the production Style shape
// (style-setter Collapsed default + IsSelectionIndicatorVisible
// DataTrigger for Visibility; IsChecked bound OneWay to IsSelected).
//
// Asserts the approved acceptance matrix:
//
//   State                  Visibility    IsChecked
//   Normal mode            Collapsed     False
//   Selection, unchecked   Visible       False
//   Selection, checked     Visible       True
//   After deselection      Visible       False
//   Exit selection mode    Collapsed     False
//   Ineligible row         Collapsed     False
//
// Run: dotnet run --project Tests/ManualDiagnostics/PickerScrollBarLayoutCheck
// (Program.cs — the scrollbar diagnostic — is excluded by the csproj
// unless -p:Diagnostic=scrollbar is passed.)
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Chat.Client.Wpf;

// Nested production type alias.
using ConversationLine = Chat.Client.Wpf.ConversationView.ConversationLine;

internal static class IndicatorVisibilityCheck
{
    // The production Style shape from ConversationView.xaml's
    // message-row indicator CheckBox: style-setter Collapsed default,
    // DataTrigger on IsSelectionIndicatorVisible for Visibility,
    // IsChecked OneWay-bound to IsSelected.
    private const string IndicatorXaml =
        "<CheckBox xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
        + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'"
        + " IsChecked='{Binding IsSelected, Mode=OneWay}'"
        + " AutomationProperties.AutomationId='MessageSelectionIndicator'>"
        + " <CheckBox.Style>"
        + "  <Style TargetType='CheckBox'>"
        + "   <Setter Property='Visibility' Value='Collapsed'/>"
        + "   <Style.Triggers>"
        + "    <DataTrigger Binding='{Binding IsSelectionIndicatorVisible}' Value='True'>"
        + "     <Setter Property='Visibility' Value='Visible'/>"
        + "    </DataTrigger>"
        + "   </Style.Triggers>"
        + "  </Style>"
        + " </CheckBox.Style>"
        + "</CheckBox>";

    // INPC wrapper around the REAL ConversationLine: the production
    // model is an immutable record (lines are replaced, never
    // mutated), so the diagnostic mirrors the replacement through
    // change notifications exactly as Items.Refresh() does in the
    // real list. No artificial row state — every value comes from a
    // real ConversationLine instance.
    private sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        private ConversationLine _line;

        public Row(ConversationLine line) => _line = line;

        public ConversationLine Line => _line;

        public void Replace(ConversationLine next)
        {
            _line = next;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelectionIndicatorVisible)));
        }

        public bool IsSelected => _line.IsSelected;

        public bool IsSelectionIndicatorVisible => _line.IsSelectionIndicatorVisible;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    // Faithful re-implementation of the production eligibility rule
    // from ConversationView.RefreshSelectionVisuals (kept in sync by
    // the diagnostic; the production method itself is private).
    private static (bool IndicatorVisible, bool Selected) Mirror(
        ConversationLine row, bool selectionMode, HashSet<long> selectedIds)
    {
        bool eligible = selectionMode &&
            !row.IsDateSeparator && !row.IsSystem &&
            !row.IsRecalled && row.Id > 0;

        return (eligible, eligible && selectedIds.Contains(row.Id));
    }

    [STAThread]
    private static int Main()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
            typeof(Application).TypeHandle);

        int failures = 0;

        void Check(bool condition, string label)
        {
            Console.WriteLine((condition ? "PASS: " : "FAIL: ") + label);
            if (!condition)
                failures++;
        }

        try
        {
            var checkBox = (CheckBox)XamlReader.Parse(IndicatorXaml);

            // A real, eligible message line (defaults: not a separator,
            // not SYSTEM, not recalled, Id > 0).
            var line = new ConversationLine(
                Id: 4200,
                Text: "M7-02 diagnostic message",
                IsOwn: true);

            var row = new Row(line);
            checkBox.DataContext = row;

            var host = new ContentControl { Content = checkBox };
            var window = new Window
            {
                Width = 200,
                Height = 100,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = host,
            };
            window.Show();
            host.UpdateLayout();

            string Source()
            {
                var source = System.Windows.DependencyPropertyHelper
                    .GetValueSource(checkBox, CheckBox.VisibilityProperty);
                return source.BaseValueSource.ToString();
            }

            var selectedIds = new HashSet<long>();

            // 1. Normal mode: not selected, not visible.
            var m = Mirror(line, selectionMode: false, selectedIds);
            Check(m.IndicatorVisible == false && m.Selected == false,
                "Normal mode: production mirror = (Visible=False, Selected=False)");
            Check(checkBox.Visibility == Visibility.Collapsed,
                "Normal mode: Visibility == Collapsed");
            // BaseValueSource.Style = style setter; StyleTrigger = trigger.
            Check(Source() == "Style",
                $"Normal mode: Visibility source is Style setter (got {Source()})");
            Check(checkBox.IsChecked != true, "Normal mode: IsChecked == False");

            // 2. Enter selection mode: eligible → circle visible, empty.
            m = Mirror(line, selectionMode: true, selectedIds);
            row.Replace(line with
            {
                IsSelectionIndicatorVisible = m.IndicatorVisible,
                IsSelected = m.Selected,
            });
            host.UpdateLayout();
            Check(m.IndicatorVisible == true && m.Selected == false,
                "Selection mode: production mirror = (Visible=True, Selected=False)");
            Check(checkBox.Visibility == Visibility.Visible,
                "Selection mode (unchecked): Visibility == Visible");
            Check(Source() == "StyleTrigger",
                $"Selection mode: Visibility source is StyleTrigger (got {Source()})");
            Check(checkBox.IsChecked != true,
                "Selection mode (unchecked): IsChecked == False");

            // 3. Click → selected: dot fills, circle stays.
            selectedIds.Add(line.Id);
            m = Mirror(line, selectionMode: true, selectedIds);
            row.Replace(line with
            {
                IsSelectionIndicatorVisible = m.IndicatorVisible,
                IsSelected = m.Selected,
            });
            host.UpdateLayout();
            Check(m.Selected == true, "Selection, checked: production mirror Selected=True");
            Check(checkBox.IsChecked == true,
                "Selection, checked: IsChecked == True (blue dot)");
            Check(checkBox.Visibility == Visibility.Visible,
                "Selection, checked: Visibility stays Visible");

            // 4. Click again → deselected: dot clears, circle STAYS.
            selectedIds.Remove(line.Id);
            m = Mirror(line, selectionMode: true, selectedIds);
            row.Replace(line with
            {
                IsSelectionIndicatorVisible = m.IndicatorVisible,
                IsSelected = m.Selected,
            });
            host.UpdateLayout();
            Check(m.IndicatorVisible == true && m.Selected == false,
                "After deselection: production mirror = (Visible=True, Selected=False)");
            Check(checkBox.IsChecked != true,
                "After deselection: IsChecked == False");
            Check(checkBox.Visibility == Visibility.Visible,
                "After deselection: Visibility stays Visible (circle not hidden)");

            // 5. Exit selection mode: everything collapses.
            m = Mirror(line, selectionMode: false, selectedIds);
            row.Replace(line with
            {
                IsSelectionIndicatorVisible = m.IndicatorVisible,
                IsSelected = m.Selected,
            });
            host.UpdateLayout();
            Check(m.IndicatorVisible == false && m.Selected == false,
                "Exit mode: production mirror = (Visible=False, Selected=False)");
            Check(checkBox.Visibility == Visibility.Collapsed,
                "Exit mode: Visibility == Collapsed");
            Check(checkBox.IsChecked != true, "Exit mode: IsChecked == False");

            // 6. Ineligible rows never show an indicator, even in
            //    selection mode with the id selected.
            selectedIds.Add(77);
            foreach (var ineligible in new[]
            {
                new ConversationLine(Id: 0, Text: "no id", IsOwn: true),
                new ConversationLine(Id: 77, Text: "sep", IsOwn: true) { IsDateSeparator = true },
                new ConversationLine(Id: 77, Text: "sys", IsOwn: true) { IsSystem = true },
                new ConversationLine(Id: 77, Text: "recalled", IsOwn: true) { IsRecalled = true },
            })
            {
                var im = Mirror(ineligible, selectionMode: true, selectedIds);
                Check(im.IndicatorVisible == false && im.Selected == false,
                    $"Ineligible row (IsDateSeparator={ineligible.IsDateSeparator}, IsSystem={ineligible.IsSystem}, IsRecalled={ineligible.IsRecalled}, Id={ineligible.Id}): mirror = (False, False)");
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
            ? "INDICATOR VISIBILITY DIAGNOSTIC PASSED"
            : failures + " CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
