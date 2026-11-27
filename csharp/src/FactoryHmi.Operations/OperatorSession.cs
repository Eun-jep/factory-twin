using System.Security.Cryptography;
using System.Text;

namespace FactoryHmi.Operations;

public enum UserRole { Operator, Admin }

/// <summary>운전자가 설비에 할 수 있는 조작 종류. 권한은 이 단위로 나눈다.</summary>
public enum OperatorAction { Start, Stop, EmergencyStop, Reset, SetMode, SetSpeed, AckAlarm }

public static class Permissions
{
    /// <summary>
    /// 운전자: 시작·정지·비상정지. 관리자: 모두(리셋·속도 설정·모드 전환 포함).
    /// 비상정지는 누구에게나 항상 허용한다 — 사람을 보호하는 조작이 권한 때문에 막히면 안 된다.
    /// 알람 확인(ACK)도 운전자에게 허용한다: 알람을 보고 확인하는 것이 운전자의 일이다 (누가 확인했는지는 이름으로 남는다).
    /// 이 규칙은 운전 화면의 규칙이다. 설비(시뮬레이터)는 누가 보냈는지 모르고, 인터록만 검사한다.
    /// </summary>
    public static bool Allows(UserRole role, OperatorAction action) =>
        action is OperatorAction.Start or OperatorAction.Stop or OperatorAction.EmergencyStop or OperatorAction.AckAlarm
        || role == UserRole.Admin;

    public static string RoleText(UserRole role) => role == UserRole.Admin ? "관리자" : "운전자";
}

public enum LoginResult { Success, WrongPin, Locked }

/// <summary>세션에서 일어난 일 중 이력에 남길 것들.</summary>
public enum SessionActivity
{
    AdminLoginSucceeded,
    AdminLoginFailed,          // PIN이 틀렸다
    AdminLoginLocked,          // 틀린 횟수가 차서 잠겼다
    AdminLoginBlocked,         // 잠겨 있는 동안의 시도 (맞는 PIN이어도 받지 않았다)
    AdminLogout,
    NameChanged,
}

public sealed record SessionEvent(SessionActivity Kind, string User, string? Detail);

/// <summary>
/// 지금 화면을 쓰는 사람: 이름과 권한. 명령 이력(단계 5)에 "누가"로 남는다.
/// 관리자로 바꾸려면 PIN이 필요하고, 틀리면 잠깐 잠근다(무작위로 눌러 보는 것을 늦춘다).
/// 시연용 PIN이며 실제 인증이 아니다 — 한계는 README에 적었다.
/// </summary>
public sealed class OperatorSession : Observable
{
    public const int MaxNameLength = 20;
    public const string DefaultName = "운전자";

    private readonly Func<string, bool> _checkPin;
    private readonly TimeProvider _time;
    private readonly int _maxAttempts;
    private readonly TimeSpan _lockout;
    private string _name = DefaultName;
    private UserRole _role = UserRole.Operator;
    private int _failedAttempts;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    public OperatorSession(Func<string, bool> checkPin, TimeProvider? time = null, int maxAttempts = 3, TimeSpan? lockout = null)
    {
        _checkPin = checkPin;
        _time = time ?? TimeProvider.System;
        _maxAttempts = maxAttempts;
        _lockout = lockout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>PIN을 그대로 보관하지 않고 해시로 비교하는 검사 함수를 만든다 (시간 차이로 맞춘 자리 수를 알아내지 못하게 고정 시간 비교).</summary>
    public static Func<string, bool> PinCheck(string pin)
    {
        if (string.IsNullOrWhiteSpace(pin)) throw new ArgumentException("PIN이 비어 있습니다.");
        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(pin));
        return attempt => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(attempt ?? "")), expected);
    }

    /// <summary>시험용: 처음부터 관리자이고 PIN 검사가 없다. 실제 화면은 이것을 쓰지 않는다.</summary>
    public static OperatorSession Unrestricted() =>
        new(_ => true) { _role = UserRole.Admin };

    /// <summary>
    /// 화면의 이름 칸. 앞뒤 공백과 제어 문자를 지우고 20자로 자른다. 비면 기본 이름으로 돌아간다
    /// (입력 중인 칸이 오류로 막히지 않게 하면서 이력에 이상한 이름이 남지 않게 한다).
    /// </summary>
    public string Name
    {
        get => _name;
        set
        {
            var cleaned = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleaned.Length > MaxNameLength) cleaned = cleaned[..MaxNameLength].TrimEnd();
            if (cleaned.Length == 0) cleaned = DefaultName;
            string previous = _name;
            if (Set(ref _name, cleaned))
                Notify(SessionActivity.NameChanged, $"{previous} → {cleaned}");
        }
    }

    /// <summary>이력에 남길 일이 생길 때마다 알린다. 이 알림 때문에 생긴 오류가 로그인 같은 동작을 막지 않는다.</summary>
    public event Action<SessionEvent>? Activity;

    private void Notify(SessionActivity kind, string? detail = null)
    {
        try { Activity?.Invoke(new SessionEvent(kind, _name, detail)); }
        catch (Exception) { /* 이력 쪽 오류가 로그인·로그아웃을 되돌리면 안 된다 */ }
    }

    public UserRole Role => _role;
    public bool IsAdmin => _role == UserRole.Admin;
    public string RoleText => Permissions.RoleText(_role);

    public bool Allows(OperatorAction action) => Permissions.Allows(_role, action);

    /// <summary>잠겨 있으면 남은 시간, 아니면 null.</summary>
    public TimeSpan? LockedFor
    {
        get
        {
            var left = _lockedUntil - _time.GetUtcNow();
            return left > TimeSpan.Zero ? left : null;
        }
    }

    public LoginResult TryLoginAdmin(string pin)
    {
        if (LockedFor is not null)                                // 잠긴 동안에는 맞는 PIN이어도 받지 않는다
        {
            Notify(SessionActivity.AdminLoginBlocked);
            return LoginResult.Locked;
        }
        if (_checkPin(pin))
        {
            _failedAttempts = 0;
            SetRole(UserRole.Admin);
            Notify(SessionActivity.AdminLoginSucceeded);
            return LoginResult.Success;
        }
        if (++_failedAttempts >= _maxAttempts)
        {
            _failedAttempts = 0;
            _lockedUntil = _time.GetUtcNow() + _lockout;
            Raise(nameof(LockedFor));
            Notify(SessionActivity.AdminLoginLocked, $"{_lockout.TotalSeconds:0}초 동안 잠금");
            return LoginResult.Locked;
        }
        Notify(SessionActivity.AdminLoginFailed, $"{_failedAttempts}/{_maxAttempts}번째 실패");
        return LoginResult.WrongPin;
    }

    public void Logout()
    {
        bool wasAdmin = _role == UserRole.Admin;
        SetRole(UserRole.Operator);
        if (wasAdmin) Notify(SessionActivity.AdminLogout);
    }

    private void SetRole(UserRole role)
    {
        if (_role == role) return;
        _role = role;
        Raise(nameof(Role));
        Raise(nameof(IsAdmin));
        Raise(nameof(RoleText));
    }
}
