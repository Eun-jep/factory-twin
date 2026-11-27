namespace FactoryHmi.Modbus;

/// <summary>레지스터 주소와 값의 의미. 시뮬레이터(simulator/robot_sim.py)·docs/CSHARP_PLAN.md와 같아야 한다.</summary>
public static class Registers
{
    // 감시용 0~9 (읽기 전용)
    public const ushort Joint1 = 0, Joint2 = 1, Gripper = 2, Phase = 3, BoxSensor = 4,
                        Count = 5, Temperature = 6, Status = 7, CycleTime = 8, Conveyor = 9;
    // 제어용 10~14
    public const ushort Command = 10, SpeedSetpoint = 11, Mode = 12, RejectReason = 13, Heartbeat = 14, MachineState = 15;
    public const int Total = 16;

    public const int MaxSpeed = 800;
}

public enum Command : ushort { Start = 1, Stop = 2, EmergencyStop = 3, Reset = 4 }

public enum OperatingMode : ushort { Auto = 0, Manual = 1 }

public enum Health { Normal = 0, Warning = 1, Fault = 2 }

/// <summary>운전 상태(레지스터 15). 설비가 직접 알려 주므로 화면이 속도 등으로 추측하지 않는다.</summary>
public enum MachineState { Running = 0, Stopped = 1, EmergencyStop = 2 }

public enum RobotPhase { Idle = 0, Approach = 1, Grab = 2, Move = 3, Release = 4, Return = 5 }

/// <summary>설비가 명령을 거절한 이유 (레지스터 13).</summary>
public enum RejectReason
{
    Unknown = -1,        // 거절은 됐는데 이유를 읽지 못했다 (설비 쪽 값이 아니라 이 프로그램이 붙인 값)
    None = 0,
    EmergencyStopActive = 1,
    Overheated = 2,
    ManualMode = 3,
    SpeedStepTooLarge = 4,
    HeartbeatLost = 5,
    NotInEmergencyStop = 6,
    ValueOutOfRange = 7,
}

public static class RejectReasons
{
    public static string Describe(RejectReason reason) => reason switch
    {
        RejectReason.Unknown => "설비가 명령을 거절했지만 이유를 읽지 못했습니다.",
        RejectReason.None => "거절 이유 없음",
        RejectReason.EmergencyStopActive => "비상정지 중입니다. 리셋한 뒤 시작하세요.",
        RejectReason.Overheated => "과열 상태입니다. 식을 때까지 시작할 수 없습니다.",
        RejectReason.ManualMode => "수동 모드입니다. 자동 모드로 바꾼 뒤 시작하세요.",
        RejectReason.SpeedStepTooLarge => "속도를 한 번에 300 넘게 바꿀 수 없습니다. 단계적으로 바꾸세요.",
        RejectReason.HeartbeatLost => "운전 화면과의 연결 확인(하트비트)이 끊겨 안전 정지되었습니다.",
        RejectReason.NotInEmergencyStop => "비상정지 상태가 아니라서 리셋할 수 없습니다.",
        RejectReason.ValueOutOfRange => "값이 허용 범위를 벗어났습니다.",
        _ => $"알 수 없는 거절 이유({(int)reason})",
    };
}

/// <summary>설비가 인터록으로 명령을 거절했다. 이유는 설비가 알려 준 코드다.</summary>
public sealed class CommandRejectedException : Exception
{
    public RejectReason Reason { get; }
    public CommandRejectedException(RejectReason reason)
        : base(RejectReasons.Describe(reason)) => Reason = reason;
}

