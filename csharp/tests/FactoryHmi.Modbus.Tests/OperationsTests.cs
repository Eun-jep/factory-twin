using FactoryHmi.Modbus;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>레지스터 16개를 가진 가짜 설비. 값은 시험이 바꾸고, 쓰기는 기록만 한다.</summary>
public sealed class FakeEquipment : IAsyncDisposable
{
    public FakeEquipment()
    {
        Server = new FakeModbusServer();
        Server.Handler = HandleAsync;
    }

    public FakeModbusServer Server { get; }
    public ushort[] Regs { get; } = [900, 200, 0, 0, 0, 5, 395, 0, 66, 500, 0, 500, 0, 0, 0, 0];  // 운전 중(15=0)
    public List<(int Addr, int Value)> Writes { get; } = [];
    public bool Refuse { get; set; }                         // true면 쓰기를 인터록으로 거절(사유는 Regs[13])
    public bool Down { get; set; }                           // true면 요청마다 연결을 끊는다
    public int WriteDelayMs { get; set; }
    public Func<Task>? BeforeWrite { get; set; }

    public int WriteCount { get { lock (Writes) return Writes.Count; } }

    private async Task HandleAsync(FakeRequest r)
    {
        if (Down) { r.Drop(); return; }
        if (r.Function == 0x03)
        {
            await r.ReplyRegistersAsync(Regs.Skip(r.Address).Take(r.Word2));
            return;
        }
        if (r.Function == 0x06)
        {
            if (BeforeWrite is not null) await BeforeWrite();
            if (WriteDelayMs > 0) await Task.Delay(WriteDelayMs);
            if (Down) { r.Drop(); return; }
            lock (Writes) Writes.Add((r.Address, r.Word2));
            if (Refuse) await r.ReplyExceptionAsync(0x04);
            else await r.EchoAsync();
            return;
        }
        await r.ReplyExceptionAsync(0x01);
    }

    public ModbusTcpClient NewClient(int timeoutMs = 1000) =>
        new("127.0.0.1", Server.Port, TimeSpan.FromMilliseconds(timeoutMs));

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}

/// <summary>화면 뒤 로직(표시 상태, 설비별 읽기 루프, 명령, 전체 비상정지)을 가짜 설비로 시험한다.</summary>
public sealed class OperationsTests
{
    private static EquipmentStatus Status(Health health = Health.Normal, MachineState machine = MachineState.Running,
                                          OperatingMode mode = OperatingMode.Auto)
    {
        ushort[] regs = [900, 200, 0, 0, 0, 5, 395, (ushort)health, 66, 500, 0, 500, (ushort)mode, 0, 0, (ushort)machine];
        return EquipmentStatus.FromRegisters(regs);
    }

