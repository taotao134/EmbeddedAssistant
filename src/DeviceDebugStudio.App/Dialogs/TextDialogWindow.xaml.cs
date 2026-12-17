using System.Windows;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App.Dialogs;

/// <summary>
/// 通用主题化文本查看与编辑对话框，用于发送预览及指令序列编辑。
/// </summary>
public partial class TextDialogWindow : FluentWindow
{
    private readonly bool _readOnly;

    /// <summary>
    /// 初始化文本对话框实例。
    /// </summary>
    /// <param name="owner">所属父窗口。</param>
    /// <param name="title">窗口标题。</param>
    /// <param name="hint">顶部提示说明文字。</param>
    /// <param name="text">初始文本内容。</param>
    /// <param name="confirmText">主确认按钮文案。</param>
    /// <param name="readOnly">是否为只读预览模式。</param>
    public TextDialogWindow(Window owner, string title, string hint, string text, string confirmText, bool readOnly = false)
    {
        Owner = owner;
        _readOnly = readOnly;
        InitializeComponent();

        Title = title;
        DialogTitleBar.Title = title;
        HintTextBlock.Text = hint;
        ContentTextBox.Text = text;
        ContentTextBox.IsReadOnly = readOnly;
        ConfirmButton.Content = confirmText;

        if (readOnly)
        {
            // 只读视图使用次级表面底色以区分可编辑输入框，并提供独立复制按钮。
            ContentTextBox.SetResourceReference(BackgroundProperty, "SubtleToolbarBackgroundBrush");
            CopyButton.Visibility = Visibility.Visible;
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.IsCancel = true;
        }
    }

    /// <summary>
    /// 获取用户在编辑框中最终确认的文本内容。
    /// </summary>
    public string ResultText => ContentTextBox.Text;

    /// <summary>
    /// 窗口句柄创建后同步应用系统标题栏深浅主题。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        App.ApplyWindowTitleBarTheme(this, ApplicationThemeManager.GetAppTheme());
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ContentTextBox.Text);
        }
        catch (Exception)
        {
            // 剪贴板被其他程序占用时忽略异常，避免弹窗崩溃。
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnConfirmClick(object sender, RoutedEventArgs e) => DialogResult = !_readOnly;
}
