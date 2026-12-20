// M7-04: emoji sequence parsing and classification. Shared by the
// composer (insertion/extraction), the message renderer (mixed vs.
// emoji-only presentation) and the tests.
//
// Design rules (task §7):
// - NEVER classify by char count, String.Length, or single UTF-16
//   surrogate values. Sequences are matched as complete units.
// - Prefer the LONGEST supported catalog sequence at each position
//   (no shorter-prefix matches inside longer sequences).
// - Unknown emoji still cluster into complete grapheme-like units
//   (safe text fallback) — they never crash, never corrupt, and
//   never partially substitute an image.
// - Variation selectors (U+FE0E/U+FE0F), zero-width joiners
//   (U+200D), keycap marks (U+FE0F + U+20E3) and regional-indicator
//   pairs (flags) are meaningful components — never normalized away.
using System;
using System.Collections.Generic;
using System.Text;
using Chat.Protocol;

namespace Chat.Protocol;

/// <summary>One parsed segment of message content: either a complete
/// emoji sequence (recognized by the catalog, with its asset) or a
/// run of ordinary text (which may contain unknown emoji — they stay
/// as text, the safe fallback).</summary>
public sealed record EmojiSegment
{
    /// <summary>True when this segment is a catalog-recognized emoji
    /// sequence (renderable as a color Twemoji image).</summary>
    public bool IsEmoji { get; init; }

    /// <summary>The segment's exact Unicode text (emoji sequence or
    /// ordinary text run). Never altered, never normalized.</summary>
    public string Text { get; init; } = "";

    /// <summary>The Twemoji asset name for a recognized emoji
    /// (null for text segments).</summary>
    public string? AssetName { get; init; }
}

/// <summary>Parses message content into emoji/text segments and
/// classifies whole messages (mixed vs. emoji-only).</summary>
public static class EmojiSequences
{
    /// <summary>Maximum length (UTF-16 code units) of one emoji
    /// sequence considered for catalog lookup. The longest catalog
    /// entries (subdivision flags) are 14 code points = 28 units;
    /// 64 is a generous bound that keeps lookups bounded.</summary>
    private const int MaxSequenceUnits = 64;

    /// <summary>Splits <paramref name="content"/> into ordered
    /// segments. Recognized emoji become IsEmoji segments (longest
    /// catalog match wins); everything else — including unknown
    /// emoji — becomes ordinary text runs. Whitespace stays inside
    /// the text runs (never silently dropped).</summary>
    public static List<EmojiSegment> Parse(string? content)
    {
        var segments = new List<EmojiSegment>();

        if (string.IsNullOrEmpty(content))
            return segments;

        var textRun = new StringBuilder();

        int i = 0;
        while (i < content.Length)
        {
            int matchUnits = MatchCatalogSequence(content, i);

            // A catalog match immediately followed by a skin-tone
            // modifier is NOT rendered as the bare emoji: the reduced
            // catalog carries no skin-tone variants, so rendering the
            // base alone would silently drop the user's modifier and
            // leave a dangling lone surrogate. The whole cluster stays
            // ordinary text (safe fallback).
            if (matchUnits > 0 &&
                StartsWithSkinToneModifier(content, i + matchUnits))
            {
                matchUnits = 0;
            }

            if (matchUnits > 0)
            {
                // Flush the pending text run first (order preserved).
                if (textRun.Length > 0)
                {
                    segments.Add(new EmojiSegment
                    {
                        IsEmoji = false,
                        Text = textRun.ToString(),
                    });
                    textRun.Clear();
                }

                segments.Add(new EmojiSegment
                {
                    IsEmoji = true,
                    Text = content.Substring(i, matchUnits),
                    AssetName = AssetNameFor(content.Substring(i, matchUnits)),
                });

                i += matchUnits;
                continue;
            }

            // Not a recognized emoji start: consume one full
            // grapheme-like cluster (base + combining/VS/ZWJ tail) so
            // an unknown emoji never splits into lone surrogates.
            int clusterUnits = MatchUnknownCluster(content, i);
            textRun.Append(content, i, clusterUnits);
            i += clusterUnits;
        }

        if (textRun.Length > 0)
        {
            segments.Add(new EmojiSegment
            {
                IsEmoji = false,
                Text = textRun.ToString(),
            });
        }

        return segments;
    }

    /// <summary>Length (UTF-16 units) of the longest catalog emoji
    /// sequence starting exactly at <paramref name="index"/>, or 0.
    /// Tries longer candidates first so a ZWJ sequence is never
    /// matched as its shorter base emoji.</summary>
    private static int MatchCatalogSequence(string content, int index)
    {
        // A sequence must start on a non-continuation position: never
        // inside a surrogate pair, never at a VS/ZWJ/keycap tail.
        char first = content[index];
        if (char.IsLowSurrogate(first) ||
            first == '\uFE0E' || first == '\uFE0F' ||
            first == '\u200D' || first == '\u20E3')
        {
            return 0;
        }

        int maxEnd = Math.Min(content.Length, index + MaxSequenceUnits);

        // Longest-first over CODE POINT boundaries. `end` is the
        // exclusive candidate end; the candidate is [index, end).
        // When content[end-1] is a low surrogate the candidate must
        // keep the whole surrogate pair (ending at end-1) — never a
        // lone high surrogate — so the first candidate length is
        // end - index and the next boundary steps back to the high
        // surrogate (end = prev). A 2-unit emoji therefore yields
        // length 2 on the first try, never 0.
        for (int end = maxEnd; end > index;)
        {
            int last = end - 1;
            int length = char.IsLowSurrogate(content[last])
                ? end - index          // keep the complete pair
                : last + 1 - index;    // single unit boundary

            if (length > 0 &&
                EmojiCatalog.ById.ContainsKey(
                    content.Substring(index, length)))
            {
                return length;
            }

            // Step back to the previous code-point boundary: if the
            // last unit was a low surrogate, its high surrogate is
            // part of the consumed pair, so the next candidate ends
            // before the high surrogate.
            end = char.IsLowSurrogate(content[last]) ? last - 1 : last;
        }

        return 0;
    }

