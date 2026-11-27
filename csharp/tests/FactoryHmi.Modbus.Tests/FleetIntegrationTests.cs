using FactoryHmi.Modbus;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>
/// 운전 화면 뒤 로직을 실제 Python 시뮬레이터 여러 대에 붙여 본다.
/// 버튼에 연결되는 명령 객체(ICommand)를 그대로 실행하므로, 화면의 버튼을 누르는 것과 같은 경로다.
/// </summary>
public sealed class FleetIntegrationTests
{
    private static readonly SlotOptions Fast = new() { PollInterval = TimeSpan.FromMilliseconds(50) };

    private static async Task<(Fleet Fleet, SimProcess[] Sims)> StartAsync(int count, params string[] extraArgs)
    {
        var sims = new SimProcess[count];
        for (int i = 0; i < count; i++) sims[i] = await SimProcess.StartAsync(null, extraArgs);
        var slots = sims.Select((s, i) =>
            new EquipmentSlot($"ARM-0{i + 1}", new ModbusTcpClient("127.0.0.1", s.Port, TimeSpan.FromMilliseconds(500)), Fast));
        var fleet = new Fleet(slots);
        fleet.StartPolling();
        await Wait.UntilAsync(() => fleet.OnlineCount == count, "모든 설비 온라인", 8000);
        return (fleet, sims);
    }

    private static async Task StopAllAsync(Fleet fleet, SimProcess[] sims)
    {
        await fleet.DisposeAsync();
        foreach (var s in sims) await s.DisposeAsync();
    }

    [Test(Integration = true)]
    public async Task Buttons_control_only_their_own_equipment()
    {
        var (fleet, sims) = await StartAsync(3);
        try
        {
            var a = fleet.Slots[0];
            var b = fleet.Slots[1];
            Check.Equal("운전 중", a.StateText);

            await a.StopCommand.ExecuteAsync();
            Check.Equal("정지", a.StateText);
            Check.Equal(Tone.Stopped, a.Tone);
            Check.Equal("운전 중", b.StateText);                          // 다른 설비는 영향 없음

            await a.StartCommand.ExecuteAsync();
            Check.Equal("운전 중", a.StateText);
            Check.Equal("시작: 완료", a.Message!.Text);
        }
        finally { await StopAllAsync(fleet, sims); }
    }

    [Test(Integration = true)]
    public async Task Emergency_stop_all_then_interlock_message_then_reset_and_start()
    {
        var (fleet, sims) = await StartAsync(3);
        try
        {
            await fleet.EmergencyStopAllCommand.ExecuteAsync();

            Check.Equal("전체 비상정지: 3대 모두 전달됨", fleet.AllStopText);
            Check.True(fleet.Slots.All(s => s.Tone == Tone.EmergencyStop), "모두 비상정지로 보여야 한다");
            Check.Equal(3, fleet.ProblemCount);

            var slot = fleet.Slots[0];
            await slot.StartCommand.ExecuteAsync();                       // 설비가 거절해야 한다
            Check.Equal(MessageLevel.Warning, slot.Message!.Level);
            Check.True(slot.Message.Text.Contains("거절") && slot.Message.Text.Contains("비상정지"), slot.Message.Text);
            Check.True(slot.RejectText.Contains("리셋"), "카드에 거절 사유가 남는다: " + slot.RejectText);
            Check.Equal("비상정지", slot.StateText, "거절되었으니 여전히 비상정지");

            await slot.ResetCommand.ExecuteAsync();
            Check.Equal("정지", slot.StateText, "리셋만으로는 운전이 시작되지 않는다");
            await slot.StartCommand.ExecuteAsync();
            Check.Equal("운전 중", slot.StateText);
            Check.Equal("", slot.RejectText, "성공한 명령이 거절 사유를 지운다");
        }
        finally { await StopAllAsync(fleet, sims); }
    }

    [Test(Integration = true)]
    public async Task One_equipment_power_off_is_isolated_and_reported_in_emergency_stop_all()
    {
        var (fleet, sims) = await StartAsync(3);
        try
        {
            await sims[1].DisposeAsync();                                   // ARM-02 전원 꺼짐
            await Wait.UntilAsync(() => fleet.Slots[1].Link == LinkState.Offline, "ARM-02 끊김 표시", 8000);

            Check.Equal(LinkState.Online, fleet.Slots[0].Link);
            Check.Equal(LinkState.Online, fleet.Slots[2].Link);
            Check.True(fleet.Slots[1].StateText.Contains("오래됨"), fleet.Slots[1].StateText);

            await fleet.EmergencyStopAllCommand.ExecuteAsync();

            Check.True(fleet.AllStopText.Contains("ARM-02") && fleet.AllStopText.Contains("현장"), fleet.AllStopText);
            Check.Equal("비상정지", fleet.Slots[0].StateText, "살아 있는 설비는 정상적으로 멈춘다");
            Check.Equal("비상정지", fleet.Slots[2].StateText);
        }
        finally { await StopAllAsync(fleet, sims); }
    }

    [Test(Integration = true)]
    public async Task Overheat_is_shown_and_start_is_refused_with_reason()
    {
        // 시뮬레이터를 아주 빠르게 달구어 과열 이상(80도)이 되게 한다
        var (fleet, sims) = await StartAsync(1, "--heat-rate", "8");
        try
        {
            var slot = fleet.Slots[0];
            await Wait.UntilAsync(() => slot.Tone == Tone.Fault, "과열 이상 표시", 25000);
            Check.Equal("이상 (과열)", slot.StateText);

            await slot.StartCommand.ExecuteAsync();
            Check.True(slot.Message!.Text.Contains("과열"), slot.Message.Text);
            Check.Equal(MessageLevel.Warning, slot.Message.Level);
        }
        finally { await StopAllAsync(fleet, sims); }
    }

