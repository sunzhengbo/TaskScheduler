using System;
using System.Globalization;

using Avalonia.Data.Converters;

using TaskScheduler.Core.Models;

namespace TaskScheduler.App.Converters;

public sealed class TriggerTypeToDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is TriggerType type
        ? type switch
        {
            TriggerType.Cron => "Cron 表达式",
            TriggerType.Simple => "简单间隔",
            TriggerType.OnStartup => "开机启动",
            TriggerType.Random => "随机调度",
            _ => type.ToString()
        }
        : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