/// <summary>레지스터 0~14를 사람이 읽는 값으로 바꾼 설비 상태 한 장면.</summary>
public sealed record EquipmentStatus(
    double Joint1Degrees,
    double Joint2Degrees,
    bool GripperClosed,
    RobotPhase Phase,
    bool BoxDetected,
    int ProductionCount,
    double TemperatureCelsius,
    Health Health,
    double LastCycleSeconds,
    int ConveyorSpeed,
    int SpeedSetpoint,
    OperatingMode Mode,
    RejectReason LastRejectReason,
    ushort Heartbeat,
    MachineState MachineState)
{
    public static EquipmentStatus FromRegisters(ReadOnlySpan<ushort> r)
    {
        if (r.Length != Registers.Total)
            throw new ModbusProtocolException($"레지스터 {Registers.Total}개가 필요합니다. 받은 개수: {r.Length}");
        // 값이 약속한 범위 밖이면 조용히 넘기지 않고 오류로 알린다 (엉뚱한 설비나 깨진 데이터 방어)
        return new EquipmentStatus(
            r[Registers.Joint1] / 10.0,
            r[Registers.Joint2] / 10.0,
            Flag(r[Registers.Gripper], "집게"),
            (RobotPhase)Choice(r[Registers.Phase], 5, "로봇 단계"),
            Flag(r[Registers.BoxSensor], "상자 감지"),
            r[Registers.Count],
            r[Registers.Temperature] / 10.0,
            (Health)Choice(r[Registers.Status], 2, "상태"),
            r[Registers.CycleTime] / 10.0,
            r[Registers.Conveyor],
            r[Registers.SpeedSetpoint],
            (OperatingMode)Choice(r[Registers.Mode], 1, "모드"),
            (RejectReason)Choice(r[Registers.RejectReason], 7, "거절 이유"),
            r[Registers.Heartbeat],
            (MachineState)Choice(r[Registers.MachineState], 2, "운전 상태"));
    }

    private static bool Flag(ushort v, string name) =>
        v <= 1 ? v == 1 : throw new ModbusProtocolException($"{name} 값이 0/1이 아닙니다: {v}");

    private static ushort Choice(ushort v, int max, string name) =>
        v <= max ? v : throw new ModbusProtocolException($"{name} 값이 범위(0~{max}) 밖입니다: {v}");
}

/// <summary>
/// 설비 1대를 다루는 상위 계층: 상태 읽기와 운전 명령.
/// 명령은 설비가 최종으로 검증한다. 이 클래스는 설비가 인터록으로 거절하면
/// 거절 이유를 읽어 <see cref="CommandRejectedException"/>으로 알려 줄 뿐, 화면에서 미리 막지 않는다.
/// </summary>
public sealed class EquipmentClient
{
    private readonly ModbusTcpClient _modbus;

    public EquipmentClient(ModbusTcpClient modbus) => _modbus = modbus;

    public async Task<EquipmentStatus> ReadStatusAsync(CancellationToken ct = default) =>
        EquipmentStatus.FromRegisters(await _modbus.ReadHoldingRegistersAsync(0, Registers.Total, ct));

    public Task StartAsync(CancellationToken ct = default) => SendAsync(Registers.Command, (ushort)Command.Start, ct);
    public Task StopAsync(CancellationToken ct = default) => SendAsync(Registers.Command, (ushort)Command.Stop, ct);
    public Task EmergencyStopAsync(CancellationToken ct = default) => SendAsync(Registers.Command, (ushort)Command.EmergencyStop, ct);
    public Task ResetAsync(CancellationToken ct = default) => SendAsync(Registers.Command, (ushort)Command.Reset, ct);

    public Task SetSpeedAsync(int speed, CancellationToken ct = default)
    {
        if (speed < 0 || speed > Registers.MaxSpeed)
            throw new ArgumentOutOfRangeException(nameof(speed), $"속도는 0~{Registers.MaxSpeed}이어야 합니다.");
        return SendAsync(Registers.SpeedSetpoint, (ushort)speed, ct);
    }

    public Task SetModeAsync(OperatingMode mode, CancellationToken ct = default) =>
        SendAsync(Registers.Mode, (ushort)mode, ct);

    /// <summary>하트비트 값을 쓴다. 설비는 값이 바뀌는 것으로 "운전 화면이 살아 있다"고 판단한다.</summary>
    public Task SendHeartbeatAsync(ushort value, CancellationToken ct = default) =>
        _modbus.WriteSingleRegisterAsync(Registers.Heartbeat, value, ct);

    private async Task SendAsync(ushort address, ushort value, CancellationToken ct)
    {
        try
        {
            await _modbus.WriteSingleRegisterAsync(address, value, ct);
        }
        catch (ModbusExceptionResponse e) when (e.Code == 0x04)
        {
            // 인터록 거절: 이유는 설비가 레지스터 13에 남겨 두었다. 읽기에 실패하면 이유를 모르는 채로 알린다.
            RejectReason reason;
            try
            {
                var regs = await _modbus.ReadHoldingRegistersAsync(Registers.RejectReason, 1, ct);
                reason = Enum.IsDefined((RejectReason)regs[0]) ? (RejectReason)regs[0] : RejectReason.Unknown;
            }
            catch (ModbusException)
            {
                reason = RejectReason.Unknown;
            }
            throw new CommandRejectedException(reason);
        }
    }
}
