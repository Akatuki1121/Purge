namespace Purge.Tests;

/// <summary>
/// 安全モード(ドライラン)の状態保存(SafeModeSettingsStore)の自動テスト。
/// 設定ファイルの保存先は一時フォルダに差し替え、実際のユーザー設定(%LocalAppData%\Purge)には触れない。
/// </summary>
public class SafeModeSettingsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public SafeModeSettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PurgeSafeModeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "settings.json");
        SafeModeSettingsStore.PathOverride = _settingsPath;
    }

    public void Dispose()
    {
        SafeModeSettingsStore.PathOverride = null;
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 一時フォルダの後始末に失敗してもテスト結果には影響させない。
        }
    }

    [Fact]
    public void 保存が無いときはオンが初期値()
    {
        Assert.True(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 保存したオフが読み戻せる()
    {
        SafeModeSettingsStore.Save(false);

        Assert.False(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 保存したオンが読み戻せる()
    {
        SafeModeSettingsStore.Save(false);
        SafeModeSettingsStore.Save(true);

        Assert.True(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 壊れた設定ファイルはオンとして扱う()
    {
        File.WriteAllText(_settingsPath, "{ これはJSONではない");

        Assert.True(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 値の型が違う場合はオンとして扱う()
    {
        File.WriteAllText(_settingsPath, "{ \"safeMode\": \"yes\" }");

        Assert.True(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 安全モードを保存しても他の設定は消えない()
    {
        File.WriteAllText(_settingsPath, "{ \"language\": \"English\" }");

        SafeModeSettingsStore.Save(false);

        var saved = File.ReadAllText(_settingsPath);
        Assert.Contains("\"language\"", saved);
        Assert.Contains("English", saved);
        Assert.Contains("\"safeMode\"", saved);
        Assert.False(SafeModeSettingsStore.Load());
    }

    [Fact]
    public void 言語と併記された設定ファイルから読み書きできる()
    {
        // 言語設定と同じ settings.json を共有する前提の確認。
        File.WriteAllText(_settingsPath, "{ \"language\": \"Japanese\", \"safeMode\": false }");

        Assert.False(SafeModeSettingsStore.Load());

        SafeModeSettingsStore.Save(true);

        Assert.True(SafeModeSettingsStore.Load());
        Assert.Contains("Japanese", File.ReadAllText(_settingsPath));
    }
}
