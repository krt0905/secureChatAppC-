using Chat.Protocol;
using Xunit;

namespace Tests;

/// <summary>
/// M7-04: emoji sequence parsing and classification — targeted tests
/// over the production EmojiSequences parser (the same code the
/// composer, the message renderer and the emoji-only presentation
/// use). Pure in-memory: no WPF, no sockets, no database.
///
/// Covers E11-E20 of the task's verification matrix (classification
/// and counting) plus the sequence-integrity requirements of §7
/// (variation selectors, ZWJ sequences, flags, keycaps, longest-match,
/// unknown-emoji fallback).
/// </summary>
public sealed class EmojiSequenceTests
{
    // ------------------------------------------------------------------
    // E11-E14: emoji-only counting and size scaling
    // ------------------------------------------------------------------

    [Fact]
    public void E11_SingleEmoji_IsEmojiOnly_At64Dip()
    {
        Assert.True(EmojiSequences.IsEmojiOnly("😂"));
        Assert.Equal(1, EmojiSequences.CountEmoji("😂"));
        Assert.Equal(64, EmojiSequences.EmojiOnlyImageSize(1));
    }

    [Fact]
    public void E12_TwoEmoji_IsEmojiOnly_At56Dip()
    {
        Assert.True(EmojiSequences.IsEmojiOnly("😂😂"));
        Assert.Equal(2, EmojiSequences.CountEmoji("😂😂"));
        Assert.Equal(56, EmojiSequences.EmojiOnlyImageSize(2));
    }

    [Fact]
    public void E13_ThreeEmoji_IsEmojiOnly_At48Dip()
    {
        Assert.True(EmojiSequences.IsEmojiOnly("😂😂😂"));
        Assert.Equal(3, EmojiSequences.CountEmoji("😂😂😂"));
        Assert.Equal(48, EmojiSequences.EmojiOnlyImageSize(3));
    }

    [Fact]
    public void E14_FourOrMoreEmoji_IsEmojiOnly_At40Dip()
    {
        Assert.True(EmojiSequences.IsEmojiOnly("😂😂😂😂"));
        Assert.Equal(4, EmojiSequences.CountEmoji("😂😂😂😂"));
        Assert.Equal(40, EmojiSequences.EmojiOnlyImageSize(4));
        Assert.Equal(40, EmojiSequences.EmojiOnlyImageSize(10));
    }

    // ------------------------------------------------------------------
    // E15-E17: mixed content classification
    // ------------------------------------------------------------------

    [Fact]
    public void E15_TextPlusEmoji_IsMixedContent()
    {
        Assert.False(EmojiSequences.IsEmojiOnly("Hello 😂"));
        Assert.False(EmojiSequences.IsEmojiOnly("Chào mọi người 👋"));
        Assert.False(EmojiSequences.IsEmojiOnly("Hôm nay vui quá 😂😂"));
        Assert.Equal(2, EmojiSequences.CountEmoji("Hôm nay vui quá 😂😂"));
    }

    [Fact]
    public void E16_EmojiPlusPunctuation_IsMixedContent()
    {
        Assert.False(EmojiSequences.IsEmojiOnly("😂!"));
        Assert.False(EmojiSequences.IsEmojiOnly("123 😂"));
        Assert.False(EmojiSequences.IsEmojiOnly("😂 haha"));
    }

    [Fact]
    public void E17_WhitespaceSeparatedEmoji_IsEmojiOnly()
    {
        // Spaces and line breaks between emoji do NOT count as text.
        Assert.True(EmojiSequences.IsEmojiOnly("👍 ❤️ 🔥"));
        Assert.True(EmojiSequences.IsEmojiOnly("😂\n😂\n😂"));
        Assert.Equal(3, EmojiSequences.CountEmoji("👍 ❤️ 🔥"));
    }

    // ------------------------------------------------------------------
    // E18-E19: multi-code-point sequences count as ONE emoji
    // ------------------------------------------------------------------

    [Fact]
    public void E18_ZwjSequence_CountsAsOneEmoji()
    {
        // ❤️‍🔥 (heart on fire): heart + VS16 + ZWJ + fire — one
        // complete sequence, never split into its base emoji.
        string heartOnFire = "\u2764\uFE0F\u200D\uD83D\uDD25";

        Assert.True(EmojiSequences.IsEmojiOnly(heartOnFire));
        Assert.Equal(1, EmojiSequences.CountEmoji(heartOnFire));

        var segments = EmojiSequences.Parse(heartOnFire);
        var emoji = segments.Where(s => s.IsEmoji).ToList();
        Assert.Single(emoji);
        Assert.Equal(heartOnFire, emoji[0].Text);
    }

    [Fact]
    public void E19_FlagSequence_CountsAsOneEmoji()
    {
        // 🇻🇳 (Vietnam): two regional indicators — one flag, one emoji.
        string vietnamFlag = "\uD83C\uDDFB\uD83C\uDDF3";

        Assert.True(EmojiSequences.IsEmojiOnly(vietnamFlag));
        Assert.Equal(1, EmojiSequences.CountEmoji(vietnamFlag));

        var segments = EmojiSequences.Parse(vietnamFlag);
        var emoji = segments.Where(s => s.IsEmoji).ToList();
        Assert.Single(emoji);
        Assert.Equal(vietnamFlag, emoji[0].Text);
    }

