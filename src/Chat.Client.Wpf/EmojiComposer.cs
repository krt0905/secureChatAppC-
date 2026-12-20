// M7-04 (composer fix): the Messenger-style editable message input.
//
// A RichTextBox over a FlowDocument so SUPPORTED emoji render as
// inline full-color Twemoji images (InlineUIContainer + Image) while
// ordinary text stays editable Runs. The logical Unicode draft is
// preserved exactly: every emoji image element carries its complete
// original sequence in Tag, and extraction walks the document
// rebuilding the plain string (never XAML, never U+FFFC, never asset
// names). Unsupported emoji stay as their original text (safe
// fallback) — the shared EmojiSequences parser decides.
//
// Editing behavior preserved: typing, Vietnamese IME, caret
// insertion, selection replacement, Backspace/Delete, copy/paste
// (plain-text data flavor carries the Unicode emoji), multiline
// (Enter is handled by the host for send; Shift+Enter inserts a
// line break), and the 4000-char limit enforced by the host.
//
// The document is NEVER rebuilt on keystrokes — insertion only
// touches the caret position, so IME composition and selection are
// never disrupted.
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>The rounded, integrated message composer: one shared
/// container holding the editable content and the embedded emoji
/// button (Messenger reference). Exposes the draft as plain Unicode
/// text and inserts emoji as inline color images.</summary>
public sealed class EmojiComposer : UserControl
{
    private const double EmojiImageSize = 22.0;

    private readonly RichTextBox _editor;
    private readonly TextBlock _placeholder;
    private readonly FlowDocument _document;

    /// <summary>Raised whenever the draft content changes (typing,
    /// insertion, clear) — the host uses it to update the placeholder
    /// and any send-button state.</summary>
    public event EventHandler? DraftChanged;

    public EmojiComposer()
    {
        _document = new FlowDocument
        {
            PagePadding = new Thickness(0),
        };

        // Start with one empty paragraph (RichTextBox requires it).
        _document.Blocks.Add(new Paragraph());

        _editor = new RichTextBox(_document)
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            AcceptsReturn = true,
            AcceptsTab = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Document = _document,
            FontSize = 14,
            Foreground = ThemeBrush("PrimaryTextBrush"),
            CaretBrush = ThemeBrush("PrimaryTextBrush"),
        };

        // Automation id preserved from the old TextBox so existing
        // diagnostics and tests keep working.
        _editor.SetValue(
            System.Windows.Automation.AutomationProperties.AutomationIdProperty,
            "ConversationMessageTextBox");

        _editor.TextChanged += (_, _) =>
        {
            UpdatePlaceholder();
            DraftChanged?.Invoke(this, EventArgs.Empty);
        };

