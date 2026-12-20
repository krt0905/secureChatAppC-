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

        var caret = _editor.CaretPosition;

        // Replace the current selection, if any.
        var selection = _editor.Selection;
        if (!selection.IsEmpty)
            selection.Text = string.Empty;

        var imageSource = ConversationView.ReactionImageSource(emojiSequence);

        if (imageSource is null)
        {
            // Unsupported emoji: safe text fallback — the original
            // sequence stays exactly as-is.
            var run = new Run(emojiSequence);
            InsertInline(caret, run);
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
        }

        UpdatePlaceholder();
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    private void InsertInline(TextPointer caret, Inline inline)
    {
        if (caret.Paragraph is { } paragraph)
        {
            // The caret sits inside a paragraph. Find the inline the
            // caret is adjacent to (the element just before the caret
            // position) and insert after it; when the caret is at the
            // paragraph start there is no such element — insert at
            // the beginning.
            if (caret.GetAdjacentElement(LogicalDirection.Backward)
                    is Inline before)
            {
                paragraph.Inlines.InsertAfter(before, inline);
            }
            else
            {
                paragraph.Inlines.InsertBefore(inline,
                    paragraph.Inlines.FirstInline);
            }

            return;
        }

        // Caret not inside a paragraph (empty-document edge): insert
        // into the first paragraph, or create one when the document
        // has none.
        var first = _document.Blocks.FirstBlock as Paragraph;
        if (first is null)
        {
            first = new Paragraph(inline);
            _document.Blocks.Add(first);
            return;
        }

        first.Inlines.Add(inline);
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
