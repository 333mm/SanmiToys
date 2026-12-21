using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using SanmiToys.Core.Interfaces;
using SanmiToys.Core.Services;
using SanmiToys.Host.Services;
using SanmiToys.Host.Views;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace SanmiToys.Host;

public class SanmiToysPageProvider : INavigationViewPageProvider
{
    private readonly List<IToyModule> _modules;
    private readonly Action<string> _navigateAction;
    private readonly Dictionary<Type, object> _pageCache = new();

    public SanmiToysPageProvider(List<IToyModule> modules, Action<string> navigateAction)
    {
        _modules = modules;
        _navigateAction = navigateAction;
    }

    public object? GetPage(Type pageType)
    {
        if (_pageCache.TryGetValue(pageType, out var cached))
        {
            return cached;
        }

        object? newPage = null;
        if (pageType == typeof(DashboardPage))
        {
            newPage = new DashboardPage(_modules, _navigateAction);
        }
        else if (pageType == typeof(GeneralSettingsPage))
        {
            newPage = new GeneralSettingsPage();
        }
        else if (pageType == typeof(FluidDragPage))
        {
            var mod = _modules.Find(m => m.Id == "FluidDrag");
            newPage = mod != null ? new FluidDragPage(mod) : null;
        }
        else if (pageType == typeof(FocusDimmerPage))
        {
            var mod = _modules.Find(m => m.Id == "FocusDimmer");
            newPage = mod != null ? new FocusDimmerPage(mod) : null;
        }
        else if (pageType == typeof(SnapTransPage))
        {
            var mod = _modules.Find(m => m.Id == "SnapTrans");
            newPage = mod != null ? new SnapTransPage(mod) : null;
        }
        else if (pageType == typeof(SwiftVolumePage))
        {
            var mod = _modules.Find(m => m.Id == "SwiftVolume");
            newPage = mod != null ? new SwiftVolumePage(mod) : null;
        }
        else if (pageType == typeof(OmniGlancePage))
        {
            var mod = _modules.Find(m => m.Id == "OmniGlance");
            newPage = mod != null ? new OmniGlancePage(mod) : null;
        }

        if (newPage != null)
        {
            _pageCache[pageType] = newPage;
        }
        return newPage;
    }

    /// <summary>
    /// ウィンドウ非表示時に Dashboard 以外の重い設定ページキャッシュを解放し、常駐メモリを大幅に削減します。
    /// </summary>
    public void ReleaseInactiveSettingsPages()
    {
        var keysToRemove = new List<Type>();
        foreach (var kv in _pageCache)
        {
            if (kv.Key != typeof(DashboardPage))
            {
                keysToRemove.Add(kv.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _pageCache.Remove(key);
        }
    }
}

public partial class MainWindow : FluentWindow
{
    private readonly List<IToyModule> _modules;
    private readonly SanmiToysPageProvider _pageProvider;
    private readonly TrayIconService _trayService;
    private bool _isRealExit = false;

    private bool _hasUpdateAvailable = false;
    private string _latestDetectedVersion = string.Empty;
    private string _updateReleaseUrl = string.Empty;
    private bool _isCheckingOrUpdating = false;
    private UpdateNotificationToastWindow? _updateToastWindow;
    private string _lastToastedVersion = string.Empty;

    public MainWindow(List<IToyModule> modules)
    {
        InitializeComponent();
        _modules = modules;

        _pageProvider = new SanmiToysPageProvider(_modules, NavigateToModule);
        RootNav.SetPageProviderService(_pageProvider);
        RootNav.Navigated += (_, args) =>
        {
            if (args.Page is UIElement pageElement)
            {
                SanmiToys.Core.Helpers.UiAnimationHelper.AnimateEntrance(
                    pageElement,
                    offsetY: 12,
                    fromScale: 0.985,
                    durationMs: 210,
                    useSpringScale: false);
            }
        };

        _trayService = new TrayIconService(_modules, ShowWindow, ExitApplication);

        if (UpdateService.IsStoreMode)
        {
            UpdateBadgeContainer.Visibility = Visibility.Collapsed;
        }
        else
        {
            ResetUpdateBtnToDefault();

            if (UpdateService.Instance.LatestResult is { HasUpdate: true } cached)
            {
                HandleUpdateDetected(cached);
            }

            // 15分間隔で新規リリースの配信を監視し、検知時にデスクトップ通知トースト＆トレイ通知を発火
            UpdateService.Instance.StartPeriodicUpdateCheck(result =>
            {
                Dispatcher.InvokeAsync(() => HandleUpdateDetected(result));
            }, TimeSpan.FromMinutes(15));
        }

        SanmiToys.Core.Services.LocalizationService.Instance.LanguageChanged += () =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (UpdateService.IsStoreMode) return;
                if (_isCheckingOrUpdating) return;
                if (_hasUpdateAvailable)
                {
                    ApplyUpdateAvailableUI();
                }
                else
                {
                    ResetUpdateBtnToDefault();
                }
            });
        };

