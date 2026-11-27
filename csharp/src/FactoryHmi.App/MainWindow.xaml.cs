using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FactoryHmi.Operations;

namespace FactoryHmi.App;

public partial class MainWindow : Window
{
    private readonly Fleet _fleet;

    /// <param name="history">명령 이력 목록. 없으면 이력 패널은 비어 있다.</param>
    /// <param name="alarms">알람 목록.</param>
    public MainWindow(Fleet fleet, AuditViewModel? history = null, AlarmFeed? alarms = null)
    {
        InitializeComponent();
        _fleet = fleet;
        DataContext = fleet;
        HistoryPanel.DataContext = history;      // 설비 카드는 Fleet을, 아래 두 패널은 각자의 모델을 본다
        AlarmPanel.DataContext = alarms;
    }

    private void OnAdminLogin(object sender, RoutedEventArgs e) =>
        new PinDialog(_fleet.Session) { Owner = this }.ShowDialog();

    private void OnLogout(object sender, RoutedEventArgs e) => _fleet.Session.Logout();

    /// <summary>창을 그림 파일(PNG)로 저장한다. 화면 확인과 문서용이고, 운전에는 쓰이지 않는다.</summary>
    public void SaveScreenshot(string path)
    {
        UpdateLayout();
        var root = (FrameworkElement)Content;            // 창 테두리를 빼고 내용만 그린다
        var dpi = VisualTreeHelper.GetDpi(this);
        int width = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);
        var bitmap = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
