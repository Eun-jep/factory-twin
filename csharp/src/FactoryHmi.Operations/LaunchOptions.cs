namespace FactoryHmi.Operations;

/// <summary>
/// 운전 화면 실행 옵션. 사용법:
///   FactoryHmi.exe [--host 127.0.0.1] [--base-port 5021] [--count 6] [--admin-pin 1234]
///                  [--login-admin PIN] [--background]
///                  [--collector http://127.0.0.1:8000] [--audit-log 파일.jsonl]
///                  [--width 픽셀]                                     (창 너비. 화면 절반에 놓고 찍는 경우 등)
///                  [--screenshot 파일.png [--screenshot-after 초]]   (화면을 그림 파일로 저장하고 끝낸다. 확인·문서용)
/// </summary>
public sealed record LaunchOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int BasePort { get; init; } = 5021;
    public int Count { get; init; } = 6;
    /// <summary>관리자 전환에 쓰는 시연용 PIN. 실제 인증이 아니다(README의 한계 참고).</summary>
    public string AdminPin { get; init; } = "1234";
    /// <summary>시작할 때 이 PIN으로 관리자 로그인한다 (시연·화면 확인용. PIN을 알아야 하고, 사람이 로그인하는 것과 같은 경로다).</summary>
    public string? LoginAdminPin { get; init; }

    /// <summary>화면 밖에 띄우고 포커스를 가져가지 않는다 (자동 확인용). --screenshot이면 자동으로 켜진다.</summary>
    public bool Background { get; init; }
    /// <summary>창 너비(픽셀). 없으면 기본 크기. 좁은 폭에서 글자가 잘리지 않는지 확인할 때도 쓴다.</summary>
    public int? WindowWidth { get; init; }
    public string? ScreenshotPath { get; init; }
    public double ScreenshotAfterSeconds { get; init; } = 3;

    /// <summary>알람을 읽고 확인할 수집기의 웹 주소. 수집기가 꺼져 있어도 운전 화면은 동작한다.</summary>
    public Uri CollectorUri { get; init; } = new("http://127.0.0.1:8000/");

    /// <summary>명령 이력 파일. 없으면 앱이 사용자 폴더의 기본 위치를 쓴다.</summary>
    public string? AuditLogPath { get; init; }

    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        var o = new LaunchOptions();
        for (int i = 0; i < args.Count; i++)
        {
            string name = args[i];
            string Next() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{name} 뒤에 값이 필요합니다.");
            switch (name)
            {
                case "--host":
                    o = o with { Host = Next() };
                    break;
                case "--base-port":
                    o = o with { BasePort = ParseInt(name, Next(), 1, 65535) };
                    break;
                case "--count":
                    o = o with { Count = ParseInt(name, Next(), 1, 32) };
                    break;
                case "--admin-pin":
                    string pin = Next();
                    if (pin.Length < 4 || pin.Length > 32 || pin.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                        throw new ArgumentException("--admin-pin은 공백 없는 4~32자여야 합니다.");
                    o = o with { AdminPin = pin };
                    break;
                case "--login-admin":
                    o = o with { LoginAdminPin = Next() };
                    break;
                case "--background":
                    o = o with { Background = true };
                    break;
                case "--collector":
                    string url = Next();
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
                        throw new ArgumentException($"--collector는 http:// 또는 https:// 주소여야 합니다: {url}");
                    o = o with { CollectorUri = uri };
                    break;
                case "--audit-log":
                    string auditPath = Next();
                    if (string.IsNullOrWhiteSpace(auditPath))
                        throw new ArgumentException("--audit-log 경로가 비어 있습니다.");
                    o = o with { AuditLogPath = auditPath };
                    break;
                case "--width":
                    o = o with { WindowWidth = ParseInt(name, Next(), 600, 7680) };
                    break;
                case "--screenshot":
                    o = o with { ScreenshotPath = Next() };
                    break;
                case "--screenshot-after":
                    o = o with { ScreenshotAfterSeconds = ParseInt(name, Next(), 0, 600) };
                    break;
                default:
                    throw new ArgumentException($"알 수 없는 옵션입니다: {name}");
            }
        }
        if (o.BasePort + o.Count - 1 > 65535)
            throw new ArgumentException("포트 범위를 넘습니다(--base-port + --count).");
        return o;
    }

    private static int ParseInt(string name, string text, int min, int max) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int v)
        && v >= min && v <= max
            ? v
            : throw new ArgumentException($"{name} 값은 {min}~{max} 사이의 숫자여야 합니다: {text}");
}
