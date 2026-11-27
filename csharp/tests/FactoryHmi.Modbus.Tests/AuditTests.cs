using System.Security.Cryptography;
using System.Text;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>시험이 쓰고 지우는 임시 폴더.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fhmi-test-" + Guid.NewGuid().ToString("N"));
    public string Path { get; }
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { /* 시험 임시 파일이라 남아도 된다 */ }
    }
}

/// <summary>명령 이력(감사 로그): 해시 사슬로 변조가 드러나는지, 이어 쓰기, 저장 실패 등.</summary>
public sealed class AuditTests
{
    private static AuditLog NewLog(TempDir dir, ManualTimeProvider? time = null) =>
        AuditLog.Open(dir.File("audit.jsonl"), time ?? new ManualTimeProvider());

    private static AuditRecord Add(AuditLog log, string detail = "d", AuditOutcome outcome = AuditOutcome.Success) =>
        log.Append("홍길동", UserRole.Operator, "ARM-01", "시작", detail, outcome, "시작: 완료");

    // ---- 기록 ------------------------------------------------------------------------------
    [Test]
    public void Records_are_numbered_and_chained_from_a_fixed_genesis()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);

        var a = Add(log);
        var b = Add(log);
        var c = Add(log);

        Check.Sequence([1L, 2L, 3L], [a.Seq, b.Seq, c.Seq]);
        Check.Equal(AuditLog.GenesisHash, a.Prev, "첫 기록은 고정된 시작 값에 이어진다");
        Check.Equal(a.Hash, b.Prev);
        Check.Equal(b.Hash, c.Prev);
        Check.Equal(64, a.Hash.Length);
        Check.True(a.Hash != b.Hash && b.Hash != c.Hash, "내용이 같아도 앞 기록이 다르니 해시가 다르다");
        Check.True(log.Verify().Ok);
        Check.Equal(3L, log.Verify().Count);
    }

    [Test]
    public void Hash_format_is_pinned_so_old_files_stay_verifiable()
    {
        // 해시 계산 방식(항목 이름·순서·글자 표현)이 바뀌면 예전에 쓴 이력 파일이 전부 "손상"으로 보인다. 그래서 값을 고정해 둔다.
        using var dir = new TempDir();
        var time = new ManualTimeProvider();
        var log = NewLog(dir, time);

        var r = log.Append("홍길동", UserRole.Admin, "ARM-02", "속도 설정", "700 mm/s", AuditOutcome.Rejected, "거절: \"과다\"");

        string canonical = "{\"Seq\":1,\"TimeMs\":" + time.GetUtcNow().ToUnixTimeMilliseconds() +
            ",\"User\":\"홍길동\",\"Role\":\"Admin\",\"Equipment\":\"ARM-02\",\"Action\":\"속도 설정\",\"Detail\":\"700 mm/s\"," +
            "\"Outcome\":\"Rejected\",\"Message\":\"거절: \\\"과다\\\"\",\"Prev\":\"" + AuditLog.GenesisHash + "\"}";
        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        Check.Equal(expected, r.Hash);
    }

    [Test]
    public void File_has_one_readable_json_line_per_record()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log);
        log.Append("김철수", UserRole.Admin, "ARM-03", "리셋", null, AuditOutcome.Success, "리셋: 완료\n두 번째 줄");

        var lines = File.ReadAllLines(log.Path, Encoding.UTF8);
        Check.Equal(2, lines.Length, "메시지 안의 줄바꿈이 기록을 두 줄로 쪼개면 안 된다");
        Check.True(lines[1].Contains("김철수") && lines[1].Contains("리셋"), "한글이 \\u 코드로 바뀌지 않고 그대로 읽혀야 한다: " + lines[1]);
        Check.True(lines[0].Contains("\"outcome\":\"Success\""), "결과는 숫자가 아니라 글자로: " + lines[0]);
        Check.True(log.Verify().Ok);
        Check.Equal("리셋: 완료\n두 번째 줄", log.ReadRecent(10)[1].Message, "줄바꿈이 있는 메시지도 그대로 되돌아온다");
    }

    [Test]
    public void Timestamp_comes_from_the_clock_in_utc_milliseconds()
    {
        using var dir = new TempDir();
        var time = new ManualTimeProvider();
        var log = NewLog(dir, time);
        var a = Add(log);
        time.Advance(TimeSpan.FromMilliseconds(1500));
        var b = Add(log);

        Check.Equal(1500L, b.TimeMs - a.TimeMs);
        Check.Equal(time.GetUtcNow(), b.At);
    }

    [Test]
    public void Record_takes_user_and_role_from_the_session()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var session = new OperatorSession(OperatorSession.PinCheck("1234")) { Name = "이영희" };
        session.TryLoginAdmin("1234");

        var r = log.Record(session, "ARM-01", "리셋", null, AuditOutcome.Success, "ok");

        Check.Equal("이영희", r.User);
        Check.Equal(UserRole.Admin, r.Role);
    }

    // ---- 이어 쓰기 ----------------------------------------------------------------------------
    [Test]
    public void Reopening_continues_numbering_and_chain()
    {
        using var dir = new TempDir();
        var first = NewLog(dir);
        Add(first);
        var last = Add(first);

        var second = NewLog(dir);
        Check.True(second.OpenStatus.Ok);
        var next = Add(second);

        Check.Equal(3L, next.Seq);
        Check.Equal(last.Hash, next.Prev);
        Check.True(second.Verify().Ok);
        Check.Equal(3L, second.Verify().Count);
    }

    [Test]
    public void ReadRecent_returns_the_latest_in_order()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 1; i <= 7; i++) Add(log, $"n{i}");

        Check.Sequence(["n5", "n6", "n7"], log.ReadRecent(3).Select(r => r.Detail!));
        Check.Equal(7, log.ReadRecent(100).Count);
        Check.Equal(0, NewLog(new TempDir()).ReadRecent(5).Count);
    }

    [Test]
    public void Empty_or_missing_file_verifies_as_ok()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Check.True(log.Verify().Ok);
        Check.Equal(0L, log.Verify().Count);
        Check.False(File.Exists(log.Path), "아무것도 기록하지 않았으면 파일을 만들지 않는다");
    }

    // ---- 변조 감지 ----------------------------------------------------------------------------
    private static void EditLine(string path, int index, Func<string, string> edit)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        lines[index] = edit(lines[index]);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    [Test]
    public void Editing_a_record_is_detected_at_that_record()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 5; i++) Add(log, outcome: i == 2 ? AuditOutcome.Rejected : AuditOutcome.Success);

        EditLine(log.Path, 2, l => l.Replace("\"outcome\":\"Rejected\"", "\"outcome\":\"Success\""));   // 거절된 명령을 성공으로 바꿔치기

        var v = log.Verify();
        Check.False(v.Ok);
        Check.Equal(3L, v.BrokenAtSeq, "세 번째 기록에서 깨졌다고 알려야 한다");
        Check.True(v.Problem!.Contains("고쳐"), v.Problem);
        Check.True(v.Text.Contains("#3"), v.Text);
    }

    [Test]
    public void A_forged_record_with_a_valid_own_hash_but_a_wrong_link_is_detected()
    {
        // 해시를 직접 다시 계산할 수 있는 사람이 만든 기록: 자기 해시는 맞지만 앞 기록과의 연결이 틀리다.
        // 해시만 보는 검사로는 통과하므로, "앞 기록과 이어지는가"를 따로 확인해야 한다.
        using var dir = new TempDir();
        var time = new ManualTimeProvider();
        var log = NewLog(dir, time);
        var first = Add(log);
        Add(log);
        Add(log);

        long forgedTime = first.TimeMs + 5;
        string canonical = "{\"Seq\":2,\"TimeMs\":" + forgedTime + ",\"User\":\"위조\",\"Role\":\"Admin\",\"Equipment\":\"ARM-01\"," +
            "\"Action\":\"리셋\",\"Detail\":null,\"Outcome\":\"Success\",\"Message\":\"위조\",\"Prev\":\"" + AuditLog.GenesisHash + "\"}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        string forged = "{\"seq\":2,\"t\":" + forgedTime + ",\"user\":\"위조\",\"role\":\"Admin\",\"equipment\":\"ARM-01\",\"action\":\"리셋\"," +
            "\"detail\":null,\"outcome\":\"Success\",\"message\":\"위조\",\"prev\":\"" + AuditLog.GenesisHash + "\",\"hash\":\"" + hash + "\"}";
        EditLine(log.Path, 1, _ => forged);

        var v = log.Verify();
        Check.False(v.Ok);
        Check.Equal(2L, v.BrokenAtSeq);
        Check.True(v.Problem!.Contains("이어지지"), "해시가 아니라 연결이 틀렸다고 알려야 한다: " + v.Problem);
    }

    [Test]
    public void Editing_the_user_name_is_detected()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log);
        Add(log);
        EditLine(log.Path, 0, l => l.Replace("홍길동", "김철수"));

        Check.Equal(1L, log.Verify().BrokenAtSeq);
    }

    [Test]
    public void Editing_the_time_is_detected()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var r = Add(log);
        EditLine(log.Path, 0, l => l.Replace($"\"t\":{r.TimeMs}", $"\"t\":{r.TimeMs + 1}"));

        Check.False(log.Verify().Ok);
    }

    [Test]
    public void Deleting_a_middle_record_is_detected()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 5; i++) Add(log);
        var lines = File.ReadAllLines(log.Path, Encoding.UTF8).ToList();
        lines.RemoveAt(2);
        File.WriteAllLines(log.Path, lines, new UTF8Encoding(false));

        var v = log.Verify();
        Check.False(v.Ok);
        Check.Equal(3L, v.BrokenAtSeq, "지워진 자리(3번)에서 번호가 이어지지 않는다");
    }

    [Test]
    public void Deleting_the_first_record_is_detected()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 3; i++) Add(log);
        File.WriteAllLines(log.Path, File.ReadAllLines(log.Path, Encoding.UTF8).Skip(1), new UTF8Encoding(false));

        Check.Equal(1L, log.Verify().BrokenAtSeq);
    }

    [Test]
    public void Swapping_two_records_is_detected()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 4; i++) Add(log);
        var lines = File.ReadAllLines(log.Path, Encoding.UTF8);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        File.WriteAllLines(log.Path, lines, new UTF8Encoding(false));

        Check.False(log.Verify().Ok);
        Check.Equal(2L, log.Verify().BrokenAtSeq);
    }

    [Test]
    public void Truncating_the_tail_cannot_be_detected_by_the_chain_alone()
    {
        // 알려진 한계를 시험으로 남겨 둔다: 끝 쪽 기록을 통째로 잘라 내면 사슬은 여전히 맞는다.
        // (막으려면 마지막 해시를 따로 보관하거나 서명해야 한다 — README의 한계 참고)
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 5; i++) Add(log);
        File.WriteAllLines(log.Path, File.ReadAllLines(log.Path, Encoding.UTF8).Take(3), new UTF8Encoding(false));

        var v = log.Verify();
        Check.True(v.Ok, "이 한계 때문에 정상으로 보인다");
        Check.Equal(3L, v.Count);
    }

    [Test]
    public void Tampering_is_still_reported_after_reopening_and_appending()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 4; i++) Add(log);
        EditLine(log.Path, 1, l => l.Replace("홍길동", "누군가"));

        var reopened = NewLog(dir);
        Check.False(reopened.OpenStatus.Ok, "열 때 손상을 알아챈다");
        var next = Add(reopened);                                     // 손상이 있어도 기록은 계속 남는다
        Check.Equal(5L, next.Seq);

        var v = reopened.Verify();
        Check.False(v.Ok, "새 기록을 붙여도 손상 지점은 계속 드러난다");
        Check.Equal(2L, v.BrokenAtSeq);
    }

    // ---- 깨진 파일 ----------------------------------------------------------------------------
    [Test]
    public void Garbage_line_is_reported_and_skipped_in_listing()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log);
        Add(log);
        File.AppendAllText(log.Path, "이건 JSON이 아닙니다\n", Encoding.UTF8);

        var v = log.Verify();
        Check.False(v.Ok);
        Check.True(v.Problem!.Contains("읽을 수 없"), v.Problem);
        Check.Equal(2, log.ReadRecent(10).Count, "읽을 수 없는 줄은 목록에서 빠진다");
    }

    [Test]
    public void Record_missing_required_fields_is_reported()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log);
        File.AppendAllText(log.Path, "{\"seq\":2}\n", Encoding.UTF8);

        Check.False(log.Verify().Ok);
    }

    [Test]
    public void Half_written_last_line_does_not_swallow_the_next_record()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var kept = Add(log);
        File.AppendAllText(log.Path, "{\"seq\":2,\"t\":123,\"user\":\"홍", new UTF8Encoding(false));   // 전원이 꺼져 줄바꿈 없이 끊김

        var reopened = NewLog(dir);
        Check.False(reopened.OpenStatus.Ok, "끊긴 줄을 알아챈다");
        var next = Add(reopened);

        Check.Equal(2L, next.Seq, "번호는 마지막으로 읽을 수 있었던 기록에서 이어진다");
        Check.Equal(kept.Hash, next.Prev, "끊긴 줄의 가짜 해시가 아니라 정상 기록의 해시에 이어진다");
        var recent = reopened.ReadRecent(10);
        Check.Equal(2, recent.Count);
        Check.Equal(2L, recent[1].Seq);
        Check.False(reopened.Verify().Ok, "끊긴 줄은 계속 손상으로 보인다");
    }

    // ---- 동시성·저장 실패 ------------------------------------------------------------------------
    [Test]
    public async Task Concurrent_appends_keep_a_valid_chain()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 25; i++) log.Append($"user{t}", UserRole.Operator, "ARM-01", "시작", $"{t}-{i}", AuditOutcome.Success, "ok");
        })));

        var v = log.Verify();
        Check.True(v.Ok, v.Text);
        Check.Equal(200L, v.Count);
        Check.Equal(200, log.ReadRecent(500).Select(r => r.Seq).Distinct().Count(), "번호가 겹치지 않는다");
    }

    [Test]
    public void Write_failure_does_not_throw_does_not_advance_the_chain_and_recovers()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var first = Add(log);
        AuditRecord failed;
        using (new FileStream(log.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // 다른 프로그램이 파일을 잠금
        {
            failed = Add(log);
            Check.True(log.LastWriteError is not null, "저장 실패를 화면이 알 수 있어야 한다");
        }
        Check.Equal("", failed.Hash, "저장되지 않은 기록은 해시가 비어 있다");

        var next = Add(log);

        Check.Equal(2L, next.Seq, "실패한 기록이 번호를 차지하지 않는다 (사슬에 빈 곳이 생기지 않는다)");
        Check.Equal(first.Hash, next.Prev);
        Check.True(log.LastWriteError is null, "다시 저장되면 오류 표시가 사라진다");
        Check.True(log.Verify().Ok);
    }

    [Test]
    public void Appended_event_fires_and_a_failing_handler_cannot_lose_the_record()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var seen = new List<long>();
        log.Appended += r => seen.Add(r.Seq);
        log.Appended += _ => throw new InvalidOperationException("화면 쪽 오류");

        Add(log);
        Add(log);

        Check.Sequence([1L, 2L], seen);
        Check.Equal(2L, log.Verify().Count, "화면 오류가 있어도 기록은 저장되어 있다");
    }

    [Test]
    public void Special_characters_round_trip_and_verify()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        log.Append("이름 \"따옴표\" \\ 슬래시", UserRole.Operator, "ARM-01", "시작/정지", "a\tb", AuditOutcome.Info, "😀 이모지 ñ é 한글");

        var r = log.ReadRecent(1)[0];
        Check.Equal("이름 \"따옴표\" \\ 슬래시", r.User);
        Check.Equal("😀 이모지 ñ é 한글", r.Message);
        Check.True(log.Verify().Ok);
    }
}
