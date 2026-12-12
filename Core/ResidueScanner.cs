using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;
using Purge.Localization;

namespace Purge
{
    public enum ResidueCategory
    {
        Registry,
        Service,
        ScheduledTask,
        EnvironmentPath,
        Startup,
        MftFile,
    }

    public enum ResidueConfidence
    {
        Medium,
        Low,
    }

    public sealed record ScanProgress(string Category, string CurrentItem, int Percent);

    public sealed class ResidueItem
    {
        public ResidueCategory Category { get; init; }
        public string Location { get; init; } = "";
        public string Detail { get; init; } = "";

        public ResidueConfidence Confidence => Category switch
        {
            ResidueCategory.Registry or ResidueCategory.Startup => ResidueConfidence.Medium,
            _ => ResidueConfidence.Low,
        };

        public string DetectionReason => Detail;

        /// <summary>
        /// サービスが削除予定(marked for deletion)かどうか。スキャン時にレジストリの
        /// DeleteFlag で判定する。削除予定の物は削除自体が既に受理されているため、
        /// 通常の削除対象には混ぜない。
        /// </summary>
        public bool IsMarkedForDeletion { get; init; }

        /// <summary>
        /// 利用者が削除対象として選べる項目かどうか。削除予定の物は対象外にする
        /// (選んで消そうとすると「消せなかった」ように見えるため)。
        /// </summary>
        public bool IsSelectable => !IsMarkedForDeletion;

        /// <summary>
        /// 初期状態で選択済みにしてよい項目かどうか。
        /// 削除予定でなく、確度が中以上の物を「おすすめ」として選択済みにする。
        /// </summary>
        public bool IsRecommended => IsSelectable && Confidence == ResidueConfidence.Medium;

        /// <summary>
        /// EnvironmentPathカテゴリの場合、削除時にどちらのPATH変数から除去するかを保持する。
        /// Detailの文言("ユーザーPATH内"等)に依存せず削除ロジックを組めるようにするためのフィールド。
        /// </summary>
        public EnvironmentVariableTarget? PathTarget { get; init; }

        public override string ToString() => $"[{Category}] {Location} {Detail}".TrimEnd();
    }

    /// <summary>
    /// アプリ名/パブリッシャー名を手がかりに、Geek Uninstaller等が見ない領域を含めて
    /// 横断的に残存物を検出する。検出のみ行い、削除はしない(呼び出し側の責任)。
    /// </summary>
    public sealed class ResidueScanner
    {
        private readonly OperationLog _log;
        private readonly MftSearchEngine _mft;

        public ResidueScanner(OperationLog log)
        {
            _log = log;
            _mft = new MftSearchEngine(log);
        }

        /// <summary>
        /// アプリ名を軸に、全カテゴリを横断してスキャンする。
        /// MFT検索はオプション(重いため既定はfalse、必要な時だけ呼び出し側でtrueにする)。
        /// </summary>
        public List<ResidueItem> ScanAll(string appName, bool includeMftSearch = false,
            string mftDrive = WellKnownConstants.DefaultMftSearchDrive,
            CancellationToken cancellationToken = default, IProgress<ScanProgress>? progress = null,
            IReadOnlyCollection<string>? mftPathPrefixes = null, string? packageFamilyName = null)
        {
            _log.Info("ResidueScan", "横断残存物スキャンを開始", appName);
            var results = new List<ResidueItem>();

            progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Prepare"), appName, 0));
            results.AddRange(ScanRegistry(appName, cancellationToken, progress));
            results.AddRange(ScanServices(appName, cancellationToken, progress));
            results.AddRange(ScanScheduledTasks(appName, cancellationToken, progress));
            results.AddRange(ScanEnvironmentPath(appName, cancellationToken, progress));
            results.AddRange(ScanStartup(appName, cancellationToken, progress));

            if (!string.IsNullOrWhiteSpace(packageFamilyName))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var packageDataPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages", packageFamilyName);
                if (Directory.Exists(packageDataPath))
                {
                    results.Add(new ResidueItem
                    {
                        Category = ResidueCategory.MftFile,
                        Location = packageDataPath,
                        Detail = Loc.T("Reason_MsixUserData"),
                    });
                }
            }

