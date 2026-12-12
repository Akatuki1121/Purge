using System.Linq;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.ComponentModel;
using System.Threading;
using Purge;
using Purge.Localization;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Purge.UI;

/// <summary>
/// アプリ一覧表示・アンインストール実行の最小画面。
/// ロジックは Purge.Core (AppInventory, AppUninstaller, OperationLog, ResidueScanner) にすべて委譲する。
///
/// 画面遷移方針: メインの流れは「アプリを選ぶ→アンインストール→(自動提案で)残存物スキャン」の1本道にし、
/// 選択と無関係な孤児候補スキャンはメニュー「ツール」からのみ呼び出す。
/// 一括アンインストール(Pro)ボタンは複数選択時のみ表示し、初心者向けの通常フローを邪魔しないようにする。
/// </summary>
public partial class MainWindow : FluentWindow
{
    private readonly OperationLog _log = App.SharedLog;
    private readonly AppInventory _inventory;
    private readonly AppUninstaller _uninstaller;
    private readonly ResidueScanner _scanner;
    private readonly OrphanDetector _orphanDetector;
    private readonly OrphanExclusionStore _orphanExclusions;
    private ICollectionView? _appView;
    private int _totalAppCount;
    private CancellationTokenSource? _scanCts;

    private void ApplyLanguageMenuState()
    {
        LanguageAutoMenuItem.IsChecked = Loc.Preference == AppLanguage.Auto;
        LanguageJapaneseMenuItem.IsChecked = Loc.Preference == AppLanguage.Japanese;
        LanguageEnglishMenuItem.IsChecked = Loc.Preference == AppLanguage.English;
    }

    private void OnLanguageChanged()
    {
        ApplyLanguageMenuState();

        // XAML の {loc:Loc ...} は LocalizationSource が更新するが、
        // コードから直接 Text/Content を設定している箇所はここで再描画する。
        if (_appView != null)
        {
            UpdateAppCount();
            UpdateEmptyState();
        }

        DryRunToggle_Changed(this, new RoutedEventArgs());
        UpdateProButton();

        if (LicenseState.IsProUnlocked)
        {
            BatchUninstallButton.Content = Loc.T("Btn_BatchUninstall");
        }

        if (UpdateAvailableBorder.Visibility == Visibility.Visible && _pendingUpdateTag != null)
        {
            ShowUpdateBanner(_pendingUpdateTag, _pendingUpdateMsiUrl);
        }
    }

