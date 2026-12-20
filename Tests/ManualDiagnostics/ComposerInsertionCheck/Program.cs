// M7-04 P0 (composer crash): headless STA diagnostic exercising the
// ACTUAL production EmojiComposer (RichTextBox + FlowDocument +
// InlineUIContainer insertion + Tag-based extraction) — no mocks.
//
// Reproduces the user-reported crash: open picker -> select emoji ->
// InsertEmoji on an EMPTY composer.
//
// Emoji literals are written as \uXXXX escapes so this file survives
// any tooling that mangles non-ASCII characters.
using System;
using System.Windows;
using System.Windows.Documents;
using Chat.Client.Wpf;

internal static class Program
{
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        // Pack URIs require the WPF Application resource machinery.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
            typeof(Application).TypeHandle);

        RunCase("W01 empty composer", () =>
        {
            var composer = new EmojiComposer();
            composer.InsertEmoji("\uD83D\uDE02"); // 😂
            AssertText(composer, "\uD83D\uDE02");
            AssertImageCount(composer, 1);
        });

        RunCase("W02 repeated insertion", () =>
        {
            var composer = new EmojiComposer();
            composer.InsertEmoji("\uD83D\uDE02");
            composer.InsertEmoji("\uD83D\uDE02");
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "\uD83D\uDE02\uD83D\uDE02\uD83D\uDE02");
            AssertImageCount(composer, 3);
        });

        RunCase("W03 different emoji", () =>
        {
            var composer = new EmojiComposer();
            composer.InsertEmoji("\uD83D\uDC4D"); // 👍
            composer.InsertEmoji("\u2764\uFE0F"); // ❤️
            composer.InsertEmoji("\uD83D\uDD25"); // 🔥
            AssertText(composer, "\uD83D\uDC4D\u2764\uFE0F\uD83D\uDD25");
            AssertImageCount(composer, 3);
        });

        RunCase("W04 mixed content", () =>
        {
            var composer = new EmojiComposer();
            composer.Editor.AppendText("Hello");
            // Real typing leaves the caret at the end of the text.
            composer.Editor.CaretPosition = composer.Editor.Document.ContentEnd;
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "Hello\uD83D\uDE02");
        });

        RunCase("W05 caret insertion", () =>
        {
            var composer = new EmojiComposer();
            composer.Editor.AppendText("Hello world");
            // Run-relative offsets count only characters: offset 5
            // inside the Run = exactly after "Hello".
            var run = FindFirstRun(composer)!;
            composer.Editor.CaretPosition =
                run.ContentStart.GetPositionAtOffset(5,
                    LogicalDirection.Forward)!;
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "Hello\uD83D\uDE02 world");
        });

        RunCase("W06 selection replacement", () =>
        {
            var composer = new EmojiComposer();
            composer.Editor.AppendText("Hello world");
            var run = FindFirstRun(composer)!;
            // Run-relative offsets 0..5 span exactly "Hello".
            composer.Editor.Selection.Select(
                run.ContentStart,
                run.ContentStart.GetPositionAtOffset(5,
                    LogicalDirection.Forward)!);
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "\uD83D\uDE02 world");
        });

        RunCase("W07 picker focus away", () =>
        {
            var composer = new EmojiComposer();
            composer.Editor.AppendText("draft");
            composer.Editor.CaretPosition = composer.Editor.Document.ContentEnd;
            // Simulate focus having moved to the picker's search box.
            var host = new Window { Content = composer, Width = 200, Height = 100 };
            host.Show();
            var other = new System.Windows.Controls.TextBox();
            other.Focus();
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "draft\uD83D\uDE02");
            host.Close();
        });

        RunCase("W08 no event recursion", () =>
        {
            var composer = new EmojiComposer();
            int draftChanges = 0;
            composer.DraftChanged += (_, _) => draftChanges++;
            composer.InsertEmoji("\uD83D\uDE02");
            // Exactly one notification per insertion — no reentry loop.
            Assert(draftChanges == 1, $"DraftChanged fired {draftChanges}x (expected 1)");
        });

        RunCase("W09 clear and reinsert", () =>
        {
            var composer = new EmojiComposer();
            composer.InsertEmoji("\uD83D\uDE02");
            composer.Clear();
            composer.InsertEmoji("\uD83D\uDE02");
            composer.Clear();
            composer.InsertEmoji("\uD83D\uDE02");
            AssertText(composer, "\uD83D\uDE02");
            AssertImageCount(composer, 1);
        });

        RunCase("W10 repeated resource use", () =>
        {
            var composer = new EmojiComposer();
            for (int i = 0; i < 5; i++)
                composer.InsertEmoji("\uD83D\uDE02");
            AssertImageCount(composer, 5);
            AssertText(composer, "\uD83D\uDE02\uD83D\uDE02\uD83D\uDE02\uD83D\uDE02\uD83D\uDE02");
        });

        RunCase("W11 unsupported fallback", () =>
        {
            var composer = new EmojiComposer();
            composer.InsertEmoji("\uE000"); // private-use: not in catalog
            AssertText(composer, "\uE000");
            AssertImageCount(composer, 0);
        });

        RunCase("W12 extraction purity", () =>
        {
            var composer = new EmojiComposer();
            composer.Editor.AppendText("Hi");
            composer.Editor.CaretPosition = composer.Editor.Document.ContentEnd;
            composer.InsertEmoji("\uD83D\uDE02");
            string text = composer.Text;
            Assert(!text.Contains('\uFFFC'), "extracted text contains U+FFFC");
            Assert(!text.Contains(".png"), "extracted text contains asset name");
            Assert(!text.Contains("pack://"), "extracted text contains pack URI");
            Assert(!text.Contains('<'), "extracted text contains XAML markup");
            AssertText(composer, "Hi\uD83D\uDE02");
        });

        Console.WriteLine(_failures == 0
            ? "ALL W-CASES PASSED"
            : _failures + " W-CASE(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void RunCase(string name, Action body)
    {
        try
        {
            body();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine("FAIL " + name);
            Console.WriteLine("  " + ex.GetType().FullName + ": " + ex.Message);
            if (ex.InnerException is not null)
                Console.WriteLine("  inner: " + ex.InnerException.GetType().FullName
                    + ": " + ex.InnerException.Message);
            Console.WriteLine("  stack: " + ex.StackTrace);
        }
    }

    private static Run? FindFirstRun(EmojiComposer composer)
    {
        foreach (var block in composer.Editor.Document.Blocks)
            if (block is Paragraph p)
                foreach (var inline in p.Inlines)
                    if (inline is Run r && r.Text.Length > 0)
                        return r;
        return null;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertText(EmojiComposer composer, string expected)
    {
        string actual = composer.Text;
        Assert(actual == expected,
            $"extracted text mismatch: expected {Describe(expected)}, got {Describe(actual)}");
    }

    private static void AssertImageCount(EmojiComposer composer, int expected)
    {
        int count = 0;
        foreach (var block in composer.Editor.Document.Blocks)
            if (block is Paragraph p)
                foreach (var inline in p.Inlines)
                    if (inline is InlineUIContainer { Child: System.Windows.Controls.Image })
                        count++;
        Assert(count == expected, $"image count {count}, expected {expected}");
    }

    private static string Describe(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in s)
        {
            if (c >= 32 && c < 127) sb.Append(c);
            else sb.Append("\\u").Append(((int)c).ToString("X4"));
        }
        return sb.ToString();
    }
}
