using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FactoryHmi.Operations;

public enum AuditOutcome
{
    /// <summary>설비가 명령을 받아들였다.</summary>
    Success,
    /// <summary>설비가 인터록 등으로 거절했다 (통신은 정상).</summary>
    Rejected,
    /// <summary>통신 오류 등으로 실패했다. 명령이 전달됐는지 알 수 없는 경우도 여기에 든다.</summary>
    Failed,
    /// <summary>이 화면의 권한 규칙이 막았다 (설비까지 가지 않았다).</summary>
    Denied,
    /// <summary>명령이 아닌 기록 (로그인, 이름 변경 등).</summary>
    Info,
}

/// <summary>
/// 이력 한 줄: 누가·언제·어느 설비에·무엇을 했고 결과가 어땠는지.
/// Prev·Hash는 변조 감지용 해시 사슬이다 (<see cref="AuditLog"/> 참고).
/// </summary>
public sealed record AuditRecord(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("t")] long TimeMs,
    [property: JsonPropertyName("user")] string User,
    [property: JsonPropertyName("role")] UserRole Role,
    [property: JsonPropertyName("equipment")] string Equipment,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("outcome")] AuditOutcome Outcome,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("prev")] string Prev,
    [property: JsonPropertyName("hash")] string Hash)
{
    [JsonIgnore]
    public DateTimeOffset At => DateTimeOffset.FromUnixTimeMilliseconds(TimeMs);
}

public sealed record AuditVerification(bool Ok, long Count, long? BrokenAtSeq, string? Problem)
{
    public string Text => Ok
        ? $"이력 {Count}건, 무결성 정상"
        : $"이력 손상: #{BrokenAtSeq}번 근처에서 {Problem} (총 {Count}건 확인)";
}

