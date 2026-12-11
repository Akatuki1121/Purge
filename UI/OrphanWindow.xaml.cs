using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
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
    /// 選択はチェックボックス列ではなく、ListView標準の行選択(Ctrl/Shiftで複数選択可)を使う。
    /// 削除は既存のResidueRemover(MftFileカテゴリ)に委譲し、削除ロジックを一本化する。
    /// </summary>
    public partial class OrphanWindow : FluentWindow
    {
        private readonly OperationLog _log;
        private readonly ResidueRemover _remover;
        private readonly RemovalBackupWriter _backupWriter;
        private readonly OrphanExclusionStore _exclusions;
        private readonly ObservableCollection<SelectableOrphanCandidate> _items;

        public OrphanWindow(System.Collections.Generic.List<OrphanCandidate> candidates, OperationLog log,
            OrphanExclusionStore? exclusions = null)
        {
            InitializeComponent();
            _log = log;
            _remover = new ResidueRemover(_log);
            _backupWriter = new RemovalBackupWriter(_log);
            _exclusions = exclusions ?? new OrphanExclusionStore();

            _items = new ObservableCollection<SelectableOrphanCandidate>(
                candidates.Select(c => new SelectableOrphanCandidate(c)));
            OrphanListView.ItemsSource = _items;

            // 安全モードの初期状態は、メイン画面と揃えて保存済みの状態(初回はオン)を復元する。
            DryRunToggle.IsChecked = SafeModeSettingsStore.Load();

            // 列幅をウィンドウ幅に追従させ、横ホイールでの横スクロールも有効化する。
            // 列順: フォルダ名/場所/サイズ/ファイル数/最終更新/フルパス。
            GridViewColumnSizer.AttachAutoSize(OrphanListView,
                new double?[] { 18, 18, 8, 8, 20, 28 });
            HorizontalScrollSupport.AttachToWindow(this);
            HorizontalScrollSupport.AttachShiftWheel(OrphanListView);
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

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = OrphanListView.SelectedItems.Cast<SelectableOrphanCandidate>().ToList();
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
                catch (System.Exception ex)
                {
                    _log.Warning("OrphanReview", "エクスプローラーで開けなかった", $"{item.FullPath}: {ex.Message}");
                }
            }
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = OrphanListView.SelectedItems.Cast<SelectableOrphanCandidate>().ToList();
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
                    $"複数フォルダ({selected.Count}件)の一括削除はPro版の機能です。\n\n" +
                    "無料版では1件ずつ削除できます。\n\n" +
                    "購入ページを開きますか？",
                    Loc.T("Common_ProFeatureAlt"), MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (purchaseConfirm == MessageBoxResult.Yes)
                {
                    LicenseState.OpenPurchasePage();
                }
                return;
            }

            if (!dryRun)
            {
                var confirm = MessageBox.Show(
                    $"選択した{selected.Count}件を実際に削除します。\n\n" +
                    "これらは「対応アプリ不明フォルダ」であり、誤検出の可能性があります。\n" +
                    "本当に不要と確認したものだけ選択していることを確認してください。\n\n" +
                    "よろしいですか？この操作は取り消せません。",
                    Loc.T("Common_Confirm"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;

                try
                {
                    var backupItems = selected.Select(item => new ResidueItem
                    {
                        Category = ResidueCategory.MftFile,
                        Location = item.FullPath,
                        Detail = "対応アプリ不明フォルダとして検出",
                    }).ToList();
                    _backupWriter.Write(backupItems);
                }
                catch (System.Exception ex)
                {
                    MessageBox.Show(
                        $"削除前マニフェストを作成できなかったため、削除を中止しました。\n{ex.Message}",
                        Loc.T("Common_BackupFailed"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }

            int successCount = 0, failCount = 0, dryRunCount = 0;
            var succeededItems = new System.Collections.Generic.List<SelectableOrphanCandidate>();

            foreach (var item in selected)
            {
                var residueItem = new ResidueItem
                {
                    Category = ResidueCategory.MftFile,
                    Location = item.FullPath,
                    Detail = "対応アプリ不明フォルダとして検出",
                };

                var result = _remover.Remove(residueItem, dryRun);
                switch (result)
                {
                    case RemovalResult.Success:
                        successCount++;
                        succeededItems.Add(item);
                        break;
                    case RemovalResult.DryRun:
                        dryRunCount++;
                        break;
                    default:
                        failCount++;
                        break;
                }
            }

            if (dryRun)
            {
                MessageBox.Show(Loc.F("Msg_CheckDone", dryRunCount),
                    Loc.T("Common_Result"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(Loc.F("Msg_DeleteDone", successCount, failCount),
                    Loc.T("Common_Result"), MessageBoxButton.OK, MessageBoxImage.Information);

                foreach (var succeeded in succeededItems)
                {
                    _items.Remove(succeeded);
                }
            }
        }

        private void ExcludeButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = OrphanListView.SelectedItems.Cast<SelectableOrphanCandidate>().ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show(Loc.T("Msg_SelectToExclude"), Loc.T("Common_NotSelected"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirm = MessageBox.Show(
                $"選択した{selected.Count}件を今後の対応アプリ不明フォルダのスキャンから除外します。\n\n" +
                "ファイルやフォルダは削除されません。\nよろしいですか？",
                Loc.T("Title_Exclude"), MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (confirm != MessageBoxResult.Yes) return;

            _exclusions.Add(selected.Select(item => item.FullPath));
            foreach (var item in selected)
            {
                _items.Remove(item);
            }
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
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.T("Csv_OrphanHeader"));
                foreach (var item in _items)
                {
                    sb.AppendLine($"{EscapeCsv(item.FolderName)},{EscapeCsv(item.LocationDescription)},{EscapeCsv(item.FileCountDisplay)},{EscapeCsv(item.SizeDisplay)},{EscapeCsv(item.LastModifiedDisplay)},{EscapeCsv(item.FullPath)}");
                }

                System.IO.File.WriteAllText(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                MessageBox.Show($"候補フォルダ一覧({_items.Count}件)をCSV出力しました:\n{dialog.FileName}",
                    Loc.T("Common_ExportDone"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"エクスポート中にエラーが発生しました:\n{ex.Message}",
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