        // Placeholder "Aa": an overlay TextBlock, IsHitTestVisible=false
        // (never intercepts mouse input), visible only when the draft
        // is empty. It is NOT part of the document — it can never leak
        // into the outgoing payload.
        _placeholder = new TextBlock
        {
            Text = "Aa",
            FontSize = 14,
            Foreground = ThemeBrush("SecondaryTextBrush"),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 0, 0),
            Visibility = Visibility.Visible,
        };

        var grid = new Grid();
        grid.Children.Add(_editor);
        grid.Children.Add(_placeholder);

        Content = grid;

        UpdatePlaceholder();
    }

    private static Brush ThemeBrush(string key) =>
        (Application.Current?.TryFindResource(key) as Brush)
            ?? Brushes.Gray;

    /// <summary>The RichTextBox editor (host wires KeyDown for the
    /// Enter-to-send behavior and focus management).</summary>
    public RichTextBox Editor => _editor;

    /// <summary>The plain Unicode draft: ordinary text plus the
    /// complete original emoji sequences carried by the inline image
    /// elements. Never XAML, never U+FFFC, never asset names, never
    /// the placeholder. Trailing paragraph line breaks introduced by
    /// the editor itself are not appended.</summary>
    public string Text => ExtractText();

    /// <summary>True when the draft has no content (placeholder
    /// visible).</summary>
    public bool IsEmpty => ExtractText().Length == 0;

    /// <summary>Clears the draft.</summary>
    public void Clear()
    {
        _document.Blocks.Clear();
        _document.Blocks.Add(new Paragraph());
        _editor.CaretPosition = _document.ContentStart;
        UpdatePlaceholder();
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves keyboard focus to the editor, placing the caret
    /// at the end of the draft.</summary>
    public void FocusEditor()
    {
        _editor.Focus();
        _editor.CaretPosition = _document.ContentEnd;
    }

    /// <summary>Inserts one emoji's complete Unicode sequence at the
    /// current caret (replacing any selection) as an inline color
    /// Twemoji image when the catalog supports it, or as plain text
    /// when it does not (safe fallback). The logical Unicode is
    /// preserved either way.</summary>
    public void InsertEmoji(string emojiSequence)
    {
        if (string.IsNullOrEmpty(emojiSequence))
            return;

        // Replace the current selection, if any. The caret is read
        // AFTER the deletion: a TextPointer captured before the edit
        // does not survive the selection removal (M7-04 P0 — W06).
        var selection = _editor.Selection;
        if (!selection.IsEmpty)
            selection.Text = string.Empty;

        var caret = _editor.CaretPosition;

        Inline inline;

        var imageSource = ConversationView.ReactionImageSource(emojiSequence);

        if (imageSource is null)
        {
            // Unsupported emoji: safe text fallback — the original
            // sequence stays exactly as-is.
            var run = new Run(emojiSequence);
            inline = InsertInline(caret, run);
        }
        else
        {
            var image = new Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(
                    new Uri(imageSource)),
                Width = EmojiImageSize,
                Height = EmojiImageSize,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = emojiSequence, // the logical Unicode travels with the image
            };

            var container = new InlineUIContainer(image)
            {
                BaselineAlignment = BaselineAlignment.Center,
            };

            InsertInline(caret, container);
            inline = container;
        }

        // 5. Reposition the caret immediately after the inserted
        // inline so the NEXT insertion (or keystroke) continues from
        // the right spot — consecutive emoji chain in order.
        _editor.CaretPosition = inline.ElementEnd;

        // NOTE: no explicit DraftChanged here — the document mutation
        // above raises TextChanged, whose handler already invokes
        // UpdatePlaceholder + DraftChanged exactly once (M7-04 P0:
        // invoking it twice produced duplicate draft notifications).
    }

    /// <summary>Inserts one inline at the given caret position using
    /// only PUBLIC WPF APIs with correct sibling resolution.
    ///
    /// M7-04 P0 crash fix: the previous implementation called
    /// <c>paragraph.Inlines.InsertBefore(inline, FirstInline)</c> —
    /// (a) with the arguments SWAPPED (the signature is
    /// InsertBefore(nextSibling, newItem)) and (b) with
    /// <c>FirstInline == null</c> on an empty composer, which WPF's
    /// TextElementCollection rejects with ArgumentNullException —
    /// an unhandled dispatcher exception that terminated the client
    /// on the first emoji picked into an empty draft.
    ///
    /// The corrected lifecycle:
    /// 1. Resolve the paragraph that owns the caret (or the first
    ///    paragraph; create one when the document has none).
    /// 2. Normalize the caret to an insertion position.
    /// 3. If the caret sits INSIDE a Run's text, split the Run so the
    ///    insertion point lands between two Inlines (mid-word
    ///    insertion keeps both halves intact).
    /// 4. Otherwise insert after the Inline that ends immediately
    ///    before the caret, before the first Inline, or append to the
    ///    (possibly empty) paragraph — never passing null siblings.
    /// 5. The caller repositions the caret after the inserted inline
    ///    so consecutive insertions chain correctly.</summary>
    private Inline InsertInline(TextPointer caret, Inline inline)
    {
        // 1. The paragraph that owns the insertion point. The caret
        // normally sits inside one; fall back to the first paragraph
        // and create one when the document has none.
        Paragraph paragraph = caret.Paragraph
            ?? _document.Blocks.FirstBlock as Paragraph;

        if (paragraph is null)
        {
            paragraph = new Paragraph();
            _document.Blocks.Add(paragraph);
        }

        // 2. Normalize to a valid insertion position inside that
        // paragraph (a stale or boundary caret falls back to the
        // paragraph's end).
        TextPointer insertion = caret.Paragraph is null
            ? paragraph.ContentEnd
            : caret.GetInsertionPosition(LogicalDirection.Forward);

        // 3. Caret inside a Run's text: split the Run at the caret.
        if (insertion.GetPointerContext(LogicalDirection.Backward)
                == TextPointerContext.Text
            && insertion.Parent is Run splitRun)
        {
            string textBefore =
                insertion.GetTextInRun(LogicalDirection.Backward);

            if (textBefore.Length > 0)
            {
                // Keep the remainder in the existing (tree-attached)
                // Run and move the preceding text into a new Run.
                string remainder = splitRun.Text.Substring(textBefore.Length);
                splitRun.Text = remainder;

                var runBefore = new Run(textBefore);
                paragraph.Inlines.InsertBefore(splitRun, runBefore);
                paragraph.Inlines.InsertAfter(runBefore, inline);
                return inline;
            }
        }

        // 4. Caret at a structural boundary: insert after the Inline
        // that ends immediately before the caret, before the first
        // Inline, or append when the paragraph is empty. Argument
        // order is (sibling, newItem) and the sibling is never null.
        Inline? beforeInline =
            insertion.GetPointerContext(LogicalDirection.Backward)
                == TextPointerContext.ElementEnd
                ? insertion.GetAdjacentElement(LogicalDirection.Backward)
                    as Inline
                : null;

        if (beforeInline is not null)
        {
            paragraph.Inlines.InsertAfter(beforeInline, inline);
        }
        else if (paragraph.Inlines.FirstInline is { } first)
        {
            paragraph.Inlines.InsertBefore(first, inline);
        }
        else
        {
            paragraph.Inlines.Add(inline);
        }

        return inline;
    }

    private string ExtractText()
    {
        var builder = new System.Text.StringBuilder();

        foreach (var block in _document.Blocks)
        {
            if (block is not Paragraph paragraph)
                continue;

            foreach (var inline in paragraph.Inlines)
            {
                switch (inline)
                {
                    case Run run:
                        builder.Append(run.Text);
                        break;

                    case InlineUIContainer container:
                        // The image's Tag carries the complete original
                        // Unicode sequence — never U+FFFC.
                        if (container.Child is Image { Tag: string emoji })
                            builder.Append(emoji);
                        else if (container.Tag is string tagged)
                            builder.Append(tagged);
                        break;

                    case LineBreak:
                        builder.Append('\n');
                        break;
                }
            }
        }

        return builder.ToString();
    }

    private void UpdatePlaceholder() =>
        _placeholder.Visibility = IsEmpty
            ? Visibility.Visible
            : Visibility.Collapsed;
}
