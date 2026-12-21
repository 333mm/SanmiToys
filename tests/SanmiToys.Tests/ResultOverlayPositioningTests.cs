using System.Windows;
using SanmiToys.Modules.SnapTrans.Views;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// SnapTrans の <see cref="ResultOverlay"/> における画面端見切れ防止・タスクバー回避・
/// マルチモニタ負座標・上下自動反転・最大サイズ算出ロジックの単体テスト。
/// </summary>
public class ResultOverlayPositioningTests
{
    [Fact]
    public void CalculateClampedPosition_ClampsRightAndBottomEdgesToWorkArea()
    {
        // フルHD・下部タスクバー 48px のワークエリア
        var workArea = new Rect(0, 0, 1920, 1032);

        var (left, top) = ResultOverlay.CalculateClampedPosition(
            left: 1750,
            top: 900,
            width: 360,
            height: 220,
            workArea: workArea,
            marginX: 10,
            marginY: 10);

        Assert.Equal(1920 - 360 - 10, left);
        Assert.Equal(1032 - 220 - 10, top);
        Assert.True(left + 360 <= workArea.Right - 10);
        Assert.True(top + 220 <= workArea.Bottom - 10);
    }

    [Fact]
    public void CalculateClampedPosition_SupportsNegativeCoordinatesOnSecondaryMonitors()
    {
        // プライマリの左上に配置されたサブモニタ
        var workArea = new Rect(-1920, -1080, 1920, 1032);

        // 内側の負座標はそのまま保持されること（以前の Math.Max(10, ...) の回帰防止）
        var (insideLeft, insideTop) = ResultOverlay.CalculateClampedPosition(
            left: -1200,
            top: -700,
            width: 300,
            height: 150,
            workArea: workArea,
            marginX: 10,
            marginY: 10);

        Assert.Equal(-1200, insideLeft);
        Assert.Equal(-700, insideTop);

        // 左端・上端オーバーフロー時は負のワークエリア境界内へクランプされること
        var (clampedLeft, clampedTop) = ResultOverlay.CalculateClampedPosition(
            left: -2000,
            top: -1200,
            width: 300,
            height: 150,
            workArea: workArea,
            marginX: 10,
            marginY: 10);

        Assert.Equal(-1910, clampedLeft);
        Assert.Equal(-1070, clampedTop);
    }

    [Fact]
    public void CalculateClampedPosition_RespectsLeftAndTopTaskbar()
    {
        var workArea = new Rect(64, 48, 1856, 1032);

        var (left, top) = ResultOverlay.CalculateClampedPosition(
            left: 20,
            top: 10,
            width: 300,
            height: 140,
            workArea: workArea,
            marginX: 10,
            marginY: 10);

        Assert.Equal(74, left);
        Assert.Equal(58, top);
    }

    [Fact]
    public void CalculateClampedPosition_WhenWindowExceedsWorkArea_KeepsTopLeftVisible()
    {
        var workArea = new Rect(0, 0, 400, 300);

        var (left, top) = ResultOverlay.CalculateClampedPosition(
            left: 200,
            top: 180,
            width: 500,
            height: 400,
            workArea: workArea,
            marginX: 10,
            marginY: 10);

        Assert.Equal(10, left);
        Assert.Equal(10, top);
    }

    [Fact]
    public void CalculateAnchoredPosition_PrefersBelowWhenEnoughSpaceExists()
    {
        var workArea = new Rect(0, 0, 1920, 1032);
        var anchor = new Rect(200, 100, 260, 60); // bottom = 160

        var (left, top) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchor,
            windowWidth: 320,
            windowHeight: 180,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: true);

