using System.Collections.ObjectModel;

namespace FactoryHmi.Operations;

/// <summary>
/// 화면 스레드 위에서만 고칠 수 있는 목록(ObservableCollection)을 다른 스레드(읽기 루프)에서 바꿔야 할 때,
/// 만든 스레드로 옮겨 실행해 주는 도구. 만든 스레드가 없으면(시험) 바로 실행한다.
/// </summary>
public sealed class UiDispatcher
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;

    public void Post(Action action)
    {
        if (_context is not null && SynchronizationContext.Current != _context)
            _context.Post(_ => action(), null);
        else
            action();
    }
}

/// <summary>알람 목록의 한 줄. 같은 알람이 갱신되어도 같은 객체가 유지되어 화면의 선택·깜빡임이 흔들리지 않는다.</summary>
public sealed class AlarmRow : Observable
{
    private AlarmInfo _info;

    public AlarmRow(AlarmInfo info, AsyncCommand ackCommand)
    {
        _info = info;
        AckCommand = ackCommand;
    }

    public AlarmInfo Info => _info;
    public int Id => _info.Id;
    public AsyncCommand AckCommand { get; }

    public string SeverityText => $"P{_info.Severity}";
    public string Device => _info.Device;
    public string KindText => AlarmKinds.Label(_info.Kind);
    public string Message => _info.Message;
    public string RaisedText => _info.LastRaisedAt.ToLocalTime().ToString("HH:mm:ss");
    public string RepeatText => _info.RepeatCount > 1 ? $"×{_info.RepeatCount}" : "";
    public string StateText => _info.State;
    public bool IsAcked => _info.AckedAt is not null;
    public bool CanAck => _info.AckedAt is null;
    public string AckedByText => _info.AckedBy is null ? "" : $"확인: {_info.AckedBy}";

    public void Update(AlarmInfo info)
    {
        _info = info;
        foreach (var name in new[]
        {
            nameof(Info), nameof(SeverityText), nameof(KindText), nameof(Message), nameof(RaisedText), nameof(RepeatText),
            nameof(StateText), nameof(IsAcked), nameof(CanAck), nameof(AckedByText),
        })
            Raise(name);
        AckCommand.RaiseCanExecuteChanged();
    }
}

public static class AlarmKinds
{
    public static string Label(string kind) => kind switch
    {
        "EQUIPMENT_FAULT" => "설비 이상",
        "COMM_LOST" => "통신 끊김",
        "TEMP_WARNING" => "온도 경고",
        "COUNTER_RESET" => "카운터 초기화",
        _ => kind,
    };
}

/// <summary>
/// 수집기의 열린 알람을 주기적으로 받아 보여 주고, 확인(ACK) 명령을 보낸다.
/// 수집기가 꺼져 있어도 운전 화면은 정상 동작한다 — 알람 칸에 "수집기에 연결되지 않음"을 알릴 뿐이다.
/// </summary>
public sealed class AlarmFeed : Observable, IAsyncDisposable
{
    private readonly CollectorClient _client;
    private readonly OperatorSession _session;
    private readonly AuditLog? _audit;
    private readonly TimeSpan _interval;
    private readonly UiDispatcher _ui = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string _statusText = "수집기 확인 중...";
    private bool? _connected;
    private string _ackMessage = "";

