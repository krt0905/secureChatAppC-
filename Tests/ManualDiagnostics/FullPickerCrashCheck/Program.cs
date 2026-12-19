// M7-01 P0: headless verification of the "+" (full picker) fix.
// Re-exercises the exact steps ShowFullPicker performs after the fix:
// ListCollectionView grouping + a code-built DataTemplate using a
// FrameworkElementFactory (no XamlReader parse context at all).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;

internal sealed class FakeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value ?? DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
            typeof(Application).TypeHandle);

        int failures = 0;

        try
        {
            var allItems = new List<object>();
            var view = new ListCollectionView(allItems);
            view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
            Console.WriteLine("OK: ListCollectionView grouping accepted");
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL STEP 1 (grouping): " + ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            // Code-built template: the converter instance is captured
            // directly in the binding — no resource lookup at all.
            var imageFactory = new FrameworkElementFactory(typeof(Image));
            imageFactory.SetValue(Image.WidthProperty, 24.0);
            imageFactory.SetValue(Image.HeightProperty, 24.0);
            imageFactory.SetBinding(Image.SourceProperty, new Binding
            {
                Path = new PropertyPath("ReactionId"),
                Converter = new FakeConverter(),
            });

            var template = new DataTemplate { VisualTree = imageFactory };

            var host = new ContentControl
            {
                Content = new { ReactionId = "ok", Name = "n" },
                ContentTemplate = template,
            };
            host.Measure(new Size(100, 100));
            host.Arrange(new Rect(0, 0, 100, 100));

            Console.WriteLine("OK: code-built template realized with direct converter binding");
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL STEP 2 (item template): " + ex.GetType().Name + ": " + ex.Message);
            if (ex.InnerException is not null)
                Console.WriteLine("  inner: " + ex.InnerException.Message);
        }

        Console.WriteLine(failures == 0
            ? "FIX VERIFIED - all steps succeeded"
            : failures + " STEP(S) STILL FAILING");

        return failures == 0 ? 0 : 1;
    }
}