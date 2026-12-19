// M7-01 (Twemoji): asset-resolution check — verifies that all six
// reaction PNG pack URIs resolve from the BUILT Chat.Client.Wpf
// assembly. Run after building Chat.Client.Wpf to obj/buildcheck:
//   dotnet run --project Tests/ManualDiagnostics/PackUriResolutionCheck
// Exit code 0 = all six resolved; 1 = any failure.
using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string buildDir = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "..",
                "src", "Chat.Client.Wpf", "obj", "buildcheck"));

        var results = new StringBuilder();
        results.AppendLine($"Build dir: {buildDir}");

        // Register the pack URI scheme exactly as a running WPF app
        // does (the Application static initializer).
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
            typeof(Application).TypeHandle);

        Assembly.LoadFrom(Path.Combine(buildDir, "Chat.Client.Wpf.dll"));

        string[] names =
        {
            "thumbsup", "heart", "joy", "openmouth", "cry", "rage"
        };

        int failures = 0;

        foreach (string n in names)
        {
            string uri = $"pack://application:,,,/Chat.Client.Wpf;component/Assets/Emoji/{n}.png";
            try
            {
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = new Uri(uri);
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.EndInit();

                if (img.PixelWidth <= 0)
                    throw new IOException("decoded image has zero width");

                results.Append("RESOLVED: ").Append(n).Append(".png (")
                    .Append(img.PixelWidth).Append("x").Append(img.PixelHeight)
                    .AppendLine(")");
            }
            catch (Exception ex)
            {
                failures++;
                results.Append("FAILED: ").Append(n).Append(".png — ")
                    .AppendLine(ex.GetBaseException().Message);
            }
        }

        Console.WriteLine(results.ToString());
        Console.WriteLine(failures == 0
            ? "ALL SIX REACTION ASSETS RESOLVE FROM THE BUILT APPLICATION"
            : $"{failures} ASSET(S) FAILED TO RESOLVE");

        return failures == 0 ? 0 : 1;
    }
}
