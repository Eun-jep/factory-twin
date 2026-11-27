using System.Net.Sockets;

namespace FactoryHmi.Modbus;

/// <summary>한 번의 요청·응답 기록. 화면의 패킷 보기나 문제 분석에 쓴다.</summary>
public sealed record ModbusExchange(DateTimeOffset At, ushort TransactionId, byte[] Request, byte[]? Response, string? Error);

/// <summary>재접속 대기 시간: 1초에서 시작해 2배씩 늘어 최대값까지. 성공하면 처음으로 돌아간다.</summary>
public sealed class ReconnectBackoff
{
    private readonly TimeSpan _initial;
    private readonly TimeSpan _max;
    private TimeSpan _current;

    public ReconnectBackoff(TimeSpan? initial = null, TimeSpan? max = null)
    {
        _initial = initial ?? TimeSpan.FromSeconds(1);
        _max = max ?? TimeSpan.FromSeconds(4);
        if (_initial <= TimeSpan.Zero || _max < _initial)
            throw new ArgumentException("대기 시간 설정이 올바르지 않습니다.");
        _current = _initial;
    }

    /// <summary>실패했을 때 다음 시도까지 기다릴 시간. 부를 때마다 다음 값은 2배(최대값까지)가 된다.</summary>
    public TimeSpan NextDelay()
    {
        var delay = _current;
        _current = TimeSpan.FromTicks(Math.Min(_current.Ticks * 2, _max.Ticks));
        return delay;
    }

    public void Reset() => _current = _initial;
}

