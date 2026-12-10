using System.ComponentModel;
using Purge.Localization;

namespace Purge.UI
{
    /// <summary>
    /// ResidueItemに選択状態と削除結果を持たせるためのUI用ラッパー。
    /// 表では確度を出さず、「おすすめ」「要確認」「削除処理中」の区分で見せる。
    /// </summary>
    public sealed class SelectableResidueItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string? _failureReason;
        private RemovalResult? _lastResult;

        public ResidueItem Item { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        /// <summary>削除に失敗した理由(エラーコードと短い説明)。再スキャン後も同じ項目へ引き継ぐ。</summary>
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

        /// <summary>利用者が削除対象として選べる項目かどうか。削除処理中の物は選べない。</summary>
        public bool IsSelectable => Item.IsSelectable;

        /// <summary>区分の並び順(おすすめ→要確認→削除処理中)。</summary>
        public int GroupOrder => Item.IsMarkedForDeletion ? 2 : Item.IsRecommended ? 0 : 1;

        /// <summary>区分の見出し文言。</summary>
        public string GroupText => Item.IsMarkedForDeletion
            ? Loc.T("Residue_GroupProcessing")
            : Item.IsRecommended
                ? Loc.T("Residue_GroupRecommended")
                : Loc.T("Residue_GroupCaution");

        public string CategoryText => Loc.T($"Category_{Item.Category}");
        public string LocationText => Item.Location;
        public string DetailText => Item.Detail;

        /// <summary>
        /// 一覧の理由欄に出す文言。失敗した項目は失敗理由を優先し、
        /// 削除処理中はその状態を、要確認は要確認である理由を検出根拠と併せて出す。
        /// </summary>
        public string ReasonText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(FailureReason))
                {
                    return FailureReason;
                }

                if (Item.IsMarkedForDeletion)
                {
                    return Loc.T("Residue_MarkedNote");
                }

                if (!Item.IsRecommended)
                {
                    return string.IsNullOrWhiteSpace(Item.DetectionReason)
                        ? Loc.T("Residue_CautionReason")
                        : $"{Loc.T("Residue_CautionReason")}({Item.DetectionReason})";
                }

                return Item.DetectionReason;
            }
        }

        /// <summary>CSV出力の結果列に出す文言。未実施の項目は空。</summary>
        public string ResultText => LastResult switch
        {
            RemovalResult.Success => Loc.T("Result_Success"),
            RemovalResult.AlreadyGone => Loc.T("Result_AlreadyGone"),
            RemovalResult.MarkedForDeletion => Loc.T("Result_MarkedForDeletion"),
            RemovalResult.DryRun => Loc.T("Result_DryRun"),
            RemovalResult.Failed => string.IsNullOrWhiteSpace(FailureReason)
                ? Loc.T("Result_Failed")
                : $"{Loc.T("Result_Failed")}: {FailureReason}",
            _ => "",
        };

        public SelectableResidueItem(ResidueItem item)
        {
            Item = item;
            // おすすめは最初から選択済みにする(利用者は外すだけに寄せる)。
            _isSelected = item.IsRecommended;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
