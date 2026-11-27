namespace FactoryHmi.Modbus.Tests;

/// <summary>프레임을 바이트 단위로 만들고 검사하는 순수 함수 시험. 기대 바이트는 손으로 적어 둔다(공백은 읽기 편하게 넣은 것).</summary>
public sealed class FrameTests
{
    private static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // ---- 요청 만들기 -----------------------------------------------------------
    [Test]
    public void ReadRequest_has_exact_bytes()
    {
        //                         tid  proto len  unit fn  addr quantity
        Check.Bytes(H("0102 0000 0006 01 03 0010 0005"), ModbusFrame.BuildReadRequest(0x0102, 1, 0x0010, 5));
    }

    [Test]
    public void WriteSingleRequest_has_exact_bytes()
    {
        //                         tid  proto len  unit fn  addr value(700)
        Check.Bytes(H("0007 0000 0006 01 06 000A 02BC"), ModbusFrame.BuildWriteSingleRequest(7, 1, 10, 700));
    }

    [Test]
    public void WriteMultipleRequest_has_exact_bytes()
    {
        // 길이 = 유닛1 + 기능1 + 주소2 + 개수2 + 바이트수1 + 데이터4 = 11
        Check.Bytes(H("0009 0000 000B 01 10 000B 0002 04 02BC 0000"),
            ModbusFrame.BuildWriteMultipleRequest(9, 1, 11, [700, 0]));
    }

    [Test]
    public void Request_uses_given_unit_and_full_tid_range()
    {
        var frame = ModbusFrame.BuildReadRequest(0xFFFF, 7, 0, 1);
        Check.Bytes(H("FFFF 0000 0006 07 03 0000 0001"), frame);
    }

    [Test]
    public void Quantity_limits_are_enforced_on_requests()
    {
        Check.Throws<ArgumentOutOfRangeException>(() => ModbusFrame.BuildReadRequest(1, 1, 0, 0));
        Check.Throws<ArgumentOutOfRangeException>(() => ModbusFrame.BuildReadRequest(1, 1, 0, 126));
        ModbusFrame.BuildReadRequest(1, 1, 0, 125);                       // 125는 허용
        Check.Throws<ArgumentOutOfRangeException>(() => ModbusFrame.BuildWriteMultipleRequest(1, 1, 0, []));
        Check.Throws<ArgumentOutOfRangeException>(() => ModbusFrame.BuildWriteMultipleRequest(1, 1, 0, new ushort[124]));
        ModbusFrame.BuildWriteMultipleRequest(1, 1, 0, new ushort[123]);  // 123은 허용
    }

    // ---- 헤더 검사 -------------------------------------------------------------
    [Test]
    public void ParseHeader_returns_pdu_length()
    {
        Check.Equal(5, ModbusFrame.ParseHeader(H("0001 0000 0006 01"), 1, 1));
        Check.Equal(1, ModbusFrame.ParseHeader(H("0001 0000 0002 01"), 1, 1));       // 길이 최소 2
        Check.Equal(252, ModbusFrame.ParseHeader(H("0001 0000 00FD 01"), 1, 1));     // 길이 최대 253
    }

