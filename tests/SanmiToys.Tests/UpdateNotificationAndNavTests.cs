using System;
using System.IO;
using System.Xml.Linq;
using SanmiToys.Core.Services;
using SanmiToys.Host.Services;
using Wpf.Ui.Controls;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// アップデート配信通知およびダッシュボード左下フッターボタン構造の単体テスト。
/// </summary>
public class UpdateNotificationAndNavTests
{
    [Fact]
    public void UpdateService_PublishIfNewUpdate_FiresOncePerVersionAndFiresAgainForNewerVersion()
    {
        var svc = new UpdateService();
        int notifyCount = 0;
        string? lastVer = null;
        svc.UpdateFound += r =>
        {
            notifyCount++;
            lastVer = r.LatestVersion;
        };

        // 更新なしの場合は通知しない
        var noUpdate = new UpdateCheckResult(false, "1.0.0-beta.212", "1.0.0-beta.212", "", "", false);
        Assert.False(svc.PublishIfNewUpdate(noUpdate));
        Assert.Equal(0, notifyCount);

        // 新規バージョン配信時は通知を発火
        var v213 = new UpdateCheckResult(true, "1.0.0-beta.212", "1.0.0-beta.213", "https://example.com/213", "", false, true);
        Assert.True(svc.PublishIfNewUpdate(v213));
        Assert.Equal(1, notifyCount);
        Assert.Equal("1.0.0-beta.213", lastVer);

        // 同一バージョンの再検知では重複通知しない
        Assert.False(svc.PublishIfNewUpdate(v213));
        Assert.Equal(1, notifyCount);

        // さらに新しいバージョンが配信されたら再度通知を発火
        var v214 = new UpdateCheckResult(true, "1.0.0-beta.212", "1.0.0-beta.214", "https://example.com/214", "", false, true);
        Assert.True(svc.PublishIfNewUpdate(v214));
        Assert.Equal(2, notifyCount);
        Assert.Equal("1.0.0-beta.214", lastVer);
    }

    [Fact]
    public void MainWindowXaml_SeparatesUpdateButtonIntoPaneFooterAndWiresGeneralSettingsClick()
    {
        string xamlPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "SanmiToys.Host", "MainWindow.xaml"));
        Assert.True(File.Exists(xamlPath), $"MainWindow.xaml not found at {xamlPath}");

        var doc = XDocument.Load(xamlPath);
        XNamespace ui = "http://schemas.lepo.co/wpfui/2022/xaml";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // UpdateBadgeContainer / DirectUpdateBtn が NavigationView.PaneFooter に配置されていること
        var paneFooter = doc.Descendants(ui + "NavigationView.PaneFooter").SingleOrDefault();
        Assert.NotNull(paneFooter);
        Assert.Contains(paneFooter!.Descendants(), e => (string?)e.Attribute(x + "Name") == "DirectUpdateBtn");

        // FooterMenuItems には NavigationViewItem のみ配置され、Click ハンドラも接続されていること
        var footerMenuItems = doc.Descendants(ui + "NavigationView.FooterMenuItems").SingleOrDefault();
        Assert.NotNull(footerMenuItems);
        var footerChildren = footerMenuItems!.Elements().ToList();
        Assert.Single(footerChildren);
        Assert.Equal(ui + "NavigationViewItem", footerChildren[0].Name);
        Assert.Equal("OnGeneralSettingsNavClicked", (string?)footerChildren[0].Attribute("Click"));
    }

    [Fact]
    public void UpdateToastSymbols_AreValidWpfUiSymbols()
    {
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.ArrowDownload24));
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.ArrowDownload20));
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.Dismiss16));
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ko")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    public void UpdateToastLocalization_ResolvesAcrossAllLanguages(string langCode)
    {
        var loc = new LocalizationService();
        loc.SetTemporaryLanguage(langCode);

        string later = loc["UpdateToast_Later"];
        Assert.False(string.IsNullOrWhiteSpace(later));
        Assert.NotEqual("UpdateToast_Later", later);
    }
}