    /// <summary>Length (UTF-16 units) of one grapheme-like cluster
    /// starting at <paramref name="index"/> for content the catalog
    /// does NOT recognize. Consumes the base code point plus any
    /// trailing modifiers (VS, ZWJ + continuation, keycap, skin-tone
    /// modifiers, regional indicators) so unknown emoji survive as
    /// intact text (safe fallback, task §7/§6).</summary>
    private static int MatchUnknownCluster(string content, int index)
    {
        int i = index;

        if (char.IsHighSurrogate(content[i]) &&
            i + 1 < content.Length &&
            char.IsLowSurrogate(content[i + 1]))
        {
            i += 2;
        }
        else
        {
            i++;
        }

        // Regional indicators pair up (unknown flags stay whole).
        if (i - index == 2 &&
            IsRegionalIndicatorPair(content, index) &&
            i < content.Length &&
            i + 1 < content.Length &&
            IsRegionalIndicatorPair(content, i))
        {
            i += 2;
        }

        // Consume trailing modifiers / ZWJ-joined continuations.
        while (i < content.Length)
        {
            char c = content[i];

            if (c == '\uFE0E' || c == '\uFE0F' || c == '\u20E3')
            {
                i++;
                continue;
            }

            // Skin-tone modifiers are surrogate pairs (U+1F3FB..
            // U+1F3FF = D83C DFFB..DFFF) — consume the whole pair.
            if (StartsWithSkinToneModifier(content, i))
            {
                i += 2;
                continue;
            }

            if (c == '\u200D' && i + 1 < content.Length)
            {
                // ZWJ: include it and the next base code point.
                i++;
                if (char.IsHighSurrogate(content[i]) &&
                    i + 1 < content.Length &&
                    char.IsLowSurrogate(content[i + 1]))
                {
                    i += 2;
                }
                else
                {
                    i++;
                }
                continue;
            }

            break;
        }

        return i - index;
    }

    /// <summary>True when the surrogate pair at
    /// <paramref name="index"/> is a regional indicator symbol
    /// (U+1F1E6..U+1F1FF — the two halves of a flag sequence).</summary>
    private static bool IsRegionalIndicatorPair(string content, int index) =>
        index + 1 < content.Length &&
        content[index] == '\uD83C' &&
        content[index + 1] >= '\uDDE6' &&
        content[index + 1] <= '\uDDFF';

    /// <summary>True when a skin-tone modifier surrogate pair
    /// (U+1F3FB..U+1F3FF = D83C DFFB..DFFF) starts exactly at
    /// <paramref name="index"/>. The modifier is TWO UTF-16 units —
    /// never tested as a single char.</summary>
    private static bool StartsWithSkinToneModifier(string content, int index) =>
        index + 1 < content.Length &&
        content[index] == '\uD83C' &&
        content[index + 1] >= '\uDFFB' &&
        content[index + 1] <= '\uDFFF';

    /// <summary>The Twemoji asset name for a recognized sequence
    /// (catalog naming: FE0F stripped, lowercase hex), or null.</summary>
    private static string? AssetNameFor(string sequence) =>
        EmojiCatalog.ById.TryGetValue(sequence, out var entry)
            ? entry.AssetName
            : null;

    /// <summary>True when <paramref name="content"/> is an
    /// emoji-only message (task §7 class B): at least one recognized
    /// emoji, no ordinary text or punctuation — only recognized
    /// emoji and optional whitespace/line breaks between them.</summary>
    public static bool IsEmojiOnly(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;

        bool sawEmoji = false;

        foreach (EmojiSegment segment in Parse(content))
        {
            if (segment.IsEmoji)
            {
                sawEmoji = true;
                continue;
            }

            // Only whitespace may appear between emoji.
            if (!string.IsNullOrWhiteSpace(segment.Text))
                return false;
        }

        return sawEmoji;
    }

    /// <summary>Counts complete recognized emoji sequences in
    /// <paramref name="content"/> (never code units, never chars).</summary>
    public static int CountEmoji(string? content)
    {
        int count = 0;

        foreach (EmojiSegment segment in Parse(content))
        {
            if (segment.IsEmoji)
                count++;
        }

        return count;
    }

    /// <summary>The emoji-only image size for a message with
    /// <paramref name="emojiCount"/> complete emoji (task §9):
    /// 1 → 64, 2 → 56, 3 → 48, 4+ → 40 DIP.</summary>
    public static double EmojiOnlyImageSize(int emojiCount) =>
        emojiCount switch
        {
            <= 0 => 0,
            1 => 64,
            2 => 56,
            3 => 48,
            _ => 40,
        };
}
