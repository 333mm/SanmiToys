using System.Windows.Input;
using SanmiToys.Modules.SnapTrans;
using SanmiToys.Modules.SnapTrans.Views;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// SnapTrans のホットキー入力・保存文字列パース・表示フォーマットの単体テスト。
/// </summary>
public class SnapTransHotkeyTests
{
    [Theory]
    [InlineData("T", true, Key.T)]
    [InlineData("Q", true, Key.Q)]
    [InlineData("t", true, Key.T)]
    [InlineData("F12", true, Key.F12)]
    [InlineData("D0", true, Key.D0)]
    [InlineData("D1", true, Key.D1)]
    [InlineData("0", true, Key.D0)]
    [InlineData("1", true, Key.D1)]
    [InlineData("9", true, Key.D9)]
    [InlineData("NumPad0", true, Key.NumPad0)]
    [InlineData("NumPad5", true, Key.NumPad5)]
    [InlineData("Num0", true, Key.NumPad0)]
    [InlineData("Num5", true, Key.NumPad5)]
    [InlineData("None", false, Key.None)]
    [InlineData("", false, Key.None)]
    [InlineData(null, false, Key.None)]
    public void TryParseHotkeyKey_ParsesDigitNumPadAndStandardKeysWithoutEnumIntCollision(
        string? input, bool expectedSuccess, Key expectedKey)
    {
        bool actualSuccess = SnapTransModule.TryParseHotkeyKey(input, out var actualKey);

        Assert.Equal(expectedSuccess, actualSuccess);
        Assert.Equal(expectedKey, actualKey);
    }

    [Theory]
    [InlineData("D1", "1")]
    [InlineData("d9", "9")]
    [InlineData("NumPad4", "Num4")]
    [InlineData("1", "1")]
    [InlineData("Num4", "Num4")]
    [InlineData("T", "T")]
    public void FormatKeyForDisplay_FormatsDigitsAndNumPadCleanly(string raw, string expectedDisplay)
    {
        Assert.Equal(expectedDisplay, SnapTransSettingsView.FormatKeyForDisplay(raw));
    }

    [Fact]
    public void FormatHotkeyDisplay_FormatsModifiersAndNotSet()
    {
        Assert.Equal("未設定", SnapTransSettingsView.FormatHotkeyDisplay(true, false, false, false, "None", "未設定"));
        Assert.Equal("Ctrl + Shift + T", SnapTransSettingsView.FormatHotkeyDisplay(true, false, true, false, "T", "未設定"));
        Assert.Equal("Alt + Q", SnapTransSettingsView.FormatHotkeyDisplay(false, true, false, false, "Q", "未設定"));
        Assert.Equal("Ctrl + Alt + 1", SnapTransSettingsView.FormatHotkeyDisplay(true, true, false, false, "D1", "未設定"));
        Assert.Equal("Win + Num5", SnapTransSettingsView.FormatHotkeyDisplay(false, false, false, true, "NumPad5", "未設定"));
    }

    [Theory]
    [InlineData(Key.LeftCtrl, true)]
    [InlineData(Key.RightAlt, true)]
    [InlineData(Key.LWin, true)]
    [InlineData(Key.ImeProcessed, true)]
    [InlineData(Key.DeadCharProcessed, true)]
    [InlineData(Key.System, true)]
    [InlineData(Key.None, true)]
    [InlineData(Key.T, false)]
    [InlineData(Key.D1, false)]
    [InlineData(Key.Back, false)]
    public void IsModifierOrPendingKey_IdentifiesNonFinalKeys(Key key, bool expected)
    {
        Assert.Equal(expected, SnapTransSettingsView.IsModifierOrPendingKey(key));
    }
}
