using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using DeviceDebugStudio.App.Views;

namespace DeviceDebugStudio.Tests;

public sealed class BaudRatePickerTests
{
    [Theory]
    [InlineData(1500000, true, -1)]
    [InlineData(115200, true, 0)]
    [InlineData(1500000, false, -1)]
    [InlineData(115200, false, 0)]
    public void PreviousPresetCanBeSelectedAgainAfterEditOrProfileLoad(int rate, bool typed, int expectedIndex)
    {
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                var model = new RateModel();
                var picker = new TestPicker
                {
                    ItemsSource = new[] { 115200, 460800, 921600 },
                    Template = (ControlTemplate)XamlReader.Parse("""
                        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                         TargetType="ComboBox">
                            <TextBox Name="PART_EditableTextBox"/>
                        </ControlTemplate>
                        """)
                };
                var binding = picker.SetBinding(ComboBox.TextProperty, new Binding(nameof(RateModel.BaudRate))
                {
                    Source = model,
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                });
                picker.ApplyTemplate();
                var editor = (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
                picker.SelectedIndex = 1;
                Assert.Equal(460800, model.BaudRate);
                if (typed)
                {
                    editor.Text = rate.ToString();
                }
                else
                {
                    model.BaudRate = rate;
                    binding.UpdateTarget();
                }

                picker.OpenList();
                Assert.Equal(expectedIndex, picker.SelectedIndex);
                Assert.Equal(rate.ToString(), editor.Text);
                Assert.Equal(rate, model.BaudRate);
                Assert.False(binding.HasError);

                picker.SelectedIndex = 1;
                Assert.Equal("460800", editor.Text);
                Assert.Equal(460800, model.BaudRate);
                picker.SelectedIndex = 2;
                Assert.Equal(921600, model.BaudRate);
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        failure?.Throw();
    }

    private sealed class TestPicker : BaudRatePicker
    {
        public void OpenList() => OnDropDownOpened(EventArgs.Empty);
    }

    private sealed class RateModel
    {
        public int BaudRate { get; set; } = 115200;
    }
}
