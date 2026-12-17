namespace DeviceDebugStudio.App.ViewModels;

public readonly record struct ChartSample(DateTimeOffset Timestamp, string Endpoint, string Channel, double Value);
