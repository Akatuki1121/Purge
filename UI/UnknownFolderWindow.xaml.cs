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
    public partial class UnknownFolderWindow : FluentWindow
    {
        private readonly OperationLog _log;
        private readonly ResidueRemover _remover;
        private readonly RemovalBackupWriter _backupWriter;
        private readonly RemovalRestoreService _restorer;
        private readonly UnknownFolderExclusionStore _exclusions;
        private readonly Func<List<UnknownFolderCandidate>>? _rescanFunc;

        private List<SelectableUnknownFolderCandidate> _items = new();
        private ICollectionView _view = null!;

        /// <summary>削除が完了した項目の記録。CSV出力の結果列に含めるため保持する。</summary>
        private readonly List<SelectableUnknownFolderCandidate> _removedResults = new();

        /// <summary>失敗理由を再スキャン後の同じ項目へ引き継ぐための控え(キー: フルパス)。</summary>
        private readonly Dictionary<string, string> _failureReasons = new();

        private string? _lastBackupManifestPath;
        private bool _isBusy;

        public UnknownFolderWindow(List<UnknownFolderCandidate> candidates, OperationLog log,
            UnknownFolderExclusionStore? exclusions = null, Func<List<UnknownFolderCandidate>>? rescanFunc = null)
        {
            InitializeComponent();
            _log = log;
            _remover = new ResidueRemover(_log);
            _backupWriter = new RemovalBackupWriter(_log);
            _restorer = new RemovalRestoreService(_log);
            _exclusions = exclusions ?? new UnknownFolderExclusionStore();
            _rescanFunc = rescanFunc;

            // 列幅をウィンドウ幅に追従させ、横ホイールでの横スクロールも有効化する。
            // 列順: フォルダ名/場所/サイズ/ファイル数/最終更新/フルパス/理由。
            GridViewColumnSizer.AttachAutoSize(UnknownFolderListView,
                new double?[] { 16, 14, 7, 7, 18, 22, 16 });
            HorizontalScrollSupport.AttachToWindow(this);
            HorizontalScrollSupport.AttachShiftWheel(UnknownFolderListView);

            RescanButton.IsEnabled = _rescanFunc != null;
            BuildItems(candidates);
            InitializeSafeMode();
        }

        /// <summary>
        /// スキャン結果から表示用の項目を組み直す。区分の順(おすすめ→要確認)に並べ、
        /// 前回の失敗理由があれば同じ項目へ引き継ぐ。
        /// </summary>
        private void BuildItems(List<UnknownFolderCandidate> candidates)
        {
            _items = candidates
                .Select(candidate =>
                {
                    var selectable = new SelectableUnknownFolderCandidate(candidate);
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
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SelectableUnknownFolderCandidate.GroupText)));
            UnknownFolderListView.ItemsSource = _view;

            UpdateTitle();
            UpdateEmptyState();
        }

        private void UpdateTitle()
        {
            TitleText.Text = Loc.F("UnknownFolder_Title", _items.Count);
        }

        private void UpdateEmptyState()
        {
            // 空の時は列見出しだけの一覧を残さず、空表示だけを見せる(見出しとの重なり防止)。
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UnknownFolderListView.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>結果や案内はダイアログではなく画面内の結果欄に出す。</summary>
        private void ShowResult(string text)
        {
            ResultText.Text = text;
            ResultText.Visibility = Visibility.Visible;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private bool IsSafeMode => DryRunToggle.IsChecked == true;

        private void InitializeSafeMode()
        {
            // 最後に使ったモードを引き継ぐ。保存が無い初めての起動は安全モードから始める。
            // 保存先は %LocalAppData%\Purge\settings.json で、MSIの更新後も消えない。
            DryRunToggle.IsChecked = SafeModeSettingsStore.Load();
            UpdateSafeModeBadge();
        }

        private void DryRunToggle_Changed(object sender, RoutedEventArgs e)
        {
            // XAMLのIsChecked="True"でInitializeComponent()中に発火する分は、部品がまだ無いため抜ける。
            // ここで保存すると、保存済みの実行モードを安全モードで上書きしてしまう。
            if (DryRunStatusBadge == null || DryRunStatusText == null)
            {
                return;
            }

            SafeModeSettingsStore.Save(IsSafeMode);
            UpdateSafeModeBadge();
        }

        private void UpdateSafeModeBadge()
        {
            if (DryRunStatusBadge == null || DryRunStatusText == null)
            {
                return;
            }

            DryRunStatusBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    IsSafeMode ? "#E6F4EA" : "#FDECEA"));
            DryRunStatusText.Text = Loc.T(IsSafeMode ? "Badge_Safe" : "Badge_Live");
            DryRunStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    IsSafeMode ? "#1E7B34" : "#C62828"));
        }

        private List<SelectableUnknownFolderCandidate> GetSelectedItems()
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
                ShowResult(Loc.T("Msg_SelectToOpen"));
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
                    _log.Warning("UnknownFolderReview", "エクスプローラーで開けなかった", $"{item.FullPath}: {ex.Message}");
                }
            }
        }

        private async void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                return;
            }

            var selected = GetSelectedItems();
            if (selected.Count == 0)
            {
                ShowResult(Loc.T("Msg_SelectToDelete"));
                return;
            }

            bool dryRun = IsSafeMode;

            // 複数選択の一括削除はPro機能。無料版では1件ずつ削除してもらう。
            // 安全モードの確認は実際には消えないため、無料版でも複数選択で試せる。
            if (!dryRun && selected.Count > 1 && !LicenseState.IsProUnlocked)
            {
                var purchaseConfirm = MessageBox.Show(
                    Loc.F("Msg_UnknownFolderBatchPro", selected.Count),
                    Loc.T("Common_ProFeatureAlt"), MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (purchaseConfirm == MessageBoxResult.Yes)
                {
                    LicenseState.OpenPurchasePage();
                }
                return;
            }

            // 削除前の確認は挟まない。その代わり、実際に消す場合は控え(バックアップ)を必ず作り、
            // 削除直後に「戻す」から復元できるようにする。控えを作れなければ削除しない。
            // 安全モードでは控えも作らず、消える予定だけを確かめる。
            if (!dryRun)
            {
                string manifestPath;
                try
                {
                    manifestPath = _backupWriter.Write(selected.Select(ToResidueItem).ToList());
                }
                catch (Exception ex)
                {
                    ShowResult(Loc.F("Msg_PreBackupFailed", ex.Message));
                    return;
                }

                _lastBackupManifestPath = manifestPath;
                _log.Info("UnknownFolderBackup", "削除前バックアップを作成", manifestPath);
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
                ShowResult(Loc.F("Msg_CheckDone", dryRunCount));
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

            var resultLines = new List<string>
            {
                Loc.F("UnknownFolder_ResultSummary", deletedCount, goneCount, failCount),
            };
            resultLines.AddRange(selected
                .Where(i => i.LastResult == RemovalResult.Failed
                    || i.LastResult == RemovalResult.NotSupported)
                .Select(i => Loc.F("UnknownFolder_ResultFailureLine", i.FolderName,
                    string.IsNullOrWhiteSpace(i.FailureReason) ? Loc.T("Result_Failed") : i.FailureReason)));
            ShowResult(string.Join(Environment.NewLine, resultLines));
            UndoButton.Visibility = Visibility.Visible;

            // 削除後は自動で再スキャンし、残りが無いことをこの画面で確かめる。
            // 再スキャン手段が無い場合は、削除結果で更新済みの一覧と空表示がその確認になる。
            await RescanAsync();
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
                ShowResult(Loc.F("Msg_RestoreDone", restored));
            }
            catch (Exception ex)
            {
                ShowResult(ex.Message);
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
        /// 対応アプリ不明フォルダを再スキャンし、一覧を差し替える。画面を閉じずに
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
                ResultText.Text = Loc.T("UnknownFolder_Rescanning");
                ResultText.Visibility = Visibility.Visible;

                var results = await Task.Run(() => _rescanFunc());
                BuildItems(results);

                ResultText.Text = previousResultText;
                ResultText.Visibility = previousResultVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                _log.Error("UnknownFolderDetect", "再スキャンでエラー", ex.Message);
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

        private static ResidueItem ToResidueItem(SelectableUnknownFolderCandidate item) => new()
        {
            Category = ResidueCategory.MftFile,
            Location = item.FullPath,
            Detail = Loc.T("UnknownFolder_DetailDetected"),
        };

        private void ExcludeButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedItems();
            if (selected.Count == 0)
            {
                ShowResult(Loc.T("Msg_SelectToExclude"));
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
            _log.Info("UnknownFolderDetect", "対応アプリ不明フォルダを除外リストに追加", $"{selected.Count}件");
            ShowResult(Loc.F("Msg_ExcludeDone", selected.Count));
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
                Title = Loc.T("Dlg_ExportUnknownFolderTitle"),
                Filter = Loc.T("Dlg_CsvFilter"),
                FileName = $"UnknownFolders_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                // 削除済みの項目も、結果(成功/既に無い/失敗+理由)と一緒に記録へ残す。
                var allItems = _removedResults.Concat(_items).ToList();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T("Csv_UnknownFolderHeader"));
                foreach (var item in allItems)
                {
                    sb.AppendLine($"{EscapeCsv(item.FolderName)},{EscapeCsv(item.LocationDescription)},{EscapeCsv(item.FileCountDisplay)},{EscapeCsv(item.SizeDisplay)},{EscapeCsv(item.LastModifiedDisplay)},{EscapeCsv(item.FullPath)},{EscapeCsv(item.ResultText)}");
                }

                System.IO.File.WriteAllText(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                MessageBox.Show(Loc.F("Msg_ExportUnknownFolderDone", allItems.Count, dialog.FileName),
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
