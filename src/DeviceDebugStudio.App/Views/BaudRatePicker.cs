using System.Windows.Controls;

namespace DeviceDebugStudio.App.Views;

public class BaudRatePicker : ComboBox
{
    public BaudRatePicker()
    {
        IsEditable = true;
        IsTextSearchEnabled = false;
    }

    protected override void OnDropDownOpened(EventArgs e)
    {
        // 禁用前缀补全后，手输或加载配置只会更新 Text。残留的选中项再次被点击时不会触发选择变化。
        string text = Text;
        int index = int.TryParse(text, out int rate) && rate.ToString() == text
            ? Items.IndexOf(rate)
            : -1;
        if (SelectedIndex != index)
        {
            SelectedIndex = index;
            // 清除旧选项时 WPF 会一并清空编辑框，保留自定义输入及其双向绑定。
            if (Text != text)
            {
                SetCurrentValue(TextProperty, text);
            }
        }

        base.OnDropDownOpened(e);
    }
}
