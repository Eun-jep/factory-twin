using System.Text.Json;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>알람 목록(AlarmFeed)과 이력 목록(AuditViewModel)의 화면용 로직.</summary>
public sealed class FeedTests
{
    private sealed class QueueContext : SynchronizationContext
    {
        public readonly Queue<(SendOrPostCallback Callback, object? State)> Posted = new();
        public override void Post(SendOrPostCallback d, object? state) => Posted.Enqueue((d, state));
        public void RunAll()
        {
            while (Posted.Count > 0)
            {
                var (cb, st) = Posted.Dequeue();
                cb(st);
            }
        }
    }

    private static T CreateOn<T>(SynchronizationContext ctx, Func<T> create)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ctx);
        try { return create(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static OperatorSession NewSession(string name = "홍길동") =>
        new(OperatorSession.PinCheck("1234")) { Name = name };

    private static AlarmFeed NewFeed(FakeCollector server, OperatorSession session, AuditLog? audit = null, int timeoutMs = 1500) =>
        new(new CollectorClient(server.BaseUri, TimeSpan.FromMilliseconds(timeoutMs)), session, audit, TimeSpan.FromMilliseconds(40));

    // ---- 알람 목록 ---------------------------------------------------------------------------
    [Test]
    public async Task Rows_are_sorted_most_urgent_first_then_newest()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(
            FakeCollector.Alarm(1, "ARM-01", "TEMP_WARNING", 2, 1_700_000_100),
            FakeCollector.Alarm(2, "ARM-02", "COMM_LOST", 1, 1_700_000_050),
            FakeCollector.Alarm(3, "ARM-03", "COMM_LOST", 1, 1_700_000_200),
            FakeCollector.Alarm(4, "ARM-04", "COUNTER_RESET", 3, 1_700_000_300));
        await using var feed = NewFeed(server, NewSession());

        await feed.RefreshOnceAsync();

        Check.Sequence([3, 2, 1, 4], feed.Rows.Select(r => r.Id));       // P1(최근 것 먼저) → P2 → P3
        Check.Sequence(["P1", "P1", "P2", "P3"], feed.Rows.Select(r => r.SeverityText));
        Check.Equal("통신 끊김", feed.Rows[0].KindText);
        Check.Equal("카운터 초기화", feed.Rows[3].KindText);
        Check.Equal("수집기 연결됨 · 열린 알람 4건", feed.StatusText);
        Check.True(feed.Connected == true);
    }

    [Test]
    public async Task Unknown_alarm_kind_is_shown_as_is()
    {
        Check.Equal("새로운_종류", AlarmKinds.Label("새로운_종류"));
        Check.Equal("설비 이상", AlarmKinds.Label("EQUIPMENT_FAULT"));
        Check.Equal("온도 경고", AlarmKinds.Label("TEMP_WARNING"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Same_alarm_keeps_its_row_object_when_updated_and_vanished_ones_are_removed()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1, repeat: 1), FakeCollector.Alarm(2, "ARM-02"));
        await using var feed = NewFeed(server, NewSession());
        await feed.RefreshOnceAsync();
        var firstRow = feed.Rows.Single(r => r.Id == 1);
        var changed = new List<string?>();
        firstRow.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1, repeat: 3), FakeCollector.Alarm(5, "ARM-05", "TEMP_WARNING", 2));
        await feed.RefreshOnceAsync();

        Check.True(ReferenceEquals(firstRow, feed.Rows.Single(r => r.Id == 1)), "같은 알람은 같은 줄 객체가 유지된다");
        Check.Equal("×3", firstRow.RepeatText);
        Check.True(changed.Contains("RepeatText") && changed.Contains("StateText"), "화면이 바뀐 값을 알 수 있어야 한다");
        Check.Sequence([1, 5], feed.Rows.Select(r => r.Id), "2번은 사라졌고 5번이 새로 생겼다 (P1 → P2)");
    }

    [Test]
    public async Task No_open_alarms_says_so()
    {
        await using var server = new FakeCollector();
        await using var feed = NewFeed(server, NewSession());

        await feed.RefreshOnceAsync();

        Check.Equal(0, feed.Rows.Count);
        Check.Equal("수집기 연결됨 · 열린 알람 없음", feed.StatusText);
    }

    [Test]
    public async Task Connection_loss_keeps_old_alarms_marked_stale_and_recovers()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1));
        await using var feed = NewFeed(server, NewSession(), timeoutMs: 300);
        await feed.RefreshOnceAsync();
        Check.Equal(1, feed.Rows.Count);

        server.AlarmsStatus = 500;
        await feed.RefreshOnceAsync();

        Check.True(feed.Connected == false);
        Check.Equal(1, feed.Rows.Count, "접속이 끊겼다고 알람을 지우면 '알람 없음'으로 오해한다");
        Check.True(feed.StatusText.Contains("오래된 것"), feed.StatusText);

        server.AlarmsStatus = 200;
        await feed.RefreshOnceAsync();
        Check.True(feed.Connected == true);
        Check.True(feed.StatusText.Contains("연결됨"), feed.StatusText);
    }

    [Test]
    public async Task Unreachable_collector_does_not_crash_and_says_so()
    {
        var client = new CollectorClient(new Uri($"http://127.0.0.1:{FakeModbusServer.UnusedPort()}/"), TimeSpan.FromMilliseconds(500));
        await using var feed = new AlarmFeed(client, NewSession(), null, TimeSpan.FromMilliseconds(40));

        await feed.RefreshOnceAsync();

        Check.True(feed.Connected == false);
        Check.True(feed.StatusText.Contains("연결되지 않음"), feed.StatusText);
    }

    [Test]
    public async Task Polling_loop_keeps_the_list_current_and_stops_on_dispose()
    {
        await using var server = new FakeCollector();
        var feed = NewFeed(server, NewSession());
        feed.Start();
        await Wait.UntilAsync(() => feed.Connected == true, "첫 응답");

        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(9, "ARM-09"));
        await Wait.UntilAsync(() => feed.Rows.Any(r => r.Id == 9), "새 알람이 목록에 나타남");

        await feed.DisposeAsync();
        int before = server.HttpRequests;
        await Task.Delay(200);
        Check.Equal(before, server.HttpRequests, "닫은 뒤에는 더 요청하지 않는다");
    }

    [Test]
    public async Task List_changes_from_a_background_thread_are_posted_to_the_ui_thread()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1), FakeCollector.Alarm(2, "ARM-02"));
        var ui = new QueueContext();
        var feed = CreateOn(ui, () => NewFeed(server, NewSession()));

        await Task.Run(() => feed.RefreshOnceAsync());                    // 읽기 루프(다른 스레드)가 갱신하는 상황

        Check.Equal(0, feed.Rows.Count, "화면 스레드가 아닌 곳에서 목록을 바로 고치면 WPF가 예외를 낸다");
        ui.RunAll();
        Check.Equal(2, feed.Rows.Count);
        Check.True(feed.Connected == true);
        await feed.DisposeAsync();
    }

    // ---- 알람 확인 ---------------------------------------------------------------------------
    [Test]
    public async Task Ack_command_sends_the_session_name_and_refreshes_the_row()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(7, "ARM-03", "COMM_LOST"));
        server.OnAck = m =>
        {
            server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(7, "ARM-03", "COMM_LOST", ackedAt: 1_700_000_500, ackedBy: "이영희"));
            return [$"{{\"type\":\"ack_result\",\"id\":{m.GetProperty("id").GetInt32()},\"ok\":true,\"reason\":null}}"];
        };
        await using var feed = NewFeed(server, NewSession("이영희"));
        await feed.RefreshOnceAsync();
        var row = feed.Rows.Single();
        Check.True(row.CanAck);
        Check.True(row.AckCommand.CanExecute(null));

        await row.AckCommand.ExecuteAsync();

        using var doc = JsonDocument.Parse(server.Acks.Single());
        Check.Equal("이영희", doc.RootElement.GetProperty("by").GetString(), "확인자는 화면의 사용자 이름이다");
        Check.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Check.True(feed.AckMessage.Contains("#7") && feed.AckMessage.Contains("이영희"), feed.AckMessage);
        Check.False(row.CanAck, "확인 직후 목록을 다시 읽어 확인됨으로 바뀐다");
        Check.Equal("확인: 이영희", row.AckedByText);
        Check.False(row.AckCommand.CanExecute(null), "이미 확인한 알람의 버튼은 막힌다");
    }

    [Test]
    public async Task Ack_outcomes_are_recorded_in_the_audit_log()
    {
        using var dir = new TempDir();
        var audit = AuditLog.Open(dir.File("a.jsonl"));
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1, "ARM-01", "COMM_LOST"), FakeCollector.Alarm(2, "ARM-02", "TEMP_WARNING", 2));
        await using var feed = NewFeed(server, NewSession(), audit);
        await feed.RefreshOnceAsync();

        await feed.AckAsync(feed.Rows.Single(r => r.Id == 1));                                    // 성공
        server.OnAck = m => [$"{{\"type\":\"ack_result\",\"id\":{m.GetProperty("id").GetInt32()},\"ok\":false,\"reason\":\"이미 확인된 알람입니다\"}}"];
        await feed.AckAsync(feed.Rows.Single(r => r.Id == 2));                                    // 수집기가 거절
        server.CloseOnAck = true;
        await feed.AckAsync(feed.Rows.Single(r => r.Id == 1));                                    // 통신 실패

        var records = audit.ReadRecent(10);
        Check.Equal(3, records.Count);
        Check.Sequence([AuditOutcome.Success, AuditOutcome.Rejected, AuditOutcome.Failed], records.Select(r => r.Outcome));
        Check.True(records.All(r => r.Action == "알람 확인" && r.User == "홍길동"));
        Check.Equal("ARM-01", records[0].Equipment, "알람이 난 설비 이름으로 남는다");
        Check.Equal("#1 통신 끊김", records[0].Detail);
        Check.Equal("ARM-02", records[1].Equipment);
        Check.True(records[1].Message.Contains("이미 확인"), records[1].Message);
        Check.True(feed.AckMessage.Contains("확인 실패"), feed.AckMessage);
    }

    [Test]
    public async Task Double_click_on_ack_sends_it_once()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1));
        server.OnAck = m =>
        {
            Thread.Sleep(250);
            return [$"{{\"type\":\"ack_result\",\"id\":{m.GetProperty("id").GetInt32()},\"ok\":true,\"reason\":null}}"];
        };
        await using var feed = NewFeed(server, NewSession());
        await feed.RefreshOnceAsync();
        var cmd = feed.Rows.Single().AckCommand;

        await Task.WhenAll(cmd.ExecuteAsync(), cmd.ExecuteAsync(), cmd.ExecuteAsync());

        Check.Equal(1, server.Acks.Count, "처리 중인 확인은 다시 보내지 않는다");
    }

    [Test]
    public async Task Operator_may_acknowledge_alarms()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1));
        var session = NewSession();
        Check.Equal(UserRole.Operator, session.Role);
        await using var feed = NewFeed(server, session);
        await feed.RefreshOnceAsync();

        Check.True(feed.Rows.Single().AckCommand.CanExecute(null), "알람 확인은 운전자의 일이다");
    }

    [Test]
    public async Task Ack_failure_is_shown_without_throwing()
    {
        await using var server = new FakeCollector { StaySilent = true };
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1));
        await using var feed = NewFeed(server, NewSession(), timeoutMs: 300);
        await feed.RefreshOnceAsync();

        await feed.Rows.Single().AckCommand.ExecuteAsync();

        Check.True(feed.AckMessage.Contains("확인 실패") && feed.AckMessage.Contains("시간 초과"), feed.AckMessage);
        Check.True(feed.Rows.Single().CanAck, "확인되지 않았으니 다시 누를 수 있다");
    }

    // ---- 이력 목록 ---------------------------------------------------------------------------
    private static AuditLog NewLog(TempDir dir) => AuditLog.Open(dir.File("a.jsonl"));

    private static void Add(AuditLog log, string detail, AuditOutcome outcome = AuditOutcome.Success, string equipment = "ARM-01") =>
        log.Append("홍길동", UserRole.Operator, equipment, "시작", detail, outcome, "m");

    [Test]
    public void History_shows_newest_first_and_limits_rows()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 1; i <= 8; i++) Add(log, $"n{i}");

        var vm = new AuditViewModel(log, maxRows: 5);

        Check.Sequence(["n8", "n7", "n6", "n5", "n4"], vm.Rows.Select(r => r.Record.Detail!));
    }

    [Test]
    public void New_records_appear_on_top_and_old_ones_fall_off()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var vm = new AuditViewModel(log, maxRows: 3);

        for (int i = 1; i <= 5; i++) Add(log, $"n{i}");

        Check.Sequence(["n5", "n4", "n3"], vm.Rows.Select(r => r.Record.Detail!));
    }

    [Test]
    public void Only_problems_filter_hides_successes_and_applies_to_new_records()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log, "ok1");
        Add(log, "거절됨", AuditOutcome.Rejected);
        Add(log, "ok2");
        Add(log, "실패함", AuditOutcome.Failed);
        Add(log, "막힘", AuditOutcome.Denied);
        Add(log, "기록만", AuditOutcome.Info);
        var vm = new AuditViewModel(log);

        vm.OnlyProblems = true;
        Check.Sequence(["막힘", "실패함", "거절됨"], vm.Rows.Select(r => r.Record.Detail!), "거절·실패·권한 거절만 (성공·기록은 숨김)");

        Add(log, "ok3");
        Check.Equal(3, vm.Rows.Count, "문제가 아닌 새 기록은 목록에 안 끼어든다");
        Add(log, "또 거절", AuditOutcome.Rejected);
        Check.Equal("또 거절", vm.Rows[0].Record.Detail);

        vm.OnlyProblems = false;
        Check.Equal(8, vm.Rows.Count, "필터를 끄면 전체가 다시 보인다 (처음 6건 + 새로 붙은 2건)");
    }

    [Test]
    public void Only_problems_view_is_still_limited_to_the_row_count()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 1; i <= 6; i++) Add(log, $"문제{i}", AuditOutcome.Rejected);
        var vm = new AuditViewModel(log, maxRows: 3);

        vm.OnlyProblems = true;

        Check.Sequence(["문제6", "문제5", "문제4"], vm.Rows.Select(r => r.Record.Detail!), "거른 뒤에도 줄 수 제한은 지킨다");
    }

    [Test]
    public async Task A_record_that_reload_already_listed_is_not_added_again_by_a_late_append_notification()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var ui = new QueueContext();
        AuditViewModel? vm = null;
        log.Appended += _ => vm?.Reload();                              // 화면 모델보다 먼저 구독: 다시 읽기가 먼저 대기열에 들어간다
        vm = CreateOn(ui, () => new AuditViewModel(log));
        ui.RunAll();

        await Task.Run(() => Add(log, "겹침"));                          // 다시 읽기 → 추가 알림 순서로 화면 스레드에 쌓인다
        ui.RunAll();

        Check.Equal(1, vm.Rows.Count, "같은 기록이 두 줄로 보이면 안 된다");
    }

    [Test]
    public void Row_formatting()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        log.Append("김철수", UserRole.Admin, "ARM-02", "속도 설정", "700 mm/s", AuditOutcome.Rejected, "설비가 거절");
        log.Append("김철수", UserRole.Admin, "ARM-02", "리셋", null, AuditOutcome.Success, "완료");

        var rows = new AuditViewModel(log).Rows;

        Check.Equal("리셋", rows[0].ActionText, "상세가 없으면 동작 이름만");
        Check.Equal("속도 설정 (700 mm/s)", rows[1].ActionText);
        Check.Equal("관리자", rows[1].RoleText);
        Check.Equal("거절", rows[1].OutcomeText);
        Check.True(rows[1].IsProblem);
        Check.False(rows[0].IsProblem);
        Check.Sequence(["성공", "거절", "실패", "권한 없음", "기록"], new[]
            { AuditOutcome.Success, AuditOutcome.Rejected, AuditOutcome.Failed, AuditOutcome.Denied, AuditOutcome.Info }
            .Select(AuditRow.OutcomeLabel));
        Check.Equal(rows[1].Record.At.ToLocalTime().ToString("MM-dd HH:mm:ss"), rows[1].TimeText);
    }

    [Test]
    public async Task Verify_command_reports_integrity_and_damage()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        for (int i = 0; i < 4; i++) Add(log, $"n{i}");
        var vm = new AuditViewModel(log);
        Check.True(vm.IntegrityText.Contains("이력 4건, 무결성 정상"), vm.IntegrityText);
        Check.True(vm.IntegrityText.Contains("확인 "), "확인한 시각이 붙는다: " + vm.IntegrityText);

        Add(log, "나중에 쌓인 기록");
        await vm.VerifyCommand.ExecuteAsync();
        Check.True(vm.IntegrityText.Contains("이력 5건, 무결성 정상"), "다시 확인하면 지금 상태가 나온다: " + vm.IntegrityText);

        var lines = File.ReadAllLines(log.Path);
        lines[1] = lines[1].Replace("홍길동", "누군가");
        File.WriteAllLines(log.Path, lines);
        await vm.VerifyCommand.ExecuteAsync();

        Check.True(vm.IntegrityText.Contains("손상") && vm.IntegrityText.Contains("#2"), vm.IntegrityText);
    }

    [Test]
    public void A_damaged_file_is_flagged_as_soon_as_it_is_opened()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log, "a");
        Add(log, "b");
        File.AppendAllText(log.Path, "깨진 줄\n");
        var reopened = NewLog(dir);

        var vm = new AuditViewModel(reopened);

        Check.True(vm.IntegrityText.Contains("손상"), vm.IntegrityText);
        Check.Equal(2, vm.Rows.Count, "읽을 수 있는 기록은 계속 보인다");
    }

    [Test]
    public void Empty_history_says_so()
    {
        using var dir = new TempDir();
        var vm = new AuditViewModel(NewLog(dir));
        Check.Equal("이력 없음", vm.IntegrityText);
        Check.Equal(0, vm.Rows.Count);
    }

    [Test]
    public void Write_failure_shows_a_warning_until_the_next_successful_write()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        Add(log, "a");
        var vm = new AuditViewModel(log);
        using (new FileStream(log.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Add(log, "저장 안 됨");

        Check.True(vm.WriteErrorText.Contains("저장하지 못했습니다"), vm.WriteErrorText);
        Check.True(vm.WriteErrorText.Contains("정상으로 실행"), "명령은 막히지 않는다고 알려 준다: " + vm.WriteErrorText);
        Check.Equal(1, vm.Rows.Count, "저장되지 않은 기록은 목록에 올리지 않는다");

        Add(log, "저장됨");
        Check.Equal("", vm.WriteErrorText);
        Check.Equal(2, vm.Rows.Count);
    }

    [Test]
    public async Task History_changes_from_a_background_thread_are_posted_to_the_ui_thread()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var ui = new QueueContext();
        var vm = CreateOn(ui, () => new AuditViewModel(log));
        ui.RunAll();

        await Task.Run(() => Add(log, "배경 스레드에서"));

        Check.Equal(0, vm.Rows.Count, "화면 스레드가 아닌 곳에서 목록을 바로 고치면 안 된다");
        ui.RunAll();
        Check.Equal(1, vm.Rows.Count);
    }

    [Test]
    public void Same_record_is_not_listed_twice_when_reload_races_with_append()
    {
        using var dir = new TempDir();
        var log = NewLog(dir);
        var vm = new AuditViewModel(log);
        Add(log, "a");
        vm.Reload();
        Add(log, "b");
        vm.Reload();

        Check.Sequence([2L, 1L], vm.Rows.Select(r => r.Seq));
    }
}
