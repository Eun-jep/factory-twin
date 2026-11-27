namespace FactoryHmi.Modbus.Tests;

/// <summary>설비 제어 계층(EquipmentClient)을 가짜 설비로 시험한다. 실제 시뮬레이터와의 시험은 IntegrationTests.</summary>
public sealed class EquipmentTests
{
    private static ModbusTcpClient NewClient(FakeModbusServer server) =>
        new("127.0.0.1", server.Port, TimeSpan.FromMilliseconds(1000));

    private static readonly ushort[] SampleRegisters = [900, 200, 0, 0, 0, 7, 395, 0, 66, 500, 0, 500, 0, 0, 9, 1];

    [Test]
    public async Task ReadStatus_reads_16_registers_from_address_zero()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyRegistersAsync(SampleRegisters);
        await using var modbus = NewClient(server);

        var status = await new EquipmentClient(modbus).ReadStatusAsync();

        Check.Bytes(Convert.FromHexString("0001 0000 0006 01 03 0000 0010".Replace(" ", "")), server.Requests[0]);
        Check.Equal(MachineState.Stopped, status.MachineState);
        Check.Equal(39.5, status.TemperatureCelsius);
        Check.Equal(7, status.ProductionCount);
        Check.Equal((ushort)9, status.Heartbeat);
    }

    [Test]
    public async Task Commands_write_the_right_register_and_value()
    {
        await using var server = new FakeModbusServer();
        await using var modbus = NewClient(server);
        var eq = new EquipmentClient(modbus);

        await eq.StartAsync();
        await eq.StopAsync();
        await eq.EmergencyStopAsync();
        await eq.ResetAsync();
        await eq.SetSpeedAsync(650);
        await eq.SetModeAsync(OperatingMode.Manual);
        await eq.SendHeartbeatAsync(4321);

        // (주소, 값) 쌍을 요청 바이트에서 읽어 확인한다
        var writes = server.Requests.Select(f => (Addr: f[8] << 8 | f[9], Value: f[10] << 8 | f[11])).ToArray();
        Check.Sequence([(10, 1), (10, 2), (10, 3), (10, 4), (11, 650), (12, 1), (14, 4321)], writes);
        Check.True(server.Requests.All(f => f[7] == 0x06), "모두 기능 0x06");
    }

    [Test]
    public async Task SetSpeed_validates_range_before_sending()
    {
        await using var server = new FakeModbusServer();
        await using var modbus = NewClient(server);
        var eq = new EquipmentClient(modbus);

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => eq.SetSpeedAsync(-1));
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => eq.SetSpeedAsync(801));
        Check.Equal(0, server.RequestCount, "범위 밖 값은 설비에 보내지 않는다");
        await eq.SetSpeedAsync(0);
        await eq.SetSpeedAsync(800);
        Check.Equal(2, server.RequestCount);
    }

    [Test]
    public async Task Interlock_refusal_becomes_CommandRejectedException_with_reason()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.Function == 0x06
            ? r.ReplyExceptionAsync(0x04)                                  // 인터록 거절
            : r.ReplyRegistersAsync([(ushort)RejectReason.EmergencyStopActive]);   // 거절 사유 레지스터(13) 읽기
        await using var modbus = NewClient(server);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => new EquipmentClient(modbus).StartAsync());

        Check.Equal(RejectReason.EmergencyStopActive, e.Reason);
        Check.True(e.Message.Contains("비상정지"), e.Message);
        Check.Bytes(Convert.FromHexString("0002 0000 0006 01 03 000D 0001".Replace(" ", "")), server.Requests[1], "사유는 레지스터 13을 한 개 읽는다");
        Check.True(modbus.Connected, "거절은 통신 오류가 아니므로 연결 유지");
    }

    [Test]
    public async Task Rejection_with_unreadable_reason_is_reported_as_unknown()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.Function == 0x06 ? r.ReplyExceptionAsync(0x04) : Task.Run(r.Drop);   // 사유를 읽다가 끊김
        await using var modbus = NewClient(server);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => new EquipmentClient(modbus).StartAsync());

        Check.Equal(RejectReason.Unknown, e.Reason);
    }

    [Test]
    public async Task Rejection_with_undefined_reason_code_is_reported_as_unknown()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.Function == 0x06 ? r.ReplyExceptionAsync(0x04) : r.ReplyRegistersAsync([99]);
        await using var modbus = NewClient(server);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => new EquipmentClient(modbus).StartAsync());

        Check.Equal(RejectReason.Unknown, e.Reason);
    }

    [Test]
    public async Task Other_exception_codes_are_not_treated_as_interlock()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyExceptionAsync(0x03);                // 값이 범위 밖
        await using var modbus = NewClient(server);

        var e = await Check.ThrowsAsync<ModbusExceptionResponse>(() => new EquipmentClient(modbus).StartAsync());

        Check.Equal((byte)0x03, e.Code);
        Check.Equal(1, server.RequestCount, "사유 읽기를 시도하지 않는다");
    }

    [Test]
    public async Task Heartbeat_does_not_translate_interlock_errors_into_rejections()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyExceptionAsync(0x02);                // 쓰기 불가 주소
        await using var modbus = NewClient(server);

        await Check.ThrowsAsync<ModbusExceptionResponse>(() => new EquipmentClient(modbus).SendHeartbeatAsync(1));
    }

    [Test]
    public void RejectReason_has_a_message_for_every_defined_value()
    {
        foreach (var reason in Enum.GetValues<RejectReason>())
            Check.True(!RejectReasons.Describe(reason).StartsWith("알 수 없는"), $"{reason}의 설명이 없습니다");
        Check.True(RejectReasons.Describe((RejectReason)123).StartsWith("알 수 없는"));
    }
}
