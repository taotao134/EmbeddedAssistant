using System.Windows;
using DeviceDebugStudio.Infrastructure.Persistence;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App.Dialogs;

/// <summary>
/// 终端多级关键词高亮规则配置对话框。
/// </summary>
public partial class HighlightRulesDialog : FluentWindow
{
    /// <summary>
    /// 初始化高亮规则编辑对话框。
    /// </summary>
    /// <param name="owner">所属父窗口。</param>
    /// <param name="errorKeywords">当前错误级别关键词文本。</param>
    /// <param name="warnKeywords">当前警告级别关键词文本。</param>
    public HighlightRulesDialog(Window owner, string errorKeywords, string warnKeywords)
    {
        Owner = owner;
        InitializeComponent();
        ErrorKeywordsTextBox.Text = errorKeywords;
        WarnKeywordsTextBox.Text = warnKeywords;
    }

    /// <summary>
    /// 获取编辑后的错误级别关键词文本。
    /// </summary>
    public string ErrorKeywords => ErrorKeywordsTextBox.Text;

    /// <summary>
    /// 获取编辑后的警告级别关键词文本。
    /// </summary>
    public string WarnKeywords => WarnKeywordsTextBox.Text;

    /// <summary>
    /// 窗口句柄创建后同步应用标题栏主题。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        App.ApplyWindowTitleBarTheme(this, ApplicationThemeManager.GetAppTheme());
    }

    private void OnResetDefaultClick(object sender, RoutedEventArgs e)
    {
        ErrorKeywordsTextBox.Text = AppSettings.DefaultTerminalErrorHighlightKeywords;
        WarnKeywordsTextBox.Text = AppSettings.DefaultTerminalWarnHighlightKeywords;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnApplyClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