    public AlarmFeed(CollectorClient client, OperatorSession session, AuditLog? audit = null, TimeSpan? pollInterval = null)
    {
        _client = client;
        _session = session;
        _audit = audit;
        _interval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    public ObservableCollection<AlarmRow> Rows { get; } = [];

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    /// <summary>수집기에 마지막으로 접속한 결과. 아직 모르면 null.</summary>
    public bool? Connected { get => _connected; private set => Set(ref _connected, value); }

    /// <summary>가장 최근 확인 시도의 결과 한 줄.</summary>
    public string AckMessage { get => _ackMessage; private set => Set(ref _ackMessage, value); }

    // ---- 읽기 ------------------------------------------------------------------------------------
    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await RefreshOnceAsync(token); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    SetStatus(false, $"알람 확인 중 예상하지 못한 오류: {e.GetType().Name}");   // 루프는 멈추지 않는다
                }
                try { await Task.Delay(_interval, token); }
                catch (OperationCanceledException) { return; }
            }
        });
    }

    public async Task RefreshOnceAsync(CancellationToken ct = default)
    {
        IReadOnlyList<AlarmInfo> alarms;
        try
        {
            alarms = await _client.GetOpenAlarmsAsync(ct);
        }
        catch (CollectorException e)
        {
            // 접속이 안 되면 표시 중인 알람은 지우지 않고 "오래된 것"이라고 알린다 (지우면 알람이 없다고 오해한다)
            SetStatus(false, $"수집기에 연결되지 않음 — 표시된 알람은 오래된 것일 수 있습니다 ({e.Message})");
            return;
        }
        _ui.Post(() => Merge(alarms));
        SetStatus(true, alarms.Count == 0 ? "수집기 연결됨 · 열린 알람 없음" : $"수집기 연결됨 · 열린 알람 {alarms.Count}건");
    }

    private void SetStatus(bool connected, string text) => _ui.Post(() =>
    {
        Connected = connected;
        StatusText = text;
    });

    /// <summary>받은 목록을 기존 줄에 맞춘다: 같은 번호는 갱신, 없어진 것은 삭제, 새 것은 중요도 순서 자리에 끼운다.</summary>
    private void Merge(IReadOnlyList<AlarmInfo> alarms)
    {
        lock (_gate)
        {
            var incoming = alarms.ToDictionary(a => a.Id);
            for (int i = Rows.Count - 1; i >= 0; i--)
                if (!incoming.ContainsKey(Rows[i].Id)) Rows.RemoveAt(i);

            foreach (var info in alarms)
            {
                var existing = Rows.FirstOrDefault(r => r.Id == info.Id);
                if (existing is not null)
                {
                    existing.Update(info);
                    continue;
                }
                var row = new AlarmRow(info, null!);
                var command = new AsyncCommand(() => AckAsync(row), () => row.CanAck && _session.Allows(OperatorAction.AckAlarm),
                    e => AckMessage = $"알람 확인 중 예상하지 못한 오류: {e.GetType().Name}: {e.Message}");
                row = new AlarmRow(info, command);
                Rows.Insert(InsertIndex(info), row);
            }
        }
    }

    /// <summary>P1(가장 급함)이 위, 같은 중요도에서는 최근에 발생한 것이 위.</summary>
    private int InsertIndex(AlarmInfo info)
    {
        int i = 0;
        while (i < Rows.Count && (Rows[i].Info.Severity < info.Severity
               || (Rows[i].Info.Severity == info.Severity && Rows[i].Info.LastRaisedAt >= info.LastRaisedAt)))
            i++;
        return i;
    }

    // ---- 확인 ------------------------------------------------------------------------------------
    public async Task AckAsync(AlarmRow row)
    {
        string who = _session.Name;
        UserRole role = _session.Role;
        string detail = $"#{row.Id} {row.KindText}";

        if (!_session.Allows(OperatorAction.AckAlarm))
        {
            AckMessage = "알람 확인: 권한이 없습니다";
            Audit(who, role, row.Device, detail, AuditOutcome.Denied, "권한이 없습니다");
            return;
        }
        try
        {
            var result = await _client.AckAsync(row.Id, who);
            if (result.Ok)
            {
                AckMessage = $"알람 #{row.Id} 확인됨 ({who})";
                Audit(who, role, row.Device, detail, AuditOutcome.Success, "수집기에 확인을 기록했습니다");
            }
            else
            {
                AckMessage = $"알람 #{row.Id} 확인 안 됨: {result.Reason}";
                Audit(who, role, row.Device, detail, AuditOutcome.Rejected, result.Reason ?? "수집기가 거절했습니다");
            }
        }
        catch (CollectorException e)
        {
            AckMessage = $"알람 #{row.Id} 확인 실패: {e.Message}";
            Audit(who, role, row.Device, detail, AuditOutcome.Failed, e.Message);
        }
        await RefreshOnceAsync();                                        // 확인 결과를 바로 목록에 반영한다
    }

    private void Audit(string who, UserRole role, string device, string detail, AuditOutcome outcome, string message)
    {
        try { _audit?.Append(who, role, device, "알람 확인", detail, outcome, message); }
        catch (Exception) { /* 이력 쪽 문제가 확인 결과를 바꾸면 안 된다 */ }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (Exception) { /* 종료 중 오류는 무시 */ }
        }
        _cts?.Dispose();
        _client.Dispose();
    }
}
