using System;
using System.ComponentModel;
using Purge.Localization;

namespace Purge.UI
{
    /// <summary>
    /// UnknownFolderCandidateにチェックボックス選択状態を持たせ、
    /// 判断材料(サイズ・最終更新日時・場所ラベル)を初心者にも分かりやすい表示形式に整形するラッパー。
    /// </summary>
    public sealed class SelectableUnknownFolderCandidate : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string? _failureReason;
        private RemovalResult? _lastResult;

        public UnknownFolderCandidate Candidate { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public string FolderName => Candidate.FolderName;
        public string FullPath => Candidate.FullPath;

        /// <summary>
        /// "AppData\Roaming" のような専門的なパス表記ではなく、
        /// 「アプリの設定・データ置き場」のような初心者にも意味が伝わる日本語ラベルに変換する。
        /// </summary>
        public string LocationDescription => Candidate.ParentLocationLabel switch
        {
            "Program Files" or "Program Files (x86)" => Loc.T("UnknownFolder_LocProgramFiles"),
            "AppData\\Roaming" => Loc.T("UnknownFolder_LocRoaming"),
            "AppData\\Local" => Loc.T("UnknownFolder_LocLocal"),
            _ => Candidate.ParentLocationLabel,
        };

        /// <summary>ファイル数を「123個」のように表示。集計できなかった場合は不明表記。</summary>
        public string FileCountDisplay => Candidate.FileCount is int count
            ? Loc.F("UnknownFolder_FileCount", count.ToString("N0"))
            : Loc.T("Common_Unknown");

        /// <summary>合計サイズを読みやすい単位(KB/MB/GB)で表示。</summary>
        public string SizeDisplay
        {
            get
            {
                if (Candidate.TotalSizeBytes is not long bytes) return Loc.T("Common_Unknown");

                return bytes switch
                {
                    < 1024 => $"{bytes} B",
                    < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
                    < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F1} MB",
                    _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:F1} GB",
                };
            }
        }

        /// <summary>
        /// 最終更新日時を「見てすぐ分かる」相対表現に変換する。
        /// 「最近更新されている=まだ使われているかもしれない」という判断のヒントを直感的に伝える。
        /// </summary>
        public string LastModifiedDisplay
        {
            get
            {
                if (Candidate.LastModified is not DateTime lastModified) return Loc.T("Common_Unknown");

                var age = DateTime.Now - lastModified;
                var relative = age switch
                {
                    { TotalDays: < 7 } => Loc.T("UnknownFolder_Age_Week"),
                    { TotalDays: < 30 } => Loc.T("UnknownFolder_Age_Month"),
                    { TotalDays: < 180 } => Loc.T("UnknownFolder_Age_HalfYear"),
                    { TotalDays: < 365 } => Loc.T("UnknownFolder_Age_Year"),
                    _ => Loc.T("UnknownFolder_Age_Older"),
                };
                return Loc.F("UnknownFolder_LastModified", lastModified, relative);
            }
        }

        /// <summary>直近1週間以内に更新されている場合、警告色で強調するためのフラグ。</summary>
        public bool LooksRecentlyUsed =>
            Candidate.LastModified is DateTime lastModified && (DateTime.Now - lastModified).TotalDays < 7;

        /// <summary>
        /// 最初から選択済みにしてよい候補かどうか。最終更新が1週間以上前で
        /// 「最近使われた可能性」が無い物だけをおすすめにする。最終更新が分からない物は
        /// 使われていないことを確かめられないため、おすすめには含めない。
        /// </summary>
        public bool IsRecommended =>
            Candidate.LastModified is DateTime lastModified && (DateTime.Now - lastModified).TotalDays >= 7;

        /// <summary>区分の並び順(おすすめ→要確認)。</summary>
        public int GroupOrder => IsRecommended ? 0 : 1;

        /// <summary>区分の見出し文言。</summary>
        public string GroupText => IsRecommended
            ? Loc.T("UnknownFolder_GroupRecommended")
            : Loc.T("UnknownFolder_GroupCaution");

        /// <summary>削除に失敗した理由(エラーメッセージ)。再スキャン後も同じ項目へ引き継ぐ。</summary>
        public string? FailureReason
        {
            get => _failureReason;
            set
            {
                _failureReason = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FailureReason)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReasonText)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResultText)));
            }
        }

        /// <summary>この項目に対する直近の削除結果。CSV出力の結果列で使う。</summary>
        public RemovalResult? LastResult
        {
            get => _lastResult;
            set
            {
                _lastResult = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastResult)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResultText)));
            }
        }

        /// <summary>
        /// 一覧の理由欄に出す文言。失敗した項目は失敗理由を優先し、
        /// 要確認は要確認である理由を、おすすめはおすすめである理由を出す。
        /// </summary>
        public string ReasonText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(FailureReason))
                {
                    return FailureReason;
                }

                if (IsRecommended)
                {
                    return Loc.T("UnknownFolder_ReasonRecommended");
                }

                return Candidate.LastModified == null
                    ? Loc.T("UnknownFolder_CautionReasonUnknown")
                    : Loc.T("UnknownFolder_CautionReasonRecent");
            }
        }

        /// <summary>CSV出力の結果列に出す文言。未実施の項目は空。</summary>
        public string ResultText => LastResult switch
        {
            RemovalResult.Success => Loc.T("Result_Success"),
            RemovalResult.AlreadyGone => Loc.T("Result_AlreadyGone"),
            RemovalResult.DryRun => Loc.T("Result_DryRun"),
            RemovalResult.Failed => string.IsNullOrWhiteSpace(FailureReason)
                ? Loc.T("Result_Failed")
                : $"{Loc.T("Result_Failed")}: {FailureReason}",
            _ => "",
        };

        public SelectableUnknownFolderCandidate(UnknownFolderCandidate candidate)
        {
            Candidate = candidate;
            // おすすめは最初から選択済みにする(利用者は外すだけに寄せる)。
            _isSelected = IsRecommended;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
