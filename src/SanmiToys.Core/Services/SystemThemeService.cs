using System;
using Microsoft.Win32;

namespace SanmiToys.Core.Services;

/// <summary>
/// Windows のシステムテーマ（タスクバー）およびアプリテーマの明暗をイベント駆動でキャッシュ管理するサービス。
/// 定期タイマーごとのレジストリ読み取りを排除し、テーマ変更時のみ再取得します。
/// </summary>
public sealed class SystemThemeService
{
    private const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static readonly Lazy<SystemThemeService> _instance = new(() => new SystemThemeService());

    /// <summary>
    /// <see cref="SystemThemeService"/> のシングルトンインスタンスを取得します。
    /// </summary>
    public static SystemThemeService Instance => _instance.Value;

    private volatile bool _isSystemLightTheme;
    private volatile bool _isAppLightTheme;

    /// <summary>
    /// Windows のテーマ設定が変更されたときに発生します。
    /// </summary>
    public event Action? ThemeChanged;

    /// <summary>
    /// タスクバー／システムシェルがライトテーマかどうかを取得します。
    /// </summary>
    public bool IsSystemLightTheme => _isSystemLightTheme;

    /// <summary>
    /// Windows アプリがライトテーマかどうかを取得します。
    /// </summary>
    public bool IsAppLightTheme => _isAppLightTheme;

    private SystemThemeService()
    {
        RefreshFromRegistry();
        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch
        {
            // 非対話セッションなどでは購読をスキップ
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            bool prevSys = _isSystemLightTheme;
            bool prevApp = _isAppLightTheme;
            RefreshFromRegistry();
            if (prevSys != _isSystemLightTheme || prevApp != _isAppLightTheme)
            {
                ThemeChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// レジストリから最新のテーマ設定を再読み込みします。
    /// </summary>
    public void RefreshFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKey);
            if (key != null)
            {
                _isSystemLightTheme = key.GetValue("SystemUsesLightTheme") is int sysVal && sysVal == 1;
                _isAppLightTheme = key.GetValue("AppsUseLightTheme") is int appVal && appVal == 1;
                return;
            }
        }
        catch
        {
            // レジストリ参照失敗時はダーク既定を維持
        }

        _isSystemLightTheme = false;
        _isAppLightTheme = false;
    }
}
