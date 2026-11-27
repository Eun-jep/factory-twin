using System.Collections.ObjectModel;

namespace FactoryHmi.Operations;

/// <summary>이력 목록의 한 줄 (화면 표시용).</summary>
public sealed class AuditRow
{
    public AuditRow(AuditRecord r)
    {
        Record = r;
        Seq = r.Seq;
        TimeText = r.At.ToLocalTime().ToString("MM-dd HH:mm:ss");
        User = r.User;
        RoleText = Permissions.RoleText(r.Role);
        Equipment = r.Equipment;
        ActionText = string.IsNullOrEmpty(r.Detail) ? r.Action : $"{r.Action} ({r.Detail})";
        OutcomeText = OutcomeLabel(r.Outcome);
        Message = r.Message;
        IsProblem = r.Outcome is AuditOutcome.Rejected or AuditOutcome.Failed or AuditOutcome.Denied;
    }

    public AuditRecord Record { get; }
    public long Seq { get; }
    public string TimeText { get; }
    public string User { get; }
    public string RoleText { get; }
    public string Equipment { get; }
    public string ActionText { get; }
    public string OutcomeText { get; }
    public string Message { get; }

    /// <summary>거절·실패·권한 거절: "문제만 보기"에 걸리고 화면에서 색이 다르게 보인다.</summary>
    public bool IsProblem { get; }

    public static string OutcomeLabel(AuditOutcome o) => o switch
    {
        AuditOutcome.Success => "성공",
        AuditOutcome.Rejected => "거절",
        AuditOutcome.Failed => "실패",
        AuditOutcome.Denied => "권한 없음",
        _ => "기록",
    };
}

/// <summary>명령 이력 목록: 최근 것이 위, "문제만 보기" 거르기, 무결성 확인.</summary>
public sealed class AuditViewModel : Observable
{
    private readonly AuditLog _log;
    private readonly int _maxRows;
    private readonly UiDispatcher _ui = new();
    private readonly object _gate = new();
    private bool _onlyProblems;
    private string _integrityText;
    private string _writeErrorText = "";

    public AuditViewModel(AuditLog log, int maxRows = 200)
    {
        _log = log;
        _maxRows = maxRows;
        _integrityText = Describe(log.Verify());           // 만들 때의 실제 상태 (열 때의 결과는 그 뒤 기록이 쌓이면 낡는다)
        VerifyCommand = new AsyncCommand(VerifyAsync, onError: e => IntegrityText = $"무결성 확인 중 오류: {e.Message}");
        _log.Appended += OnAppended;
        _log.WriteFailed += OnWriteFailed;
        Reload();
    }

    public ObservableCollection<AuditRow> Rows { get; } = [];
    public AsyncCommand VerifyCommand { get; }

    /// <summary>무결성 확인 결과 한 줄. 손상이 있으면 어느 기록에서 깨졌는지 보인다.</summary>
    public string IntegrityText { get => _integrityText; private set => Set(ref _integrityText, value); }

    /// <summary>이력을 파일에 저장하지 못한 경우의 경고 (정상이면 빈 글자).</summary>
    public string WriteErrorText { get => _writeErrorText; private set => Set(ref _writeErrorText, value); }

    public bool OnlyProblems
    {
        get => _onlyProblems;
        set
        {
            if (Set(ref _onlyProblems, value)) Reload();
        }
    }

    public void Reload()
    {
        // 거르면 보이는 줄이 줄어들므로, 화면에 채울 만큼 넉넉히 읽은 뒤 거른다
        var records = _log.ReadRecent(_onlyProblems ? _maxRows * 10 : _maxRows);
        var rows = records.Select(r => new AuditRow(r)).Where(Show).Reverse().Take(_maxRows).ToList();
        _ui.Post(() =>
        {
            lock (_gate)
            {
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
            }
        });
    }

    private bool Show(AuditRow row) => !_onlyProblems || row.IsProblem;

    private void OnAppended(AuditRecord record)
    {
        var row = new AuditRow(record);
        _ui.Post(() =>
        {
            WriteErrorText = "";
            if (!Show(row)) return;
            lock (_gate)
            {
                if (Rows.Any(r => r.Seq == record.Seq)) return;           // Reload와 겹쳐 같은 줄이 두 번 들어오지 않게
                Rows.Insert(0, row);
                while (Rows.Count > _maxRows) Rows.RemoveAt(Rows.Count - 1);
            }
        });
    }

    private void OnWriteFailed(string error) =>
        _ui.Post(() => WriteErrorText = $"이력을 파일에 저장하지 못했습니다 ({error}). 명령은 정상으로 실행됩니다.");

    private async Task VerifyAsync()
    {
        IntegrityText = "무결성 확인 중...";
        var result = await Task.Run(_log.Verify);
        IntegrityText = Describe(result);
    }

    /// <summary>
    /// 확인 결과 한 줄. 확인한 시각을 붙인다: 결과는 그 시점의 것이라, 그 뒤에 기록이 쌓였거나 파일이 바뀌었을 수 있다.
    /// </summary>
    private static string Describe(AuditVerification v) =>
        v.Ok && v.Count == 0 ? "이력 없음" : $"{v.Text} (확인 {DateTime.Now:HH:mm:ss})";
}
