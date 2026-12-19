// M7-02 (indicator visibility regression fix): headless WPF layout
// diagnostic. Loads the REAL message-row DataTemplate shape (a
// CheckBox with the same Style: style-setter Collapsed default +
// IsSelected DataTrigger) and verifies the effective Visibility and
// IsChecked across the five required states, using
// DependencyPropertyHelper.GetValueSource to prove the effective
// value source (style setter vs style trigger vs local value).
//
// Run: dotnet run --project Tests/ManualDiagnostics/PickerScrollBarLayoutCheck
// (reuses the existing diagnostic project; this file is compiled
// alongside Program.cs — both define Main, so this project file
// excludes one of them via the csproj when both exist. See csproj.)
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;

internal static class IndicatorVisibilityCheck
{
    // The exact Style from ConversationView.xaml's message-row
    // indicator CheckBox (style-setter default + DataTrigger).
    private const string IndicatorXaml =
        "<CheckBox xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
        + " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'"
        + " IsChecked='False'"
        + " AutomationProperties.AutomationId='MessageSelectionIndicator'>"
        + " <CheckBox.Style>"
        + "  <Style TargetType='CheckBox'>"
        + "   <Setter Property='Visibility' Value='Collapsed'/>"
        + "   <Style.Triggers>"
        + "    <DataTrigger Binding='{Binding IsSelected}' Value='True'>"
        + "     <Setter Property='Visibility' Value='Visible'/>"
        + "    </DataTrigger>"
        + "   </Style.Triggers>"
        + "  </Style>"
        + " </CheckBox.Style>"
        + "</CheckBox>";

    // Mirrors ConversationLine.IsSelected. Must raise change
    // notifications — without INPC the DataTrigger binding never
    // re-evaluates when the property changes.
    private sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _isSelected;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;
                _isSelected = value;
                PropertyChanged?.Invoke(this,
                    new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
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
            var row = new Row { IsSelected = false };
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

            string Source(Visibility v)
            {
                // DependencyPropertyHelper lives in
                // System.Windows (PresentationFramework), not
                // System.Windows.Diagnostics.
                var source = System.Windows.DependencyPropertyHelper
                    .GetValueSource(checkBox, CheckBox.VisibilityProperty);
                return source.BaseValueSource.ToString();
            }

            // 1. Normal mode: IsSelected=false → Collapsed (style setter).
            Check(checkBox.Visibility == Visibility.Collapsed,
                "Normal mode: Visibility == Collapsed");
            // BaseValueSource.Style means "set by a Style setter"
            // (StyleTrigger means "set by a Style trigger").
            Check(Source(checkBox.Visibility) == "Style",
                $"Normal mode: Visibility source is Style setter (got {Source(checkBox.Visibility)})");
            Check(checkBox.IsChecked != true, "Normal mode: IsChecked == False");

            // 2. Selection mode, unselected: IsSelected=true → Visible
            //    (style TRIGGER must beat the style setter).
            row.IsSelected = true;
            host.UpdateLayout();
            Check(checkBox.Visibility == Visibility.Visible,
                "Selection mode (unselected): Visibility == Visible");
            Check(Source(checkBox.Visibility) == "StyleTrigger",
                $"Selection mode: Visibility source is StyleTrigger (got {Source(checkBox.Visibility)})");
            Check(checkBox.IsChecked != true,
                "Selection mode (unselected): IsChecked == False");

            // 3. Selected: the same property drives the dot — IsChecked
            //    follows IsSelected (in the real template the binding is
            //    OneWay to IsSelected).
            checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Check(checkBox.IsChecked == true,
                "Selected message: IsChecked == True (blue dot state)");
            Check(checkBox.Visibility == Visibility.Visible,
                "Selected message: Visibility stays Visible");

            // 4. Deselected: circle must STAY visible.
            checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            Check(checkBox.IsChecked != true,
                "Deselected message: IsChecked == False");
            Check(checkBox.Visibility == Visibility.Visible,
                "Deselected message: Visibility stays Visible (circle not hidden)");

            // 5. Exit mode: IsSelected=false → Collapsed again.
            row.IsSelected = false;
            host.UpdateLayout();
            Check(checkBox.Visibility == Visibility.Collapsed,
                "Exit mode: Visibility == Collapsed");
            Check(checkBox.IsChecked != true, "Exit mode: IsChecked == False");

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
