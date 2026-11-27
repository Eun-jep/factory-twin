using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace FactoryHmi.Modbus.Tests;

/// <summary>가짜 설비가 요청 하나를 받았을 때 쓰는 도구. 정상 응답, 깨진 응답, 지연, 끊기를 마음대로 연출한다.</summary>
public sealed class FakeRequest
{
    private readonly NetworkStream _stream;
    private readonly TcpClient _client;

    public FakeRequest(TcpClient client, byte[] frame, int requestNumber, int connectionNumber)
    {
        _client = client;
        _stream = client.GetStream();
        Frame = frame;
        RequestNumber = requestNumber;
        ConnectionNumber = connectionNumber;
    }

    public byte[] Frame { get; }
    public int RequestNumber { get; }           // 서버 전체에서 몇 번째 요청인가 (1부터)
    public int ConnectionNumber { get; }        // 몇 번째 접속인가 (1부터)
    public bool Dropped { get; private set; }

    public ushort Tid => BinaryPrimitives.ReadUInt16BigEndian(Frame);
    public byte Unit => Frame[6];
    public byte Function => Frame[7];
    public ushort Address => BinaryPrimitives.ReadUInt16BigEndian(Frame.AsSpan(8));
    public ushort Word2 => BinaryPrimitives.ReadUInt16BigEndian(Frame.AsSpan(10));   // 읽기·다중 쓰기는 개수, 단일 쓰기는 값

    /// <summary>올바른 헤더를 붙여 PDU를 보낸다.</summary>
    public Task ReplyAsync(params byte[] pdu) => SendRawAsync(ModbusFrame.Wrap(Tid, Unit, pdu));

    public Task ReplyHeaderAsync(ushort tid, ushort protocol, ushort length, byte unit, params byte[] pdu)
    {
        var frame = new byte[7 + pdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, tid);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), protocol);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), length);
        frame[6] = unit;
        pdu.CopyTo(frame, 7);
        return SendRawAsync(frame);
    }

    public Task ReplyRegistersAsync(IEnumerable<ushort> values)
    {
        var list = values.ToArray();
        var pdu = new byte[2 + list.Length * 2];
        pdu[0] = 0x03;
        pdu[1] = (byte)(list.Length * 2);
        for (int i = 0; i < list.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(2 + i * 2), list[i]);
        return ReplyAsync(pdu);
    }

    public Task ReplyExceptionAsync(byte code) => ReplyAsync((byte)(Function | 0x80), code);

    /// <summary>요청을 그대로 돌려준다(기능 0x06의 정상 응답).</summary>
    public Task EchoAsync() => ReplyAsync(Frame[7..]);

    public async Task SendRawAsync(byte[] bytes)
    {
        await _stream.WriteAsync(bytes);
        await _stream.FlushAsync();
    }

    /// <summary>응답 없이 연결을 끊는다 (설비 전원이 꺼진 것처럼).</summary>
    public void Drop()
    {
        Dropped = true;
        _client.Dispose();
    }
}

/// <summary>
/// 시험용 가짜 Modbus 서버. 기본 동작은 정상 설비이고(읽기는 값=주소+순번, 쓰기는 정상 응답),
/// 시험이 Handler를 바꿔 장애를 연출한다.
/// </summary>
public sealed class FakeModbusServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly object _lock = new();
    private readonly List<TcpClient> _clients = [];
    private readonly List<byte[]> _requests = [];
    private int _connections;
    private int _requestCount;

    public FakeModbusServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Handler = DefaultHandlerAsync;
        _ = AcceptLoopAsync();
    }

    public int Port { get; }
    public Func<FakeRequest, Task> Handler { get; set; }
    public int ConnectionCount => Volatile.Read(ref _connections);
    public int RequestCount => Volatile.Read(ref _requestCount);
    public IReadOnlyList<byte[]> Requests { get { lock (_lock) return [.. _requests]; } }

    public static Task DefaultHandlerAsync(FakeRequest r)
    {
        switch (r.Function)
        {
            case 0x03:
                return r.ReplyRegistersAsync(Enumerable.Range(0, r.Word2).Select(i => (ushort)(r.Address + i)));
            case 0x06:
                return r.EchoAsync();
            case 0x10:
                return r.ReplyAsync(0x10, (byte)(r.Address >> 8), (byte)r.Address, (byte)(r.Word2 >> 8), (byte)r.Word2);
            default:
                return r.ReplyExceptionAsync(0x01);
        }
    }

    /// <summary>아무도 쓰지 않는 포트 번호를 하나 얻는다 (접속하면 거부되어야 하는 시험용).</summary>
    public static int UnusedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                int number = Interlocked.Increment(ref _connections);
                lock (_lock) _clients.Add(client);
                _ = ServeAsync(client, number);
            }
        }
        catch (Exception)
        {
            // 서버를 닫으면 여기로 온다
        }
    }

    private async Task ServeAsync(TcpClient client, int connectionNumber)
    {
        try
        {
            var stream = client.GetStream();
            var header = new byte[7];
            while (true)
            {
                await stream.ReadExactlyAsync(header);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                var pdu = new byte[length - 1];
                await stream.ReadExactlyAsync(pdu);
                byte[] frame = [.. header, .. pdu];
                int n = Interlocked.Increment(ref _requestCount);
                lock (_lock) _requests.Add(frame);

                var request = new FakeRequest(client, frame, n, connectionNumber);
                await Handler(request);
                if (request.Dropped) return;
            }
        }
        catch (Exception)
        {
            // 클라이언트가 끊거나 서버를 닫으면 여기로 온다
        }
        finally
        {
            client.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        lock (_lock)
        {
            foreach (var c in _clients) c.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
