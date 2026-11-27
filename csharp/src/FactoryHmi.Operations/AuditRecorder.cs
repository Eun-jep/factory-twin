namespace FactoryHmi.Operations;

/// <summary>세션에서 일어난 일(관리자 로그인·로그아웃·이름 변경)을 이력에 옮겨 적는다.</summary>
public sealed class AuditRecorder : IDisposable
{
    public const string SessionEquipment = "(화면)";

    private readonly AuditLog _log;
    private readonly OperatorSession _session;

    public AuditRecorder(AuditLog log, OperatorSession session)
    {
        _log = log;
        _session = session;
        _session.Activity += OnActivity;
    }

    private void OnActivity(SessionEvent e)
    {
        var (action, outcome, message) = e.Kind switch
        {
            SessionActivity.AdminLoginSucceeded => ("관리자 로그인", AuditOutcome.Success, "관리자 권한을 얻었습니다"),
            SessionActivity.AdminLoginFailed => ("관리자 로그인", AuditOutcome.Failed, "PIN이 맞지 않습니다"),
            SessionActivity.AdminLoginLocked => ("관리자 로그인", AuditOutcome.Failed, "PIN을 여러 번 틀려 잠겼습니다"),
            SessionActivity.AdminLoginBlocked => ("관리자 로그인", AuditOutcome.Denied, "잠겨 있는 동안의 시도라 거절했습니다"),
            SessionActivity.AdminLogout => ("로그아웃", AuditOutcome.Info, "운전자 권한으로 돌아갔습니다"),
            SessionActivity.NameChanged => ("이름 변경", AuditOutcome.Info, "사용자 이름을 바꿨습니다"),
            _ => ("세션", AuditOutcome.Info, e.Kind.ToString()),
        };
        // 이름 변경은 새 이름으로, 나머지는 그 시점의 이름과 권한으로 남긴다
        _log.Record(_session, SessionEquipment, action, e.Detail, outcome, message);
    }

    public void Dispose() => _session.Activity -= OnActivity;
}
