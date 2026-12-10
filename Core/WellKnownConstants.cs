namespace Purge
{
    /// <summary>
    /// レジストリ値名・外部プロセス名・環境変数名など、複数クラスにまたがって
    /// 使われる文字列/数値定数をここに集約する。個々のクラスに散らばせない。
    /// </summary>
    internal static class WellKnownConstants
    {
        /// <summary>Windowsのプロセス終了コードにおける「正常終了」を表す値。</summary>
        public const int ProcessExitCodeSuccess = 0;

        public static class RegistryValueNames
        {
            public const string DisplayName = "DisplayName";
            public const string DisplayVersion = "DisplayVersion";
            public const string Publisher = "Publisher";
            public const string InstallLocation = "InstallLocation";
            public const string UninstallString = "UninstallString";
            public const string DisplayIcon = "DisplayIcon";
            public const string EstimatedSize = "EstimatedSize";
            public const string SystemComponent = "SystemComponent";

            /// <summary>EstimatedSize の単位はキロバイト。バイトへの換算係数。</summary>
            public const long EstimatedSizeBytesPerKilobyte = 1024;

            /// <summary>SystemComponent値がこの値の場合、システムコンポーネントとして一覧から除外する。</summary>
            public const int SystemComponentTrueValue = 1;

            /// <summary>タスクスケジューラのTaskCacheキー配下で、タスクのフルパスを保持する値名。</summary>
            public const string ScheduledTaskPath = "Path";

            /// <summary>サービス登録キー配下で、削除予定(marked for deletion)かどうかを示す値名。</summary>
            public const string DeleteFlag = "DeleteFlag";

            /// <summary>DeleteFlag がこの値の場合、そのサービスは削除予定として扱う。</summary>
            public const int DeleteFlagMarkedValue = 1;
        }

        public static class RegistryKeyPaths
        {
            public const string UninstallSubKey =
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            public const string UninstallSubKeyWow6432 =
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
            public const string RunSubKey =
                @"Software\Microsoft\Windows\CurrentVersion\Run";
            public const string ScheduledTaskCacheSubKey =
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks";
            /// <summary>HKLM配下のサービス登録キーのルート。各サービスはこの配下にサービス名のキーを持つ。</summary>
            public const string ServicesSubKey =
                @"SYSTEM\CurrentControlSet\Services";
        }

        public static class ExternalTools
        {
            public const string ServiceControl = "sc.exe";
            public const string ServiceControlDeleteArgsFormat = "delete \"{0}\"";

            public const string TaskScheduler = "schtasks.exe";
            public const string TaskSchedulerDeleteArgsFormat = "/Delete /TN \"{0}\" /F";
        }

        /// <summary>スタートメニュー(アプリ一覧)への自動登録で使う名前・場所。</summary>
        public static class StartMenu
        {
            /// <summary>Programs直下に作るフォルダー名(#84)。</summary>
            public const string ShortcutFolderName = "Purge";

            public const string ShortcutFileName = "Purge.lnk";

            public const string ShortcutDescription = "Purge";

            /// <summary>
            /// MSIが書き込むレジストリキー(HKLM)。このキーがあれば、この PC には MSI 版がインストール済みで、
            /// スタートメニューのショートカットを作るかどうかはインストーラー側の選択に従う。
            /// </summary>
            public const string MsiInstallRegistryKey = @"SOFTWARE\Purge";

            public const string MsiInstallRegistryValue = "InstallLanguage";

            public const string Explorer = "explorer.exe";

            public const string ExplorerSelectArgsFormat = "/select,\"{0}\"";
        }

        /// <summary>sc.exe が返す Windows のサービス関連エラーコード。</summary>
        public static class ServiceErrorCodes
        {
            /// <summary>ERROR_ACCESS_DENIED。管理者権限が無い場合など。</summary>
            public const int AccessDenied = 5;

            /// <summary>ERROR_SERVICE_DOES_NOT_EXIST。対象のサービス登録が既に無い。</summary>
            public const int DoesNotExist = 1060;

            /// <summary>ERROR_SERVICE_MARKED_FOR_DELETE。削除予定で、削除自体は既に受理されている。</summary>
            public const int MarkedForDelete = 1072;
        }

        public const string PathEnvironmentVariableName = "PATH";

        /// <summary>MFT検索でドライブレターを省略した場合の既定ドライブ。</summary>
        public const string DefaultMftSearchDrive = "C";
    }
}
