using System.Windows;
using Wpf.Ui.Controls;

namespace Purge.UI
{
    /// <summary>
    /// アプリを消す流れ、残存物まわりの挙動(おすすめ/要確認の分け方、控えと削除直後の「戻す」、
    /// 削除後の自動再スキャン)、不明フォルダ、復元、Pro版で増える機能を、実画面の画像と一緒に事前に伝えるための説明画面。
    /// 入口はメインメニューだけに置き、流れの中には挟まない。
    /// </summary>
    public partial class TutorialWindow : FluentWindow
    {
        public TutorialWindow()
        {
            InitializeComponent();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