    private void LanguageAutoMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Loc.SetPreference(AppLanguage.Auto);
        ApplyLanguageMenuState();
    }

    private void LanguageJapaneseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Loc.SetPreference(AppLanguage.Japanese);
        ApplyLanguageMenuState();
    }

    private void LanguageEnglishMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Loc.SetPreference(AppLanguage.English);
        ApplyLanguageMenuState();
    }

    public MainWindow()
    {
        InitializeComponent();
        Title = BuildInfo.AppTitle;
        MainTitleBar.Title = BuildInfo.AppTitle;
        Loc.LanguageChanged += OnLanguageChanged;
        ApplyLanguageMenuState();
        _inventory = new AppInventory(_log);
        _uninstaller = new AppUninstaller(_log);
        _scanner = new ResidueScanner(_log);
        _orphanExclusions = new OrphanExclusionStore();
        _orphanDetector = new OrphanDetector(_log, _orphanExclusions);

        if (!ElevationChecker.IsRunningAsAdministrator())
        {
            ElevationWarningBorder.Visibility = Visibility.Visible;
            _log.Warning("Startup", "管理者権限で実行されていません。MFT検索系の機能は失敗します。");
        }

        if (LicenseState.IsProUnlocked)
        {
            BatchUninstallButton.Content = Loc.T("Btn_BatchUninstall");
        }

        UpdateProButton();

        AppListView.SelectionChanged += AppListView_SelectionChanged;

        // バックグラウンドの更新チェックがコンストラクタより先に完了していた場合(通常はまず
        // 無いが将来的な実行順序変更に備え)と、これから完了する場合の両方に対応する。
        if (App.AvailableUpdateTag != null)
        {
            ShowUpdateBanner(App.AvailableUpdateTag, App.AvailableUpdateMsiUrl);
        }
        App.UpdateAvailable += OnUpdateAvailable;
        Closed += (_, _) => App.UpdateAvailable -= OnUpdateAvailable;

        // 列幅をウィンドウ幅に追従させる(固定幅だと縮小時に列が見切れ、拡大時に右側が空く)。
        // 先頭のアイコン列はnull=固定幅、以降はアプリ名・バージョン・発行元・場所の伸縮比率。
        GridViewColumnSizer.AttachAutoSize(AppListView, new double?[] { null, 34, 13, 24, 29 });

        // 横ホイール(チルトホイール)とShift+ホイールでの横スクロールを有効化。
        HorizontalScrollSupport.AttachToWindow(this);
        HorizontalScrollSupport.AttachShiftWheel(AppListView);

        // 安全モードの初期状態は、前回ユーザーが切り替えた状態(バージョン更新後も引き継がれる)を復元する。
        // 保存が無い初回はオン。代入で Checked/Unchecked が発火し、バッジ表示の更新まで行われる。
        DryRunToggle.IsChecked = SafeModeSettingsStore.Load();

        LoadApps();
    }

    /// <summary>
    /// ドライラン切り替え時、トグルの状態だけでなく色付きバッジでも
    /// 「安全モードか実際に削除するモードか」をひと目で分かるようにする。
    ///
    /// 注意: XAMLでToggleSwitchにIsChecked="True"を指定していると、InitializeComponent()の
    /// 実行中(=このウィンドウのコンストラクタの途中)にCheckedイベントが発火する。
    /// その時点ではDryRunStatusBadge等のフィールドがまだnullのままのため、ここで参照すると
    /// NullReferenceExceptionで即クラッシュする。そのためnullガードを入れて安全に抜ける。
    /// </summary>
    private void DryRunToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (DryRunStatusBadge == null || DryRunStatusText == null)
        {
            return;
        }

        bool dryRun = DryRunToggle.IsChecked == true;

        // 切り替えた状態は設定へ保存し、次回起動時・バージョン更新後も同じ状態で始める。
        SafeModeSettingsStore.Save(dryRun);

        if (dryRun)
        {
            DryRunStatusBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E6F4EA"));
            DryRunStatusText.Text = Loc.T("Badge_Safe");
            DryRunStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E7B34"));
        }
        else
        {
            DryRunStatusBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FDECEA"));
            DryRunStatusText.Text = Loc.T("Badge_Live");
            DryRunStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C62828"));
        }
    }

    private string _sortColumn = "DisplayName";
    private bool _sortAscending = true;

    private static readonly string[] AppSortTieBreakers =
    {
        "DisplayName",
        "PublisherDisplay",
        "DisplayVersion",
        "InstallLocation",
        "InstallSizeBytes"
    };

    private void AppListView_ColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.GridViewColumnHeader header ||
            header.Tag is not string propertyName ||
            _appView == null)
        {
            return;
        }

        if (string.Equals(_sortColumn, propertyName, StringComparison.Ordinal))
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = propertyName;
            _sortAscending = true;
        }

        ApplyAppSort(_sortColumn, _sortAscending);
    }

    private void ApplyAppSort(string propertyName, bool ascending)
    {
        if (_appView == null)
        {
            return;
        }

        _sortColumn = propertyName;
        _sortAscending = ascending;
        _appView.SortDescriptions.Clear();

        var direction = ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        _appView.SortDescriptions.Add(new SortDescription(propertyName, direction));

        // 同値の行も毎回同じ順序にし、一覧が不必要に入れ替わらないようにする。
        foreach (var tieBreaker in AppSortTieBreakers)
        {
            if (!string.Equals(tieBreaker, propertyName, StringComparison.Ordinal))
            {
                _appView.SortDescriptions.Add(new SortDescription(tieBreaker, ListSortDirection.Ascending));
            }
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        LoadApps();
    }

    /// <summary>
    /// アプリ一覧の読み込みを表示の段で分ける。
    /// 1段目: レジストリ読み取り(112件規模で数百ms〜要することがある)をバックグラウンドスレッドで行い、
    /// UIスレッドを一切ブロックせず、Win32アプリ分を先に表示する。
    /// 2段目: MSIX/AppX分は PowerShell の起動を伴い数秒規模になり得るため、完了を待たず、
    /// 取得でき次第レジストリ分へマージする(重複する名前は除く)。
    /// アイコン抽出・発行元補完(いずれも1件あたり数十ms、100件超だと合計で数秒規模)も
    /// バックグラウンドで行い、完了したものから順にUIへ反映する。
    /// これによりウィンドウ表示(UAC承認直後)からアプリ一覧が見えるまでの体感待ち時間を最小化する。
    /// </summary>
    private async void LoadApps()
    {
        CountText.Text = Loc.T("Count_Loading");
        EmptyStateText.Text = Loc.T("Empty_Loading");
        EmptyStatePanel.Visibility = Visibility.Visible;

        var registryApps = await Task.Run(() => _inventory.GetRegistryInstalledApps());
        var items = new System.Collections.ObjectModel.ObservableCollection<AppListItem>(
            registryApps.Select(a => new AppListItem(a)));
        _totalAppCount = items.Count;
        _appView = CollectionViewSource.GetDefaultView(items);
        _appView.Filter = FilterApp;
        ApplyAppSort("DisplayName", ascending: true);
        AppListView.ItemsSource = _appView;
        UpdateAppCount();
        UpdateEmptyState();
        RefreshLogView();

        // サイズ計測はアイコン・発行元の補完と並行して進める。
        StartInstallSizeScan(items);

        // アイコン・発行元の補完は裏で進め、Store分の取得と並行させる。
        var resolveTask = ResolveIconsAndPublishers(items.ToList());

        var knownNames = new HashSet<string>(
            items.Select(i => i.DisplayName), StringComparer.OrdinalIgnoreCase);
        var storeApps = await Task.Run(() => _inventory.GetStoreInstalledApps(knownNames));
        if (storeApps.Count > 0)
        {
            var storeItems = storeApps.Select(a => new AppListItem(a)).ToList();
            foreach (var storeItem in storeItems)
            {
                items.Add(storeItem);
            }

            _totalAppCount = items.Count;
            UpdateAppCount();
            UpdateEmptyState();

            // マージ分もサイズ計測とアイコン・発行元の補完の対象にする。
            StartInstallSizeScan(storeItems);
            await ResolveIconsAndPublishers(storeItems);
        }

        await resolveTask;
    }

    /// <summary>
    /// アイコン抽出と発行元補完をバックグラウンドで全件分行う。
    /// 完了したものから順に各項目がUIへ反映する。
    /// </summary>
    private static Task ResolveIconsAndPublishers(IReadOnlyList<AppListItem> items)
    {
        return Task.Run(() =>
        {
            foreach (var item in items)
            {
                item.ResolveIcon();
                // 発行元がレジストリ未登録の場合、exe/dllのCompanyNameで補完する(発行元が空欄になる問題への対策)
                item.ResolvePublisher();
            }
        });
    }

    /// <summary>
    /// インストール先フォルダーのサイズをバックグラウンドで計測する。
    /// $MFT 索引（ドライブごとに1回構築）→ 実走査 → レジストリの EstimatedSize の順に試し、
    /// 一覧表示を待たせず、重複パスは1回だけ測る。
    /// </summary>
    private void StartInstallSizeScan(IReadOnlyList<AppListItem> items)
    {
        // 計測対象のフォルダーをアプリごとに決める。InstallLocation が使えない場合は
        // UninstallString / DisplayIcon から本体フォルダーを導出する。
        var targets = items
            .Select(item => (Item: item, Path: NormalizeInstallLocation(item.InstallLocation)
                ?? NormalizeInstallLocation(InstallDirectoryDeriver.Derive(item.App))))
            .ToArray();
        var paths = targets
            .Where(target => target.Path != null)
            .Select(target => target.Path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var view = _appView;
        _ = Task.Run(() =>
        {
            var sizes = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            // 第1段: $MFT 索引。ドライブごとに1回だけ構築し、引けるフォルダーは即座に確定する。
            // ACL で読めないサブフォルダーがあっても全体が不明にならないのが実走査との違い。
            var unresolvedPaths = new List<string>();
            foreach (var driveGroup in paths.GroupBy(path => Path.GetPathRoot(path) ?? string.Empty))
            {
                var index = MftSizeIndex.TryBuild(driveGroup.Key, _log);
                foreach (var path in driveGroup)
                {
                    var size = index?.GetFolderSizeBytes(path);
                    if (size.HasValue)
                    {
                        sizes[path] = size.Value;
                    }
                    else
                    {
                        unresolvedPaths.Add(path);
                    }
                }
            }

            // 第2段: 索引で引けなかった分だけ、従来の実走査で測る。
            Parallel.ForEach(
                unresolvedPaths,
                new ParallelOptions { MaxDegreeOfParallelism = 2 },
                path =>
                {
                    var size = InstallDirectorySizeCalculator.CalculateBytes(path);
                    if (size.HasValue)
                    {
                        sizes[path] = size.Value;
                    }
                });

            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                foreach (var (item, path) in targets)
                {
                    // 第3段: それでも実測できない場合は、レジストリの EstimatedSize を最後の手がかりにする。
                    long? bytes = path != null && sizes.TryGetValue(path, out var measured)
                        ? measured
                        : item.App.EstimatedSizeBytes;
                    item.SetInstallSize(bytes);
                }

                // サイズ確定後に1回だけ再評価し、サイズ列でのソートも反映する。
                if (ReferenceEquals(_appView, view))
                {
                    view?.Refresh();
                }
            }));
        });
    }

    private static string? NormalizeInstallLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(path.Trim());
            var normalizedPath = Path.TrimEndingDirectorySeparator(fullPath);
            var driveRoot = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(fullPath) ?? string.Empty);

            // Uninstall レジストリがアプリ固有ではない親フォルダーを返す場合、
            // その中の全アプリを同じ巨大なサイズとして表示しないよう「不明」にする。
            var genericLocations = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Common Files")
            }
            .Where(location => !string.IsNullOrWhiteSpace(location))
            .Select(location => Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (string.Equals(normalizedPath, driveRoot, StringComparison.OrdinalIgnoreCase) ||
                genericLocations.Contains(normalizedPath))
            {
                return null;
            }

            return fullPath;
        }
        catch
        {
            return null;
        }
    }

    private bool FilterApp(object item)
    {
        if (item is not AppListItem app)
        {
            return false;
        }

        var query = SearchTextBox?.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return new[] { app.DisplayName, app.DisplayVersion, app.Publisher, app.InstallLocation }
            .Any(value => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void SearchTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _appView?.Refresh();
        UpdateAppCount();
    }

    private void UpdateAppCount()
    {
        if (_appView == null)
        {
            return;
        }

        var visibleCount = _appView.Cast<object>().Count();
        CountText.Text = visibleCount == _totalAppCount
            ? Loc.F("Count_Total", _totalAppCount)
            : Loc.F("Count_Filtered", visibleCount, _totalAppCount);
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_appView == null)
        {
            return;
        }

        var visibleCount = _appView.Cast<object>().Count();
        EmptyStatePanel.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateText.Text = _totalAppCount == 0
            ? Loc.T("Empty_None")
            : Loc.T("Empty_NoMatch");
    }

    /// <summary>
    /// 複数選択されたときだけ一括アンインストールボタンを表示する。
    /// 単一選択/未選択の通常フローでは隠しておき、初心者を混乱させない。
    /// </summary>
    private void AppListView_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        BatchUninstallButton.Visibility = AppListView.SelectedItems.Count >= 2
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppListView.SelectedItem is not AppListItem selectedItem)
        {
            MessageBox.Show(Loc.T("Msg_SelectApp"), Loc.T("Common_NotSelected"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var selectedApp = selectedItem.App;

        bool dryRun = DryRunToggle.IsChecked == true;

        if (!dryRun)
        {
            var confirm = MessageBox.Show(
                Loc.F("Msg_ConfirmUninstall", selectedApp.DisplayName),
                Loc.T("Common_Confirm"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                RefreshLogView();
                return;
            }
        }

        var result = _uninstaller.ExecuteUninstall(selectedApp, dryRun);
        RefreshLogView();

        MessageBox.Show(Loc.F("Msg_UninstallResult", result), Loc.T("Title_Uninstall"), MessageBoxButton.OK, MessageBoxImage.Information);

        if (!dryRun)
        {
            LoadApps();
        }

        // アンインストール完了後、確認を挟まずそのまま残存物スキャンへ移行する
        // (以前は「スキャンしますか？」の確認ダイアログを挟んでいたが、
        // アンインストール後に残存物を確認するのは既定の流れなので、都度尋ねる必要はないと判断)
        await RunResidueScanAsync(selectedApp.DisplayName, packageFamilyName: selectedApp.PackageFamilyName);
    }

    /// <summary>
    /// 残存物スキャンの共通処理。単体アンインストール後の自動提案からも、
    /// 一括アンインストール後からも呼べるよう独立したメソッドにしている。
    /// </summary>
    private async Task RunResidueScanAsync(string appName, bool silentIfEmpty = false, string? packageFamilyName = null)
    {
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        CancelScanButton.Visibility = Visibility.Visible;
        ScanStatusText.Text = Loc.T("Scan_Preparing");

        try
        {
            var progress = new Progress<ScanProgress>(value =>
            {
                ScanStatusText.Text = $"{value.Category}: {value.CurrentItem}";
            });
            var results = await Task.Run(() =>
                _scanner.ScanAll(appName, includeMftSearch: false,
                    cancellationToken: _scanCts.Token, progress: progress, packageFamilyName: packageFamilyName), _scanCts.Token);

            RefreshLogView();

            if (results.Count == 0)
            {
                if (!silentIfEmpty)
                {
                    MessageBox.Show(Loc.T("Msg_NoResidue"), Loc.T("Title_ScanResult"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            var residueWindow = new ResidueWindow(appName, results, _log,
                () => _scanner.ScanAll(appName, includeMftSearch: false, packageFamilyName: packageFamilyName))
            {
                Owner = this,
            };
            residueWindow.ShowDialog();
            RefreshLogView();
        }
        catch (OperationCanceledException)
        {
            _log.Info("ResidueScan", "残存物スキャンをキャンセルしました", appName);
            RefreshLogView();
        }
        catch (System.Exception ex)
        {
            new CrashReportWindow(_log.BuildErrorReport(ex)) { Owner = this }.ShowDialog();
        }
        finally
        {
            _scanCts?.Dispose();
            _scanCts = null;
            CancelScanButton.Visibility = Visibility.Collapsed;
            ScanStatusText.Text = Loc.T("Scan_Idle");
        }
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        ScanStatusText.Text = Loc.T("Scan_Cancelling");
    }

    /// <summary>
    /// 対応アプリ不明フォルダのスキャン: 特定アプリの選択は不要(システム全体を横断走査するため)。
    /// メニュー「ツール」からのみ呼び出される、選択操作から独立した機能。
    /// MFT検索+exe/dllメタデータチェックを含む重い処理のため、UIスレッドをブロックしないよう別スレッドで実行する。
    /// </summary>
    private async void ScanOrphanButton_Click(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        var originalContent = button.Content;

        try
        {
            // スキャンはMFT検索を含み数十秒かかることがあるため、進行中であることを
            // 明示してボタンの二重押しを防ぐ(押せたかどうか分からない、という指摘への対応)。
            button.IsEnabled = false;
            button.Content = Loc.T("Btn_FindOrphansBusy");
            ScanStatusText.Text = Loc.T("Scan_Searching");
            Mouse.OverrideCursor = Cursors.Wait;

            var apps = _inventory.GetInstalledApps();

            var orphans = await Task.Run(() =>
                _orphanDetector.DetectOrphans("C", apps, includeExecutableMetadataCheck: true));

            RefreshLogView();

            if (orphans.Count == 0)
            {
                ScanStatusText.Text = Loc.T("Scan_SearchDoneNone");
                MessageBox.Show(Loc.T("Msg_NoOrphans"), Loc.T("Title_SearchResult"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ScanStatusText.Text = Loc.F("Scan_SearchDone", orphans.Count);

            var orphanWindow = new OrphanWindow(orphans, _log, _orphanExclusions,
                () => _orphanDetector.DetectOrphans("C", _inventory.GetInstalledApps(), includeExecutableMetadataCheck: true))
            {
                Owner = this,
            };
            orphanWindow.ShowDialog();
            RefreshLogView();
        }
        catch (System.Exception ex)
        {
            ScanStatusText.Text = Loc.T("Scan_SearchFailed");
            new CrashReportWindow(_log.BuildErrorReport(ex)) { Owner = this }.ShowDialog();
        }
        finally
        {
            Mouse.OverrideCursor = null;
            button.IsEnabled = true;
            button.Content = originalContent;
        }
    }

    /// <summary>
    /// 複数アプリの一括アンインストール(Pro機能)。複数選択時のみボタンが表示される。
    /// LicenseState.IsProUnlockedがfalseの間は案内のみ表示して実行しない。
    /// (開発者ローカルフラグにより自分自身は常に利用可能 — LicenseState参照)
    /// </summary>
    private async void BatchUninstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (!LicenseState.IsProUnlocked)
        {
            var purchaseConfirm = MessageBox.Show(
                Loc.T("Msg_BatchProPrompt"),
                Loc.T("Common_ProFeature"), MessageBoxButton.YesNo, MessageBoxImage.Information);

            if (purchaseConfirm == MessageBoxResult.Yes)
            {
                try
                {
                    LicenseState.OpenPurchasePage();
                }
                catch (System.Exception ex)
                {
                    _log.Warning("Purchase", "購入ページを開けなかった", ex.Message);
                }
            }
            return;
        }

        var selectedApps = AppListView.SelectedItems.Cast<AppListItem>().Select(i => i.App).ToList();
        if (selectedApps.Count == 0)
        {
            return;
        }

        bool dryRun = DryRunToggle.IsChecked == true;

        if (!dryRun)
        {
            var names = string.Join("\n", selectedApps.Select(a => Loc.F("List_Bullet", a.DisplayName)));
            var confirm = MessageBox.Show(
                $"以下の{selectedApps.Count}件を一括でアンインストールします。\n\n{names}\n\nよろしいですか？",
                Loc.T("Common_Confirm"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        BatchUninstallButton.IsEnabled = false;
        var originalContent = BatchUninstallButton.Content;
        BatchUninstallButton.Content = Loc.T("Btn_BatchUninstalling");

        try
        {
            int successCount = 0, failCount = 0, dryRunCount = 0;
            var successApps = new List<InstalledApp>();

            foreach (var app in selectedApps)
            {
                var result = await Task.Run(() => _uninstaller.ExecuteUninstall(app, dryRun));
                switch (result)
                {
                    case UninstallResult.Success:
                        successCount++;
                        successApps.Add(app);
                        break;
                    case UninstallResult.DryRun:
                        dryRunCount++;
                        break;
                    default:
                        failCount++;
                        break;
                }
                RefreshLogView();
            }

            var summary = dryRun
                ? Loc.F("Msg_CheckDone", dryRunCount)
                : Loc.F("Msg_BatchDone", successCount, failCount);
            MessageBox.Show(summary, Loc.T("Title_BatchResult"), MessageBoxButton.OK, MessageBoxImage.Information);

            if (!dryRun)
            {
                LoadApps();

                // アンインストール成功したアプリの残存物を順次スキャン(見つかったもののみ表示)
                foreach (var app in successApps)
                {
                    await RunResidueScanAsync(app.DisplayName, silentIfEmpty: true);
                }
            }
        }
        finally
        {
            BatchUninstallButton.IsEnabled = true;
            BatchUninstallButton.Content = originalContent;
        }
    }

    /// <summary>
    /// ツール自身の完全削除。確認を2段階(通常確認+入力確認)にすることで誤操作を防ぐ。
    /// 呼び出し後はプロセスをすぐに終了させる(batが自分のPIDの終了を待っているため)。
    /// </summary>
    private void SelfUninstallButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm1 = MessageBox.Show(
            Loc.T("Msg_SelfUninstallConfirm1"),
            Loc.T("Common_Confirm"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm1 != MessageBoxResult.Yes) return;

        var confirm2 = MessageBox.Show(
            Loc.T("Msg_SelfUninstallConfirm2"),
            Loc.T("Title_FinalConfirm"), MessageBoxButton.YesNo, MessageBoxImage.Stop);
        if (confirm2 != MessageBoxResult.Yes) return;

        SelfUninstaller.BeginSelfUninstall(_log);
        Application.Current.Shutdown();
    }

    private void RefreshLogView()
    {
        var lines = _log.GetRecent(200);
        LogText.Text = string.Join("\n", lines);
    }

    /// <summary>
    /// 操作ログ全文をクリップボードにコピーする。範囲選択ではなくワンクリックで確実にコピーできるようにする。
    /// </summary>
    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        // Issue #28対応でヘッダーをHeaderTemplate(DataTemplate)化したため、内部のButtonに
        // x:Nameでは直接アクセスできなくなった。senderから取得する。
        var button = (System.Windows.Controls.Button)sender;

        if (string.IsNullOrEmpty(LogText.Text))
        {
            return;
        }

        Clipboard.SetText(LogText.Text);
        button.Content = Loc.T("Common_Copied");

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = System.TimeSpan.FromSeconds(1.5),
        };
        timer.Tick += (_, _) =>
        {
            button.Content = Loc.T("Common_Copy");
            timer.Stop();
        };
        timer.Start();
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }

    private void AboutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var versionText = BuildInfo.VersionText;
        var latestChangelogEntry = GetLatestChangelogEntry();

        var message = Loc.F("Msg_About", versionText);

        if (!string.IsNullOrWhiteSpace(latestChangelogEntry))
        {
            message += Loc.F("Msg_AboutChangelog", latestChangelogEntry);
        }

        MessageBox.Show(message, Loc.T("Title_About"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 埋め込みリソース化されたCHANGELOG.mdから、先頭(最新)バージョンのセクションのみを抽出する。
    /// 取得・パースに失敗した場合は空文字を返し、呼び出し側で説明文のみの表示にフォールバックする。
    /// </summary>
    private static string GetLatestChangelogEntry()
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("Purge.UI.CHANGELOG.md");
            if (stream is null) return string.Empty;

            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd()
                .Replace("\r\n", "\n")
                .Split('\n');

            var sb = new System.Text.StringBuilder();
            var headingCount = 0;

            foreach (var line in lines)
            {
                if (line.StartsWith("## "))
                {
                    headingCount++;
                    if (headingCount > 1) break; // 2つ目の見出しに到達したら最新セクション分は終わり
                    continue; // 見出し自体(バージョン番号)は本文に含めない
                }

                if (headingCount == 1 && !string.IsNullOrWhiteSpace(line))
                {
                    sb.AppendLine(line.TrimStart('-', ' '));
                }
            }

            return sb.ToString().TrimEnd();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void ReportBugMenuItem_Click(object sender, RoutedEventArgs e)
    {
        new BugReportWindow(_log)
        {
            Owner = this,
        }.ShowDialog();
    }

    private void TutorialMenuItem_Click(object sender, RoutedEventArgs e)
    {
        new TutorialWindow
        {
            Owner = this,
        }.ShowDialog();
    }

    private void RestoreBackupMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("Dlg_RestoreTitle"),
            Filter = Loc.T("Dlg_RestoreFilter"),
            InitialDirectory = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Purge", "RemovalBackups"),
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var confirm = MessageBox.Show(
            "選択したバックアップからファイル・フォルダ・レジストリを復元します。\n" +
            "既存のファイルやレジストリ値は上書きされる場合があります。\n\n実行しますか？",
            Loc.T("Title_Restore"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var restored = new RemovalRestoreService(_log).Restore(dialog.FileName);
            MessageBox.Show(Loc.F("Msg_RestoreDone", restored), Loc.T("Title_RestoreDone"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshLogView();
        }
        catch (System.Exception ex)
        {
            new CrashReportWindow(_log.BuildErrorReport(ex)) { Owner = this }.ShowDialog();
        }
    }

    /// <summary>
    /// 起動中に手動で更新を確認する(#86)。新バージョンが見つかった場合は、起動時チェックと同じく
    /// App.UpdateAvailable経由で更新バナーが(閉じていても再度)表示されるため、ここでは表示しない。
    /// </summary>
    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var result = await App.CheckForUpdatesAsync();
        _log.Info("UpdateCheck", $"手動の更新確認: {result}");

        switch (result)
        {
            case UpdateCheckResult.UpToDate:
                var current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
                MessageBox.Show(this, Loc.F("Msg_UpToDate", current), Loc.T("Title_CheckUpdate"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            case UpdateCheckResult.Failed:
                MessageBox.Show(this, Loc.T("Msg_UpdateCheckFailed"), Loc.T("Title_CheckUpdate"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
            case UpdateCheckResult.AlreadyRunning:
                MessageBox.Show(this, Loc.T("Msg_UpdateChecking"), Loc.T("Title_CheckUpdate"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                break;
        }
    }

    /// <summary>
    /// メイン画面右上に常設した「Proにアップグレード」ボタン。
    /// 以前は「その他」メニューの奥にしかPro導線がなく気づかれにくかったため、
    /// 常に見える位置に配置した(Pro解放済みの場合はコンストラクタでVisibility.Collapsedにする)。
    /// </summary>
    private void ProUpgradeButton_Click(object sender, RoutedEventArgs e)
    {
        OpenLicenseWindowAndRefresh();
    }

    private void OpenLicenseWindowAndRefresh()
    {
        new LicenseWindow
        {
            Owner = this,
        }.ShowDialog();

        // ライセンス状態が変わった可能性があるため、関連するUIの表示を更新する
        BatchUninstallButton.Content = LicenseState.IsProUnlocked
            ? Loc.T("Btn_BatchUninstall")
            : Loc.T("Btn_BatchUninstallPro");
        UpdateProButton();
    }

    /// <summary>
    /// 右上のライセンスボタン(#94)。無料版は「Proにアップグレード」、Pro版は「Pro ✓」(押すとライセンス画面)。
    /// </summary>
    private void UpdateProButton()
    {
        bool pro = LicenseState.IsProUnlocked;
        ProUpgradeButton.Content = Loc.T(pro ? "Btn_LicensePro" : "Btn_UpgradePro");
        ProUpgradeButton.Appearance = pro
            ? Wpf.Ui.Controls.ControlAppearance.Secondary
            : Wpf.Ui.Controls.ControlAppearance.Primary;
    }

    /// <summary>
    /// App.UpdateAvailableイベントのハンドラ。App.xaml.cs側でUIスレッドから呼ばれることが
    /// 保証されているため、ここではDispatcher対応は不要。
    /// </summary>
    private void OnUpdateAvailable(string tag, string? msiUrl)
    {
        ShowUpdateBanner(tag, msiUrl);
    }

    /// <summary>
    /// 新バージョン通知バナーを表示する。本アプリは管理者権限起動が前提のため、
    /// 更新のたびに必ずUAC同意が要り完全な自動更新はできない。そのため「気づいたら
    /// ユーザー自身がダウンロード・実行する」半自動方式とし、起動やその後の操作を
    /// 一切妨げない控えめな通知に留める。
    /// </summary>
    private void ShowUpdateBanner(string tag, string? msiUrl)
    {
        UpdateAvailableText.Text = Loc.F("Upd_Available", tag);
        _pendingUpdateTag = tag;
        _pendingUpdateMsiUrl = msiUrl;

        // assetsからMSIが見つからなかった場合(命名規則変更等)は、ダウンロードではなく
        // Releasesページを開くボタンに切り替える(URLが完全に無いよりは救済になる)。
        UpdateDownloadButton.Content = msiUrl != null ? Loc.T("Btn_Download") : Loc.T("Btn_OpenReleases");

        UpdateAvailableBorder.Visibility = Visibility.Visible;
    }

    private string? _pendingUpdateTag;
    private string? _pendingUpdateMsiUrl;

    /// <summary>
    /// 「ダウンロード」ボタン押下時の処理。
    /// MSIのURLが取得できている場合はアプリ内でダウンロードし、完了後にインストーラーを
    /// 起動するかユーザーに確認する。取得できていない場合はRelasesページをブラウザで開く。
    /// </summary>
    private async void UpdateDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdateMsiUrl == null)
        {
            LicenseState.OpenUrl("https://github.com/Akatuki1121/Purge/releases/latest");
            return;
        }

        var originalContent = UpdateDownloadButton.Content;
        UpdateDownloadButton.IsEnabled = false;
        UpdateDismissButton.IsEnabled = false;

        try
        {
            var progress = new Progress<double?>(p =>
            {
                UpdateDownloadButton.Content = p.HasValue
                    ? Loc.F("Upd_DownloadingPercent", p.Value)
                    : Loc.T("Upd_Downloading");
            });

            var msiPath = await UpdateDownloader.DownloadAsync(_pendingUpdateMsiUrl, progress);

            var result = MessageBox.Show(
                $"バージョン {_pendingUpdateTag} のダウンロードが完了しました。\n\n" +
                "今すぐインストーラーを起動しますか?\n" +
                "(インストール中はPurgeを終了する必要があります。管理者権限の確認が表示されます)",
                Loc.T("Title_DownloadDone"), MessageBoxButton.YesNo, MessageBoxImage.Information);

            if (result == MessageBoxResult.Yes)
            {
                UpdateDownloader.LaunchInstaller(msiPath);
                Close();
            }
            else
            {
                // 「後で」を選んだ場合、次回もダウンロードから促せるようバナーは維持しつつ
                // ボタンだけ元に戻す(再ダウンロードは避けたいが、パスを覚えておく必要はない。
                // 次回ダウンロード実行時はUpdateDownloader側で同名ファイルの再利用に任せる)。
                UpdateDownloadButton.Content = Loc.T("Btn_LaunchInstaller");
                UpdateDownloadButton.IsEnabled = true;
                UpdateDismissButton.IsEnabled = true;
                _downloadedMsiPath = msiPath;
                UpdateDownloadButton.Click -= UpdateDownloadButton_Click;
                UpdateDownloadButton.Click += UpdateLaunchButton_Click;
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"アップデートのダウンロードに失敗しました。\n\n{ex.Message}\n\n" +
                "手動でRelasesページからダウンロードしてください。",
                Loc.T("Title_DownloadFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateDownloadButton.Content = originalContent;
        }
        finally
        {
            UpdateDownloadButton.IsEnabled = true;
            UpdateDismissButton.IsEnabled = true;
        }
    }

    private string? _downloadedMsiPath;

    /// <summary>
    /// ダウンロード済みMSIの起動だけを行うハンドラ。「後で」を選んだ後にボタンを押した場合用。
    /// </summary>
    private void UpdateLaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadedMsiPath == null) return;
        UpdateDownloader.LaunchInstaller(_downloadedMsiPath);
        Close();
    }

    private void UpdateDismissButton_Click(object sender, RoutedEventArgs e)
    {
        // 「後で」は今回のセッション中だけ非表示にする(次回起動時はまた表示される)。
        // 恒久的な非表示設定は現状持たない。
        UpdateAvailableBorder.Visibility = Visibility.Collapsed;
    }
}
