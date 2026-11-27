using FactoryHmi.Modbus;

namespace FactoryHmi.Operations;

public enum LinkState { Connecting, Online, Offline }

/// <summary>화면에서 색으로 구분하는 상태 종류.</summary>
public enum Tone { Offline, Normal, Warning, Fault, Stopped, EmergencyStop }

public enum MessageLevel { Info, Warning, Error }

public sealed record OperatorMessage(DateTimeOffset At, MessageLevel Level, string Text);

/// <summary>설비 상태를 화면 표시(색·글자)로 바꾸는 순수 함수. 화면 로직을 시험할 수 있게 따로 뒀다.</summary>
public static class EquipmentDisplay
{
    /// <summary>
    /// 우선순위: 통신 끊김 > 비상정지 > 이상(과열) > 정지 > 주의 > 운전 중.
    /// 위험한 것이 항상 먼저 보이게 하고, 끊긴 설비의 마지막 값은 현재 값이 아니라고 알린다.
    /// </summary>
    public static (Tone Tone, string Text) Describe(LinkState link, EquipmentStatus? status)
    {
        if (status is null)
            return link == LinkState.Connecting ? (Tone.Offline, "연결 중") : (Tone.Offline, "연결 안 됨");
        if (link != LinkState.Online)
            return (Tone.Offline, "통신 끊김 (값은 오래됨)");
        if (status.MachineState == MachineState.EmergencyStop)
            return (Tone.EmergencyStop, "비상정지");
        if (status.Health == Health.Fault)
            return (Tone.Fault, "이상 (과열)");
        if (status.MachineState == MachineState.Stopped)
            return (Tone.Stopped, status.Mode == OperatingMode.Manual ? "정지 (수동 모드)" : "정지");
        if (status.Health == Health.Warning)
            return (Tone.Warning, "주의 (고온)");
        return (Tone.Normal, "운전 중");
    }

    public static string PhaseText(RobotPhase phase) => phase switch
    {
        RobotPhase.Idle => "대기",
        RobotPhase.Approach => "접근",
        RobotPhase.Grab => "집기",
        RobotPhase.Move => "이동",
        RobotPhase.Release => "놓기",
        RobotPhase.Return => "복귀",
        _ => "?",
    };

    public static string ModeText(OperatingMode mode) => mode == OperatingMode.Auto ? "자동" : "수동";
}
