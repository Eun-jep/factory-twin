using System.Windows;
using System.Windows.Threading;
using FactoryHmi.Operations;

namespace FactoryHmi.App;

/// <summary>관리자 PIN 입력 창. 판단(맞는지, 잠겼는지)은 OperatorSession이 하고, 이 창은 결과를 보여 줄 뿐이다.</summary>
public partial class PinDialog : Window
{
    private readonly OperatorSession _session;
    private readonly DispatcherTimer _lockTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public PinDialog(OperatorSession session)
    {
        InitializeComponent();
        _session = session;
        _lockTimer.Tick += (_, _) => UpdateLockState();
        Loaded += (_, _) =>
        {
            UpdateLockState();
            PinBox.Focus();
        };
        Closed += (_, _) => _lockTimer.Stop();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        string pin = PinBox.Password;
        PinBox.Clear();                       // 화면에 PIN을 남겨 두지 않는다
        switch (_session.TryLoginAdmin(pin))
        {
            case LoginResult.Success:
                DialogResult = true;
                break;
            case LoginResult.WrongPin:
                ShowError("PIN이 맞지 않습니다.");
                PinBox.Focus();
                break;
            case LoginResult.Locked:
                UpdateLockState();
                break;
        }
    }

    /// <summary>잠겨 있으면 남은 시간을 보여 주고 로그인 버튼을 막는다. 시간이 지나면 저절로 풀린다.</summary>
    private void UpdateLockState()
    {
        if (_session.LockedFor is { } left)
        {
            ShowError($"PIN을 여러 번 틀려 잠겼습니다. {Math.Ceiling(left.TotalSeconds):0}초 뒤에 다시 시도하세요.");
            OkButton.IsEnabled = false;
            PinBox.IsEnabled = false;
            _lockTimer.Start();
        }
        else
        {
            if (!OkButton.IsEnabled) ErrorText.Visibility = Visibility.Collapsed;
            OkButton.IsEnabled = true;
            PinBox.IsEnabled = true;
            _lockTimer.Stop();
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