/// <summary>
/// Modbus TCP 마스터. 연결 1개를 쓰고, 요청 하나가 끝나야 다음 요청을 보낸다(트랜잭션 직렬화).
///
/// 이 직렬화가 필요한 이유: 운전 화면은 하트비트 타이머, 상태 읽기, 사용자 버튼이 동시에 같은 연결을 쓴다.
/// 응답이 서로 섞이면 다른 요청의 값을 읽게 되므로, 한 번에 하나씩만 보낸다.
///
/// 오류 처리 (ModbusExceptions.cs 참고)
/// - 시간 초과 · 연결 오류 · 규격 위반이면 연결을 스스로 닫는다. 늦게 도착한 응답이 다음 요청과 섞이는 것을 막기 위해서다.
/// - 연결이 닫힌 뒤 다음 호출은 자동으로 재접속을 시도한다. 단 실패가 이어지면 1,2,4초(최대)씩 기다린 뒤에야 다시 시도한다.
/// - **쓰기는 자동으로 재시도하지 않는다.** 응답을 못 받았다고 해서 설비가 명령을 못 받았다는 뜻은 아니기 때문에,
///   같은 명령을 다시 보내면 두 번 실행될 수 있다. 어떻게 할지는 호출한 쪽이 상태를 읽어 보고 정한다.
/// </summary>
public sealed class ModbusTcpClient : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly byte _unit;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private readonly ReconnectBackoff _backoff;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private ushort _tid;
    private DateTimeOffset _nextAttemptAt = DateTimeOffset.MinValue;
    private bool _firstSuccessPending;
    private int _disposed;

    public ModbusTcpClient(string host, int port, TimeSpan? timeout = null, byte unitId = 1,
                           ReconnectBackoff? backoff = null, TimeProvider? timeProvider = null)
    {
        _host = host;
        _port = port;
        _unit = unitId;
        _timeout = timeout ?? TimeSpan.FromSeconds(1);
        _backoff = backoff ?? new ReconnectBackoff();
        _time = timeProvider ?? TimeProvider.System;
    }

    public bool Connected => _stream is not null;
    public ModbusExchange? LastExchange { get; private set; }
    public ModbusExchange? LastFailedExchange { get; private set; }

    // ---- 공개 기능 ---------------------------------------------------------------
    public async Task<ushort[]> ReadHoldingRegistersAsync(ushort address, int quantity, CancellationToken ct = default)
    {
        return await TransactAsync(tid => ModbusFrame.BuildReadRequest(tid, _unit, address, quantity),
                                   p => ModbusFrame.ParseReadResponse(p, quantity), ct);
    }

    public Task WriteSingleRegisterAsync(ushort address, ushort value, CancellationToken ct = default) =>
        TransactAsync(tid => ModbusFrame.BuildWriteSingleRequest(tid, _unit, address, value),
                      p => { ModbusFrame.ParseWriteSingleResponse(p, address, value); return true; }, ct);

    public Task WriteMultipleRegistersAsync(ushort address, ushort[] values, CancellationToken ct = default) =>
        TransactAsync(tid => ModbusFrame.BuildWriteMultipleRequest(tid, _unit, address, values),
                      p => { ModbusFrame.ParseWriteMultipleResponse(p, address, values.Length); return true; }, ct);

    public async Task CloseAsync()
    {
        await _gate.WaitAsync();
        try { CloseConnection(); }
        finally { _gate.Release(); }
    }

    /// <summary>여러 번 불러도 안전하다 (화면 모델과 호출한 쪽이 각각 정리하는 경우를 견딘다).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await CloseAsync();
        _gate.Dispose();
    }

    // ---- 내부 -------------------------------------------------------------------
    /// <summary>요청 하나를 보내고 응답 PDU를 해석한다. 한 번에 하나만 실행된다.</summary>
    private async Task<T> TransactAsync<T>(Func<ushort, byte[]> buildRequest, Func<byte[], T> parse, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);                  // 접속·전송·수신을 합쳐 제한 시간 하나로 묶는다

            await EnsureConnectedAsync(cts.Token, ct);
            var stream = _stream!;

            ushort tid = ++_tid;                        // 0xFFFF 다음은 0으로 돌아간다
            byte[] request = buildRequest(tid);
            byte[]? response = null;
            string? error = null;
            try
            {
                try
                {
                    await stream.WriteAsync(request, cts.Token);
                    var header = new byte[ModbusFrame.MbapLength];
                    await stream.ReadExactlyAsync(header, cts.Token);                       // 1) 헤더 7바이트
                    int pduLength = ModbusFrame.ParseHeader(header, tid, _unit);
                    var pdu = new byte[pduLength];
                    await stream.ReadExactlyAsync(pdu, cts.Token);                          // 2) PDU
                    response = [.. header, .. pdu];
                    var result = parse(pdu);
                    FirstSuccess();
                    return result;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new ModbusTimeoutException($"응답 시간 초과 ({_timeout.TotalMilliseconds:F0} ms)");
                }
                catch (EndOfStreamException e)
                {
                    throw new ModbusConnectionException("연결이 끊겼습니다(응답 도중 종료).", e);
                }
                catch (IOException e)
                {
                    throw new ModbusConnectionException($"연결이 끊겼습니다: {e.GetType().Name}", e);
                }
                catch (ObjectDisposedException e)
                {
                    throw new ModbusConnectionException("연결이 이미 닫혀 있습니다.", e);
                }
            }
            catch (ModbusExceptionResponse e)
            {
                error = e.Message;       // 설비의 "안 된다" 응답: 연결은 정상이므로 닫지 않는다
                FirstSuccess();          // 설비가 대답했으니 통신 자체는 성공이다
                throw;
            }
            catch (ModbusException e)
            {
                error = e.Message;
                CloseConnection(failure: true);       // 시간 초과·끊김·규격 위반: 연결 상태를 믿을 수 없다
                throw;
            }
            catch (OperationCanceledException)
            {
                error = "취소됨";
                CloseConnection();       // 호출자가 취소하면 응답이 아직 오는 중일 수 있어 연결을 닫는다 (오류가 아니므로 대기 없음)
                throw;
            }
            finally
            {
                var exchange = new ModbusExchange(_time.GetUtcNow(), tid, request, response, error);
                LastExchange = exchange;
                if (error is not null) LastFailedExchange = exchange;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken linked, CancellationToken caller)
    {
        if (_stream is not null) return;

        var now = _time.GetUtcNow();
        if (now < _nextAttemptAt)
            throw new ModbusConnectionException(
                $"재접속 대기 중입니다 ({(_nextAttemptAt - now).TotalMilliseconds:F0} ms 후 다시 시도).") { CommandNotSent = true };

        var tcp = new TcpClient { NoDelay = true };       // 요청이 작아서 묶어 보내기를 끄면 지연이 줄어든다
        try
        {
            await tcp.ConnectAsync(_host, _port, linked);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            tcp.Dispose();
            _nextAttemptAt = _time.GetUtcNow() + _backoff.NextDelay();
            throw new ModbusTimeoutException($"연결 시간 초과 ({_timeout.TotalMilliseconds:F0} ms)") { CommandNotSent = true };
        }
        catch (OperationCanceledException)
        {
            tcp.Dispose();
            throw;
        }
        catch (SocketException e)
        {
            tcp.Dispose();
            _nextAttemptAt = _time.GetUtcNow() + _backoff.NextDelay();
            throw new ModbusConnectionException($"연결 실패: {e.SocketErrorCode}", e) { CommandNotSent = true };
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
        _firstSuccessPending = true;           // 첫 응답을 받아야 연결이 정상이라고 보고 대기 시간을 되돌린다
    }

    private void FirstSuccess()
    {
        if (!_firstSuccessPending) return;
        _firstSuccessPending = false;
        _backoff.Reset();
    }

    /// <summary>
    /// 연결을 닫는다. 오류 때문이면(failure) 바로 다시 접속을 시도해 설비를 몰아붙이지 않도록 다음 시도 시각을 정한다.
    /// 사용자가 직접 닫은 경우에는 기다릴 필요가 없다.
    /// </summary>
    private void CloseConnection(bool failure = false)
    {
        bool wasConnected = _stream is not null;
        _stream?.Dispose();
        _tcp?.Dispose();
        _stream = null;
        _tcp = null;
        if (failure && wasConnected)
            _nextAttemptAt = _time.GetUtcNow() + _backoff.NextDelay();
    }
}