    [Test]
    public void ParseHeader_rejects_bad_headers()
    {
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 1234 0006 01"), 1, 1));  // 프로토콜 ID
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 0000 0001 01"), 1, 1));  // 길이 1
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 0000 0000 01"), 1, 1));  // 길이 0
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 0000 00FE 01"), 1, 1));  // 길이 254
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0002 0000 0006 01"), 1, 1));  // 번호 불일치
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 0000 0006 02"), 1, 1));  // 유닛 불일치
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseHeader(H("0001 0000 0006"), 1, 1));     // 길이 부족
    }

    // ---- 읽기 응답 -------------------------------------------------------------
    [Test]
    public void ParseReadResponse_decodes_values_big_endian()
    {
        Check.Sequence<ushort>([0x0102, 0xFFFF, 0], ModbusFrame.ParseReadResponse(H("03 06 0102 FFFF 0000"), 3));
    }

    [Test]
    public void ParseReadResponse_exception_response()
    {
        var e = Check.Throws<ModbusExceptionResponse>(() => ModbusFrame.ParseReadResponse(H("83 02"), 1));
        Check.Equal((byte)0x03, e.Function);
        Check.Equal((byte)0x02, e.Code);
    }

    [Test]
    public void ParseReadResponse_rejects_malformed_pdus()
    {
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("03"), 1));               // 너무 짧음
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("04 02 0001"), 1));       // 다른 기능
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("03 02 0001"), 2));       // 개수 불일치
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("03 04 0001"), 2));       // 데이터 모자람
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("03 02 0001 00"), 1));    // 데이터 남음
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseReadResponse(H("83 02 00"), 1));         // 예외 응답이 너무 김
    }

    // ---- 쓰기 응답 -------------------------------------------------------------
    [Test]
    public void ParseWriteSingleResponse_accepts_only_exact_echo()
    {
        ModbusFrame.ParseWriteSingleResponse(H("06 000B 02BC"), 11, 700);
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteSingleResponse(H("06 000B 02BD"), 11, 700));  // 값
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteSingleResponse(H("06 000C 02BC"), 11, 700));  // 주소
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteSingleResponse(H("03 000B 02BC"), 11, 700));  // 기능
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteSingleResponse(H("06 000B 02"), 11, 700));    // 짧음
        var e = Check.Throws<ModbusExceptionResponse>(() => ModbusFrame.ParseWriteSingleResponse(H("86 04"), 11, 700));
        Check.Equal((byte)0x06, e.Function);
        Check.Equal((byte)0x04, e.Code);
    }

    [Test]
    public void ParseWriteMultipleResponse_accepts_only_matching_address_and_count()
    {
        ModbusFrame.ParseWriteMultipleResponse(H("10 000B 0002"), 11, 2);
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteMultipleResponse(H("10 000B 0003"), 11, 2));  // 개수
        Check.Throws<ModbusProtocolException>(() => ModbusFrame.ParseWriteMultipleResponse(H("10 000C 0002"), 11, 2));  // 주소
        var e = Check.Throws<ModbusExceptionResponse>(() => ModbusFrame.ParseWriteMultipleResponse(H("90 03"), 11, 2));
        Check.Equal((byte)0x03, e.Code);
    }

    [Test]
    public void ExceptionResponse_message_names_the_code()
    {
        Check.True(new ModbusExceptionResponse(0x06, 0x04).Message.Contains("인터록"), "코드 4 설명에 인터록이 있어야 합니다");
        Check.True(new ModbusExceptionResponse(0x06, 0x7F).Message.Contains("알 수 없는"), "모르는 코드는 그렇게 표시");
    }

    // ---- 설비 상태 해석 ---------------------------------------------------------
    [Test]
    public void EquipmentStatus_decodes_all_fields()
    {
        // 주소 0~14: 관절1 90.0°, 관절2 20.0°, 집게 닫힘, 단계 이동, 상자 있음, 카운트 12, 39.5℃, 주의, 사이클 6.6초,
        //           컨베이어 500, (명령 0), 속도설정 700, 수동, 거절 사유 3, 하트비트 4321
        ushort[] regs = [900, 200, 1, 3, 1, 12, 395, 1, 66, 500, 0, 700, 1, 3, 4321, 2];
        var s = EquipmentStatus.FromRegisters(regs);
        Check.Equal(90.0, s.Joint1Degrees);
        Check.Equal(20.0, s.Joint2Degrees);
        Check.True(s.GripperClosed);
        Check.Equal(RobotPhase.Move, s.Phase);
        Check.True(s.BoxDetected);
        Check.Equal(12, s.ProductionCount);
        Check.Equal(39.5, s.TemperatureCelsius);
        Check.Equal(Health.Warning, s.Health);
        Check.Equal(6.6, s.LastCycleSeconds);
        Check.Equal(500, s.ConveyorSpeed);
        Check.Equal(700, s.SpeedSetpoint);
        Check.Equal(OperatingMode.Manual, s.Mode);
        Check.Equal(RejectReason.ManualMode, s.LastRejectReason);
        Check.Equal((ushort)4321, s.Heartbeat);
        Check.Equal(MachineState.EmergencyStop, s.MachineState);
    }

    [Test]
    public void EquipmentStatus_rejects_out_of_range_values_and_wrong_length()
    {
        static ushort[] Good() => [900, 200, 0, 0, 0, 0, 400, 0, 0, 500, 0, 500, 0, 0, 0, 0];
        EquipmentStatus.FromRegisters(Good());
        foreach (var (index, bad) in new (int, ushort)[] { (2, 2), (3, 6), (4, 2), (7, 3), (12, 2), (13, 8), (15, 3) })
        {
            var regs = Good();
            regs[index] = bad;
            Check.Throws<ModbusProtocolException>(() => EquipmentStatus.FromRegisters(regs));
        }
        Check.Throws<ModbusProtocolException>(() => EquipmentStatus.FromRegisters(new ushort[10]));
        Check.Throws<ModbusProtocolException>(() => EquipmentStatus.FromRegisters(new ushort[15]));
        Check.Throws<ModbusProtocolException>(() => EquipmentStatus.FromRegisters(new ushort[17]));
    }

    [Test]
    public void EquipmentStatus_accepts_boundary_values()
    {
        // 허용되는 최댓값들: 단계 5, 상태 2, 모드 1, 거절 사유 7
        ushort[] regs = [0, 0, 1, 5, 1, 65535, 0, 2, 0, 0, 0, 800, 1, 7, 65535, 2];
        var s = EquipmentStatus.FromRegisters(regs);
        Check.Equal(RobotPhase.Return, s.Phase);
        Check.Equal(Health.Fault, s.Health);
        Check.Equal(RejectReason.ValueOutOfRange, s.LastRejectReason);
        Check.Equal(65535, s.ProductionCount);
    }
}
