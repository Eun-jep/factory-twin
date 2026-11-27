using FactoryHmi.Modbus;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>운전자 세션(이름·권한·PIN·잠금)과 권한이 명령에 걸리는 방식.</summary>
public sealed class SessionTests
{
    private static OperatorSession NewSession(TimeProvider? time = null) =>
        new(OperatorSession.PinCheck("1234"), time);

    // ---- 권한 표 -----------------------------------------------------------------------
    [Test]
    public void Permission_table_is_exactly_as_planned()
    {
        // 운전자: 시작·정지·비상정지 / 관리자: 전부
        foreach (var action in new[] { OperatorAction.Start, OperatorAction.Stop, OperatorAction.EmergencyStop })
        {
            Check.True(Permissions.Allows(UserRole.Operator, action), $"운전자가 {action}을 할 수 있어야 합니다");
            Check.True(Permissions.Allows(UserRole.Admin, action));
        }
        foreach (var action in new[] { OperatorAction.Reset, OperatorAction.SetMode, OperatorAction.SetSpeed })
        {
            Check.False(Permissions.Allows(UserRole.Operator, action), $"운전자가 {action}을 할 수 없어야 합니다");
            Check.True(Permissions.Allows(UserRole.Admin, action));
        }
    }

    [Test]
    public void Every_action_has_an_explicit_permission_decision()
    {
        // 동작이 새로 생기면 이 표에 권한을 적지 않고는 시험이 통과하지 못한다 (깜빡하고 기본값으로 열어 두는 일을 막는다)
        var operatorMay = new HashSet<OperatorAction>
        {
            OperatorAction.Start, OperatorAction.Stop, OperatorAction.EmergencyStop, OperatorAction.AckAlarm,
        };
        var adminOnly = new HashSet<OperatorAction> { OperatorAction.Reset, OperatorAction.SetMode, OperatorAction.SetSpeed };
        foreach (var action in Enum.GetValues<OperatorAction>())
        {
            Check.True(operatorMay.Contains(action) ^ adminOnly.Contains(action), $"{action}의 권한이 표에 정확히 한 곳에 적혀 있어야 합니다");
            Check.Equal(operatorMay.Contains(action), Permissions.Allows(UserRole.Operator, action), $"운전자 {action}");
            Check.True(Permissions.Allows(UserRole.Admin, action), $"관리자 {action}");
        }
    }

    [Test]
    public void Emergency_stop_is_allowed_for_everyone_always()
    {
        foreach (var role in Enum.GetValues<UserRole>())
            Check.True(Permissions.Allows(role, OperatorAction.EmergencyStop), "비상정지는 권한과 무관하게 항상 허용");
    }

    [Test]
    public void Session_starts_as_operator_with_default_name()
    {
        var s = NewSession();
        Check.Equal(UserRole.Operator, s.Role);
        Check.False(s.IsAdmin);
        Check.Equal("운전자", s.RoleText);
        Check.Equal("운전자", s.Name);
        Check.True(OperatorSession.Unrestricted().IsAdmin, "시험용 세션은 관리자");
    }

    // ---- 이름 ---------------------------------------------------------------------------
    [Test]
    public void Name_is_sanitized()
    {
        var s = NewSession();
        s.Name = "  홍길동  ";
        Check.Equal("홍길동", s.Name);
        s.Name = "김\n철\t수\u0000";
        Check.Equal("김철수", s.Name, "제어 문자는 지운다");
        s.Name = new string('가', 20);
        Check.Equal(20, s.Name.Length);
        s.Name = new string('나', 21);
        Check.Equal(new string('나', 20), s.Name, "20자로 자른다");
        s.Name = new string('다', 19) + " 라마";
        Check.Equal(new string('다', 19), s.Name, "자른 뒤 끝의 공백은 남기지 않는다");
        s.Name = "   ";
        Check.Equal("운전자", s.Name, "비면 기본 이름");
        s.Name = null!;
        Check.Equal("운전자", s.Name);
    }