        this.Loaded += (s, e) =>
        {
            try
            {
                if (RootNav.SelectedItem == null)
                {
                    RootNav.Navigate(typeof(DashboardPage));
                }
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("Host", $"Initial navigation warning: {ex.Message}");
            }
        };

        this.Closing += OnWindowClosing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        SanmiToys.Core.Helpers.DwmCompositionHelper.AttachEarly(this);
        base.OnSourceInitialized(e);
    }

    private void ApplyUpdateAvailableUI()
    {
        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        bool wasHidden = UpdateBadgeContainer.Visibility != Visibility.Visible;
        UpdateBadgeContainer.Visibility = Visibility.Visible;
        if (wasHidden)
        {
            SanmiToys.Core.Helpers.UiAnimationHelper.AnimateEntrance(UpdateBadgeContainer, offsetY: 8, fromScale: 0.92, durationMs: 220);
        }
        DirectUpdateBtn.Appearance = Wpf.Ui.Controls.ControlAppearance.Primary;
        UpdateBtnIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowDownload24;
        UpdateBtnIcon.Visibility = Visibility.Visible;
        UpdateBtnRing.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrEmpty(_latestDetectedVersion))
        {
            UpdateBtnText.Text = string.Format(loc["Nav_UpdateVersion"], _latestDetectedVersion);
            DirectUpdateBtn.ToolTip = string.Format(loc["General_UpdateAvailable"], _latestDetectedVersion);
        }
        else
        {
            UpdateBtnText.Text = loc["Nav_UpdateNow"];
            DirectUpdateBtn.ToolTip = loc["Nav_UpdateNotificationTitle"];
        }
    }

    private void ResetUpdateBtnToDefault()
    {
        UpdateBadgeContainer.Visibility = Visibility.Collapsed;
        DirectUpdateBtn.Appearance = Wpf.Ui.Controls.ControlAppearance.Primary;
        UpdateBtnIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowDownload24;
        UpdateBtnIcon.Visibility = Visibility.Visible;
        UpdateBtnRing.Visibility = Visibility.Collapsed;
        UpdateBtnText.Text = string.Empty;
        DirectUpdateBtn.ToolTip = null;
    }

    private void HandleUpdateDetected(UpdateCheckResult result)
    {
        if (!result.HasUpdate) return;

        _hasUpdateAvailable = true;
        _latestDetectedVersion = result.LatestVersion;
        _updateReleaseUrl = result.ReleaseUrl;

        ApplyUpdateAvailableUI();
        _trayService.SetAvailableUpdate(result.LatestVersion, () =>
        {
            ShowWindow();
            StartDirectUpdateFlow();
        });

        bool notifyEnabled = SanmiToys.Core.Services.SettingsService.Instance.GetGeneralSetting("NotifyOnUpdate", true);
        if (!notifyEnabled) return;
        if (string.Equals(_lastToastedVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase)) return;

        _lastToastedVersion = result.LatestVersion;

        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        string title = loc["Nav_UpdateNotificationTitle"];
        string msg = string.Format(loc["Nav_UpdateNotificationBody"], result.LatestVersion);

        // Windows 11 集中モードや AUMID 制約に左右されないモダンな独自トースト通知を表示 + バルーン通知も併送
        try
        {
            _updateToastWindow?.Close();
        }
        catch { }

        _updateToastWindow = new UpdateNotificationToastWindow(
            result.LatestVersion,
            onUpdateNow: () =>
            {
                ShowWindow();
                StartDirectUpdateFlow();
            });
        _updateToastWindow.Closed += (_, _) => _updateToastWindow = null;
        _updateToastWindow.Show();

        _trayService.ShowBalloonTip(title, msg);
    }

    private void OnGeneralSettingsNavClicked(object sender, RoutedEventArgs e)
    {
        if (RootNav.SelectedItem is not NavigationViewItem selected || selected.TargetPageType != typeof(GeneralSettingsPage))
        {
            NavigateToModule("GeneralSettings");
        }
    }

    private void StartDirectUpdateFlow()
    {
        if (_isCheckingOrUpdating || !_hasUpdateAvailable) return;
        OnDirectUpdateBtnClicked(DirectUpdateBtn, new RoutedEventArgs());
    }

    private async void OnDirectUpdateBtnClicked(object sender, RoutedEventArgs e)
    {
        if (_isCheckingOrUpdating) return;
        if (!_hasUpdateAvailable) return;

        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        _isCheckingOrUpdating = true;
        DirectUpdateBtn.IsEnabled = false;

        try
        {
            // すでに検知済みの更新をワンクリックでダウンロード・適用 / ブラウザオープン
            UpdateBtnIcon.Visibility = Visibility.Collapsed;
            UpdateBtnRing.Visibility = Visibility.Visible;
            UpdateBtnText.Text = loc["Nav_ApplyingUpdate"];

            bool canUseVelopack = UpdateService.Instance.IsVelopackInstalled
                                  && (UpdateService.Instance.LatestResult?.IsVelopack ?? true);
            bool applied = false;

            if (canUseVelopack)
            {
                applied = await UpdateService.Instance.DownloadAndApplyVelopackUpdateAsync(progress =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        UpdateBtnText.Text = string.Format(loc["Nav_UpdatingProgress"], progress);
                    });
                });
            }

            if (!applied)
            {
                // ポータブル版・開発環境・Velopack 適用失敗時は Releases ページを開く
                string url = !string.IsNullOrEmpty(_updateReleaseUrl)
                    ? _updateReleaseUrl
                    : $"https://github.com/{UpdateService.DefaultGitHubRepo}/releases";

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("MainWindow", $"Failed to open release URL: {ex.Message}");
                }

                UpdateBtnText.Text = loc["Nav_ReleasePageOpened"];
                await Task.Delay(3000);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow", $"OnDirectUpdateBtnClicked exception: {ex.Message}");
            UpdateBtnText.Text = loc["Nav_UpdateFailed"];
            await Task.Delay(2500);
        }
        finally
        {
            _isCheckingOrUpdating = false;
            DirectUpdateBtn.IsEnabled = true;
            if (_hasUpdateAvailable)
            {
                ApplyUpdateAvailableUI();
            }
            else
            {
                ResetUpdateBtnToDefault();
            }
        }
    }

    public void ShowWindow()
    {
        this.Show();
        if (this.WindowState == WindowState.Minimized)
        {
            this.WindowState = WindowState.Normal;
        }
        this.Activate();
    }

    public void ExitApplication()
    {
        _isRealExit = true;
        try { _updateToastWindow?.Close(); } catch { }
        _trayService.Dispose();
        foreach (var mod in _modules)
        {
            mod.Stop();
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isRealExit)
        {
            e.Cancel = true;
            this.Hide();
            // 非表示時に重い設定ページのビジュアルツリーキャッシュを解放してからワーキングセットをトリム
            _pageProvider.ReleaseInactiveSettingsPages();
            SanmiToys.Core.Helpers.MemoryTrimHelper.TrimWorkingSetDelayed(1500);
        }
    }

    public void NavigateToModule(string moduleId)
    {
        Type? targetType = moduleId switch
        {
            "FluidDrag" => typeof(FluidDragPage),
            "FocusDimmer" => typeof(FocusDimmerPage),
            "SnapTrans" => typeof(SnapTransPage),
            "SwiftVolume" => typeof(SwiftVolumePage),
            "OmniGlance" => typeof(OmniGlancePage),
            "GeneralSettings" => typeof(GeneralSettingsPage),
            _ => typeof(DashboardPage)
        };

        try
        {
            RootNav.Navigate(targetType);
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("Host", $"NavigateToModule error: {ex.Message}");
        }
    }

    public void RefreshDashboardState()
    {
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (_pageProvider.GetPage(typeof(DashboardPage)) is DashboardPage dp)
                {
                    dp.RefreshState();
                }

                if (RootNav.SelectedItem == null && RootNav.IsLoaded)
                {
                    RootNav.Navigate(typeof(DashboardPage));
                }
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("Host", $"RefreshDashboardState warning: {ex.Message}");
            }
        });
    }

    private void OnSupportHeartBtnClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var supportWin = new SupportWindow
            {
                Owner = this
            };
            supportWin.ShowDialog();
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("Host", $"SupportWindow open error: {ex.Message}");
        }
    }
}

