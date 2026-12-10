using System.Text.RegularExpressions;

namespace Purge
{
    /// <summary>
    /// sc.exe の出力から失敗コードを取り出し、削除結果へ振り分ける純粋関数群。
    /// 出力の文言は Windows の表示言語で変わるため、判定は文言ではなく
    /// コード番号(1060/1072 等)で行う。
    /// </summary>
    internal static class ServiceControlOutputParser
    {
        /// <summary>
        /// "[SC] DeleteService FAILED 1060:" のような行から失敗コードを取り出す。
        /// 失敗コードが含まれない出力では null を返す。
        /// </summary>
        public static int? ExtractFailureCode(string? output)
        {
            if (string.IsNullOrEmpty(output))
            {
                return null;
            }

            var match = Regex.Match(output, @"FAILED\s+(\d+)");
            return match.Success && int.TryParse(match.Groups[1].Value, out var code) ? code : null;
        }

        /// <summary>
        /// 失敗コードを削除結果へ振り分ける。既に無い(1060)と削除予定(1072)は
        /// 目的が達成済みのため失敗には数えず、それ以外は失敗として扱う。
        /// </summary>
        public static RemovalResult ClassifyFailureCode(int? failureCode) => failureCode switch
        {
            WellKnownConstants.ServiceErrorCodes.DoesNotExist => RemovalResult.AlreadyGone,
            WellKnownConstants.ServiceErrorCodes.MarkedForDelete => RemovalResult.MarkedForDeletion,
            _ => RemovalResult.Failed,
        };

        /// <summary>
        /// 失敗コードに対する短い説明。利用者への理由表示とログの両方で使う。
        /// </summary>
        public static string DescribeFailureCode(int? failureCode) => failureCode switch
        {
            WellKnownConstants.ServiceErrorCodes.AccessDenied => "アクセスが拒否されました",
            WellKnownConstants.ServiceErrorCodes.DoesNotExist => "サービスが存在しません",
            WellKnownConstants.ServiceErrorCodes.MarkedForDelete => "削除予定のため削除できません",
            null => "sc.exe がエラーを返しました",
            _ => "sc.exe がエラーを返しました",
        };
    }
}
