using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Purge.Localization;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Purge.UI
{
    /// <summary>
    /// 対応アプリ不明フォルダのスキャン結果を一覧表示し、選択した項目のみ削除する画面。
    /// 残存物画面と同じ作法に揃える: 確度は表に出さず「おすすめ(最初から選択済み)」
    /// 「要確認(未選択・理由表示)」の区分で見せ、削除前の確認は挟まず、削除直後に
    /// 「戻す」を出し、失敗した項目だけを理由付きで残す。
    /// 選択はチェックボックス列ではなく、ListView標準の行選択(Ctrl/Shiftで複数選択可)を使い、
    /// 行選択と項目の IsSelected を双方向で結び付ける。
    /// 削除は既存のResidueRemover(MftFileカテゴリ)に委譲し、削除ロジックを一本化する。
    /// </summary>
    public partial class OrphanWindow : FluentWindow
    {
        private readonly OperationLog _log;
        private readonly ResidueRemover _remover;
        private readonly RemovalBackupWriter _backupWriter;
        private readonly RemovalRestoreService _restorer;
        private readonly OrphanExclusionStore _exclusions;
        private readonly Func<List<OrphanCandidate>>? _rescanFunc;

        private List<SelectableOrphanCandidate> _items = new();
        private ICollectionView _view = null!;

        /// <summary>削除が完了した項目の記録。CSV出力の結果列に含めるため保持する。</summary>
        private readonly List<SelectableOrphanCandidate> _removedResults = new();

        /// <summary>失敗理由を再スキャン後の同じ項目へ引き継ぐための控え(キー: フルパス)。</summary>
        private readonly Dictionary<string, string> _failureReasons = new();

        private string? _lastBackupManifestPath;
        private bool _isBusy;

        public OrphanWindow(List<OrphanCandidate> candidates, OperationLog log,
            OrphanExclusionStore? exclusions = null, Func<List<OrphanCandidate>>? rescanFunc = null)
        {
            InitializeComponent();
            _log = log;
            _remover = new ResidueRemover(_log);
            _backupWriter = new RemovalBackupWriter(_log);
            _restorer = new RemovalRestoreService(_log);
            _exclusions = exclusions ?? new OrphanExclusionStore();
            _rescanFunc = rescanFunc;

            // 列幅をウィンドウ幅に追従させ、横ホイールでの横スクロールも有効化する。
            // 列順: フォルダ名/場所/サイズ/ファイル数/最終更新/フルパス/理由。
            GridViewColumnSizer.AttachAutoSize(OrphanListView,
                new double?[] { 16, 14, 7, 7, 18, 22, 16 });
            HorizontalScrollSupport.AttachToWindow(this);
            HorizontalScrollSupport.AttachShiftWheel(OrphanListView);

            RescanButton.IsEnabled = _rescanFunc != null;
            BuildItems(candidates);

            // 安全モードの初期状態は、メイン画面と揃えて保存済みの状態(初回はオン)を復元する。
            DryRunToggle.IsChecked = SafeModeSettingsStore.Load();
        }

        /// <summary>
        /// スキャン結果から表示用の項目を組み直す。区分の順(おすすめ→要確認)に並べ、
        /// 前回の失敗理由があれば同じ項目へ引き継ぐ。
        /// </summary>
        private void BuildItems(List<OrphanCandidate> candidates)
        {
            _items = candidates
                .Select(candidate =>
                {
                    var selectable = new SelectableOrphanCandidate(candidate);
                    if (_failureReasons.TryGetValue(candidate.FullPath, out var reason))
                    {
                        selectable.LastResult = RemovalResult.Failed;
                        selectable.FailureReason = reason;
                    }
                    return selectable;
                })
                .OrderBy(i => i.GroupOrder)
                .ThenBy(i => i.FolderName, StringComparer.CurrentCulture)
                .ToList();

            _view = CollectionViewSource.GetDefaultView(_items);
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SelectableOrphanCandidate.GroupText)));
            OrphanListView.ItemsSource = _view;

            UpdateTitle();
            UpdateEmptyState();
        }

        private void UpdateTitle()
        {
            TitleText.Text = Loc.F("Orphan_Title", _items.Count);
        }

        private void UpdateEmptyState()
        {
            // 空の時は列見出しだけの一覧を残さず、空表示だけを見せる(見出しとの重なり防止)。
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            OrphanListView.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>
        /// ドライラン切り替え時、色付きバッジで安全モードか実行モードかを明示する。
        /// XAMLのIsChecked="True"によりInitializeComponent()実行中にCheckedが発火するため、
        /// バッジ未初期化のnullガードが必須(MainWindowで実際に起きたクラッシュと同種の問題)。
        /// </summary>
        private void DryRunToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (DryRunStatusBadge == null || DryRunStatusText == null)
            {
                return;
            }

            bool dryRun = DryRunToggle.IsChecked == true;

            // メイン画面のトグルと状態を共有するため、切り替えは同じ設定へ保存する。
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

        private List<SelectableOrphanCandidate> GetSelectedItems()
            => _items.Where(i => i.IsSelected).ToList();

        private void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items)
            {
                item.IsSelected = true;
            }
        }

        private void DeselectAllButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items)
            {
                item.IsSelected = false;
            }
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItems();
            if (selected.Count == 0)
            {
                MessageBox.Show(Loc.T("Msg_SelectToOpen"), Loc.T("Common_NotSelected"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            foreach (var item in selected)
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{item.FullPath}\"",
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    _log.Warning("OrphanReview", "エクスプローラーで開けなかった", $"{item.FullPath}: {ex.Message}");
                }
            }
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                return;
            }

            var selected = GetSelectedItems();
            if (selected.Count == 0)
            {
                MessageBox.Show(Loc.T("Msg_SelectToDelete"), Loc.T("Common_NotSelected"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool dryRun = DryRunToggle.IsChecked == true;

            // 複数選択の一括削除はPro機能。無料版では1件ずつ削除してもらう。
            // (テスト実行は無料版でも複数選択で試せるようにして、Pro購入の判断材料にする)
            if (!dryRun && selected.Count > 1 && !LicenseState.IsProUnlocked)
            {
                var purchaseConfirm = MessageBox.Show(
                    Loc.F("Msg_OrphanBatchPro", selected.Count),
                    Loc.T("Common_ProFeatureAlt"), MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (purchaseConfirm == MessageBoxResult.Yes)
                {
                    LicenseState.OpenPurchasePage();
                }
                return;
            }

            // 削除前の確認は挟まない。その代わり、実際に消す場合は控え(バックアップ)を必ず作り、
            // 削除直後に「戻す」から復元できるようにする。
            if (!dryRun)
            {
                string manifestPath;
                try
                {
                    manifestPath = _backupWriter.Write(selected.Select(ToResidueItem).ToList());
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Loc.F("Msg_ManifestFailed", ex.Message),
                        Loc.T("Common_BackupFailed"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _lastBackupManifestPath = manifestPath;
                _log.Info("OrphanBackup", "削除前バックアップを作成", manifestPath);
            }

            int deletedCount = 0, goneCount = 0, failCount = 0, dryRunCount = 0;

            foreach (var item in selected)
            {
                var result = _remover.Remove(ToResidueItem(item), dryRun, out var failureDetail);
                item.LastResult = result;
                switch (result)
                {
                    case RemovalResult.Success:
                        deletedCount++;
                        break;
                    case RemovalResult.AlreadyGone:
                        goneCount++;
                        break;
                    case RemovalResult.DryRun:
                        dryRunCount++;
                        break;
                    default:
                        failCount++;
                        var reason = string.IsNullOrWhiteSpace(failureDetail)
                            ? Loc.T("Result_Failed")
                            : failureDetail;
                        item.FailureReason = reason;
                        _failureReasons[item.FullPath] = reason;
                        break;
                }
            }

            if (dryRun)
            {
                ResultText.Text = Loc.F("Msg_CheckDone", dryRunCount);
                ResultText.Visibility = Visibility.Visible;
                return;
            }

            // 完了した項目は一覧から外し、失敗した項目だけを理由付きで残す。
            // フォルダの削除はその場で完了する(サービスのような削除予定の遅延が無い)ため、
            // 削除結果そのものが「残っていないこと」の確認になる。再確認は再スキャンで行う。
            foreach (var item in selected.Where(i => i.LastResult != RemovalResult.Failed
                        && i.LastResult != RemovalResult.NotSupported))
            {
                _removedResults.Add(item);
                _items.Remove(item);
            }
            _view.Refresh();
            UpdateTitle();
            UpdateEmptyState();

            ResultText.Text = Loc.F("Orphan_ResultSummary", deletedCount, goneCount, failCount);
            ResultText.Visibility = Visibility.Visible;
            UndoButton.Visibility = Visibility.Visible;
        }

        private async void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy || _lastBackupManifestPath == null)
            {
                return;
            }

            try
            {
                var restored = _restorer.Restore(_lastBackupManifestPath);
                ResultText.Text = Loc.F("Msg_RestoreDone", restored);
                ResultText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Loc.T("Common_Error"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _lastBackupManifestPath = null;
            UndoButton.Visibility = Visibility.Collapsed;

            // 戻した物が一覧へ戻るよう、再スキャンして確かめる。
            await RescanAsync();
        }

        private async void RescanButton_Click(object sender, RoutedEventArgs e)
        {
            await RescanAsync();
        }

        private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                await RescanAsync();
            }
        }

        /// <summary>
        /// 孤児候補を再スキャンし、一覧を差し替える。画面を閉じずに
        /// 「残っていないこと」を確かめ直せるようにするための手段。
        /// </summary>
        private async Task RescanAsync()
        {
            if (_rescanFunc == null || _isBusy)
            {
                return;
            }

            SetBusy(true);
            // 再スキャン前の結果表示(削除の3分類)は、終わった後も残すため控えておく。
            var previousResultText = ResultText.Text;
            var previousResultVisible = ResultText.Visibility == Visibility.Visible;
            try
            {
                ResultText.Text = Loc.T("Orphan_Rescanning");
                ResultText.Visibility = Visibility.Visible;

                var results = await Task.Run(() => _rescanFunc());
                BuildItems(results);

                ResultText.Text = previousResultText;
                ResultText.Visibility = previousResultVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                _log.Error("OrphanDetect", "再スキャンでエラー", ex.Message);
                ResultText.Text = ex.Message;
                ResultText.Visibility = Visibility.Visible;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void SetBusy(bool busy)
        {
            _isBusy = busy;
            DeleteButton.IsEnabled = !busy;
            RescanButton.IsEnabled = !busy && _rescanFunc != null;
            SelectAllButton.IsEnabled = !busy;
            DeselectAllButton.IsEnabled = !busy;
            ExportButton.IsEnabled = !busy;
            UndoButton.IsEnabled = !busy;
            OpenFolderButton.IsEnabled = !busy;
            ExcludeButton.IsEnabled = !busy;
        }

        private static ResidueItem ToResidueItem(SelectableOrphanCandidate item) => new()
        {
            Category = ResidueCategory.MftFile,
            Location = item.FullPath,
            Detail = "対応アプリ不明フォルダとして検出",
        };

        private void ExcludeButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItems();
            if (selected.Count == 0)
            {
                MessageBox.Show(Loc.T("Msg_SelectToExclude"), Loc.T("Common_NotSelected"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirm = MessageBox.Show(
                Loc.F("Msg_ConfirmExclude", selected.Count),
                Loc.T("Title_Exclude"), MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (confirm != MessageBoxResult.Yes) return;

            _exclusions.Add(selected.Select(item => item.FullPath));
            foreach (var item in selected)
            {
                _items.Remove(item);
            }
            _view.Refresh();
            UpdateTitle();
            UpdateEmptyState();
            _log.Info("OrphanDetect", "対応アプリ不明フォルダを除外リストに追加", $"{selected.Count}件");
            MessageBox.Show(Loc.F("Msg_ExcludeDone", selected.Count),
                Loc.T("Title_Exclude"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (!LicenseState.IsProUnlocked)
            {
                var purchaseConfirm = MessageBox.Show(
                    Loc.T("Msg_ExportProPrompt"),
                    Loc.T("Common_ProFeature"), MessageBoxButton.YesNo, MessageBoxImage.Information);

                if (purchaseConfirm == MessageBoxResult.Yes)
                {
                    try
                    {
                        LicenseState.OpenPurchasePage();
                    }
                    catch (Exception ex)
                    {
                        _log.Warning("Purchase", "購入ページを開けなかった", ex.Message);
                    }
                }
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.T("Dlg_ExportOrphanTitle"),
                Filter = Loc.T("Dlg_CsvFilter"),
                FileName = $"OrphanFolders_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                // 削除済みの項目も、結果(成功/既に無い/失敗+理由)と一緒に記録へ残す。
                var allItems = _removedResults.Concat(_items).ToList();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T("Csv_OrphanHeader"));
                foreach (var item in allItems)
                {
                    sb.AppendLine($"{EscapeCsv(item.FolderName)},{EscapeCsv(item.LocationDescription)},{EscapeCsv(item.FileCountDisplay)},{EscapeCsv(item.SizeDisplay)},{EscapeCsv(item.LastModifiedDisplay)},{EscapeCsv(item.FullPath)},{EscapeCsv(item.ResultText)}");
                }

                System.IO.File.WriteAllText(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                MessageBox.Show(Loc.F("Msg_ExportOrphanDone", allItems.Count, dialog.FileName),
                    Loc.T("Common_ExportDone"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(Loc.F("Msg_ExportFailed", ex.Message),
                    Loc.T("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static string EscapeCsv(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
    }
}