    [Test]
    public void Name_change_notifies_only_when_changed()
    {
        var s = NewSession();
        int raised = 0;
        s.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OperatorSession.Name)) raised++; };
        s.Name = "A";
        s.Name = "A";
        s.Name = " A ";
        Check.Equal(1, raised);
    }

    // ---- PIN ----------------------------------------------------------------------------
    [Test]
    public void PinCheck_accepts_only_the_exact_pin()
    {
        var check = OperatorSession.PinCheck("1234");
        Check.True(check("1234"));
        Check.False(check("1235"));
        Check.False(check("123"));
        Check.False(check("12345"));
        Check.False(check(" 1234"));
        Check.False(check(""));
        Check.False(check(null!));
        Check.Throws<ArgumentException>(() => OperatorSession.PinCheck(""));
        Check.Throws<ArgumentException>(() => OperatorSession.PinCheck("   "));
    }

    [Test]
    public void Admin_login_with_right_pin_changes_role_and_notifies()
    {
        var s = NewSession();
        var changed = new HashSet<string?>();
        s.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Check.Equal(LoginResult.Success, s.TryLoginAdmin("1234"));

        Check.Equal(UserRole.Admin, s.Role);
        Check.Equal("관리자", s.RoleText);
        foreach (var n in new[] { "Role", "IsAdmin", "RoleText" })
            Check.True(changed.Contains(n), $"{n} 변경 알림이 없습니다");
    }

    [Test]
    public void Wrong_pin_keeps_operator_role()
    {
        var s = NewSession();
        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("0000"));
        Check.Equal(UserRole.Operator, s.Role);
    }

    [Test]
    public void Logout_returns_to_operator_and_notifies()
    {
        var s = NewSession();
        s.TryLoginAdmin("1234");
        int raised = 0;
        s.PropertyChanged += (_, e) => { if (e.PropertyName == "Role") raised++; };

        s.Logout();
        s.Logout();                                                   // 이미 운전자면 알리지 않는다

        Check.Equal(UserRole.Operator, s.Role);
        Check.Equal(1, raised);
    }

    // ---- 잠금 ---------------------------------------------------------------------------
    [Test]
    public void Three_wrong_pins_lock_login_even_for_the_right_pin()
    {
        var time = new ManualTimeProvider();
        var s = NewSession(time);

        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("1"));
        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("2"));
        Check.Equal(LoginResult.Locked, s.TryLoginAdmin("3"), "세 번째 실패에서 잠긴다");
        Check.True(s.LockedFor is not null);

        Check.Equal(LoginResult.Locked, s.TryLoginAdmin("1234"), "잠긴 동안에는 맞는 PIN도 받지 않는다");
        Check.Equal(UserRole.Operator, s.Role);
    }

    [Test]
    public void Lock_expires_after_exactly_thirty_seconds()
    {
        var time = new ManualTimeProvider();
        var s = NewSession(time);
        for (int i = 0; i < 3; i++) s.TryLoginAdmin("x");

        time.Advance(TimeSpan.FromMilliseconds(29_999));
        Check.True(s.LockedFor is not null, "29.999초에는 아직 잠김");
        Check.Equal(LoginResult.Locked, s.TryLoginAdmin("1234"));

        time.Advance(TimeSpan.FromMilliseconds(1));
        Check.True(s.LockedFor is null, "30초가 되면 풀린다");
        Check.Equal(LoginResult.Success, s.TryLoginAdmin("1234"));
    }

    [Test]
    public void Failed_attempt_counter_resets_after_success_and_after_lock()
    {
        var time = new ManualTimeProvider();
        var s = NewSession(time);
        s.TryLoginAdmin("x");
        s.TryLoginAdmin("x");
        Check.Equal(LoginResult.Success, s.TryLoginAdmin("1234"));      // 성공하면 실패 횟수가 지워진다
        s.Logout();

        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("x"));
        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("x"));
        Check.Equal(LoginResult.Locked, s.TryLoginAdmin("x"), "다시 처음부터 세어 세 번째에 잠긴다");

        time.Advance(TimeSpan.FromSeconds(31));                          // 잠금이 풀린 뒤에도 새로 센다
        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("x"));
        Check.Equal(LoginResult.WrongPin, s.TryLoginAdmin("x"));
    }

    [Test]
    public void Lock_notifies_view()
    {
        var s = NewSession(new ManualTimeProvider());
        bool lockedRaised = false;
        s.PropertyChanged += (_, e) => lockedRaised |= e.PropertyName == nameof(OperatorSession.LockedFor);
        for (int i = 0; i < 3; i++) s.TryLoginAdmin("x");
        Check.True(lockedRaised);
        Check.True(s.LockedFor!.Value > TimeSpan.FromSeconds(29));
    }

    // ---- 슬롯에 걸리는 권한 ---------------------------------------------------------------
    private static readonly SlotOptions Fast = new() { PollInterval = TimeSpan.FromMilliseconds(20), HeartbeatInterval = TimeSpan.Zero };

    [Test]
    public async Task Operator_can_start_stop_and_estop_but_not_reset_mode_or_speed()
    {
        await using var fake = new FakeEquipment();
        var session = NewSession();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, session);
        await slot.RefreshOnceAsync();

        Check.True(slot.StartCommand.CanExecute(null));
        Check.True(slot.StopCommand.CanExecute(null));
        Check.True(slot.EmergencyStopCommand.CanExecute(null));
        Check.False(slot.ResetCommand.CanExecute(null), "리셋은 관리자만");
        Check.False(slot.ToggleModeCommand.CanExecute(null), "모드 전환은 관리자만");
        Check.False(slot.ApplySpeedCommand.CanExecute(null), "속도 설정은 관리자만");
        Check.False(slot.CanSetSpeed);

        session.TryLoginAdmin("1234");

        Check.True(slot.ResetCommand.CanExecute(null));
        Check.True(slot.ToggleModeCommand.CanExecute(null));
        Check.True(slot.ApplySpeedCommand.CanExecute(null));
        Check.True(slot.CanSetSpeed);

        session.Logout();
        Check.False(slot.ResetCommand.CanExecute(null), "로그아웃하면 다시 막힌다");
        Check.False(slot.CanSetSpeed);
    }

    [Test]
    public async Task Role_change_notifies_buttons_and_slider()
    {
        await using var fake = new FakeEquipment();
        var session = NewSession();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, session);
        await slot.RefreshOnceAsync();
        int buttonEvents = 0;
        bool sliderEvent = false;
        slot.ResetCommand.CanExecuteChanged += (_, _) => buttonEvents++;
        slot.PropertyChanged += (_, e) => sliderEvent |= e.PropertyName == nameof(EquipmentSlot.CanSetSpeed);

        session.TryLoginAdmin("1234");

        Check.True(buttonEvents > 0, "버튼 활성 알림이 와야 한다");
        Check.True(sliderEvent, "슬라이더 활성 알림이 와야 한다");
    }

    [Test]
    public async Task Operator_pressing_a_disabled_button_sends_nothing()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession());
        await slot.RefreshOnceAsync();

        await slot.ResetCommand.ExecuteAsync();
        await slot.ApplySpeedCommand.ExecuteAsync();

        Check.Equal(0, fake.WriteCount);
    }

    [Test]
    public async Task Permission_is_checked_again_at_execution_not_only_on_the_button()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession());
        await slot.RefreshOnceAsync();
        bool ran = false;

        // 버튼을 거치지 않고 실행 지점으로 바로 들어오는 경우 (다른 기능이 나중에 이 경로를 쓰더라도)
        bool ok = await slot.RunCommandAsync("리셋", OperatorAction.Reset, () => { ran = true; return Task.CompletedTask; });

        Check.False(ok);
        Check.False(ran, "권한 없는 조작은 실행되지 않는다");
        Check.Equal(0, fake.WriteCount);
        Check.Equal(MessageLevel.Warning, slot.Message!.Level);
        Check.True(slot.Message.Text.Contains("권한이 없습니다"), slot.Message.Text);
    }

    [Test]
    public async Task Emergency_stop_all_works_for_an_operator()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        var session = NewSession();                                  // 운전자
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(), Fast, session),
            new EquipmentSlot("B", b.NewClient(), Fast, session)], session);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();

        var results = await fleet.EmergencyStopAllAsync();

        Check.True(results.All(r => r.Delivered), "비상정지는 운전자도 보낼 수 있다");
        Check.Sequence([(10, 3)], a.Writes);
        Check.Sequence([(10, 3)], b.Writes);
    }

    [Test]
    public async Task All_slots_follow_the_same_session()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        var session = NewSession();
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(), Fast, session),
            new EquipmentSlot("B", b.NewClient(), Fast, session)], session);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();

        session.TryLoginAdmin("1234");

        Check.True(fleet.Slots.All(s => s.ResetCommand.CanExecute(null)), "한 번 로그인하면 모든 설비에 적용된다");
    }

    [Test]
    public async Task Fleet_create_hands_the_shared_session_to_every_slot()
    {
        await using var fake = new FakeEquipment();
        var session = NewSession();                                   // 운전자
        await using var fleet = Fleet.Create("127.0.0.1", fake.Server.Port, 1, TimeSpan.FromMilliseconds(500), session, Fast);
        await fleet.Slots[0].RefreshOnceAsync();

        Check.True(fleet.Slots[0].StartCommand.CanExecute(null));
        Check.False(fleet.Slots[0].ResetCommand.CanExecute(null), "Create로 만든 설비도 운전자 권한을 따른다");

        session.TryLoginAdmin("1234");
        Check.True(fleet.Slots[0].ResetCommand.CanExecute(null), "로그인하면 같은 세션이므로 바로 반영된다");
    }

    // ---- 하트비트 -------------------------------------------------------------------------
    private static readonly SlotOptions WithHeartbeat = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(20),
        HeartbeatInterval = TimeSpan.FromMilliseconds(30),
    };

    private static int[] HeartbeatValues(FakeEquipment fake)
    {
        lock (fake.Writes) return fake.Writes.Where(w => w.Addr == 14).Select(w => w.Value).ToArray();
    }

    [Test]
    public void Heartbeat_value_always_changes_and_wraps()
    {
        Check.Equal((ushort)2, EquipmentSlot.NextHeartbeatValue(1));
        Check.Equal((ushort)0, EquipmentSlot.NextHeartbeatValue(65535), "65535 다음은 0");
        Check.Equal((ushort)1, EquipmentSlot.NextHeartbeatValue(0));
        for (ushort v = 0; v < 1000; v++)
            Check.True(EquipmentSlot.NextHeartbeatValue(v) != v, "같은 값이 이어지면 설비가 살아 있다고 보지 않는다");
    }

    [Test]
    public async Task Heartbeat_is_sent_with_increasing_values_to_register_14()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), WithHeartbeat, NewSession());
        slot.StartPolling();

        await Wait.UntilAsync(() => HeartbeatValues(fake).Length >= 4, "하트비트 4번 전송");
        await slot.DisposeAsync();

        var values = HeartbeatValues(fake);
        Check.Sequence(Enumerable.Range(1, values.Length), values, "1, 2, 3 ... 순서로 하나씩 늘어난다");
        Check.True(slot.HeartbeatOk == true);
        Check.Equal("하트비트 정상", slot.HeartbeatText);
    }

    [Test]
    public async Task Heartbeat_respects_the_configured_interval()
    {
        await using var fake = new FakeEquipment();
        var options = new SlotOptions { PollInterval = TimeSpan.FromMilliseconds(50), HeartbeatInterval = TimeSpan.FromMilliseconds(200) };
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), options, NewSession());

        slot.StartPolling();
        await Task.Delay(900);
        await slot.DisposeAsync();

        int count = HeartbeatValues(fake).Length;
        Check.True(count is >= 3 and <= 6, $"200ms 간격이면 0.9초에 3~6번이어야 한다 (쉬지 않고 보내면 설비를 몰아붙인다): {count}번");
    }

    [Test]
    public async Task Disposed_slot_no_longer_reacts_to_role_changes()
    {
        await using var fake = new FakeEquipment();
        var session = NewSession();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, session);
        await slot.RefreshOnceAsync();
        int raised = 0;
        slot.ResetCommand.CanExecuteChanged += (_, _) => raised++;

        await slot.DisposeAsync();
        session.TryLoginAdmin("1234");

        Check.Equal(0, raised, "닫힌 설비가 세션 변경을 계속 따라가면 안 된다 (화면이 오래 켜져 있을수록 쌓이는 누수)");
    }

    [Test]
    public async Task Heartbeat_is_not_sent_when_disabled_or_before_polling_starts()
    {
        await using var fake = new FakeEquipment();
        await using var disabled = new EquipmentSlot("ARM-01", fake.NewClient(), Fast, NewSession());   // HeartbeatInterval = 0
        disabled.StartPolling();
        await Wait.UntilAsync(() => disabled.Link == LinkState.Online, "온라인");
        await Task.Delay(150);

        Check.Equal(0, HeartbeatValues(fake).Length, "끄면 보내지 않는다");
        Check.True(disabled.HeartbeatOk is null);
        Check.Equal("", disabled.HeartbeatText);
    }

    [Test]
    public async Task Heartbeat_stops_when_the_slot_is_disposed()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), WithHeartbeat, NewSession());
        slot.StartPolling();
        await Wait.UntilAsync(() => HeartbeatValues(fake).Length >= 2, "하트비트 시작");

        await slot.DisposeAsync();
        int before = HeartbeatValues(fake).Length;
        await Task.Delay(200);

        Check.Equal(before, HeartbeatValues(fake).Length, "화면이 닫히면 더 보내지 않는다 (그래야 설비가 멈춘다)");
    }

    [Test]
    public async Task Heartbeat_failure_is_shown_and_recovers_by_itself()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(timeoutMs: 300), WithHeartbeat, NewSession());
        slot.StartPolling();
        await Wait.UntilAsync(() => slot.HeartbeatOk == true,
            () => $"하트비트 정상 (HeartbeatOk={slot.HeartbeatOk?.ToString() ?? "null"}, Link={slot.Link}, LastError={slot.LastError})");

        fake.Down = true;
        await Wait.UntilAsync(() => slot.HeartbeatOk == false, "하트비트 실패 표시");
        Check.True(slot.HeartbeatText.Contains("3초"), "얼마나 위험한지 알려 준다: " + slot.HeartbeatText);

        fake.Down = false;
        await Wait.UntilAsync(() => slot.HeartbeatOk == true, "스스로 복구", 6000);   // 재접속 대기(1초)가 지나면 다시 보낸다
        await slot.DisposeAsync();
    }

    [Test]
    public async Task Heartbeat_change_notifies_view()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), WithHeartbeat, NewSession());
        // 읽기 루프와 하트비트 루프가 서로 다른 스레드에서 알리므로, 스레드 안전한 컬렉션을 쓴다
        var changed = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        slot.PropertyChanged += (_, e) => changed[e.PropertyName ?? ""] = true;

        slot.StartPolling();
        await Wait.UntilAsync(() => changed.ContainsKey("HeartbeatOk") && changed.ContainsKey("HeartbeatText"),
            () => $"하트비트 변경 알림 (HeartbeatOk={slot.HeartbeatOk?.ToString() ?? "null"}, 받은 알림={string.Join(",", changed.Keys)})");
        await slot.DisposeAsync();
    }

    [Test]
    public async Task A_failing_view_handler_does_not_turn_a_delivered_heartbeat_into_a_failure()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), WithHeartbeat, NewSession());
        slot.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EquipmentSlot.HeartbeatText)) throw new InvalidOperationException("화면 쪽 오류");
        };

        slot.StartPolling();
        await Wait.UntilAsync(() => HeartbeatValues(fake).Length >= 4, "하트비트가 계속 나감");
        await slot.DisposeAsync();

        Check.True(slot.HeartbeatOk == true, "하트비트는 전달됐다. 화면 쪽 오류 때문에 '실패'로 표시되면 거짓 경고가 된다");
    }

    [Test]
    public async Task Heartbeat_loop_survives_unexpected_errors_in_the_view()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), WithHeartbeat, NewSession());
        int calls = 0;
        slot.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EquipmentSlot.HeartbeatOk) && Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("화면 쪽 오류");
        };

        slot.StartPolling();
        await Wait.UntilAsync(() => HeartbeatValues(fake).Length >= 5, "오류 뒤에도 하트비트가 계속 나간다");
        await slot.DisposeAsync();
    }
}
