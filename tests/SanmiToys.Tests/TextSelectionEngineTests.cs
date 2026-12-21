using System.Windows;
using SanmiToys.Core.Helpers;
using SanmiToys.Modules.SnapTrans.Services;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// <see cref="TextSelectionEngine"/> の非破壊 UIA 補助ロジックおよび
/// Discord 等のトリプルクリック時に混入する末尾ツールバー除去ロジックの単体テスト。
/// </summary>
public class TextSelectionEngineTests
{
    [Fact]
    public void SanitizeSelectionText_DiscordJapaneseTripleClickNoise_StripsEntireToolbarAndTrailingMention()
    {
        string raw = string.Join("\n",
        [
            "これはDiscordのテストメッセージです。",
            "👍",
            "リアクションを追加",
            "❤️",
            "リアクションを追加",
            "🎉",
            "リアクションを追加",
            "翻訳",
            "リアクションを追加",
            "リアクションを追加",
            "返信",
            "返信",
            "転送",
            "転送",
            "その他",
            "その他",
            "返信にジャンプ",
            "@reficious"
        ]);

        string? result = TextSelectionEngine.SanitizeSelectionText(raw);
        Assert.Equal("これはDiscordのテストメッセージです。", result);
    }

    [Fact]
    public void SanitizeSelectionText_DiscordOnlyToolbarNoise_ReturnsNull()
    {
        string raw = string.Join("\n",
        [
            "👍",
            "リアクションを追加",
            "❤️",
            "リアクションを追加",
            "🎉",
            "リアクションを追加",
            "翻訳",
            "リアクションを追加",
            "リアクションを追加",
            "返信",
            "返信",
            "転送",
            "転送",
            "その他",
            "その他",
            "返信にジャンプ",
            "@reficious"
        ]);

        string? result = TextSelectionEngine.SanitizeSelectionText(raw);
        Assert.Null(result);
    }

    [Fact]
    public void SanitizeSelectionText_DiscordEnglishTripleClickNoise_StripsToolbar()
    {
        string raw = string.Join("\n",
        [
            "Hello everyone, please check this update.",
            "👍",
            "Add Reaction",
            "❤️",
            "Add Reaction",
            "Reply",
            "Reply",
            "Forward",
            "Forward",
            "More",
            "More",
            "Jump to reply",
            "@someone"
        ]);

        string? result = TextSelectionEngine.SanitizeSelectionText(raw);
        Assert.Equal("Hello everyone, please check this update.", result);
    }

    [Fact]
    public void SanitizeSelectionText_MultiLineDiscordMessage_PreservesAllBodyLines()
    {
        string raw = string.Join("\r\n",
        [
            "1行目の本文です。",
            "2行目の本文です。",
            "👍",
            "リアクションを追加",
            "返信",
            "返信",
            "転送",
            "転送",
            "その他",
            "その他"
        ]);

        string? result = TextSelectionEngine.SanitizeSelectionText(raw);
        Assert.Equal("1行目の本文です。\n2行目の本文です。", result);
    }

    [Fact]
    public void SanitizeSelectionText_DuplicatedActionLabelsWithoutAddReaction_StripsCluster()
    {
        string raw = string.Join("\n",
        [
            "Meeting starts at 3 PM.",
            "返信",
            "返信",
            "転送",
            "転送",
            "その他",
            "その他"
        ]);

        string? result = TextSelectionEngine.SanitizeSelectionText(raw);
        Assert.Equal("Meeting starts at 3 PM.", result);
    }

    [Fact]
    public void SanitizeSelectionText_NormalMessagesWithActionWordsOrEmojis_ArePreserved()
    {
        string normal1 = "翻訳結果を確認しました。\n返信をお待ちしております。";
        Assert.Equal(normal1, TextSelectionEngine.SanitizeSelectionText(normal1));

        string normal2 = "お疲れ様です！\n🎉\n👍";
        Assert.Equal(normal2, TextSelectionEngine.SanitizeSelectionText(normal2));

        string normal3 = "ボタン名は\nリアクションを追加\nです。";
        Assert.Equal(normal3, TextSelectionEngine.SanitizeSelectionText(normal3));
    }

    [Fact]
    public void SanitizeSelectionText_RemovesInvisibleZeroWidthChars_PreservesZwjEmoji()
    {
        string raw = "\uFEFFHello\u200B world\u200C 👨‍💻";
        Assert.Equal("Hello world 👨‍💻", TextSelectionEngine.SanitizeSelectionText(raw));
    }

    [Theory]
    [InlineData("👍", true)]
    [InlineData("❤️", true)]
    [InlineData("🎉", true)]
    [InlineData("👍🏻", true)]
    [InlineData("👨‍💻", true)]
    [InlineData("123", false)]
    [InlineData("翻訳", false)]
    [InlineData("Hello!", false)]
    [InlineData("a❤️", false)]
    [InlineData("", false)]
    public void IsStandaloneEmojiLine_ClassifiesCorrectly(string line, bool expected)
    {
        Assert.Equal(expected, TextSelectionEngine.IsStandaloneEmojiLine(line));
    }

    [Fact]
    public void BuildSamplePoints_DragReturnsEndMidStart_MultiClickReturnsEndOnly()
    {
        var start = new NativeMethods.POINT { X = 100, Y = 200 };
        var end = new NativeMethods.POINT { X = 300, Y = 240 };

        var dragPoints = TextSelectionEngine.BuildSamplePoints(start, end, isMultiClick: false);
        Assert.Equal(3, dragPoints.Length);
        Assert.Equal(end.X, dragPoints[0].X);
        Assert.Equal(200, dragPoints[1].X);
        Assert.Equal(220, dragPoints[1].Y);
        Assert.Equal(start.X, dragPoints[2].X);

        var multiPoints = TextSelectionEngine.BuildSamplePoints(start, end, isMultiClick: true);
        Assert.Single(multiPoints);
        Assert.Equal(end.X, multiPoints[0].X);

        var samePoints = TextSelectionEngine.BuildSamplePoints(start, start, isMultiClick: false);
        Assert.Single(samePoints);
    }

    [Theory]
    [InlineData(1.0, 8)]
    [InlineData(1.25, 10)]
    [InlineData(1.5, 12)]
    [InlineData(2.0, 16)]
    public void CalculateMinDragDistancePx_ScalesWithDpi(double scaleX, int expectedPx)
    {
        Assert.Equal(expectedPx, TextSelectionEngine.CalculateMinDragDistancePx(scaleX));
    }

    [Fact]
    public void IsPointCloseToAnyRect_FiltersStaleSelectionsAndKeepsMissingRects()
    {
        var start = new NativeMethods.POINT { X = 100, Y = 100 };
        var end = new NativeMethods.POINT { X = 260, Y = 120 };

        Assert.True(TextSelectionEngine.IsPointCloseToAnyRect(start, end, [new Rect(110, 95, 140, 24)], paddingPx: 40));
        Assert.False(TextSelectionEngine.IsPointCloseToAnyRect(start, end, [new Rect(800, 600, 140, 24)], paddingPx: 40));
        Assert.True(TextSelectionEngine.IsPointCloseToAnyRect(start, end, [Rect.Empty], paddingPx: 40));
    }

    [Fact]
    public void JoinSelectionTexts_SkipsEmptySegmentsAndJoinsWithNewline()
    {
        string joined = TextSelectionEngine.JoinSelectionTexts(["", "  First line  ", "   ", null, "Second line"]);
        Assert.Equal("First line\nSecond line", joined);
    }
}