    // 하트비트는 끈다: 이 시험들은 설비에 간 쓰기 요청을 세므로, 주기적으로 나가는 하트비트가 섞이면 안 된다 (하트비트는 SessionTests에서 시험)
    private static readonly SlotOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(20), HeartbeatInterval = TimeSpan.Zero,
    };

    // ---- 표시 상태 (순수 함수) ------------------------------------------------------
    [Test]
    public void Display_for_each_state()
    {
        Check.Equal((Tone.Normal, "운전 중"), EquipmentDisplay.Describe(LinkState.Online, Status()));
        Check.Equal((Tone.Warning, "주의 (고온)"), EquipmentDisplay.Describe(LinkState.Online, Status(Health.Warning)));
        Check.Equal((Tone.Fault, "이상 (과열)"), EquipmentDisplay.Describe(LinkState.Online, Status(Health.Fault)));
        Check.Equal((Tone.Stopped, "정지"), EquipmentDisplay.Describe(LinkState.Online, Status(machine: MachineState.Stopped)));
        Check.Equal((Tone.Stopped, "정지 (수동 모드)"),
            EquipmentDisplay.Describe(LinkState.Online, Status(machine: MachineState.Stopped, mode: OperatingMode.Manual)));
        Check.Equal((Tone.EmergencyStop, "비상정지"),
            EquipmentDisplay.Describe(LinkState.Online, Status(machine: MachineState.EmergencyStop)));
    }

    [Test]
    public void Display_priority_puts_the_most_dangerous_state_first()
    {
        // 비상정지 > 이상 > 정지 > 주의 > 운전 중
        Check.Equal(Tone.EmergencyStop, EquipmentDisplay.Describe(LinkState.Online,
            Status(Health.Fault, MachineState.EmergencyStop)).Tone);
        Check.Equal(Tone.Fault, EquipmentDisplay.Describe(LinkState.Online,
            Status(Health.Fault, MachineState.Stopped)).Tone);
        Check.Equal(Tone.Stopped, EquipmentDisplay.Describe(LinkState.Online,
            Status(Health.Warning, MachineState.Stopped)).Tone);
    }

    [Test]
    public void Display_when_not_online_says_values_are_stale()
    {
        Check.Equal((Tone.Offline, "연결 중"), EquipmentDisplay.Describe(LinkState.Connecting, null));
        Check.Equal((Tone.Offline, "연결 안 됨"), EquipmentDisplay.Describe(LinkState.Offline, null));
        // 끊긴 설비는 마지막 값이 비상정지·정상이어도 "오래됨"으로 보여야 한다 (현재 값이라고 믿으면 위험)
        var (tone, text) = EquipmentDisplay.Describe(LinkState.Offline, Status(machine: MachineState.EmergencyStop));
        Check.Equal(Tone.Offline, tone);
        Check.True(text.Contains("오래됨"), text);
    }

    [Test]
    public void Phase_and_mode_texts()
    {
        Check.Sequence(["대기", "접근", "집기", "이동", "놓기", "복귀"],
            Enum.GetValues<RobotPhase>().Select(EquipmentDisplay.PhaseText));
        Check.Equal("자동", EquipmentDisplay.ModeText(OperatingMode.Auto));
        Check.Equal("수동", EquipmentDisplay.ModeText(OperatingMode.Manual));
    }

    // ---- 읽기 루프 -------------------------------------------------------------------
    [Test]
    public async Task Slot_shows_values_after_first_read()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        Check.Equal(LinkState.Connecting, slot.Link);
        Check.Equal("-", slot.TemperatureText);

        await slot.RefreshOnceAsync();

        Check.Equal(LinkState.Online, slot.Link);
        Check.Equal("39.5 ℃", slot.TemperatureText);
        Check.Equal("5", slot.ProductionText);
        Check.Equal("500 mm/s", slot.ConveyorText);
        Check.Equal("대기", slot.PhaseText);
        Check.Equal("자동", slot.ModeText);
        Check.Equal("운전 중", slot.StateText);
        Check.True(slot.IsRunning);
    }

    /// <summary>기본 설정(끊김 판정 3초)으로 만든 슬롯. 시계만 시험이 움직일 수 있게 바꿔 끼운다.</summary>
    private static (ModbusTcpClient Client, EquipmentSlot Slot, ManualTimeProvider Time) TimedSlot(FakeEquipment fake)
    {
        var time = new ManualTimeProvider();
        var client = new ModbusTcpClient("127.0.0.1", fake.Server.Port, TimeSpan.FromMilliseconds(300), 1, null, time);
        var slot = new EquipmentSlot("ARM-01", client, new SlotOptions { TimeProvider = time });
        return (client, slot, time);
    }

    [Test]
    public void Offline_threshold_defaults_to_three_seconds()
    {
        // 설비는 하트비트가 3초 끊기면 안전 정지한다. 화면이 "통신 끊김"을 알리는 시간도 같은 3초 안팎이어야 앞뒤가 맞는다
        Check.Equal(TimeSpan.FromSeconds(3), new SlotOptions().OfflineAfter);
    }

    [Test]
    public async Task Once_offline_further_failures_do_not_keep_notifying_the_view()
    {
        await using var fake = new FakeEquipment();
        var (client, slot, time) = TimedSlot(fake);
        await using var _c = client;
        await using var _s = slot;
        await slot.RefreshOnceAsync();
        fake.Down = true;
        await slot.RefreshOnceAsync();
        time.Advance(TimeSpan.FromSeconds(3));
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Offline, slot.Link);

        var raised = new List<string?>();
        slot.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        time.Advance(TimeSpan.FromSeconds(5));
        await slot.RefreshOnceAsync();                                // 여전히 실패

        Check.False(raised.Contains(nameof(EquipmentSlot.StateText)) || raised.Contains(nameof(EquipmentSlot.Tone)),
            "이미 끊김으로 표시된 설비가 실패할 때마다 화면 전체를 다시 그리게 하면 안 된다");
    }

    [Test]
    public async Task Slot_goes_offline_when_there_is_no_good_answer_for_three_seconds_and_recovers()
    {
        await using var fake = new FakeEquipment();
        var (client, slot, time) = TimedSlot(fake);
        await using var _c = client;
        await using var _s = slot;
        await slot.RefreshOnceAsync();                                // 마지막 정상 응답 (t=0)
        Check.Equal(LinkState.Online, slot.Link);

        fake.Down = true;
        await slot.RefreshOnceAsync();                                // 첫 실패
        time.Advance(TimeSpan.FromMilliseconds(2900));
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Online, slot.Link, "마지막 정상 응답으로부터 3초가 안 되었으면 온라인으로 둔다");
        Check.True(slot.LastError is not null);

        time.Advance(TimeSpan.FromMilliseconds(100));                 // 합계 정확히 3초
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Offline, slot.Link, "3초 동안 정상 응답이 없으면 통신 끊김");
        Check.Equal(Tone.Offline, slot.Tone);
        Check.True(slot.StateText.Contains("오래됨"));
        Check.Equal("39.5 ℃", slot.TemperatureText, "마지막 값은 남겨 둔다(오래됨 표시와 함께)");
    }

    [Test]
    public async Task A_brief_failure_followed_by_recovery_never_marks_the_equipment_offline()
    {
        // 연결이 한 번 끊기면 1초 동안 재접속을 기다린다. 읽기 주기가 짧아도(대기 중 시도가 여러 번 실패해도)
        // 정상 응답이 3초 안에 돌아오면 화면은 흔들리지 않아야 한다 (실패 "횟수"로 판단하면 여기서 끊김이 된다).
        await using var fake = new FakeEquipment();
        var (client, slot, time) = TimedSlot(fake);
        await using var _c = client;
        await using var _s = slot;
        await slot.RefreshOnceAsync();

        fake.Down = true;
        await slot.RefreshOnceAsync();                                // 실제 실패
        for (int i = 0; i < 9; i++)                                   // 읽기 주기 0.1초로 9번: 재접속 대기(1초) 중이라 모두 실패
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await slot.RefreshOnceAsync();
        }
        Check.Equal(LinkState.Online, slot.Link, "0.9초 동안 10번 실패해도 정상 응답이 없던 시간은 0.9초뿐이라 온라인");

        fake.Down = false;
        time.Advance(TimeSpan.FromMilliseconds(200));                 // t=1.1초: 재접속 대기가 끝난다
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Online, slot.Link);
        Check.True(slot.LastError is null);
    }

    [Test]
    public async Task One_successful_read_restarts_the_three_second_clock()
    {
        await using var fake = new FakeEquipment();
        var (client, slot, time) = TimedSlot(fake);
        await using var _c = client;
        await using var _s = slot;
        await slot.RefreshOnceAsync();                                // t=0 정상

        fake.Down = true;
        await slot.RefreshOnceAsync();
        time.Advance(TimeSpan.FromMilliseconds(2500));
        await slot.RefreshOnceAsync();                                // 2.5초째 아직 온라인
        fake.Down = false;
        time.Advance(TimeSpan.FromSeconds(2));                        // t=4.5초: 재접속 대기가 끝남
        await slot.RefreshOnceAsync();                                // 정상 응답 (시계가 여기서 다시 시작된다)
        Check.Equal(LinkState.Online, slot.Link);

        fake.Down = true;
        await slot.RefreshOnceAsync();
        time.Advance(TimeSpan.FromMilliseconds(2900));
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Online, slot.Link, "처음 끊겼던 때가 아니라 가장 최근 정상 응답부터 센다");
        time.Advance(TimeSpan.FromMilliseconds(200));
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Offline, slot.Link);
    }

    [Test]
    public async Task Equipment_that_never_answered_becomes_not_connected_after_the_same_time()
    {
        var time = new ManualTimeProvider();
        var client = new ModbusTcpClient("127.0.0.1", FakeModbusServer.UnusedPort(), TimeSpan.FromMilliseconds(300), 1, null, time);
        await using var slot = new EquipmentSlot("ARM-01", client, new SlotOptions { TimeProvider = time });

        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Connecting, slot.Link, "시작 직후에는 아직 연결 중");
        time.Advance(TimeSpan.FromMilliseconds(3000));
        await slot.RefreshOnceAsync();

        Check.Equal(LinkState.Offline, slot.Link);
        Check.Equal("연결 안 됨", slot.StateText, "한 번도 값을 받지 못했으니 오래된 값도 없다");
    }

    [Test]
    public async Task Command_result_is_visible_immediately_without_waiting_for_next_poll()
    {
        await using var fake = new FakeEquipment();
        fake.BeforeWrite = () => { fake.Regs[15] = 1; return Task.CompletedTask; };      // 정지 명령을 받으면 설비가 '정지'가 됨
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);       // 읽기 루프는 켜지 않았다
        await slot.RefreshOnceAsync();
        Check.Equal("운전 중", slot.StateText);

        await slot.StopCommand.ExecuteAsync();

        Check.Equal("정지", slot.StateText, "명령 직후 상태를 다시 읽어 화면에 보여 준다");
    }

    [Test]
    public async Task Slot_emergency_stop_can_be_pressed_again_while_the_first_is_still_pending()
    {
        await using var fake = new FakeEquipment();
        fake.WriteDelayMs = 250;
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();

        await Task.WhenAll(slot.EmergencyStopCommand.ExecuteAsync(), slot.EmergencyStopCommand.ExecuteAsync());

        Check.Sequence([(10, 3), (10, 3)], fake.Writes);              // 비상 상황의 연타는 막지 않는다
    }

    [Test]
    public async Task Slot_recovers_when_equipment_returns()
    {
        await using var fake = new FakeEquipment();
        var time = new ManualTimeProvider();
        await using var client = new ModbusTcpClient("127.0.0.1", fake.Server.Port, TimeSpan.FromMilliseconds(300), 1, null, time);
        await using var slot = new EquipmentSlot("ARM-01", client, new SlotOptions { OfflineAfter = TimeSpan.Zero });
        await slot.RefreshOnceAsync();
        fake.Down = true;
        await slot.RefreshOnceAsync();
        Check.Equal(LinkState.Offline, slot.Link);

        fake.Down = false;
        time.Advance(TimeSpan.FromSeconds(5));                    // 재접속 대기 시간이 지남
        await slot.RefreshOnceAsync();

        Check.Equal(LinkState.Online, slot.Link);
        Check.True(slot.LastError is null, "복구되면 오류 표시가 사라진다");
    }

    [Test]
    public async Task Polling_loop_keeps_values_fresh_and_stops_on_dispose()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        slot.StartPolling();
        await Wait.UntilAsync(() => slot.Link == LinkState.Online, "첫 읽기");

        fake.Regs[6] = 612;                                         // 온도 61.2
        await Wait.UntilAsync(() => slot.TemperatureText == "61.2 ℃", "바뀐 온도 반영");

        await slot.DisposeAsync();
        int before = fake.Server.RequestCount;
        await Task.Delay(150);
        Check.Equal(before, fake.Server.RequestCount, "종료 뒤에는 더 읽지 않는다");
    }

    [Test]
    public async Task Slot_notifies_view_when_state_changes()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        var changed = new HashSet<string?>();
        slot.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        int canExecuteChanged = 0;
        slot.StartCommand.CanExecuteChanged += (_, _) => canExecuteChanged++;

        await slot.RefreshOnceAsync();

        foreach (var name in new[] { "StateText", "Tone", "TemperatureText", "Link", "IsOnline" })
            Check.True(changed.Contains(name), $"{name} 변경 알림이 없습니다");
        Check.True(canExecuteChanged > 0, "버튼 활성 상태 변경 알림이 없습니다");
    }

    // ---- 명령 -------------------------------------------------------------------------
    [Test]
    public async Task Commands_are_disabled_until_online()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        Check.False(slot.StartCommand.CanExecute(null));
        Check.False(slot.EmergencyStopCommand.CanExecute(null));

        await slot.RefreshOnceAsync();

        Check.True(slot.StartCommand.CanExecute(null));
        Check.True(slot.EmergencyStopCommand.CanExecute(null));
    }

    [Test]
    public async Task Command_success_writes_and_reports()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();

        await slot.StopCommand.ExecuteAsync();

        Check.Sequence([(10, 2)], fake.Writes);
        Check.Equal(MessageLevel.Info, slot.Message!.Level);
        Check.Equal("정지: 완료", slot.Message.Text);
    }

    [Test]
    public async Task Rejected_command_shows_reason_to_operator()
    {
        await using var fake = new FakeEquipment();
        fake.Refuse = true;
        fake.Regs[13] = 1;                                         // 사유: 비상정지 중
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();

        await slot.StartCommand.ExecuteAsync();

        Check.Equal(MessageLevel.Warning, slot.Message!.Level);
        Check.True(slot.Message.Text.Contains("시작 거절") && slot.Message.Text.Contains("비상정지"), slot.Message.Text);
        Check.Equal("비상정지 중입니다. 리셋한 뒤 시작하세요.", slot.RejectText, "설비의 마지막 거절 사유도 카드에 보인다");
    }

    [Test]
    public async Task Communication_failure_on_write_is_reported_as_unknown_delivery_and_not_retried()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(timeoutMs: 300), Fast);
        await slot.RefreshOnceAsync();
        fake.BeforeWrite = () => { fake.Down = true; return Task.CompletedTask; };      // 쓰기를 받자마자 끊김

        await slot.StartCommand.ExecuteAsync();
        await Task.Delay(300);

        Check.Equal(MessageLevel.Error, slot.Message!.Level);
        Check.True(slot.Message.Text.Contains("전달됐는지 알 수 없습니다"), slot.Message.Text);
        Check.Equal(0, fake.WriteCount, "끊긴 쓰기는 기록되지 않고");
        Check.Equal(1, fake.Server.Requests.Count(f => f[7] == 0x06), "같은 쓰기 요청이 다시 나가지 않았다");
    }

    [Test]
    public async Task Double_click_sends_the_command_once()
    {
        await using var fake = new FakeEquipment();
        fake.WriteDelayMs = 200;
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();

        await Task.WhenAll(slot.StartCommand.ExecuteAsync(), slot.StartCommand.ExecuteAsync(), slot.StartCommand.ExecuteAsync());

        Check.Equal(1, fake.WriteCount, "처리 중인 명령은 다시 실행되지 않는다");
    }

    [Test]
    public async Task Emergency_stop_stays_available_while_another_command_is_running()
    {
        await using var fake = new FakeEquipment();
        fake.WriteDelayMs = 250;
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();

        var start = slot.StartCommand.ExecuteAsync();
        await Wait.UntilAsync(() => slot.StartCommand.IsRunning, "시작 명령 처리 시작");
        Check.False(slot.StartCommand.CanExecute(null), "시작 버튼은 처리 중 잠긴다");
        Check.True(slot.EmergencyStopCommand.CanExecute(null), "비상정지 버튼은 계속 눌릴 수 있다");
        var estop = slot.EmergencyStopCommand.ExecuteAsync();
        await Task.WhenAll(start, estop);

        Check.Sequence([(10, 1), (10, 3)], fake.Writes);
    }

    [Test]
    public async Task Speed_input_is_not_overwritten_while_operator_is_editing()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();
        Check.Equal(500, slot.SpeedInput, "처음에는 설비의 설정값을 보여 준다");

        slot.SpeedInput = 700;
        fake.Regs[11] = 500;
        await slot.RefreshOnceAsync();
        Check.Equal(700, slot.SpeedInput, "운전자가 고치는 중에는 읽기 결과가 덮어쓰지 않는다");
        Check.True(slot.SpeedDirty);

        await slot.ApplySpeedCommand.ExecuteAsync();
        Check.Sequence([(11, 700)], fake.Writes);
        Check.False(slot.SpeedDirty);

        fake.Regs[11] = 650;                                         // 다른 곳에서 바꾼 값이 다시 반영된다
        await slot.RefreshOnceAsync();
        Check.Equal(650, slot.SpeedInput);
    }

    [Test]
    public async Task Rejected_speed_stays_dirty_so_operator_can_fix_it()
    {
        await using var fake = new FakeEquipment();
        fake.Refuse = true;
        fake.Regs[13] = 4;                                           // 속도 변화 과다
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();
        slot.SpeedInput = 800;

        await slot.ApplySpeedCommand.ExecuteAsync();

        Check.True(slot.SpeedDirty, "거절되면 입력값을 유지해 운전자가 고칠 수 있게 한다");
        Check.Equal(MessageLevel.Warning, slot.Message!.Level);
    }

    [Test]
    public async Task Speed_input_is_clamped_to_valid_range()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        slot.SpeedInput = 900;
        Check.Equal(800, slot.SpeedInput);
        slot.SpeedInput = -5;
        Check.Equal(0, slot.SpeedInput);
    }

    [Test]
    public async Task Toggle_mode_switches_between_auto_and_manual()
    {
        await using var fake = new FakeEquipment();
        await using var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        await slot.RefreshOnceAsync();                               // 자동 모드

        await slot.ToggleModeCommand.ExecuteAsync();
        fake.Regs[12] = 1;                                           // 설비가 수동으로 바뀜
        await slot.RefreshOnceAsync();
        await slot.ToggleModeCommand.ExecuteAsync();

        Check.Sequence([(12, 1), (12, 0)], fake.Writes);
    }

    private sealed class QueueContext : SynchronizationContext
    {
        public readonly Queue<(SendOrPostCallback Callback, object? State)> Posted = new();
        public override void Post(SendOrPostCallback d, object? state) => Posted.Enqueue((d, state));
    }

    private static AsyncCommand CreateOn(SynchronizationContext ctx)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ctx);
        try { return new AsyncCommand(() => Task.CompletedTask); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Test]
    public async Task Button_state_change_from_background_thread_is_posted_to_the_ui_thread()
    {
        // WPF 버튼은 화면 스레드에서만 고칠 수 있다. 읽기 루프(다른 스레드)가 알릴 때 화면 스레드로 옮겨지지 않으면 버튼이 갱신되지 않는다.
        var ui = new QueueContext();
        var cmd = CreateOn(ui);
        int raised = 0;
        cmd.CanExecuteChanged += (_, _) => raised++;

        await Task.Run(() => cmd.RaiseCanExecuteChanged());           // 다른 스레드에서 호출

        Check.Equal(0, raised, "다른 스레드에서 바로 알리면 안 된다");
        Check.Equal(1, ui.Posted.Count, "화면 스레드에 맡겨야 한다");
        var (callback, state) = ui.Posted.Dequeue();
        callback(state);
        Check.Equal(1, raised);
    }

    [Test]
    public void Button_state_change_on_the_ui_thread_is_raised_immediately()
    {
        var ui = new QueueContext();
        var cmd = CreateOn(ui);
        int raised = 0;
        cmd.CanExecuteChanged += (_, _) => raised++;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try { cmd.RaiseCanExecuteChanged(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        Check.Equal(1, raised);
        Check.Equal(0, ui.Posted.Count);
    }

    [Test]
    public async Task Polling_loop_survives_an_unexpected_error_in_a_view_handler()
    {
        await using var fake = new FakeEquipment();
        var slot = new EquipmentSlot("ARM-01", fake.NewClient(), Fast);
        int calls = 0;
        slot.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EquipmentSlot.StateText) && Interlocked.Increment(ref calls) <= 2)
                throw new InvalidOperationException("화면 쪽 오류");
        };

        slot.StartPolling();
        await Wait.UntilAsync(() => calls > 2, "오류 뒤에도 읽기가 계속됨");
        fake.Regs[6] = 655;
        await Wait.UntilAsync(() => slot.TemperatureText == "65.5 ℃", "그 뒤 값도 계속 갱신");

        await slot.DisposeAsync();
    }

    [Test]
    public async Task Command_exceptions_never_escape_to_the_button()
    {
        Exception? reported = null;
        var cmd = new AsyncCommand(() => throw new InvalidOperationException("예상 밖"), onError: e => reported = e);

        await cmd.ExecuteAsync();                                    // 던지지 않아야 한다

        Check.True(reported is InvalidOperationException);
        Check.True(cmd.CanExecute(null), "오류 뒤에도 버튼은 다시 쓸 수 있다");
    }

    // ---- 여러 대 -----------------------------------------------------------------------
    [Test]
    public async Task Fleet_summary_counts()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        await using var c = new FakeEquipment();
        b.Regs[15] = 2;                                              // 비상정지
        c.Regs[5] = 7;
        c.Regs[15] = 1;                                              // 정지
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(), Fast),
            new EquipmentSlot("B", b.NewClient(), Fast),
            new EquipmentSlot("C", c.NewClient(), Fast)]);

        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();

        Check.Equal(3, fleet.OnlineCount);
        Check.Equal(1, fleet.RunningCount);
        Check.Equal(1, fleet.ProblemCount, "비상정지 1대");
        Check.Equal(17, fleet.TotalProduction);
        Check.Equal("온라인 3/3 · 운전 중 1 · 문제 1", fleet.SummaryText);
    }

    [Test]
    public async Task Fleet_summary_keeps_offline_equipment_visible_as_a_problem()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        b.Regs[5] = 7;
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(timeoutMs: 300), Fast),
            new EquipmentSlot("B", b.NewClient(timeoutMs: 300), new SlotOptions { OfflineAfter = TimeSpan.Zero })]);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();
        b.Down = true;
        await fleet.Slots[1].RefreshOnceAsync();                          // B 끊김

        Check.Equal(LinkState.Offline, fleet.Slots[1].Link);
        Check.Equal(1, fleet.OnlineCount);
        Check.Equal(1, fleet.ProblemCount, "끊긴 설비는 문제로 센다");
        Check.Equal(12, fleet.TotalProduction, "끊긴 설비의 마지막 생산 카운트도 누적 합계에 남는다 (5 + 7)");
        Check.Equal("온라인 1/2 · 운전 중 1 · 문제 1", fleet.SummaryText);
    }

    [Test]
    public void Emergency_stop_all_summary_text()
    {
        Check.Equal("전체 비상정지: 3대 모두 전달됨",
            Fleet.DescribeAllStop([new("A", true), new("B", true), new("C", true)]));

        var text = Fleet.DescribeAllStop([new("ARM-01", true), new("ARM-02", false), new("ARM-03", false)]);
        Check.True(text.StartsWith("전체 비상정지: 1대 전달"), text);
        Check.True(text.Contains("ARM-02, ARM-03"), "전달 못 한 설비 이름을 모두 알려야 한다: " + text);
        Check.True(text.Contains("현장에서 직접 정지"), "운전자가 해야 할 일을 알려야 한다: " + text);
    }

    [Test]
    public async Task Emergency_stop_all_button_stays_pressable_while_previous_press_is_pending()
    {
        await using var a = new FakeEquipment();
        a.WriteDelayMs = 250;
        await using var fleet = new Fleet([new EquipmentSlot("A", a.NewClient(), Fast)]);
        await fleet.Slots[0].RefreshOnceAsync();

        await Task.WhenAll(fleet.EmergencyStopAllCommand.ExecuteAsync(), fleet.EmergencyStopAllCommand.ExecuteAsync());

        Check.Equal(2, a.WriteCount, "연타해도 두 번 다 설비에 전달된다 (비상 상황에서 버튼이 잠기면 안 된다)");
    }

    [Test]
    public async Task One_dead_equipment_does_not_disturb_the_others()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        var quickOffline = Fast with { OfflineAfter = TimeSpan.Zero };      // 이 시험의 관심은 "격리"라서 끊김 판정을 빠르게 한다
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(timeoutMs: 200), quickOffline),
            new EquipmentSlot("B", b.NewClient(timeoutMs: 200), Fast)]);
        fleet.StartPolling();
        await Wait.UntilAsync(() => fleet.OnlineCount == 2, "둘 다 온라인");

        a.Down = true;
        await Wait.UntilAsync(() => fleet.Slots[0].Link == LinkState.Offline, "A 끊김 표시");
        b.Regs[6] = 700;
        await Wait.UntilAsync(() => fleet.Slots[1].TemperatureText == "70.0 ℃", "B는 계속 갱신");

        Check.Equal(LinkState.Online, fleet.Slots[1].Link);
        Check.Equal(1, fleet.OnlineCount);
    }

    [Test]
    public async Task Emergency_stop_all_is_sent_to_every_equipment_in_parallel()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        await using var c = new FakeEquipment();
        var release = new TaskCompletionSource();
        a.BeforeWrite = () => release.Task;                          // A는 응답이 한참 늦다
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(timeoutMs: 5000), Fast),
            new EquipmentSlot("B", b.NewClient(), Fast),
            new EquipmentSlot("C", c.NewClient(), Fast)]);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();

        var all = fleet.EmergencyStopAllAsync();

        // A가 막혀 있어도 B, C는 바로 비상정지 명령을 받아야 한다 (순서대로 보내면 여기서 시간 초과로 실패한다)
        await Wait.UntilAsync(() => b.WriteCount == 1 && c.WriteCount == 1, "B, C가 A를 기다리지 않고 비상정지를 받음");
        release.SetResult();
        var results = await all;

        Check.True(results.All(r => r.Delivered), "모두 전달됨");
        Check.Sequence([(10, 3)], a.Writes);
        Check.Sequence([(10, 3)], b.Writes);
        Check.Sequence([(10, 3)], c.Writes);
    }

    [Test]
    public async Task Emergency_stop_all_reports_which_equipment_could_not_be_reached()
    {
        await using var a = new FakeEquipment();
        await using var b = new FakeEquipment();
        await using var fleet = new Fleet([
            new EquipmentSlot("A", a.NewClient(timeoutMs: 300), Fast),
            new EquipmentSlot("B", b.NewClient(timeoutMs: 300), Fast)]);
        foreach (var s in fleet.Slots) await s.RefreshOnceAsync();
        a.Down = true;

        var results = await fleet.EmergencyStopAllAsync();

        Check.False(results.Single(r => r.Name == "A").Delivered, "A는 전달하지 못했다고 알려야 한다");
        Check.True(results.Single(r => r.Name == "B").Delivered);
        Check.Sequence([(10, 3)], b.Writes);
        Check.True(fleet.Slots[0].Message!.Text.Contains("전달됐는지 알 수 없습니다"));
    }

    // ---- 실행 옵션 ----------------------------------------------------------------------
    [Test]
    public void LaunchOptions_defaults_and_full_parse()
    {
        var d = LaunchOptions.Parse([]);
        Check.Equal("127.0.0.1", d.Host);
        Check.Equal(5021, d.BasePort);
        Check.Equal(6, d.Count);
        Check.True(d.ScreenshotPath is null);

        var o = LaunchOptions.Parse(["--host", "10.0.0.5", "--base-port", "7211", "--count", "3",
                                     "--screenshot", "a.png", "--screenshot-after", "7"]);
        Check.Equal("10.0.0.5", o.Host);
        Check.Equal(7211, o.BasePort);
        Check.Equal(3, o.Count);
        Check.Equal("a.png", o.ScreenshotPath);
        Check.Equal(7.0, o.ScreenshotAfterSeconds);
    }

    [Test]
    public void LaunchOptions_rejects_bad_input()
    {
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--nope"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--count"]));                    // 값 없음
        foreach (var bad in new[] { "abc", "-1", "+5", "٣", "", "1.5", "0", "33" })                 // 33은 --count 상한 초과
            Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--count", bad]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--base-port", "0"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--base-port", "65536"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--screenshot-after", "601"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--width", "599"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--width", "7681"]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--width", "wide"]));
    }

    [Test]
    public void LaunchOptions_width_option()
    {
        Check.True(LaunchOptions.Parse([]).WindowWidth is null, "기본은 지정 없음");
        Check.Equal(960, LaunchOptions.Parse(["--width", "960"]).WindowWidth);
        Check.Equal(600, LaunchOptions.Parse(["--width", "600"]).WindowWidth);
        Check.Equal(7680, LaunchOptions.Parse(["--width", "7680"]).WindowWidth);
    }

    [Test]
    public void LaunchOptions_admin_pin_login_and_background_options()
    {
        var d = LaunchOptions.Parse([]);
        Check.Equal("1234", d.AdminPin);
        Check.True(d.LoginAdminPin is null, "기본은 자동 로그인 없음");
        Check.False(d.Background);

        var o = LaunchOptions.Parse(["--admin-pin", "9876", "--login-admin", "9876", "--background"]);
        Check.Equal("9876", o.AdminPin);
        Check.Equal("9876", o.LoginAdminPin);
        Check.True(o.Background);
    }

    [Test]
    public void LaunchOptions_collector_and_audit_log_options()
    {
        var d = LaunchOptions.Parse([]);
        Check.Equal("http://127.0.0.1:8000/", d.CollectorUri.ToString());
        Check.True(d.AuditLogPath is null);

        var o = LaunchOptions.Parse(["--collector", "http://127.0.0.1:8111", "--audit-log", "C:\\x\\audit.jsonl"]);
        Check.Equal(8111, o.CollectorUri.Port);
        Check.Equal("C:\\x\\audit.jsonl", o.AuditLogPath);
        Check.Equal("https", LaunchOptions.Parse(["--collector", "https://plant.example:9000/"]).CollectorUri.Scheme);

        foreach (var bad in new[] { "ftp://127.0.0.1", "127.0.0.1:8000", "ws://127.0.0.1/", "not a url", "http://", "" })
            Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--collector", bad]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--audit-log", "  "]));
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--collector"]));
    }

    [Test]
    public void LaunchOptions_rejects_bad_admin_pin()
    {
        foreach (var bad in new[] { "123", "12 34", "12\t34", "12\u000734", new string('9', 33), "" })   // \u0007 = 공백이 아닌 제어 문자(벨)
            Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--admin-pin", bad]));
        Check.Equal("1234", LaunchOptions.Parse(["--admin-pin", "1234"]).AdminPin);                       // 4자 경계
        Check.Equal(new string('9', 32), LaunchOptions.Parse(["--admin-pin", new string('9', 32)]).AdminPin);   // 32자 경계
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--admin-pin"]));
    }

    [Test]
    public void LaunchOptions_checks_port_range_boundaries()
    {
        Check.Equal(65535, LaunchOptions.Parse(["--base-port", "65535", "--count", "1"]).BasePort);   // 마지막 포트 1대는 허용
        Check.Throws<ArgumentException>(() => LaunchOptions.Parse(["--base-port", "65535", "--count", "2"]));
        Check.Equal(32, LaunchOptions.Parse(["--count", "32"]).Count);                                // 상한 경계
        Check.Equal(1, LaunchOptions.Parse(["--count", "1"]).Count);
    }

    [Test]
    public async Task Fleet_create_names_and_ports()
    {
        var session = new OperatorSession(OperatorSession.PinCheck("1234"));
        await using var fleet = Fleet.Create("127.0.0.1", 5021, 6, TimeSpan.FromSeconds(1), session);
        Check.True(ReferenceEquals(session, fleet.Session), "모든 설비가 같은 세션을 본다");
        Check.Sequence(["ARM-01", "ARM-02", "ARM-03", "ARM-04", "ARM-05", "ARM-06"], fleet.Slots.Select(s => s.Name));
        Check.Equal("ARM-10", Fleet.SlotName(9));                    // 두 자리 순번
        Check.Equal(5021, Fleet.SlotPort(5021, 0));
        Check.Equal(5026, Fleet.SlotPort(5021, 5));
    }
}