    [Test(Integration = true)]
    public async Task Closing_the_hmi_makes_equipment_stop_safely_and_it_needs_an_explicit_start_afterwards()
    {
        // 시연 시나리오 5: 운전 화면이 강제로 닫히면(하트비트 끊김) 설비가 스스로 안전 정지한다
        await using var sim = await SimProcess.StartAsync();
        var options = new SlotOptions { PollInterval = TimeSpan.FromMilliseconds(50), HeartbeatInterval = TimeSpan.FromMilliseconds(300) };
        ModbusTcpClient NewClient() => new("127.0.0.1", sim.Port, TimeSpan.FromMilliseconds(500));

        var slot = new EquipmentSlot("ARM-01", NewClient(), options);
        slot.StartPolling();
        await Wait.UntilAsync(() => slot.Link == LinkState.Online && slot.HeartbeatOk == true, "온라인과 하트비트", 8000);
        await Task.Delay(1000);                                          // 하트비트가 몇 번 나가는 동안
        Check.Equal("운전 중", slot.StateText);

        await slot.DisposeAsync();                                       // 운전 화면이 닫힘 (신호가 끊긴다)
        await Task.Delay(4000);

        await using var probe = new ModbusTcpClient("127.0.0.1", sim.Port, TimeSpan.FromMilliseconds(500));
        var stopped = await new EquipmentClient(probe).ReadStatusAsync();
        Check.Equal(MachineState.Stopped, stopped.MachineState, "설비가 스스로 정지했다");
        Check.Equal(RejectReason.HeartbeatLost, stopped.LastRejectReason, "이유가 설비에 남는다");

        // 운전 화면을 다시 켜면: 신호가 돌아와도 저절로 다시 돌지 않고, 이유가 화면에 보인다
        var slot2 = new EquipmentSlot("ARM-01", NewClient(), options);
        slot2.StartPolling();
        await Wait.UntilAsync(() => slot2.Link == LinkState.Online && slot2.HeartbeatOk == true, "다시 온라인", 8000);
        await Task.Delay(800);
        Check.Equal("정지", slot2.StateText, "하트비트가 돌아왔어도 운전자가 시작을 눌러야 한다");
        Check.True(slot2.RejectText.Contains("하트비트"), "정지 이유를 화면이 알려 준다: " + slot2.RejectText);

        await slot2.StartCommand.ExecuteAsync();
        Check.Equal("운전 중", slot2.StateText);
        await slot2.DisposeAsync();
    }

    [Test(Integration = true)]
    public async Task Operator_cannot_reset_until_admin_logs_in_with_pin()
    {
        await using var sim = await SimProcess.StartAsync();
        var session = new OperatorSession(OperatorSession.PinCheck("1234"));
        var slot = new EquipmentSlot("ARM-01", new ModbusTcpClient("127.0.0.1", sim.Port, TimeSpan.FromMilliseconds(500)), Fast, session);
        await using var fleet = new Fleet([slot], session);
        fleet.StartPolling();
        await Wait.UntilAsync(() => fleet.OnlineCount == 1, "온라인", 8000);

        await fleet.EmergencyStopAllCommand.ExecuteAsync();              // 운전자도 비상정지는 가능
        Check.Equal("비상정지", slot.StateText);

        Check.False(slot.ResetCommand.CanExecute(null), "운전자는 리셋을 못 한다");
        await slot.ResetCommand.ExecuteAsync();
        Check.Equal("비상정지", slot.StateText, "눌러도 아무 일도 일어나지 않는다");

        Check.Equal(LoginResult.WrongPin, session.TryLoginAdmin("0000"));
        Check.False(slot.ResetCommand.CanExecute(null), "틀린 PIN으로는 권한이 바뀌지 않는다");
        Check.Equal(LoginResult.Success, session.TryLoginAdmin("1234"));
        Check.True(slot.ResetCommand.CanExecute(null));

        await slot.ResetCommand.ExecuteAsync();
        await slot.StartCommand.ExecuteAsync();
        Check.Equal("운전 중", slot.StateText);

        session.Logout();
        Check.False(slot.ResetCommand.CanExecute(null), "로그아웃하면 다시 막힌다");
    }

    [Test(Integration = true)]
    public async Task Speed_slider_value_reaches_the_equipment()
    {
        var (fleet, sims) = await StartAsync(1);
        try
        {
            var slot = fleet.Slots[0];
            slot.SpeedInput = 700;
            await slot.ApplySpeedCommand.ExecuteAsync();

            Check.Equal("700 mm/s", slot.ConveyorText);
            Check.Equal(700, slot.Status!.SpeedSetpoint);
            Check.False(slot.SpeedDirty);

            slot.SpeedInput = 100;                                          // 한 번에 600을 내리려 함: 설비가 거절
            await slot.ApplySpeedCommand.ExecuteAsync();
            Check.True(slot.Message!.Text.Contains("300"), slot.Message.Text);
            Check.True(slot.SpeedDirty, "거절되면 운전자가 고칠 수 있게 입력값이 남는다");
            Check.Equal("700 mm/s", slot.ConveyorText, "설비 값은 그대로");
        }
        finally { await StopAllAsync(fleet, sims); }
    }
}
