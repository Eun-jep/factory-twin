using System.IO;
using System.Windows;
using System.Windows.Threading;
using FactoryHmi.Operations;

namespace FactoryHmi.App;

public partial class App : Application
{
    private Fleet? _fleet;
    private AlarmFeed? _alarms;
    private AuditRecorder? _recorder;

    /// <summary>예상 밖 오류의 기록 위치. 화면이 오류로 조용히 죽거나 조용히 삼키지 않도록 기록하고 운전자에게도 알린다.</summary>
    public static string ErrorLogPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FactoryHmi", "error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
                File.AppendAllText(ErrorLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\n\n");
            }
            catch (IOException)
            {
                // 기록할 수 없어도 알리는 것은 계속한다
            }
            args.Handled = true;       // 화면을 닫지 않는다: 오류 때문에 운전자가 비상정지 버튼을 잃으면 안 된다
            MessageBox.Show($"예상하지 못한 오류가 났습니다.\n{args.Exception.GetType().Name}: {args.Exception.Message}\n\n기록: {ErrorLogPath}",
                "운전 화면 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        LaunchOptions options;
        try
        {
            options = LaunchOptions.Parse(e.Args);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(ex.Message, "실행 옵션 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        var session = new OperatorSession(OperatorSession.PinCheck(options.AdminPin));     // 처음에는 운전자 권한

        // 명령 이력: 못 열어도 운전은 계속한다 (이력 때문에 비상정지를 못 누르게 되면 안 된다). 대신 눈에 띄게 알린다.
        AuditLog? audit = null;
        string auditPath = options.AuditLogPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FactoryHmi", "audit.jsonl");
        try
        {
            audit = AuditLog.Open(auditPath);
            _recorder = new AuditRecorder(audit, session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"명령 이력 파일을 열 수 없습니다.\n{auditPath}\n{ex.Message}\n\n이력을 남기지 못한 채로 운전 화면을 엽니다.",
                "명령 이력", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _fleet = Fleet.Create(options.Host, options.BasePort, options.Count, TimeSpan.FromSeconds(1), session, audit: audit);
        var history = audit is null ? null : new AuditViewModel(audit);
        _alarms = new AlarmFeed(new CollectorClient(options.CollectorUri), session, audit);
        if (options.LoginAdminPin is { } loginPin && session.TryLoginAdmin(loginPin) != LoginResult.Success)
        {
            MessageBox.Show("--login-admin의 PIN이 맞지 않아 운전자 권한으로 시작합니다.", "자동 로그인 실패",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        var window = new MainWindow(_fleet, history, _alarms);
        if (options.Background || options.ScreenshotPath is not null)
        {
            // 화면 확인·자동 시험용: 화면 밖에 띄우고 포커스를 가져가지 않아, 같은 PC에서 다른 일을 하는 사람을 방해하지 않는다
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = 0;
        }
        if (options.WindowWidth is { } width) window.Width = width;
        window.Show();
        _fleet.StartPolling();
        _alarms.Start();

        if (options.ScreenshotPath is { } path)
        {
            // 확인용: 일정 시간 뒤 화면을 저장하고 끝낸다 (값이 채워질 시간을 준다)
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(options.ScreenshotAfterSeconds) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    window.SaveScreenshot(path);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(path + ".error.txt", ex.ToString());
                }
                Shutdown();
            };
            timer.Start();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 읽기 루프를 멈추고 연결을 닫는다 (오래 걸리면 기다리지 않는다)
        _recorder?.Dispose();
        _alarms?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _fleet?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        base.OnExit(e);
    }
}
