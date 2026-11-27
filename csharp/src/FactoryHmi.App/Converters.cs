using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using FactoryHmi.Operations;

namespace FactoryHmi.App;

/// <summary>상태 종류를 색으로 바꾼다. 색만으로 구분하지 않도록 화면에는 글자도 함께 보인다.</summary>
public sealed class ToneToBrushConverter : IValueConverter
{
    private static readonly Dictionary<Tone, Brush> Brushes = new()
    {
        [Tone.Normal] = Freeze("#2EA043"),
        [Tone.Warning] = Freeze("#D29922"),
        [Tone.Fault] = Freeze("#F85149"),
        [Tone.EmergencyStop] = Freeze("#B62324"),
        [Tone.Stopped] = Freeze("#388BFD"),
        [Tone.Offline] = Freeze("#6E7681"),
    };

    public static Brush For(Tone tone) => Brushes[tone];

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Tone tone ? Brushes[tone] : Brushes[Tone.Offline];

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// 로봇 그림의 몸통 색. 웹 3D 화면과 같은 색을 쓴다(정상 주황, 주의 노랑, 이상 빨강, 끊김 회색).
/// 정지·비상정지는 설비의 건강 상태가 아니라 운전 상태라서 몸통 색은 건강 상태를 따른다
/// (비상정지는 이상과 같은 빨강으로 눈에 띄게 한다).
/// </summary>
public sealed class ToneToRobotBrushConverter : IValueConverter
{
    private static readonly Brush Normal = ToneToBrushConverter.Freeze("#F08A1C");
    private static readonly Brush Warning = ToneToBrushConverter.Freeze("#F0B429");
    private static readonly Brush Fault = ToneToBrushConverter.Freeze("#E5484D");
    private static readonly Brush Offline = ToneToBrushConverter.Freeze("#566079");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Tone tone ? tone switch
        {
            Tone.Warning => Warning,
            Tone.Fault or Tone.EmergencyStop => Fault,
            Tone.Offline => Offline,
            _ => Normal,
        } : Offline;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>상태 표시 알약 위의 글자색: 어두운 배경에서 읽히도록 대부분 흰색, 노랑일 때만 어둡게.</summary>
public sealed class ToneToTextBrushConverter : IValueConverter
{
    private static readonly Brush Dark = ToneToBrushConverter.Freeze("#0D1117");
    private static readonly Brush Light = ToneToBrushConverter.Freeze("#FFFFFF");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Tone.Warning ? Dark : Light;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LevelToBrushConverter : IValueConverter
{
    private static readonly Brush Info = ToneToBrushConverter.Freeze("#8B949E");
    private static readonly Brush Warning = ToneToBrushConverter.Freeze("#E3B341");
    private static readonly Brush Error = ToneToBrushConverter.Freeze("#FF7B72");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is MessageLevel level ? level switch
        {
            MessageLevel.Warning => Warning,
            MessageLevel.Error => Error,
            _ => Info,
        } : Info;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>참이면 숨기고 거짓이면 보인다 (관리자일 때 "관리자 로그인" 버튼을 숨기는 데 쓴다).</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null or "" ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
