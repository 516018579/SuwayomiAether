using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Suwayomi.Client.Converters;

/// <summary>
/// 把 <c>true</c> / <c>false</c> 映射成两个 double。用于淡入淡出窗口蒙层，
/// 让亚克力（模糊桌面）层只在用户主动要求时才透出来。
/// </summary>
public sealed class BoolToDoubleConverter : IValueConverter
{
    public double True { get; set; } = 1;

    public double False { get; set; } = 0;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? True : False;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