/// <summary>
/// 명령 이력 저장소: JSON 한 줄이 기록 하나인 파일에 덧붙이기만 한다 (고치거나 지우는 기능이 없다).
///
/// 변조 감지: 각 기록에는 직전 기록의 해시(Prev)와 자기 내용의 해시(Hash)가 들어 있다.
/// 중간 기록을 고치거나 지우거나 순서를 바꾸면 해시가 맞지 않아 <see cref="Verify"/>가 어디서 깨졌는지 알려 준다.
/// 한계: 파일 전체를 처음부터 새로 만들어 바꿔 치우는 것, 마지막 기록들을 잘라 내는 것은 이 방식만으로는
/// 막지 못한다(해시를 따로 보관하거나 서명해야 한다). 변조를 "막는" 것이 아니라 "드러나게" 한다.
///
/// 이력을 못 남겨도 명령 실행은 막지 않는다: 저장 실패가 비상정지를 막으면 안 된다.
/// 대신 <see cref="LastWriteError"/>로 화면에 알린다.
/// </summary>
public sealed class AuditLog
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly JsonSerializerOptions Json = new()
    {
        // 파일을 사람이 열어도 한글이 읽히도록 (HTML이 아니라 데이터 파일이므로 안전하다)
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private long _lastSeq;
    private string _lastHash = GenesisHash;
    private string? _lastWriteError;

    private AuditLog(string path, TimeProvider time)
    {
        _path = path;
        _time = time;
    }

    /// <summary>기록이 하나 덧붙을 때마다 알린다 (어느 스레드에서든 올 수 있다).</summary>
    public event Action<AuditRecord>? Appended;

    /// <summary>파일에 저장하지 못했을 때 알린다 (이유 글자와 함께). 명령 실행은 막지 않는다.</summary>
    public event Action<string>? WriteFailed;

    public string Path => _path;
    public string? LastWriteError { get { lock (_lock) return _lastWriteError; } }

    /// <summary>열 때 확인한 결과. 이미 손상된 파일이어도 열리고, 새 기록은 이어서 붙는다(손상 지점은 계속 드러난다).</summary>
    public AuditVerification OpenStatus { get; private set; } = new(true, 0, null, null);

    public static AuditLog Open(string path, TimeProvider? time = null)
    {
        var log = new AuditLog(path, time ?? TimeProvider.System);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        var (records, parseProblem) = ReadAll(path);
        log.OpenStatus = VerifyRecords(records, parseProblem);

        // 사슬은 마지막으로 읽을 수 있었던 기록에서 이어 간다 (끊긴 줄의 가짜 번호·해시를 쓰지 않는다)
        var lastValid = records.LastOrDefault(r => r.Hash != BrokenMarker);
        if (lastValid is not null)
        {
            log._lastSeq = lastValid.Seq;
            log._lastHash = lastValid.Hash;
        }

        // 전원이 꺼져 마지막 줄이 중간에 끊겼다면, 줄바꿈을 먼저 넣어 새 기록이 그 줄에 이어붙지 않게 한다
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            using var check = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            check.Seek(-1, SeekOrigin.End);
            if (check.ReadByte() != '\n')
            {
                using var fix = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                fix.WriteByte((byte)'\n');
            }
        }
        return log;
    }

    private const string BrokenMarker = "BROKEN";

    // ---- 기록하기 ----------------------------------------------------------------------
    public AuditRecord Record(OperatorSession session, string equipment, string action, string? detail,
                              AuditOutcome outcome, string message) =>
        Append(session.Name, session.Role, equipment, action, detail, outcome, message);

    public AuditRecord Append(string user, UserRole role, string equipment, string action, string? detail,
                              AuditOutcome outcome, string message)
    {
        AuditRecord record;
        string? failure = null;
        lock (_lock)
        {
            long seq = _lastSeq + 1;
            long t = _time.GetUtcNow().ToUnixTimeMilliseconds();
            string hash = ComputeHash(seq, t, user, role, equipment, action, detail, outcome, message, _lastHash);
            record = new AuditRecord(seq, t, user, role, equipment, action, detail, outcome, message, _lastHash, hash);
            try
            {
                // WriteThrough + Flush(true): 운영체제 버퍼에만 남지 않고 디스크까지 내려가게 한다
                using var fs = new FileStream(_path, FileMode.Append, FileAccess.Write,
                                              FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.WriteThrough);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, Json) + "\n");
                fs.Write(bytes);
                fs.Flush(true);
                _lastWriteError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 저장하지 못했다. 사슬을 이어 가지 않고(번호·해시를 올리지 않고) 오류만 남긴다
                _lastWriteError = $"{e.GetType().Name}: {e.Message}";
                failure = _lastWriteError;
                record = record with { Hash = "" };
            }
            if (failure is null)
            {
                _lastSeq = seq;
                _lastHash = hash;
            }
        }
        if (failure is not null)
        {
            try { WriteFailed?.Invoke(failure); }
            catch (Exception) { /* 화면 쪽 오류 */ }
            return record;
        }
        try { Appended?.Invoke(record); }
        catch (Exception) { /* 화면 쪽 오류가 기록을 되돌리지 못한다 */ }
        return record;
    }

    // ---- 읽기·검증 ---------------------------------------------------------------------
    /// <summary>가장 최근 기록 limit개를 오래된 것부터 돌려준다. 읽을 수 없는 줄은 건너뛴다.</summary>
    public IReadOnlyList<AuditRecord> ReadRecent(int limit)
    {
        var (all, _) = ReadAll(_path);
        var records = all.Where(r => r.Hash != BrokenMarker).ToList();     // 읽을 수 없는 줄은 목록에서 빼고 Verify가 알린다
        return records.Count <= limit ? records : records.GetRange(records.Count - limit, limit);
    }

    /// <summary>처음부터 끝까지 해시 사슬을 다시 계산해 확인한다.</summary>
    public AuditVerification Verify()
    {
        var (records, parseProblem) = ReadAll(_path);
        return VerifyRecords(records, parseProblem);
    }

    private static (List<AuditRecord> Records, string? ParseProblem) ReadAll(string path)
    {
        var records = new List<AuditRecord>();
        if (!File.Exists(path)) return (records, null);
        string? problem = null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        int lineNo = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNo++;
            if (line.Length == 0) continue;
            try
            {
                var r = JsonSerializer.Deserialize<AuditRecord>(line, Json);
                if (r is null || r.User is null || r.Equipment is null || r.Action is null || r.Message is null
                    || r.Prev is null || r.Hash is null)
                    throw new JsonException("필수 항목이 없습니다");
                records.Add(r);
            }
            catch (JsonException)
            {
                problem ??= $"{lineNo}번째 줄을 읽을 수 없습니다";
                // 읽을 수 없는 줄은 건너뛰지만, 검증은 이 줄에서 깨진 것으로 알린다
                records.Add(new AuditRecord(-lineNo, 0, "", UserRole.Operator, "", "", null, AuditOutcome.Info, "", "", BrokenMarker));
            }
        }
        return (records, problem);
    }

    private static AuditVerification VerifyRecords(List<AuditRecord> records, string? parseProblem)
    {
        string prev = GenesisHash;
        long expectedSeq = 1;
        foreach (var r in records)
        {
            if (r.Hash == BrokenMarker)
                return new AuditVerification(false, expectedSeq - 1, expectedSeq, parseProblem ?? "읽을 수 없는 줄");
            if (r.Seq != expectedSeq)
                return new AuditVerification(false, expectedSeq - 1, expectedSeq, $"번호가 이어지지 않습니다(#{r.Seq}) — 기록이 빠졌거나 순서가 바뀌었습니다");
            if (r.Prev != prev)
                return new AuditVerification(false, expectedSeq - 1, r.Seq, "앞 기록과 이어지지 않습니다 — 앞 기록이 바뀌었거나 지워졌습니다");
            string expected = ComputeHash(r.Seq, r.TimeMs, r.User, r.Role, r.Equipment, r.Action, r.Detail, r.Outcome, r.Message, r.Prev);
            if (!string.Equals(r.Hash, expected, StringComparison.Ordinal))
                return new AuditVerification(false, expectedSeq - 1, r.Seq, "내용이 해시와 맞지 않습니다 — 기록이 고쳐졌습니다");
            prev = r.Hash;
            expectedSeq++;
        }
        return new AuditVerification(true, records.Count, null, null);
    }

    private sealed record HashInput(long Seq, long TimeMs, string User, UserRole Role, string Equipment, string Action,
                                    string? Detail, AuditOutcome Outcome, string Message, string Prev);

    /// <summary>기록의 해시: 해시를 뺀 모든 항목을 같은 방식으로 글자로 만들어 SHA-256을 계산한다.</summary>
    private static string ComputeHash(long seq, long t, string user, UserRole role, string equipment, string action,
                                      string? detail, AuditOutcome outcome, string message, string prev)
    {
        string canonical = JsonSerializer.Serialize(
            new HashInput(seq, t, user, role, equipment, action, detail, outcome, message, prev), Json);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