        Assert.Equal(200, left);
        Assert.Equal(170, top); // 160 + 10
    }

    [Fact]
    public void CalculateAnchoredPosition_FlipsAboveWhenBelowWouldClip()
    {
        var workArea = new Rect(0, 0, 1920, 1032);
        var anchor = new Rect(1500, 880, 280, 60); // bottom = 940

        var (left, top) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchor,
            windowWidth: 420,
            windowHeight: 200,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: true);

        // 右端は見切れないよう左へシフト
        Assert.Equal(1920 - 420 - 10, left);
        // 下側は入らないため選択範囲の上側 (880 - 200 - 10 = 670) へ反転
        Assert.Equal(670, top);
    }

    [Fact]
    public void CalculateAnchoredPosition_WhenNeitherSideFitsCompletely_PicksSideWithMoreSpaceAndClamps()
    {
        var workArea = new Rect(0, 0, 1280, 720);
        // 上側に広い余白があるアンカー
        var anchorLower = new Rect(100, 420, 200, 260); // above space: 400, below space: 20

        var (_, topLower) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchorLower,
            windowWidth: 300,
            windowHeight: 450,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: true);

        Assert.Equal(10, topLower);

        // 下側に広い余白があるアンカー
        var anchorUpper = new Rect(100, 40, 200, 200); // above space: 20, below space: 460

        var (_, topUpper) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchorUpper,
            windowWidth: 300,
            windowHeight: 500,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: true);

        Assert.Equal(720 - 500 - 10, topUpper);
    }

    [Fact]
    public void CalculateAnchoredPosition_PreferAbove_FlipsBelowNearTopEdge()
    {
        var workArea = new Rect(0, 0, 1920, 1032);
        var anchor = new Rect(400, 30, 180, 40); // top = 30, bottom = 70

        var (left, top) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchor,
            windowWidth: 320,
            windowHeight: 160,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: false);

        Assert.Equal(400, left);
        Assert.Equal(80, top); // 上側に入らないため下側へ反転 (70 + 10)
    }

    [Fact]
    public void CalculateAnchoredPosition_HandlesNegativeSecondaryMonitorRightBottomCorner()
    {
        var workArea = new Rect(-1920, 0, 1920, 1040);
        var anchor = new Rect(-120, 920, 100, 80); // right = -20, bottom = 1000

        var (left, top) = ResultOverlay.CalculateAnchoredPosition(
            anchorRect: anchor,
            windowWidth: 360,
            windowHeight: 200,
            workArea: workArea,
            marginX: 10,
            marginY: 10,
            gapY: 10,
            preferBelow: true);

        Assert.Equal(0 - 360 - 10, left);   // -370
        Assert.Equal(920 - 200 - 10, top);  // 710
    }

    [Fact]
    public void CalculateMaxOverlayDimensions_StandardMonitor_UsesDefaultLimits()
    {
        var (maxW, maxH, maxScrollH) = ResultOverlay.CalculateMaxOverlayDimensions(1920, 1032);

        Assert.Equal(600, maxW);
        Assert.Equal(500, maxH);
        Assert.Equal(350, maxScrollH);
    }

    [Fact]
    public void CalculateMaxOverlayDimensions_CompactOrHighDpiMonitor_ClampsDimensionsAndKeepsToolbarSpace()
    {
        // 例: 狭い画面や高DPIスケール時（DIP 480x360）
        var (maxW, maxH, maxScrollH) = ResultOverlay.CalculateMaxOverlayDimensions(480, 360);

        Assert.Equal(460, maxW);
        Assert.Equal(340, maxH);
        Assert.Equal(252, maxScrollH); // 340 - 88 (縦積み案Cの余白・区切り線・ボタン領域) = 252
        Assert.True(maxScrollH < maxH);
    }

    [Theory]
    [InlineData(null, 600, true)]
    [InlineData("", 600, true)]
    [InlineData("Hello world", 600, true)]
    [InlineData("こんにちは、世界！", 600, true)]
    [InlineData("短い翻訳結果なら横並びピルで表示します。", 600, true)]
    [InlineData("Line 1\nLine 2", 600, false)]
    [InlineData("Line 1\r\nLine 2", 600, false)]
    [InlineData("This is a very long translated English sentence that clearly exceeds the horizontal compact pill threshold.", 600, false)]
    [InlineData("画面上のあらゆるテキストを矩形選択またはダブルクリックで素早く翻訳できます。", 600, false)]
    [InlineData("OK", 280, false)] // 狭幅モニタでは短文でも縦積みにフォールバック
    public void ShouldUseHorizontalLayout_EvaluatesDisplayWidthNewlinesAndMonitorWidth(
        string? text, double availableWidthDip, bool expectedHorizontal)
    {
        Assert.Equal(expectedHorizontal, ResultOverlay.ShouldUseHorizontalLayout(text, availableWidthDip));
    }

    [Fact]
    public void CalculateMaxOverlayDimensions_TinyWorkArea_DoesNotProduceInvalidValues()
    {
        var (maxW, maxH, maxScrollH) = ResultOverlay.CalculateMaxOverlayDimensions(100, 80);

        Assert.True(maxW >= 120);
        Assert.True(maxH >= 100);
        Assert.True(maxScrollH >= 40);
    }
}
