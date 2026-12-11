using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Purge
{
    /// <summary>
    /// 安全モード(ドライラン)のオン/オフを %LocalAppData%\Purge\settings.json に保存・読み込みする。
    /// 言語設定(LanguageSettingsStore)と同じファイル・同じ作法で持ち、保存時は既存のJSONを
    /// 読み込んで safeMode だけ更新する(言語など他の設定を消さない)。
    /// 保存先は exe フォルダではなく %LocalAppData% 側のため、MSI のバージョン更新後も引き継がれる。
    /// 保存が無い場合(初回起動時)の既定はオン(安全側)。
    /// 読み書きの失敗は致命的ではないので握りつぶし、読み込み失敗時は既定にフォールバックする。
    /// </summary>
    public static class SafeModeSettingsStore
    {
        private const string SettingsDirectoryName = "Purge";
        private const string SettingsFileName = "settings.json";
        private const string SafeModeKey = "safeMode";

        /// <summary>安全モードの初期値。保存が無い場合はオンにする。</summary>
        public const bool DefaultSafeMode = true;

        private static readonly JsonSerializerOptions s_writeOptions = new() { WriteIndented = true };

        /// <summary>保存済みの安全モード状態を返す。保存が無い・読めない場合は初期値(オン)。</summary>
        public static bool Load()
        {
            try
            {
                var path = GetSettingsPath();
                if (!File.Exists(path))
                {
                    return DefaultSafeMode;
                }

                return ReadRootOrEmpty(path)[SafeModeKey]?.GetValue<bool>() ?? DefaultSafeMode;
            }
            catch
            {
                return DefaultSafeMode;
            }
        }

        public static void Save(bool safeMode)
        {
            try
            {
                var path = GetSettingsPath();
                var root = ReadRootOrEmpty(path);
                root[SafeModeKey] = safeMode;

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, root.ToJsonString(s_writeOptions));
            }
            catch
            {
                // 保存に失敗しても今回のセッションでは切り替わる(次回起動時は保存済みの状態に戻る)。
            }
        }

        private static JsonObject ReadRootOrEmpty(string path)
        {
            try
            {
                return File.Exists(path)
                    ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                    : new JsonObject();
            }
            catch (JsonException)
            {
                // 壊れた設定ファイルは空として扱い、上書きして復旧させる。
                return new JsonObject();
            }
        }

        /// <summary>テストが実際のユーザー設定を触らないよう、保存先を差し替えるための口。通常は null。</summary>
        internal static string? PathOverride { get; set; }

        private static string GetSettingsPath()
        {
            if (PathOverride is not null)
            {
                return PathOverride;
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                SettingsDirectoryName,
                SettingsFileName);
        }
    }
}
