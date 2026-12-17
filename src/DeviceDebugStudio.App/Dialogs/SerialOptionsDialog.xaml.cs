using System.Windows;
using System.Windows.Controls;
using DeviceDebugStudio.Core.Transports;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App.Dialogs;

/// <summary>
/// 串口高级参数（数据位、校验位、停止位、流控）配置对话框。
/// </summary>
public partial class SerialOptionsDialog : FluentWindow
{
    /// <summary>
    /// 初始化串口高级参数配置对话框。
    /// </summary>
    /// <param name="owner">所属父窗口。</param>
    /// <param name="dataBits">当前数据位。</param>
    /// <param name="parity">当前校验位。</param>
    /// <param name="stopBits">当前停止位。</param>
    /// <param name="handshake">当前流控模式。</param>
    public SerialOptionsDialog(
        Window owner,
        int dataBits,
        SerialParity parity,
        SerialStopBits stopBits,
        SerialHandshake handshake)
    {
        Owner = owner;
        InitializeComponent();

        DataBitsComboBox.ItemsSource = new[] { 5, 6, 7, 8 };
        ParityComboBox.ItemsSource = Enum.GetValues<SerialParity>();
        StopBitsComboBox.ItemsSource = Enum.GetValues<SerialStopBits>();
        HandshakeComboBox.ItemsSource = Enum.GetValues<SerialHandshake>();

        DataBitsComboBox.SelectedItem = dataBits;
        ParityComboBox.SelectedItem = parity;
        StopBitsComboBox.SelectedItem = stopBits;
        HandshakeComboBox.SelectedItem = handshake;
        UpdatePreview();
    }

    /// <summary>
    /// 获取选择的数据位。
    /// </summary>
    public int SelectedDataBits => DataBitsComboBox.SelectedItem is int bits ? bits : 8;

    /// <summary>
    /// 获取选择的校验位。
    /// </summary>
    public SerialParity SelectedParity => ParityComboBox.SelectedItem is SerialParity parity ? parity : SerialParity.None;

    /// <summary>
    /// 获取选择的停止位。
    /// </summary>
    public SerialStopBits SelectedStopBits => StopBitsComboBox.SelectedItem is SerialStopBits stop ? stop : SerialStopBits.One;

    /// <summary>
    /// 获取选择的流控方式。
    /// </summary>
    public SerialHandshake SelectedHandshake => HandshakeComboBox.SelectedItem is SerialHandshake flow ? flow : SerialHandshake.None;

    /// <summary>
    /// 格式化串口帧格式简写（如 8N1、8E1·RTS）。
    /// </summary>
    public static string FormatFrameSummary(int dataBits, SerialParity parity, SerialStopBits stopBits, SerialHandshake handshake)
    {
        string parityCode = parity switch
        {
            SerialParity.None => "N",
            SerialParity.Odd => "O",
            SerialParity.Even => "E",
            SerialParity.Mark => "M",
            SerialParity.Space => "S",
            _ => "N"
        };
        string stopCode = stopBits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1"
        };
        string flowSuffix = handshake switch
        {
            SerialHandshake.RtsCts => "·RTS",
            SerialHandshake.XOnXOff => "·XON",
            SerialHandshake.RtsCtsXOnXOff => "·RTS/XON",
            _ => string.Empty
        };
        return $"{dataBits}{parityCode}{stopCode}{flowSuffix}";
    }

    /// <summary>
    /// 窗口句柄创建后同步应用标题栏主题。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        App.ApplyWindowTitleBarTheme(this, ApplicationThemeManager.GetAppTheme());
    }

    private void OnOptionSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (PreviewSummaryText is null)
        {
            return;
        }
        PreviewSummaryText.Text = FormatFrameSummary(SelectedDataBits, SelectedParity, SelectedStopBits, SelectedHandshake);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnApplyClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
