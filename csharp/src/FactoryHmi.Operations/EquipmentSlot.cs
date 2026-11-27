using System.Diagnostics;
using System.Windows.Input;
using FactoryHmi.Modbus;

namespace FactoryHmi.Operations;

public sealed record SlotOptions
{
    /// <summary>상태를 읽는 간격. 고정 주기(밀리면 몰아 읽지 않고 다시 맞춘다).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 하트비트를 보내는 간격. 설비는 값이 3초 동안 안 바뀌면 안전 정지하므로, 1초 간격이면 두 번까지 놓쳐도 버틴다.
    /// <see cref="TimeSpan.Zero"/>이면 보내지 않는다(시험용).
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 마지막 정상 응답으로부터 이 시간이 지나도록 응답이 없으면 "통신 끊김"으로 표시한다.
    /// 한 번의 끊김은 재접속(1초 안팎)으로 회복되어 화면이 흔들리지 않고, 정말 죽은 설비는 이 시간 안에 알아챈다.
    /// <see cref="TimeSpan.Zero"/>이면 첫 실패에 바로 끊김으로 표시한다(시험용).
    /// </summary>
    public TimeSpan OfflineAfter { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>"마지막 정상 응답 이후 시간"을 재는 시계. 시험이 시간을 직접 움직일 수 있게 둔다.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// 설비 1대를 위한 화면 모델: 자기 연결 하나, 자기 읽기 루프 하나, 자기 명령들.
/// 설비마다 완전히 따로 돌기 때문에 한 대가 끊기거나 느려도 다른 설비 화면에 번지지 않는다(장애 격리).
/// </summary>
public sealed class EquipmentSlot : Observable, IAsyncDisposable
{
    private readonly ModbusTcpClient _modbus;
    private readonly EquipmentClient _equipment;
    private readonly SlotOptions _options;
    private readonly TimeProvider _time;
    private readonly OperatorSession _session;
    private readonly AuditLog? _audit;
    private readonly object _applyLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Task? _heartbeatLoop;
    private bool? _heartbeatOk;

    private LinkState _link = LinkState.Connecting;
    private EquipmentStatus? _status;
    private DateTimeOffset _lastSuccessAt;
    private string? _lastError;
    private OperatorMessage? _message;
    private int _speedInput = -1;
    private bool _speedDirty;

    /// <param name="session">지금 쓰는 사람과 권한. 없으면 제한 없는 시험용 세션이다(실제 화면은 항상 넘긴다).</param>
    /// <param name="audit">명령 이력. 없으면 남기지 않는다(시험용).</param>
    public EquipmentSlot(string name, ModbusTcpClient modbus, SlotOptions? options = null, OperatorSession? session = null,
                         AuditLog? audit = null)
    {
        Name = name;
        _modbus = modbus;
        _equipment = new EquipmentClient(modbus);
        _options = options ?? new SlotOptions();
        _time = _options.TimeProvider;
        _lastSuccessAt = _time.GetUtcNow();      // 한 번도 응답을 못 받은 채로 OfflineAfter가 지나도 "연결 안 됨"이 된다
        _session = session ?? OperatorSession.Unrestricted();
        _audit = audit;
        _session.PropertyChanged += OnSessionChanged;

        StartCommand = Command("시작", OperatorAction.Start, () => _equipment.StartAsync());
        StopCommand = Command("정지", OperatorAction.Stop, () => _equipment.StopAsync());
        ResetCommand = Command("리셋", OperatorAction.Reset, () => _equipment.ResetAsync());
        ToggleModeCommand = Command("모드 전환", OperatorAction.SetMode, () => _equipment.SetModeAsync(
            _status?.Mode == OperatingMode.Manual ? OperatingMode.Auto : OperatingMode.Manual),
            describe: () => _status?.Mode == OperatingMode.Manual ? "수동 → 자동" : "자동 → 수동");
        ApplySpeedCommand = Command("속도 설정", OperatorAction.SetSpeed, async () =>
        {
            await _equipment.SetSpeedAsync(SpeedInput);
            _speedDirty = false;
        }, describe: () => $"{SpeedInput} mm/s");
        // 비상정지는 다른 명령이 진행 중이어도 눌릴 수 있어야 한다 (통신은 직렬화되어 곧 이어서 나간다)
        EmergencyStopCommand = Command("비상정지", OperatorAction.EmergencyStop, () => _equipment.EmergencyStopAsync(),
            blockWhileRunning: false);
    }

    private void OnSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OperatorSession.Role))
        {
            Raise(nameof(CanSetSpeed));
            foreach (var c in AllCommands) c.RaiseCanExecuteChanged();
        }
    }

    private AsyncCommand[] AllCommands =>
        [StartCommand, StopCommand, EmergencyStopCommand, ResetCommand, ToggleModeCommand, ApplySpeedCommand];

    public string Name { get; }

    // ---- 화면이 읽는 값 ------------------------------------------------------------
    public LinkState Link { get => _link; private set => Set(ref _link, value); }
    public EquipmentStatus? Status => _status;
    public string? LastError { get => _lastError; private set => Set(ref _lastError, value); }
    public OperatorMessage? Message { get => _message; private set => Set(ref _message, value); }

    public Tone Tone => EquipmentDisplay.Describe(_link, _status).Tone;
    public string StateText => EquipmentDisplay.Describe(_link, _status).Text;
    public string PhaseText => _status is null ? "-" : EquipmentDisplay.PhaseText(_status.Phase);
    public string ModeText => _status is null ? "-" : EquipmentDisplay.ModeText(_status.Mode);
    public string TemperatureText => _status is null ? "-" : $"{_status.TemperatureCelsius:F1} ℃";
    public string ProductionText => _status is null ? "-" : $"{_status.ProductionCount}";
    public string ConveyorText => _status is null ? "-" : $"{_status.ConveyorSpeed} mm/s";
    public string RejectText => _status is null || _status.LastRejectReason == RejectReason.None
        ? "" : RejectReasons.Describe(_status.LastRejectReason);
    public bool IsOnline => _link == LinkState.Online;
    public bool IsRunning => IsOnline && _status?.MachineState == MachineState.Running;
    public bool IsEmergencyStopped => IsOnline && _status?.MachineState == MachineState.EmergencyStop;

    // ---- 로봇 그림에 쓰는 값 (값을 받기 전에는 대기 자세: 정면, 약간 숙임) ----
    public double Joint1Degrees => _status?.Joint1Degrees ?? 90;
    public double Joint2Degrees => _status?.Joint2Degrees ?? 20;
    public bool GripperClosed => _status?.GripperClosed ?? false;

    /// <summary>그림의 모양: 이름 끝 번호가 홀수면 관절 팔, 짝수면 스카라 팔 (웹 3D 화면과 같은 규칙).</summary>
    public RobotShape Shape => RobotGeometry.ShapeForName(Name);

    /// <summary>속도 슬라이더를 쓸 수 있는가 (온라인이고 권한이 있을 때).</summary>
    public bool CanSetSpeed => IsOnline && _session.Allows(OperatorAction.SetSpeed);

    /// <summary>
    /// 운전 화면이 설비에 "살아 있다"는 신호를 잘 보내고 있는가. 이 신호가 3초 끊기면 설비가 스스로 안전 정지한다.
    /// 보내지 않는 중이면 null.
    /// </summary>
    public bool? HeartbeatOk => _heartbeatOk;

    public string HeartbeatText => _heartbeatOk switch
    {
        true => "하트비트 정상",
        false => "하트비트 전송 실패 (3초 이상 끊기면 설비가 안전 정지)",
        null => "",
    };

    /// <summary>슬라이더에 연결하는 속도 설정값. 운전자가 만지는 동안(바뀐 뒤 적용 전)에는 읽기 결과가 덮어쓰지 않는다.</summary>
    public int SpeedInput
    {
        get => _speedInput < 0 ? 0 : _speedInput;
        set
        {
            int v = Math.Clamp(value, 0, Registers.MaxSpeed);
            if (v == _speedInput) return;
            _speedInput = v;
            _speedDirty = true;
            Raise();
            Raise(nameof(SpeedDirty));
        }
    }

    public bool SpeedDirty => _speedDirty;

    // ---- 명령 ---------------------------------------------------------------------
    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand EmergencyStopCommand { get; }
    public AsyncCommand ResetCommand { get; }
    public AsyncCommand ToggleModeCommand { get; }
    public AsyncCommand ApplySpeedCommand { get; }

    private AsyncCommand Command(string label, OperatorAction kind, Func<Task> action, bool blockWhileRunning = true,
                                 Func<string?>? describe = null) =>
        new(() => RunCommandAsync(label, kind, action, describe), () => IsOnline && _session.Allows(kind),
            e => Report(MessageLevel.Error, $"{label}: 예상하지 못한 오류 ({e.GetType().Name}: {e.Message})"),
            blockWhileRunning);

    /// <summary>
    /// 명령 하나를 실행하고 결과를 운전자에게 보여 준다. 쓰기는 자동으로 다시 보내지 않는다:
    /// 통신 오류일 때는 "명령이 전달됐는지 알 수 없다"고 알리고 상태를 다시 읽어 보여 준다.
    /// </summary>
    public async Task<bool> RunCommandAsync(string label, OperatorAction kind, Func<Task> action, Func<string?>? describe = null)
    {
        // 이력의 "누가"는 명령을 시작한 시점의 이름·권한이다 (실행 중에 바뀌어도 시작할 때의 것이 남는다)
        string? detail = describe?.Invoke();
        string who = _session.Name;
        UserRole role = _session.Role;

        // 버튼이 막혀 있어도 이 지점에서 한 번 더 검사한다: 버튼 말고 다른 경로(전체 비상정지, 이후 추가될 기능)로
        // 들어와도 권한 없는 조작이 설비까지 가지 않게 한다. 화면의 막힘은 편의이고 이 검사가 실제 방어다.
        if (!_session.Allows(kind))
        {
            string denied = $"{label}: 권한이 없습니다 ({Permissions.RoleText(UserRole.Admin)} 권한 필요)";
            Report(MessageLevel.Warning, denied);
            Audit(who, role, label, detail, AuditOutcome.Denied, denied);
            return false;
        }
        bool ok = false;
        try
        {
            await action();
            Report(MessageLevel.Info, $"{label}: 완료");
            Audit(who, role, label, detail, AuditOutcome.Success, "완료");
            ok = true;
        }
        catch (CommandRejectedException e)
        {
            Report(MessageLevel.Warning, $"{label} 거절: {e.Message}");
            Audit(who, role, label, detail, AuditOutcome.Rejected, $"설비가 거절: {e.Message}");
        }
        catch (ModbusExceptionResponse e)
        {
            Report(MessageLevel.Error, $"{label} 실패: {e.Message}");
            Audit(who, role, label, detail, AuditOutcome.Failed, e.Message);
        }
        catch (ModbusException e) when (e.CommandNotSent)
        {
            // 연결이 안 되어 한 바이트도 나가지 않았다: 명령은 확실히 전달되지 않았다 (다시 시도해도 두 번 실행될 걱정이 없다)
            Report(MessageLevel.Error, $"{label}: 설비에 연결되지 않아 명령을 보내지 못했습니다. ({e.Message})");
            Audit(who, role, label, detail, AuditOutcome.Failed, $"보내지 못함, 설비에 연결되지 않음: {e.Message}");
        }
        catch (ModbusException e)
        {
            Report(MessageLevel.Error,
                $"{label}: 통신 오류로 명령이 전달됐는지 알 수 없습니다. 상태를 확인한 뒤 다시 시도하세요. ({e.Message})");
            Audit(who, role, label, detail, AuditOutcome.Failed, $"통신 오류, 전달 여부 알 수 없음: {e.Message}");
        }
        await RefreshOnceAsync();
        return ok;
    }

    private void Audit(string who, UserRole role, string label, string? detail, AuditOutcome outcome, string message)
    {
        try { _audit?.Append(who, role, Name, label, detail, outcome, message); }
        catch (Exception) { /* 이력 쪽 문제가 명령 실행 결과를 바꾸면 안 된다 */ }
    }

    /// <summary>화면의 개별 버튼과 "전체 비상정지"가 같은 경로로 비상정지를 보내도록 하는 진입점.</summary>
    public Task SendEmergencyStopAsync() => _equipment.EmergencyStopAsync();

    private void Report(MessageLevel level, string text) => Message = new OperatorMessage(DateTimeOffset.Now, level, text);

    // ---- 읽기 루프 ------------------------------------------------------------------
    public void StartPolling()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => PollLoopAsync(token));
        if (_options.HeartbeatInterval > TimeSpan.Zero)
            _heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(token));
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RefreshOnceAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // 화면 쪽 처리 중 생긴 예상 밖 오류가 읽기 루프를 영영 멈추게 해서는 안 된다 (화면이 조용히 굳는다)
                LastError = $"내부 오류: {e.GetType().Name}: {e.Message}";
            }
            next += _options.PollInterval;
            var delay = next - clock.Elapsed;
            if (delay < TimeSpan.Zero)
            {
                next = clock.Elapsed;          // 밀렸으면 몰아 읽지 않고 지금부터 다시 맞춘다
                delay = TimeSpan.Zero;
            }
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// 상태를 한 번 읽어 화면에 반영한다. 실패해도 바로 "통신 끊김"으로 바꾸지 않고,
    /// <b>마지막으로 정상 응답을 받은 지 <see cref="SlotOptions.OfflineAfter"/>(기본 3초)가 지나면</b> 바꾼다.
    /// 실패 "횟수"가 아니라 "시간"을 기준으로 하는 이유: 횟수는 재접속 대기 간격(1→2→4초)이나 읽기 주기에 따라
    /// 한 번의 끊김이 곧바로 "끊김"이 되기도 하고(대기 중의 시도까지 세면), 죽은 설비를 6초나 지나서야 알아채기도 한다
    /// (실제 접속 시도만 세면). 시간 기준은 둘 다 피한다.
    /// </summary>
    public async Task RefreshOnceAsync(CancellationToken ct = default)
    {
        try
        {
            var status = await _equipment.ReadStatusAsync(ct);
            lock (_applyLock)
            {
                _lastSuccessAt = _time.GetUtcNow();
                _status = status;
                if (!_speedDirty) _speedInput = status.SpeedSetpoint;
            }
            LastError = null;
            Link = LinkState.Online;
            RaiseDerived();
        }
        catch (OperationCanceledException)
        {
            // 종료 중
        }
        catch (ModbusException e)
        {
            bool offline;
            lock (_applyLock)
            {
                offline = _time.GetUtcNow() - _lastSuccessAt >= _options.OfflineAfter;
            }
            LastError = e.Message;
            if (offline && _link != LinkState.Offline)
            {
                Link = LinkState.Offline;
                RaiseDerived();
            }
        }
    }

    private void RaiseDerived()
    {
        foreach (var name in new[]
        {
            nameof(Status), nameof(Tone), nameof(StateText), nameof(PhaseText), nameof(ModeText),
            nameof(TemperatureText), nameof(ProductionText), nameof(ConveyorText), nameof(RejectText),
            nameof(IsOnline), nameof(IsRunning), nameof(IsEmergencyStopped), nameof(SpeedInput), nameof(SpeedDirty),
            nameof(CanSetSpeed), nameof(Joint1Degrees), nameof(Joint2Degrees), nameof(GripperClosed),
        })
            Raise(name);
        foreach (var c in AllCommands)
            c.RaiseCanExecuteChanged();
    }

    // ---- 하트비트 -----------------------------------------------------------------
    /// <summary>
    /// 설비에 "운전 화면이 살아 있다"는 신호(값이 계속 바뀌는 숫자)를 주기적으로 쓴다.
    /// 이 프로그램이 멈추거나 닫히면 신호가 끊기고, 설비가 3초 뒤 스스로 안전 정지한다.
    /// 실패해도 다시 보내는 것은 다음 주기의 새 값이다(같은 값을 재시도하지 않는다 — 같은 값은 살아 있다는 증거가 아니므로).
    /// </summary>
    /// <summary>다음 하트비트 값. 65535 다음은 0으로 돌아가며, 바로 앞 값과 항상 다르다.</summary>
    public static ushort NextHeartbeatValue(ushort value) => unchecked((ushort)(value + 1));

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        ushort value = 0;
        while (!ct.IsCancellationRequested)
        {
            value = NextHeartbeatValue(value);
            bool delivered;
            try
            {
                await _equipment.SendHeartbeatAsync(value, ct);
                delivered = true;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                delivered = false;                // 통신 오류든 예상 밖 오류든, 보내지 못한 것이다. 루프는 계속한다
            }

            // 결과를 화면에 알리는 중의 오류(화면 쪽 처리)는 하트비트를 보냈는지와 무관하다:
            // 그것 때문에 "실패"로 뒤집어 표시하거나 루프를 멈추면 안 된다.
            try { SetHeartbeat(delivered); }
            catch (Exception) { /* 화면 쪽 오류 */ }

            try { await Task.Delay(_options.HeartbeatInterval, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void SetHeartbeat(bool ok)
    {
        if (_heartbeatOk == ok) return;
        _heartbeatOk = ok;
        Raise(nameof(HeartbeatOk));
        Raise(nameof(HeartbeatText));
    }

    public async ValueTask DisposeAsync()
    {
        _session.PropertyChanged -= OnSessionChanged;
        _cts?.Cancel();
        foreach (var loop in new[] { _loop, _heartbeatLoop })
        {
            if (loop is null) continue;
            try { await loop; } catch (Exception) { /* 종료 중 오류는 무시 */ }
        }
        _cts?.Dispose();
        await _modbus.DisposeAsync();
    }
}