    [Fact]
    public void KeycapSequence_CountsAsOneEmoji()
    {
        // 1️⃣ (keycap one): digit + VS16 + U+20E3 — one sequence.
        string keycap = "1\uFE0F\u20E3";

        Assert.True(EmojiSequences.IsEmojiOnly(keycap));
        Assert.Equal(1, EmojiSequences.CountEmoji(keycap));
    }

    [Fact]
    public void SkinToneModifierTail_StaysOutOfCatalogMatch()
    {
        // The reduced catalog intentionally carries NO skin-tone
        // variants (M7-04 scope: do not restore them). A base emoji
        // followed by a skin-tone modifier is therefore NOT a
        // catalog sequence: the base must not be matched alone with
        // the modifier left dangling — the whole cluster stays text
        // (safe fallback), and the message is not emoji-only.
        string thumbsMedium = "\uD83D\uDC4D\uD83C\uDFFD";

        Assert.False(EmojiSequences.IsEmojiOnly(thumbsMedium));

        var segments = EmojiSequences.Parse(thumbsMedium);
        string rejoined = string.Concat(segments.Select(s => s.Text));
        Assert.Equal(thumbsMedium, rejoined);
        Assert.DoesNotContain(segments, s => s.IsEmoji);
    }

    // ------------------------------------------------------------------
    // E20: unknown emoji — safe fallback, content preserved
    // ------------------------------------------------------------------

    [Fact]
    public void E20_UnknownEmoji_FallsBackToText_PreservingContent()
    {
        // An emoji absent from the catalog must NOT crash, NOT
        // partially substitute an image, and NOT lose content: it
        // stays an intact text segment with its exact Unicode.
        // The packaged catalog covers the full RGI set, so a truly
        // unknown "emoji" is exercised with a private-use code point
        // (U+E000 — never a catalog key, still a valid char).
        string unknown = "\uE000";

        var segments = EmojiSequences.Parse("x " + unknown + " y");

        string rejoined = string.Concat(segments.Select(s => s.Text));
        Assert.Equal("x " + unknown + " y", rejoined);
        Assert.False(EmojiSequences.IsEmojiOnly(unknown));
    }

    [Fact]
    public void VariationSelector_IsNeverNormalizedAway()
    {
        // ❤️ (heart + VS16) and ❤ (bare heart) are DIFFERENT
        // sequences — the parser must preserve the VS16 exactly.
        string withVs = "\u2764\uFE0F";
        string bare = "\u2764";

        var withVsSegments = EmojiSequences.Parse(withVs);
        var bareSegments = EmojiSequences.Parse(bare);

        Assert.Equal(withVs, string.Concat(withVsSegments.Select(s => s.Text)));
        Assert.Equal(bare, string.Concat(bareSegments.Select(s => s.Text)));
    }

    // ------------------------------------------------------------------
    // Order preservation and round-trip integrity (§4/§6)
    // ------------------------------------------------------------------

    [Fact]
    public void MixedContent_PreservesExactOrderAndContent()
    {
        string message = "Chào 👋 mọi người 😂😂 test 🇻🇳!";

        var segments = EmojiSequences.Parse(message);

        // Rejoining every segment reproduces the original byte-for-byte
        // (no normalization, no dropped whitespace, no reordering).
        Assert.Equal(message, string.Concat(segments.Select(s => s.Text)));

        // The emoji are recognized in order: 👋 😂 😂 🇻🇳.
        var emojiTexts = segments.Where(s => s.IsEmoji)
            .Select(s => s.Text).ToList();
        Assert.Equal(new[] { "👋", "😂", "😂", "\uD83C\uDDFB\uD83C\uDDF3" }, emojiTexts);
    }

    [Fact]
    public void MultilineEmojiOnly_WithTrailingNewline_IsEmojiOnly()
    {
        Assert.True(EmojiSequences.IsEmojiOnly("😂😂\n"));
        Assert.False(EmojiSequences.IsEmojiOnly("😂😂\nhello"));
    }

    [Fact]
    public void EmptyAndWhitespace_AreNotEmojiOnly()
    {
        Assert.False(EmojiSequences.IsEmojiOnly(null));
        Assert.False(EmojiSequences.IsEmojiOnly(""));
        Assert.False(EmojiSequences.IsEmojiOnly("   "));
        Assert.False(EmojiSequences.IsEmojiOnly("\n\n"));
        Assert.Equal(0, EmojiSequences.EmojiOnlyImageSize(0));
    }

    [Fact]
    public void LongestMatchWins_NoShorterPrefixInsideLongerSequence()
    {
        // A ZWJ family sequence must not be counted as its base emoji
        // plus separate joined members.
        string family = "\uD83D\uDC68\u200D\uD83D\uDC69\u200D\uD83D\uDC66";

        Assert.Equal(1, EmojiSequences.CountEmoji(family));
        Assert.True(EmojiSequences.IsEmojiOnly(family));
    }
}

