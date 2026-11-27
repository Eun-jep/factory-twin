using System.Buffers.Binary;

namespace FactoryHmi.Modbus;

/// <summary>
/// Modbus TCP 프레임(MBAP 헤더 7바이트 + PDU)을 만들고 검사하는 순수 함수 모음.
/// 소켓과 무관해서 바이트 단위로 시험할 수 있다. 숫자는 모두 빅엔디언.
/// </summary>
public static class ModbusFrame
{
    public const int MbapLength = 7;
    public const byte ReadHoldingRegisters = 0x03;
    public const byte WriteSingleRegister = 0x06;
    public const byte WriteMultipleRegisters = 0x10;
    public const int MaxReadQuantity = 125;
    public const int MaxWriteQuantity = 123;

    // ---- 요청 만들기 ----------------------------------------------------------
    public static byte[] BuildReadRequest(ushort tid, byte unit, ushort address, int quantity)
    {
        if (quantity < 1 || quantity > MaxReadQuantity)
            throw new ArgumentOutOfRangeException(nameof(quantity), $"읽기 개수는 1~{MaxReadQuantity}여야 합니다.");
        var pdu = new byte[5];
        pdu[0] = ReadHoldingRegisters;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)quantity);
        return Wrap(tid, unit, pdu);
    }

    public static byte[] BuildWriteSingleRequest(ushort tid, byte unit, ushort address, ushort value)
    {
        var pdu = new byte[5];
        pdu[0] = WriteSingleRegister;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), value);
        return Wrap(tid, unit, pdu);
    }

    public static byte[] BuildWriteMultipleRequest(ushort tid, byte unit, ushort address, ReadOnlySpan<ushort> values)
    {
        if (values.Length < 1 || values.Length > MaxWriteQuantity)
            throw new ArgumentOutOfRangeException(nameof(values), $"쓰기 개수는 1~{MaxWriteQuantity}여야 합니다.");
        var pdu = new byte[6 + values.Length * 2];
        pdu[0] = WriteMultipleRegisters;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)values.Length);
        pdu[5] = (byte)(values.Length * 2);
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + i * 2), values[i]);
        return Wrap(tid, unit, pdu);
    }

    /// <summary>MBAP 헤더 = 트랜잭션 번호(2) + 프로토콜 ID(2, 항상 0) + 길이(2, 유닛 ID부터 센다) + 유닛 ID(1).</summary>
    public static byte[] Wrap(ushort tid, byte unit, ReadOnlySpan<byte> pdu)
    {
        var frame = new byte[MbapLength + pdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0), tid);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
        frame[6] = unit;
        pdu.CopyTo(frame.AsSpan(MbapLength));
        return frame;
    }

    // ---- 응답 검사 ------------------------------------------------------------
    /// <summary>헤더를 검사하고, 뒤따라올 PDU의 바이트 수를 돌려준다.</summary>
    public static int ParseHeader(ReadOnlySpan<byte> header, ushort expectedTid, byte expectedUnit)
    {
        if (header.Length != MbapLength)
            throw new ModbusProtocolException($"헤더는 {MbapLength}바이트여야 합니다. 받은 길이: {header.Length}");
        ushort tid = BinaryPrimitives.ReadUInt16BigEndian(header);
        ushort protocol = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
        ushort length = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
        byte unit = header[6];
        if (protocol != 0)
            throw new ModbusProtocolException($"프로토콜 ID가 0이 아닙니다: 0x{protocol:X4}");
        if (length < 2 || length > 253)
            throw new ModbusProtocolException($"길이 필드가 비정상입니다: {length}");
        if (tid != expectedTid)
            throw new ModbusProtocolException($"트랜잭션 번호 불일치: 요청 {expectedTid}, 응답 {tid}");
        if (unit != expectedUnit)
            throw new ModbusProtocolException($"유닛 ID 불일치: 요청 {expectedUnit}, 응답 {unit}");
        return length - 1;      // 길이 필드는 유닛 ID 1바이트를 포함한다
    }

    public static ushort[] ParseReadResponse(ReadOnlySpan<byte> pdu, int quantity)
    {
        ThrowIfExceptionResponse(pdu, ReadHoldingRegisters);
        if (pdu[0] != ReadHoldingRegisters)
            throw new ModbusProtocolException($"예상하지 못한 기능 코드: 0x{pdu[0]:X2}");
        int byteCount = pdu[1];
        if (byteCount != quantity * 2 || pdu.Length != 2 + byteCount)
            throw new ModbusProtocolException(
                $"바이트 수 불일치: 필드 {byteCount}, 기대 {quantity * 2}, 실제 PDU {pdu.Length}");
        var values = new ushort[quantity];
        for (int i = 0; i < quantity; i++)
            values[i] = BinaryPrimitives.ReadUInt16BigEndian(pdu[(2 + i * 2)..]);
        return values;
    }

    /// <summary>기능 0x06의 정상 응답은 요청을 그대로 돌려주는 것이다.</summary>
    public static void ParseWriteSingleResponse(ReadOnlySpan<byte> pdu, ushort address, ushort value)
    {
        ThrowIfExceptionResponse(pdu, WriteSingleRegister);
        if (pdu.Length != 5 || pdu[0] != WriteSingleRegister
            || BinaryPrimitives.ReadUInt16BigEndian(pdu[1..]) != address
            || BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]) != value)
            throw new ModbusProtocolException("쓰기 응답이 요청과 다릅니다(주소 또는 값 불일치).");
    }

    /// <summary>기능 0x10의 정상 응답은 시작 주소와 개수다.</summary>
    public static void ParseWriteMultipleResponse(ReadOnlySpan<byte> pdu, ushort address, int quantity)
    {
        ThrowIfExceptionResponse(pdu, WriteMultipleRegisters);
        if (pdu.Length != 5 || pdu[0] != WriteMultipleRegisters
            || BinaryPrimitives.ReadUInt16BigEndian(pdu[1..]) != address
            || BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]) != quantity)
            throw new ModbusProtocolException("다중 쓰기 응답이 요청과 다릅니다(주소 또는 개수 불일치).");
    }

    private static void ThrowIfExceptionResponse(ReadOnlySpan<byte> pdu, byte function)
    {
        if (pdu.Length < 2)
            throw new ModbusProtocolException("PDU가 너무 짧습니다.");
        if (pdu[0] == (function | 0x80))
        {
            if (pdu.Length != 2)
                throw new ModbusProtocolException($"예외 응답의 길이가 2바이트가 아닙니다: {pdu.Length}");
            throw new ModbusExceptionResponse(function, pdu[1]);
        }
    }
}
