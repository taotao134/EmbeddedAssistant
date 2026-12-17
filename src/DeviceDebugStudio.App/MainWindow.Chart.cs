using System.ComponentModel;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeviceDebugStudio.App.ViewModels;
using DeviceDebugStudio.Core.Terminal;
using DeviceDebugStudio.Core.Transports;
using DeviceDebugStudio.Infrastructure.Persistence;
using DeviceDebugStudio.Infrastructure.Transports;
using DeviceDebugStudio.Infrastructure.Updates;
using Microsoft.Win32;
using ScottPlot.Plottables;
using Serilog;
using Wpf.Ui.Appearance;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace DeviceDebugStudio.App;

public partial class MainWindow
{
    private readonly Queue<ChartSample> _samples = new();
    private ScottPlot.WPF.WpfPlot? _plot;
    private ScottPlot.WPF.WpfPlot RealtimePlot => _plot ??= new();

    private void OnSample(ChartSample sample)
    {
        if (_samples.Count >= 200000) _samples.Dequeue();
        _samples.Enqueue(sample);
        _chartDirty = true;
    }

    private void ResetChart()
    {
        _samples.Clear();
        _chartDirty = true;
        RefreshChart();
    }

    private void OnChartVisibility(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue) return;
        if (ChartHost.Children.Count == 0) ChartHost.Children.Add(RealtimePlot);
        _chartDirty = true;
        RefreshChart();
    }

    private void OnChartSpanChanged(object sender, RoutedEventArgs e) => _chartDirty = true;
    private void OnClearChartClick(object sender, RoutedEventArgs e) => _viewModel.ClearChart();

    private IEnumerable<ChartSample> ChartWindow()
    {
        if (_samples.Count == 0) return [];
        if (ChartSpan.SelectedIndex == 3)
            return _samples.TakeLast(int.TryParse(ChartCount.Text, out int n) ? Math.Clamp(n, 1, 200000) : 1000);
        var span = TimeSpan.FromMinutes(ChartSpan.SelectedIndex switch { 1 => 5, 2 => 30, _ => 1 });
        var start = _samples.Last().Timestamp - span;
        return _samples.Where(s => s.Timestamp >= start);
    }

    private void RefreshChart()
    {
        if (!_chartDirty || !ChartHost.IsVisible || _plot == null) return;
        _chartDirty = false;
        var plot = _plot.Plot;
        plot.Clear();
        var data = ChartWindow().ToArray();
        if (data.Length > 0)
        {
            var start = data[0].Timestamp;
            var channels = data.GroupBy(s => (s.Endpoint, s.Channel)).ToArray();
            foreach (var group in channels.Take(16))
            {
                int step = Math.Max(1, group.Count() / 3000);
                var points = group.Where((_, i) => i % step == 0 || i == group.Count()-1).ToArray();
                var line = plot.Add.Scatter(points.Select(p => (p.Timestamp - start).TotalSeconds).ToArray(), points.Select(p => p.Value).ToArray());
                line.MarkerSize = points.Length > 80 ? 0 : 3;
                line.LegendText = $"{group.Key.Endpoint} {group.Key.Channel}";
            }
            plot.ShowLegend();
            if (channels.Length > 16) _viewModel.StatusText = "图表显示前 16 个通道，CSV 包含当前范围全部通道";
            plot.XLabel("Time (s)");
            plot.Axes.AutoScale();
        }
        _plot.Refresh();
    }

    private async void OnExportChartCsvClick(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new() { Filter = "CSV 文件 (*.csv)|*.csv", FileName = $"Chart_{DateTime.Now:yyyyMMdd_HHmmss}.csv" };
        if (dialog.ShowDialog(this) != true) return;
        var samples = ChartWindow().ToArray();
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        await File.WriteAllLinesAsync(dialog.FileName, samples.Select(s => FormattableString.Invariant(
            $"{s.Timestamp:O},{Quote(s.Endpoint)},{Quote(s.Channel)},{s.Value:R}")).Prepend("Timestamp,Endpoint,Channel,Value"), new UTF8Encoding(true));
    }
}