            if (includeMftSearch)
            {
                results.AddRange(ScanMftFiles(appName, mftDrive, cancellationToken, progress, mftPathPrefixes));
            }

            _log.Info("ResidueScan", "横断残存物スキャン完了", $"{results.Count}件");
            return results;
        }

        /// <summary>
        /// HKCU/HKLMの主要ハイブを、Uninstallキーに限らず文字列一致で横断検索する。
        /// 深い探索はコストが高いため、代表的な場所(Software直下、数階層まで)に絞る。
        /// </summary>
        private List<ResidueItem> ScanRegistry(string appName, CancellationToken cancellationToken, IProgress<ScanProgress>? progress)
        {
            _log.Info("ResidueScan", "レジストリ横断検索を開始", appName);
            var results = new List<ResidueItem>();

            var roots = new (RegistryKey Hive, string SubKey)[]
            {
                (Registry.CurrentUser, @"Software"),
                (Registry.LocalMachine, @"Software"),
                (Registry.LocalMachine, @"Software\WOW6432Node"),
            };

            foreach (var (hive, subKeyPath) in roots)
            {
                try
                {
                    using var root = hive.OpenSubKey(subKeyPath);
                    if (root == null) continue;

                    foreach (var childName in root.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Registry"), childName, 0));
                        if (NameMatcher.IsSafeMatch(childName, appName))
                        {
                            results.Add(new ResidueItem
                            {
                                Category = ResidueCategory.Registry,
                                Location = $@"{hive.Name}\{subKeyPath}\{childName}",
                                Detail = Loc.T("Reason_KeyNameMatches"),
                            });
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning("ResidueScan", "レジストリ検索でエラー", $"{hive.Name}\\{subKeyPath}: {ex.Message}");
                }
            }

            _log.Info("ResidueScan", "レジストリ横断検索完了", $"{results.Count}件");
            return results;
        }

        /// <summary>
        /// Windowsサービス登録の中からアプリ名に一致するものを探す。
        /// 一致したサービスはレジストリ側の実体も確認し、キーが既に無い物は
        /// 結果に含めない(列挙と実体のズレの吸収)。DeleteFlag が立っている物は
        /// 削除予定として記録し、通常の削除対象とは分けて扱えるようにする。
        /// </summary>
        private List<ResidueItem> ScanServices(string appName, CancellationToken cancellationToken, IProgress<ScanProgress>? progress)
        {
            _log.Info("ResidueScan", "サービス登録を確認", appName);
            var results = new List<ResidueItem>();

            try
            {
                foreach (var service in ServiceController.GetServices())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Service"), service.DisplayName, 0));
                    if (NameMatcher.IsSafeMatch(service.ServiceName, appName) ||
                        NameMatcher.IsSafeMatch(service.DisplayName, appName))
                    {
                        var registryState = CheckServiceRegistry(service.ServiceName);
                        if (registryState == ServiceRegistryState.Missing)
                        {
                            _log.Info("ResidueScan", "レジストリキーが既に無いサービスは結果に含めない", service.ServiceName);
                            continue;
                        }

                        results.Add(new ResidueItem
                        {
                            Category = ResidueCategory.Service,
                            Location = service.ServiceName,
                            Detail = Loc.F("Reason_ServiceInfo", service.DisplayName, service.Status),
                            IsMarkedForDeletion = registryState == ServiceRegistryState.MarkedForDeletion,
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning("ResidueScan", "サービス一覧取得でエラー", ex.Message);
            }

            _log.Info("ResidueScan", "サービス登録確認完了", $"{results.Count}件");
            return results;
        }

        private enum ServiceRegistryState
        {
            /// <summary>レジストリキーが存在しない(列挙だけに残っている)。</summary>
            Missing,
            /// <summary>キーが存在し、削除予定ではない。</summary>
            Present,
            /// <summary>キーが存在し、DeleteFlag により削除予定と分かる。</summary>
            MarkedForDeletion,
            /// <summary>確認自体に失敗した。列挙側の情報を優先し、通常の項目として扱う。</summary>
            Unknown,
        }

        /// <summary>
        /// サービスのレジストリキー(HKLM\SYSTEM\CurrentControlSet\Services配下)を見て、
        /// キーの有無と削除予定かどうかを返す。
        /// </summary>
        private ServiceRegistryState CheckServiceRegistry(string serviceName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"{WellKnownConstants.RegistryKeyPaths.ServicesSubKey}\{serviceName}");
                if (key == null)
                {
                    return ServiceRegistryState.Missing;
                }

                var deleteFlag = key.GetValue(WellKnownConstants.RegistryValueNames.DeleteFlag);
                return deleteFlag is int flag && flag == WellKnownConstants.RegistryValueNames.DeleteFlagMarkedValue
                    ? ServiceRegistryState.MarkedForDeletion
                    : ServiceRegistryState.Present;
            }
            catch (Exception ex)
            {
                _log.Warning("ResidueScan", "サービスレジストリ確認でエラー", $"{serviceName}: {ex.Message}");
                return ServiceRegistryState.Unknown;
            }
        }

        /// <summary>
        /// タスクスケジューラのタスクフォルダ(レジストリ経由)からアプリ名一致を探す。
        /// schtasks.exeを使わず、レジストリのタスク定義を直接読む簡易実装。
        /// </summary>
        private List<ResidueItem> ScanScheduledTasks(string appName, CancellationToken cancellationToken, IProgress<ScanProgress>? progress)
        {
            _log.Info("ResidueScan", "タスクスケジューラのエントリを確認", appName);
            var results = new List<ResidueItem>();

            const string taskCacheTasksPath = WellKnownConstants.RegistryKeyPaths.ScheduledTaskCacheSubKey;

            try
            {
                using var tasksKey = Registry.LocalMachine.OpenSubKey(taskCacheTasksPath);
                if (tasksKey == null)
                {
                    _log.Warning("ResidueScan", "タスクキャッシュキーが見つからない", taskCacheTasksPath);
                    return results;
                }

                foreach (var taskGuid in tasksKey.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new ScanProgress(Loc.T("Scan_Stage_ScheduledTask"), taskGuid, 0));
                    using var taskKey = tasksKey.OpenSubKey(taskGuid);
                    var taskPath = taskKey?.GetValue(WellKnownConstants.RegistryValueNames.ScheduledTaskPath) as string;

                    if (!string.IsNullOrEmpty(taskPath) &&
                        NameMatcher.IsSafeMatchAnywhere(taskPath, appName))
                    {
                        results.Add(new ResidueItem
                        {
                            Category = ResidueCategory.ScheduledTask,
                            Location = taskPath,
                            Detail = Loc.F("Reason_TaskId", taskGuid),
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning("ResidueScan", "タスクスケジューラ確認でエラー", ex.Message);
            }

            _log.Info("ResidueScan", "タスクスケジューラ確認完了", $"{results.Count}件");
            return results;
        }

        /// <summary>
        /// システム/ユーザーのPATH環境変数に、アプリ名を含むパスが残っていないか確認する。
        /// </summary>
        private List<ResidueItem> ScanEnvironmentPath(string appName, CancellationToken cancellationToken, IProgress<ScanProgress>? progress)
        {
            _log.Info("ResidueScan", "環境変数PATHを確認", appName);
            var results = new List<ResidueItem>();

            var targets = new[]
            {
                (EnvironmentVariableTarget.User, "ユーザー"),
                (EnvironmentVariableTarget.Machine, "システム"),
            };

            foreach (var (target, label) in targets)
            {
                try
                {
                    var pathValue = Environment.GetEnvironmentVariable(
                        WellKnownConstants.PathEnvironmentVariableName, target) ?? "";
                    var entries = pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries);

                    foreach (var entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(new ScanProgress(Loc.T("Scan_Stage_EnvironmentPath"), entry, 0));
                        if (NameMatcher.IsSafeMatchAnywhere(entry, appName))
                        {
                            results.Add(new ResidueItem
                            {
                                Category = ResidueCategory.EnvironmentPath,
                                Location = entry,
                                Detail = Loc.T(target == EnvironmentVariableTarget.User ? "Reason_PathUser" : "Reason_PathSystem"),
                                PathTarget = target,
                            });
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning("ResidueScan", "PATH確認でエラー", $"{label}: {ex.Message}");
                }
            }

            _log.Info("ResidueScan", "環境変数PATH確認完了", $"{results.Count}件");
            return results;
        }

        /// <summary>
        /// スタートアップ項目(レジストリRunキー + スタートアップフォルダ)を確認する。
        /// </summary>
        private List<ResidueItem> ScanStartup(string appName, CancellationToken cancellationToken, IProgress<ScanProgress>? progress)
        {
            _log.Info("ResidueScan", "スタートアップ項目を確認", appName);
            var results = new List<ResidueItem>();

            var runKeyLocations = new (RegistryKey Hive, string SubKey)[]
            {
                (Registry.CurrentUser, WellKnownConstants.RegistryKeyPaths.RunSubKey),
                (Registry.LocalMachine, WellKnownConstants.RegistryKeyPaths.RunSubKey),
            };

            foreach (var (hive, subKeyPath) in runKeyLocations)
            {
                try
                {
                    using var runKey = hive.OpenSubKey(subKeyPath);
                    if (runKey == null) continue;

                    foreach (var valueName in runKey.GetValueNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Startup"), valueName, 0));
                        var value = runKey.GetValue(valueName) as string ?? "";
                        if (NameMatcher.IsSafeMatch(valueName, appName) ||
                            NameMatcher.IsSafeMatchAnywhere(value, appName))
                        {
                            results.Add(new ResidueItem
                            {
                                Category = ResidueCategory.Startup,
                                Location = $@"{hive.Name}\{subKeyPath}\{valueName}",
                                Detail = value,
                            });
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning("ResidueScan", "スタートアップRunキー確認でエラー", ex.Message);
                }
            }

            try
            {
                var startupFolders = new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                };

                foreach (var folder in startupFolders)
                {
                    if (!Directory.Exists(folder)) continue;

                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Startup"), Path.GetFileName(file), 0));
                        if (NameMatcher.IsSafeMatch(Path.GetFileName(file), appName))
                        {
                            results.Add(new ResidueItem
                            {
                                Category = ResidueCategory.Startup,
                                Location = file,
                                Detail = Loc.T("Reason_StartupFolder"),
                            });
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning("ResidueScan", "スタートアップフォルダ確認でエラー", ex.Message);
            }

            _log.Info("ResidueScan", "スタートアップ項目確認完了", $"{results.Count}件");
            return results;
        }

        /// <summary>
        /// Phase4のMFT高速検索エンジンを使い、ファイルシステム全体からアプリ名一致を探す。
        /// 他のスキャンより大幅に時間がかかるため、呼び出し側の判断でオプトインさせる。
        /// </summary>
        private List<ResidueItem> ScanMftFiles(string appName, string driveLetter,
            CancellationToken cancellationToken, IProgress<ScanProgress>? progress,
            IReadOnlyCollection<string>? pathPrefixes)
        {
            progress?.Report(new ScanProgress(Loc.T("Scan_Stage_Mft"), Loc.F("Scan_MftWhole", driveLetter), 0));
            var paths = _mft.Search(driveLetter, appName, cancellationToken,
                new Progress<int>(records => progress?.Report(new ScanProgress(
                    Loc.T("Scan_Stage_Mft"), Loc.F("Scan_MftRecords", driveLetter, records.ToString("N0")), -1))), pathPrefixes);
            return paths.Select(p => new ResidueItem
            {
                Category = ResidueCategory.MftFile,
                Location = p,
                Detail = Loc.T("Reason_MftMatch"),
            }).ToList();
        }
    }
}
