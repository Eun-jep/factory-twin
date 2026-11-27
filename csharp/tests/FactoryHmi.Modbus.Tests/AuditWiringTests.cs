using FactoryHmi.Modbus;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>명령과 세션 활동이 이력에 제대로 남는지 (누가·무엇을·결과).</summary>
public sealed class AuditWiringTests
{
    private static readonly SlotOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(20), HeartbeatInterval = TimeSpan.Zero,
    };

    private static OperatorSession NewSession(string name = "홍길동")
    {
        var s = new OperatorSession(OperatorSession.PinCheck("1234"));
        s.Name = name;
        return s;
    }

    private static (AuditLog Log, TempDir Dir) NewLog()
    {
        var dir = new TempDir();
        return (AuditLog.Open(dir.File("audit.jsonl")), dir);
    }

    // ---- 명령 결과별 기록 -------------------------------------------------------------------
    [Test]
    public async Task Successful_command_is_recorded_with_who_what_and_outcome()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();

        await slot.StopCommand.ExecuteAsync();

        var r = log.ReadRecent(10).Single();
        Check.Equal("홍길동", r.User);
        Check.Equal(UserRole.Operator, r.Role);
        Check.Equal("ARM-01", r.Equipment);
        Check.Equal("정지", r.Action);
        Check.Equal(AuditOutcome.Success, r.Outcome);
        Check.Equal("완료", r.Message);
        Check.True(log.Verify().Ok);
    }

    [Test]
    public async Task Interlock_rejection_is_recorded_as_rejected_with_the_reason()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        fake.Refuse = true;
        fake.Regs[13] = 1;                                              // 비상정지 중
        await using var slot = new EquipmentSlot("ARM-02", fake.NewClient(), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();

        await slot.StartCommand.ExecuteAsync();

        var r = log.ReadRecent(10).Single();
        Check.Equal(AuditOutcome.Rejected, r.Outcome);
        Check.True(r.Message.Contains("비상정지"), r.Message);
        Check.Equal("ARM-02", r.Equipment);
    }

    [Test]
    public async Task Communication_failure_is_recorded_once_as_failed_with_unknown_delivery()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(timeoutMs: 300), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();
        fake.BeforeWrite = () => { fake.Down = true; return Task.CompletedTask; };

        await slot.StartCommand.ExecuteAsync();
        await Task.Delay(200);

        var r = log.ReadRecent(10).Single();                           // 재시도 때문에 두 줄이 되면 안 된다
        Check.Equal(AuditOutcome.Failed, r.Outcome);
        Check.True(r.Message.Contains("전달 여부 알 수 없음"), r.Message);
    }

    [Test]
    public async Task Command_to_an_unreachable_equipment_is_recorded_as_not_sent()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        // 아무도 듣지 않는 포트: 처음부터 연결이 안 된다 (이미 끊긴 설비에 비상정지를 누른 경우와 같다)
        var client = new ModbusTcpClient("127.0.0.1", FakeModbusServer.UnusedPort(), TimeSpan.FromMilliseconds(400));
        await using var slot = new EquipmentSlot("ARM-06", client, Fast, NewSession(), log);

        await slot.RunCommandAsync("비상정지", OperatorAction.EmergencyStop, () => slot.SendEmergencyStopAsync());

        var r = log.ReadRecent(10).Single();
        Check.Equal(AuditOutcome.Failed, r.Outcome);
        Check.True(r.Message.Contains("보내지 못함"), "한 바이트도 안 나갔으면 '알 수 없음'이 아니라 '보내지 못함': " + r.Message);
        Check.False(r.Message.Contains("알 수 없음"), r.Message);
        Check.True(slot.Message!.Text.Contains("보내지 못했습니다"), slot.Message.Text);
        Check.False(slot.Message.Text.Contains("전달됐는지 알 수 없습니다"), slot.Message.Text);
    }

    [Test]
    public async Task Permission_denial_is_recorded_and_nothing_reaches_the_equipment()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();

        bool ok = await slot.RunCommandAsync("리셋", OperatorAction.Reset, () => Task.CompletedTask);

        Check.False(ok);
        Check.Equal(0, fake.WriteCount);
        var r = log.ReadRecent(10).Single();
        Check.Equal(AuditOutcome.Denied, r.Outcome);
        Check.Equal("리셋", r.Action);
        Check.True(r.Message.Contains("권한"), r.Message);
    }

    [Test]
    public async Task Disabled_button_presses_leave_no_record()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();

        await slot.ResetCommand.ExecuteAsync();                         // 운전자에게 막힌 버튼: 아무 일도 일어나지 않는다

        Check.Equal(0, log.ReadRecent(10).Count);
    }

    [Test]
    public async Task Details_carry_the_speed_value_and_the_mode_change()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        var session = NewSession();
        session.TryLoginAdmin("1234");
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, session, log);
        await slot.RefreshOnceAsync();

        slot.SpeedInput = 700;
        await slot.ApplySpeedCommand.ExecuteAsync();
        await slot.ToggleModeCommand.ExecuteAsync();                    // 자동 -> 수동
        fake.Regs[12] = 1;
        await slot.RefreshOnceAsync();
        await slot.ToggleModeCommand.ExecuteAsync();                    // 수동 -> 자동

        var records = log.ReadRecent(10);
        Check.Equal("700 mm/s", records[0].Detail);
        Check.Equal("자동 → 수동", records[1].Detail);
        Check.Equal("수동 → 자동", records[2].Detail);
        Check.True(records.All(r => r.Role == UserRole.Admin));
    }

    [Test]
    public async Task User_in_the_record_is_the_one_who_started_the_command()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        fake.WriteDelayMs = 300;
        var session = NewSession("처음사람");
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, session, log);
        await slot.RefreshOnceAsync();

        var running = slot.StopCommand.ExecuteAsync();
        await Wait.UntilAsync(() => slot.StopCommand.IsRunning, "명령 처리 시작");
        session.Name = "다른사람";                                       // 실행 중에 이름이 바뀜
        await running;

        var stop = log.ReadRecent(10).Single(r => r.Action == "정지");
        Check.Equal("처음사람", stop.User, "명령을 시작한 사람이 남아야 한다");
    }

    [Test]
    public async Task Emergency_stop_all_records_one_line_per_equipment()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        var session = NewSession();
        await using var fleet = new Fleet([
            new EquipmentSlot("ARM-01", a.NewClient(), Fast, session, log),
            new EquipmentSlot("ARM-02", b.NewClient(), Fast, session, log)], session);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();

        await fleet.EmergencyStopAllAsync();

        var records = log.ReadRecent(10);
        Check.Equal(2, records.Count);
        Check.Sequence(["ARM-01", "ARM-02"], records.Select(r => r.Equipment).OrderBy(x => x));
        Check.True(records.All(r => r.Action == "비상정지" && r.Outcome == AuditOutcome.Success && r.User == "홍길동"));
    }

    [Test]
    public async Task Fleet_create_hands_the_audit_log_to_every_slot()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        var session = NewSession();
        await using var fleet = Fleet.Create("127.0.0.1", fake.Server.Port, 1, TimeSpan.FromMilliseconds(500), session, Fast, log);
        await fleet.Slots[0].RefreshOnceAsync();

        await fleet.Slots[0].StopCommand.ExecuteAsync();

        Check.Equal(1, log.ReadRecent(10).Count);
    }

    [Test]
    public async Task Audit_write_failure_does_not_change_the_command_result()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession(), log);
        await slot.RefreshOnceAsync();
        Add(log);                                                       // 파일을 먼저 만들어 둔다

        bool ok;
        using (new FileStream(log.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // 이력 파일이 잠김
        {
            ok = await slot.RunCommandAsync("정지", OperatorAction.Stop, () => Task.CompletedTask);
        }

        Check.True(ok, "이력을 못 남겨도 명령은 정상으로 끝난다");
        Check.Equal("정지: 완료", slot.Message!.Text);
        Check.True(log.LastWriteError is not null, "이력 저장 실패는 따로 알 수 있어야 한다");
    }

    private static void Add(AuditLog log) =>
        log.Append("x", UserRole.Operator, "ARM-01", "a", null, AuditOutcome.Info, "m");

    // ---- 세션 활동 ---------------------------------------------------------------------------
    [Test]
    public void Session_events_are_recorded_by_the_recorder()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        var time = new ManualTimeProvider();
        var session = new OperatorSession(OperatorSession.PinCheck("1234"), time) { Name = "홍길동" };
        using var recorder = new AuditRecorder(log, session);

        session.TryLoginAdmin("0000");                                  // 틀림 1/3
        session.TryLoginAdmin("0000");                                  // 틀림 2/3
        session.TryLoginAdmin("0000");                                  // 잠김
        session.TryLoginAdmin("1234");                                  // 잠겨 있는 동안: 맞는 PIN도 거절
        time.Advance(TimeSpan.FromSeconds(31));
        session.TryLoginAdmin("1234");                                  // 성공
        session.Name = "김철수";
        session.Logout();

        var r = log.ReadRecent(20);
        Check.Equal(7, r.Count);
        Check.Sequence([AuditOutcome.Failed, AuditOutcome.Failed, AuditOutcome.Failed, AuditOutcome.Denied,
                        AuditOutcome.Success, AuditOutcome.Info, AuditOutcome.Info], r.Select(x => x.Outcome));
        Check.Equal("1/3번째 실패", r[0].Detail);
        Check.Equal("2/3번째 실패", r[1].Detail);
        Check.True(r[2].Message.Contains("잠겼"), r[2].Message);
        Check.True(r[3].Message.Contains("잠겨 있는 동안"), r[3].Message);
        Check.Equal(UserRole.Admin, r[4].Role);
        Check.Equal("홍길동 → 김철수", r[5].Detail);
        Check.Equal("김철수", r[5].User);
        Check.Equal("로그아웃", r[6].Action);
        Check.True(r.All(x => x.Equipment == AuditRecorder.SessionEquipment));
        Check.True(log.Verify().Ok);
    }

    [Test]
    public void The_pin_is_never_written_to_the_log()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        var session = new OperatorSession(OperatorSession.PinCheck("5678"));
        using var recorder = new AuditRecorder(log, session);

        session.TryLoginAdmin("1111");
        session.TryLoginAdmin("5678");

        string file = File.ReadAllText(log.Path);
        Check.False(file.Contains("1111") || file.Contains("5678"), "PIN은 틀린 것이든 맞는 것이든 이력에 남으면 안 된다");
    }

    [Test]
    public void Name_change_is_not_recorded_when_nothing_changed_and_logout_only_when_admin()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        var session = NewSession("홍길동");
        using var recorder = new AuditRecorder(log, session);

        session.Name = "홍길동";
        session.Name = " 홍길동 ";
        session.Logout();                                               // 운전자가 로그아웃해도 기록할 일이 아니다

        Check.Equal(0, log.ReadRecent(10).Count);
    }

    [Test]
    public void Recorder_stops_after_dispose()
    {
        var (log, dir) = NewLog();
        using var _ = dir;
        var session = NewSession();
        var recorder = new AuditRecorder(log, session);
        recorder.Dispose();

        session.TryLoginAdmin("0000");

        Check.Equal(0, log.ReadRecent(10).Count);
    }

    [Test]
    public void A_failing_activity_listener_cannot_break_login()
    {
        var session = NewSession();
        session.Activity += _ => throw new InvalidOperationException("이력 쪽 오류");

        Check.Equal(LoginResult.Success, session.TryLoginAdmin("1234"));
        Check.Equal(UserRole.Admin, session.Role);
        session.Logout();
        Check.Equal(UserRole.Operator, session.Role);
    }

    [Test]
    public void Activity_events_carry_the_right_kinds()
    {
        var time = new ManualTimeProvider();
        var session = new OperatorSession(OperatorSession.PinCheck("1234"), time, maxAttempts: 2) { Name = "A" };
        var kinds = new List<SessionActivity>();
        session.Activity += e => kinds.Add(e.Kind);

        session.TryLoginAdmin("x");
        session.TryLoginAdmin("x");
        session.TryLoginAdmin("1234");
        time.Advance(TimeSpan.FromMinutes(1));
        session.TryLoginAdmin("1234");
        session.Name = "B";
        session.Logout();

        Check.Sequence([SessionActivity.AdminLoginFailed, SessionActivity.AdminLoginLocked, SessionActivity.AdminLoginBlocked,
                        SessionActivity.AdminLoginSucceeded, SessionActivity.NameChanged, SessionActivity.AdminLogout], kinds);
    }
}
