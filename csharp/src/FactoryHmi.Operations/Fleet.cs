using FactoryHmi.Modbus;

namespace FactoryHmi.Operations;

/// <summary>전체 비상정지의 설비별 결과.</summary>
public sealed record EmergencyStopResult(string Name, bool Delivered);

/// <summary>설비 여러 대를 묶은 화면 모델: 요약 숫자와 전체 비상정지.</summary>
public sealed class Fleet : Observable, IAsyncDisposable
{
    /// <param name="session">화면을 쓰는 사람. 없으면 제한 없는 시험용 세션이다(실제 화면은 항상 넘긴다).</param>
    public Fleet(IEnumerable<EquipmentSlot> slots, OperatorSession? session = null)
    {
        Session = session ?? OperatorSession.Unrestricted();
        Slots = slots.ToList();
        foreach (var slot in Slots)
            slot.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(EquipmentSlot.Status) or nameof(EquipmentSlot.Link)) RaiseSummary();
            };
    }

    /// <summary>같은 호스트의 연속 포트로 설비 N대를 만든다 (이름은 ARM-01, ARM-02 ...).</summary>
    public static Fleet Create(string host, int firstPort, int count, TimeSpan timeout, OperatorSession session,
                               SlotOptions? options = null, AuditLog? audit = null)
    {
        var slots = Enumerable.Range(0, count).Select(i =>
            new EquipmentSlot(SlotName(i), new ModbusTcpClient(host, SlotPort(firstPort, i), timeout), options, session, audit));
        return new Fleet(slots, session);
    }

    /// <summary>화면을 쓰는 사람과 권한. 모든 설비가 같은 세션을 본다.</summary>
    public OperatorSession Session { get; }

    /// <summary>순번(0부터)에 해당하는 설비 이름: ARM-01, ARM-02 ...</summary>
    public static string SlotName(int index) => $"ARM-{index + 1:00}";

    /// <summary>순번(0부터)에 해당하는 포트: 시작 포트에서 하나씩 늘어난다 (시뮬레이터 5021~5026과 같은 규칙).</summary>
    public static int SlotPort(int firstPort, int index) => firstPort + index;

    public IReadOnlyList<EquipmentSlot> Slots { get; }

    /// <summary>화면의 "전체 비상정지" 버튼. 여러 번 눌러도 막지 않는다(비상 상황에서 버튼이 잠기면 안 된다).</summary>
    public AsyncCommand EmergencyStopAllCommand =>
        _emergencyStopAll ??= new AsyncCommand(RunEmergencyStopAllAsync, blockWhileRunning: false,
            onError: e => AllStopText = $"전체 비상정지 중 예상하지 못한 오류: {e.Message}");

    private AsyncCommand? _emergencyStopAll;
    private string _allStopText = "";

    /// <summary>전체 비상정지 결과 한 줄 (몇 대에 전달됐고 어떤 설비가 못 받았는지).</summary>
    public string AllStopText { get => _allStopText; private set => Set(ref _allStopText, value); }

    private async Task RunEmergencyStopAllAsync()
    {
        AllStopText = "전체 비상정지를 보내는 중...";
        var results = await EmergencyStopAllAsync();
        AllStopText = DescribeAllStop(results);
    }

    public static string DescribeAllStop(IReadOnlyList<EmergencyStopResult> results)
    {
        var failed = results.Where(r => !r.Delivered).Select(r => r.Name).ToList();
        return failed.Count == 0
            ? $"전체 비상정지: {results.Count}대 모두 전달됨"
            : $"전체 비상정지: {results.Count - failed.Count}대 전달, 전달 못 함 → {string.Join(", ", failed)} (현장에서 직접 정지하세요)";
    }

    public int OnlineCount => Slots.Count(s => s.IsOnline);
    public int RunningCount => Slots.Count(s => s.IsRunning);
    public int ProblemCount => Slots.Count(s => s.Tone is Tone.Fault or Tone.EmergencyStop or Tone.Offline);
    public int TotalProduction => Slots.Where(s => s.Status is not null).Sum(s => s.Status!.ProductionCount);
    public string SummaryText => $"온라인 {OnlineCount}/{Slots.Count} · 운전 중 {RunningCount} · 문제 {ProblemCount}";

    private void RaiseSummary()
    {
        Raise(nameof(OnlineCount));
        Raise(nameof(RunningCount));
        Raise(nameof(ProblemCount));
        Raise(nameof(TotalProduction));
        Raise(nameof(SummaryText));
    }

    public void StartPolling()
    {
        foreach (var s in Slots) s.StartPolling();
    }

    /// <summary>
    /// 모든 설비에 비상정지를 동시에 보낸다. 한 대의 통신 실패가 다른 설비의 전송을 막거나 늦추지 않는다.
    /// 끊긴 설비에도 시도하고, 전달하지 못한 설비는 결과에 표시한다 (운전자가 현장에서 직접 눌러야 하므로).
    /// </summary>
    public async Task<IReadOnlyList<EmergencyStopResult>> EmergencyStopAllAsync()
    {
        var tasks = Slots.Select(async s =>
        {
            bool delivered = await s.RunCommandAsync("비상정지", OperatorAction.EmergencyStop, () => s.SendEmergencyStopAsync());
            return new EmergencyStopResult(s.Name, delivered);
        });
        return await Task.WhenAll(tasks);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in Slots) await s.DisposeAsync();
    }
}
