using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
    /// 残存物スキャン結果を一覧表示し、選択した項目のみ削除する画面。
    /// 確度は表に出さず、「おすすめ(最初から選択済み)」「要確認(未選択・理由表示)」
    /// 「削除処理中(選択対象外)」の区分で見せる。
    /// 削除前の確認は挟まず、削除直後に「戻す」を出し、削除後は自動で再スキャンして
    /// 残りが無いことをこの画面の中で確かめられるようにする。
    /// </summary>
    public partial class ResidueWindow : FluentWindow
    {
        private readonly OperationLog _log;
        private readonly ResidueRemover _remover;
        private readonly RemovalBackupWriter _backupWriter;
        private readonly RemovalRestoreService _restorer;
        private readonly Func<List<ResidueItem>>? _rescanFunc;
        private readonly string _appName;

        private List<SelectableResidueItem> _items = new();
        private ICollectionView _view = null!;

        /// <summary>削除が完了した項目の記録。CSV出力の結果列に含めるため保持する。</summary>
        private readonly List<SelectableResidueItem> _removedResults = new();

        /// <summary>失敗理由を再スキャン後の同じ項目へ引き継ぐための控え(キー: 種別|場所)。</summary>
        private readonly Dictionary<string, string> _failureReasons = new();

        private string? _lastBackupManifestPath;
        private ResidueCategory? _filterCategory;
        private bool _isBusy;

        public ResidueWindow(string appName, List<ResidueItem> residueItems, OperationLog log,
            Func<List<ResidueItem>>? rescanFunc = null)
        {
            InitializeComponent();
            _appName = appName;
            _log = log;
            _remover = new ResidueRemover(_log);
            _backupWriter = new RemovalBackupWriter(_log);
            _restorer = new RemovalRestoreService(_log);
            _rescanFunc = rescanFunc;

            // 列幅をウィンドウ幅に追従させ、横ホイールでの横スクロールも有効化する。
            // 列順: 種別/場所/理由。
            GridViewColumnSizer.AttachAutoSize(ResidueListView,
                new double?[] { 13, 52, 35 });
            HorizontalScrollSupport.AttachToWindow(this);
            HorizontalScrollSupport.AttachShiftWheel(ResidueListView);

            RescanButton.IsEnabled = _rescanFunc != null;
            BuildItems(residueItems);
            InitializeSafeMode();
        }

        /// <summary>
        /// スキャン結果から表示用の項目を組み直す。区分の順(おすすめ→要確認→削除処理中)に並べ、
        /// 前回の失敗理由があれば同じ項目へ引き継ぐ。
        /// </summary>
        private void BuildItems(List<ResidueItem> residueItems)
        {
            _items = residueItems
                .Select(item =>
                {
                    var selectable = new SelectableResidueItem(item);
                    if (_failureReasons.TryGetValue(FailureReasonKey(item), out var reason))
                    {
                        selectable.LastResult = RemovalResult.Failed;
                        selectable.FailureReason = reason;
                    }
                    return selectable;
                })
                .OrderBy(i => i.GroupOrder)
                .ThenBy(i => i.Item.Category)
                .ThenBy(i => i.Item.Location, StringComparer.CurrentCulture)
                .ToList();

            _view = CollectionViewSource.GetDefaultView(_items);
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SelectableResidueItem.GroupText)));
            ApplyFilter();
            ResidueListView.ItemsSource = _view;

            UpdateFilterComboBox();
            UpdateTitle();
            // 空の時は列見出しだけの一覧を残さず、空表示だけを見せる(見出しとの重なり防止)。
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResidueListView.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FailureReasonKey(ResidueItem item) => $"{item.Category}|{item.Location}";

        private void UpdateTitle()
        {
            var processingCount = _items.Count(i => i.Item.IsMarkedForDeletion);
            if (processingCount > 0)
            {
                TitleText.Text = Loc.F("Residue_TitleWithProcessing",
                    _appName, _items.Count - processingCount, processingCount);
            }
            else
            {
                TitleText.Text = Loc.F("Residue_Title", _appName, _items.Count);
            }
        }

        /// <summary>種別の絞り込み候補を、今ある項目の種別から組み直す。</summary>
        private void UpdateFilterComboBox()
        {
            var categories = _items.Select(i => i.Item.Category).Distinct().OrderBy(c => c).ToList();
            if (_filterCategory != null && !categories.Contains(_filterCategory.Value))
            {
                _filterCategory = null;
            }

            CategoryFilterComboBox.Items.Clear();
            CategoryFilterComboBox.Items.Add(new ComboBoxItem
            {
                Content = Loc.T("Residue_FilterAll"),
                Tag = (ResidueCategory?)null,
            });
            foreach (var category in categories)
            {
                CategoryFilterComboBox.Items.Add(new ComboBoxItem
                {
                    Content = Loc.T($"Category_{category}"),
                    Tag = (ResidueCategory?)category,
                });
            }

            CategoryFilterComboBox.SelectedIndex = _filterCategory is { } selected
                ? categories.IndexOf(selected) + 1
                : 0;
        }

        private void CategoryFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CategoryFilterComboBox.SelectedItem is ComboBoxItem item)
            {
                _filterCategory = item.Tag as ResidueCategory?;
                ApplyFilter();
            }
        }

        private void ApplyFilter()
        {
            if (_view == null)
            {
                return;
            }

            _view.Filter = _filterCategory is { } category
                ? obj => obj is SelectableResidueItem selectable && selectable.Item.Category == category
                : null;
        }

        private bool MatchesFilter(SelectableResidueItem item)
            => _filterCategory == null || item.Item.Category == _filterCategory.Value;

        private void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items.Where(i => i.IsSelectable && MatchesFilter(i)))
            {
                item.IsSelected = true;
            }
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

        private void DeselectAllButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items.Where(MatchesFilter))
            {
                item.IsSelected = false;
            }
        }

        private async void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                return;
            }

            var selected = _items.Where(i => i.IsSelectable && i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show(Loc.T("Msg_SelectToDelete"), Loc.T("Common_NotSelected"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool dryRun = IsSafeMode;

            // 削除前の確認は挟まない。その代わり、実際に消す場合は控え(バックアップ)を必ず作り、
            // 削除直後に「戻す」から復元できるようにする。安全モードでは控えも作らない。
            if (!dryRun)
            {
                string manifestPath;
                try
                {
                    manifestPath = _backupWriter.Write(selected.Select(item => item.Item).ToList());
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Loc.F("Msg_PreBackupFailed", ex.Message),
                        Loc.T("Common_BackupFailed"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _lastBackupManifestPath = manifestPath;
                _log.Info("ResidueBackup", "削除前バックアップを作成", manifestPath);
            }

            int deletedCount = 0, goneCount = 0, failCount = 0, dryRunCount = 0;

            foreach (var selectableItem in selected)
            {
                var result = _remover.Remove(selectableItem.Item, dryRun, out var failureDetail);
                selectableItem.LastResult = result;
                switch (result)
                {
                    case RemovalResult.Success:
                        deletedCount++;
                        break;
                    case RemovalResult.AlreadyGone:
                    case RemovalResult.MarkedForDeletion:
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
                        selectableItem.FailureReason = reason;
                        _failureReasons[FailureReasonKey(selectableItem.Item)] = reason;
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
            foreach (var selectableItem in selected.Where(i => i.LastResult != RemovalResult.Failed
                        && i.LastResult != RemovalResult.NotSupported))
            {
                _removedResults.Add(selectableItem);
                _items.Remove(selectableItem);
            }
            _view.Refresh();
            UpdateTitle();

            ResultText.Text = Loc.F("Residue_ResultSummary", deletedCount, goneCount, failCount);
            ResultText.Visibility = Visibility.Visible;
            UndoButton.Visibility = Visibility.Visible;

            // 削除後は少し待ってから自動で再スキャンし、残りが無いことをこの画面で確かめる。
            await RescanAsync(waitFirst: true);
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
            await RescanAsync(waitFirst: false);
        }

        private async void RescanButton_Click(object sender, RoutedEventArgs e)
        {
            await RescanAsync(waitFirst: false);
        }

        private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                await RescanAsync(waitFirst: false);
            }
        }

        /// <summary>
        /// 同じアプリ名で再スキャンし、一覧を差し替える。自動再スキャンでは、
        /// 削除処理中の物が消えるまでの間を少し置いてから確かめ直す。
        /// </summary>
        private async Task RescanAsync(bool waitFirst)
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
                if (waitFirst)
                {
                    await Task.Delay(1500);
                }

                ResultText.Text = Loc.T("Residue_Rescanning");
                ResultText.Visibility = Visibility.Visible;

                var results = await Task.Run(() => _rescanFunc());
                BuildItems(results);

                ResultText.Text = previousResultText;
                ResultText.Visibility = previousResultVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                _log.Error("ResidueScan", "再スキャンでエラー", ex.Message);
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
                Title = Loc.T("Dlg_ExportResidueTitle"),
                Filter = Loc.T("Dlg_CsvFilter"),
                FileName = $"ResidueScan_{_appName}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                // 削除済みの項目も、結果(成功/既に無い/削除予定/失敗+理由)と一緒に記録へ残す。
                var allItems = _removedResults.Concat(_items).ToList();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T("Csv_ResidueHeader"));
                foreach (var item in allItems)
                {
                    sb.AppendLine($"{EscapeCsv(item.CategoryText)},{EscapeCsv(item.LocationText)},{EscapeCsv(item.DetailText)},{EscapeCsv(item.ResultText)}");
                }

                System.IO.File.WriteAllText(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                MessageBox.Show(Loc.F("Msg_ExportResidueDone", allItems.Count, dialog.FileName),
                    Loc.T("Common_ExportDone"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(Loc.F("Msg_ExportFailed", ex.Message),
                    Loc.T("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private static string EscapeCsv(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
    }
}
