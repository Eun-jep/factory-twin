namespace FactoryHmi.Modbus;

/// <summary>
/// 통신 중 생기는 모든 오류의 부모. 아래 네 종류로 나누는 이유는 대응이 다르기 때문이다.
/// <list type="bullet">
/// <item>시간 초과 · 연결 오류 · 규격 위반: 연결 상태를 믿을 수 없으므로 연결을 닫는다(다음 호출 때 재접속).</item>
/// <item>설비 예외 응답: 설비가 "안 된다"고 대답한 것이므로 연결은 정상이다.</item>
/// </list>
/// </summary>
public class ModbusException : Exception
{
    public ModbusException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>
    /// 참이면 요청이 설비로 한 바이트도 나가지 않았다는 뜻이다 (연결 전에 실패했거나 재접속 대기 중이었다).
    /// 이 경우 명령은 확실히 전달되지 않았다. 거짓이면 보내던 중에 문제가 생겨 전달됐는지 알 수 없다.
    /// 감사 기록과 운전자 안내에서 이 둘은 의미가 다르다.
    /// </summary>
    public bool CommandNotSent { get; init; }
}

/// <summary>응답이 제한 시간 안에 오지 않았다.</summary>
public sealed class ModbusTimeoutException : ModbusException
{
    public ModbusTimeoutException(string message) : base(message) { }
}

/// <summary>접속이 거부되었거나 연결이 끊겼다(재접속 대기 중인 경우 포함).</summary>
public sealed class ModbusConnectionException : ModbusException
{
    public ModbusConnectionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>응답이 Modbus 규격에 맞지 않는다(깨진 헤더, 길이·번호 불일치 등).</summary>
public sealed class ModbusProtocolException : ModbusException
{
    public ModbusProtocolException(string message) : base(message) { }
}

/// <summary>설비가 예외 코드로 응답했다(없는 주소, 범위 밖 값, 인터록 거절 등). 연결은 정상이다.</summary>
public sealed class ModbusExceptionResponse : ModbusException
{
    public byte Function { get; }
    public byte Code { get; }

    public ModbusExceptionResponse(byte function, byte code)
        : base($"설비 예외 응답: 기능 0x{function:X2}, 코드 0x{code:X2} ({Describe(code)})")
    {
        Function = function;
        Code = code;
    }

    public static string Describe(byte code) => code switch
    {
        0x01 => "지원하지 않는 기능",
        0x02 => "없거나 쓸 수 없는 주소",
        0x03 => "값이 범위 밖",
        0x04 => "지금 상태에서는 거절(인터록)",
        _ => "알 수 없는 코드",
    };
}
