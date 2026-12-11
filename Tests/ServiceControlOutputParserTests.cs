using Purge;

namespace Purge.Tests;

/// <summary>
/// sc.exe出力の失敗コード判定(ServiceControlOutputParser)のテスト。
/// 出力文言はWindowsの表示言語で変わるため、文言ではなくコード番号で
/// 判定できていることを、言語に依存しない形で固定する。
/// </summary>
public class ServiceControlOutputParserTests
{
    [Fact]
    public void 存在しないサービスのコード1060を取り出せる()
    {
        var output = "[SC] DeleteService FAILED 1060:\n\nThe specified service does not exist as an installed service.\n";

        var code = ServiceControlOutputParser.ExtractFailureCode(output);

        Assert.Equal(1060, code);
        Assert.Equal(RemovalResult.AlreadyGone, ServiceControlOutputParser.ClassifyFailureCode(code));
    }

    [Fact]
    public void 削除予定のコード1072を取り出せる()
    {
        var output = "[SC] DeleteService FAILED 1072:\n\nThe specified service has been marked for deletion.\n";

        var code = ServiceControlOutputParser.ExtractFailureCode(output);

        Assert.Equal(1072, code);
        Assert.Equal(RemovalResult.MarkedForDeletion, ServiceControlOutputParser.ClassifyFailureCode(code));
    }

    [Fact]
    public void それ以外のコードは失敗として扱う()
    {
        var output = "[SC] OpenService FAILED 5:\n\nAccess is denied.\n";

        var code = ServiceControlOutputParser.ExtractFailureCode(output);

        Assert.Equal(5, code);
        Assert.Equal(RemovalResult.Failed, ServiceControlOutputParser.ClassifyFailureCode(code));
    }

    [Fact]
    public void 失敗コードを含まない出力ではnullを返し失敗として扱う()
    {
        Assert.Null(ServiceControlOutputParser.ExtractFailureCode("[SC] DeleteService SUCCESS"));
        Assert.Null(ServiceControlOutputParser.ExtractFailureCode(""));
        Assert.Null(ServiceControlOutputParser.ExtractFailureCode(null));
        Assert.Equal(RemovalResult.Failed, ServiceControlOutputParser.ClassifyFailureCode(null));
    }
}
