namespace FactoryHmi.Modbus.Tests;

/// <summary>가짜 설비 서버를 상대로 클라이언트의 통신·오류 처리·재접속을 시험한다.</summary>
public sealed class ClientTests
{
    private static ModbusTcpClient NewClient(FakeModbusServer server, int timeoutMs = 1000, byte unit = 1,
                                             TimeProvider? time = null, ReconnectBackoff? backoff = null) =>
        new("127.0.0.1", server.Port, TimeSpan.FromMilliseconds(timeoutMs), unit, backoff, time);

    private static async Task WaitUntil(Func<bool> condition, int ms = 2000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(10);
    }

    // ---- 정상 동작 -------------------------------------------------------------
    [Test]
    public async Task Read_returns_values_and_records_exchange()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server);

        var values = await client.ReadHoldingRegistersAsync(10, 3);

        Check.Sequence<ushort>([10, 11, 12], values);
        Check.True(client.Connected);
        var ex = client.LastExchange!;
        Check.Bytes(Convert.FromHexString("000100000006010300 0A0003".Replace(" ", "")), ex.Request, "보낸 바이트");
        Check.Equal(7 + 2 + 6, ex.Response!.Length, "받은 바이트 수");
        Check.Equal<string?>(null, ex.Error);
        Check.True(client.LastFailedExchange is null);
    }

    [Test]
    public async Task Transaction_ids_increase_per_request()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server);

        await client.ReadHoldingRegistersAsync(0, 1);
        await client.ReadHoldingRegistersAsync(0, 1);
        await client.ReadHoldingRegistersAsync(0, 1);

        Check.Sequence<int>([1, 2, 3], server.Requests.Select(r => r[0] << 8 | r[1]), "트랜잭션 번호");
    }

    [Test]
    public async Task Requests_carry_the_configured_unit_id()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server, unit: 7);
        await client.ReadHoldingRegistersAsync(0, 1);
        Check.Equal((byte)7, server.Requests[0][6]);
    }

    [Test]
    public async Task WriteSingle_sends_exact_frame_and_accepts_echo()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server);

        await client.WriteSingleRegisterAsync(11, 700);

        Check.Bytes(Convert.FromHexString("00010000000601 06000B02BC".Replace(" ", "")), server.Requests[0]);
    }

    [Test]
    public async Task WriteMultiple_sends_exact_frame_and_accepts_response()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server);

        await client.WriteMultipleRegistersAsync(11, [700, 1]);

        Check.Bytes(Convert.FromHexString("0001 0000 000B 01 10 000B 0002 04 02BC 0001".Replace(" ", "")), server.Requests[0]);
    }

    [Test]
    public async Task Parallel_callers_never_see_each_others_responses()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server);

        // 서로 다른 주소를 동시에 읽는다. 기본 가짜 서버는 "값 = 주소"를 돌려주므로 섞이면 바로 드러난다.
        var tasks = Enumerable.Range(0, 60).Select(async i =>
        {
            ushort address = (ushort)(i * 3);
            var values = await client.ReadHoldingRegistersAsync(address, 2);
            return (address, values);
        }).ToArray();
        var results = await Task.WhenAll(tasks);

        foreach (var (address, values) in results)
            Check.Sequence<ushort>([address, (ushort)(address + 1)], values, $"주소 {address}");
        Check.Equal(1, server.ConnectionCount, "연결 수");
    }

    // ---- 오류 종류별 처리 --------------------------------------------------------
    [Test]
    public async Task Exception_response_keeps_connection_open()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.RequestNumber == 1 ? r.ReplyExceptionAsync(0x02) : FakeModbusServer.DefaultHandlerAsync(r);
        await using var client = NewClient(server);

        var e = await Check.ThrowsAsync<ModbusExceptionResponse>(() => client.ReadHoldingRegistersAsync(99, 1));
        Check.Equal((byte)0x02, e.Code);
        Check.True(client.Connected, "예외 응답 뒤에도 연결은 유지");

        Check.Sequence<ushort>([5], await client.ReadHoldingRegistersAsync(5, 1));
        Check.Equal(1, server.ConnectionCount, "재접속 없이 같은 연결");
        Check.True(client.LastFailedExchange is not null, "실패 기록은 남는다");
        Check.True(client.LastExchange!.Error is null, "마지막 교환은 성공");
    }

    [Test]
    public async Task Timeout_closes_connection()
    {
        await using var server = new FakeModbusServer();
        server.Handler = async r => { await Task.Delay(600); };      // 응답을 주지 않는다
        await using var client = NewClient(server, timeoutMs: 150);

        await Check.ThrowsAsync<ModbusTimeoutException>(() => client.ReadHoldingRegistersAsync(0, 1));

        Check.False(client.Connected, "시간 초과 뒤에는 연결을 닫는다(늦은 응답이 다음 요청과 섞이지 않게)");
        Check.True(client.LastFailedExchange!.Error!.Contains("시간 초과"));
    }

    [Test]
    public async Task Late_reply_after_timeout_never_leaks_into_next_request()
    {
        await using var server = new FakeModbusServer();
        // 첫 요청은 늦게(타임아웃 뒤에) 엉뚱한 값으로 응답하고, 둘째부터는 정상
        server.Handler = async r =>
        {
            if (r.RequestNumber == 1)
            {
                await Task.Delay(400);
                try { await r.ReplyRegistersAsync([4242]); } catch (Exception) { /* 클라이언트가 이미 닫았을 수 있다 */ }
            }
            else await FakeModbusServer.DefaultHandlerAsync(r);
        };
        var time = new ManualTimeProvider();
        await using var client = NewClient(server, timeoutMs: 100, time: time);

        await Check.ThrowsAsync<ModbusTimeoutException>(() => client.ReadHoldingRegistersAsync(7, 1));
        await Task.Delay(500);                       // 늦은 응답이 도착할 시간을 준다
        time.Advance(TimeSpan.FromSeconds(2));
        var values = await client.ReadHoldingRegistersAsync(7, 1);

        Check.Sequence<ushort>([7], values, "둘째 요청은 자기 응답만 받는다");
        Check.Equal(2, server.ConnectionCount, "새 연결로 다시 접속");
    }

    [Test]
    public async Task Connection_dropped_before_reply()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => { r.Drop(); return Task.CompletedTask; };
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }

    [Test]
    public async Task Connection_dropped_in_the_middle_of_header()
    {
        await using var server = new FakeModbusServer();
        server.Handler = async r => { await r.SendRawAsync([0x00, 0x01, 0x00]); r.Drop(); };    // 헤더 3바이트만 보내고 끊김
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }

    [Test]
    public async Task Garbage_header_is_protocol_error_and_closes_connection()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyHeaderAsync(r.Tid, 0x1234, 3, r.Unit, 0x00, 0x00);   // 프로토콜 ID가 틀림
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusProtocolException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }

    [Test]
    public async Task Mismatched_transaction_id_is_protocol_error()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyHeaderAsync((ushort)(r.Tid + 1), 0, 5, r.Unit, 0x03, 0x02, 0x00, 0x01);
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusProtocolException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }

    [Test]
    public async Task Mismatched_unit_id_is_protocol_error()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyHeaderAsync(r.Tid, 0, 5, (byte)(r.Unit + 1), 0x03, 0x02, 0x00, 0x01);
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusProtocolException>(() => client.ReadHoldingRegistersAsync(0, 1));
    }

    [Test]
    public async Task Wrong_byte_count_is_protocol_error()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyAsync(0x03, 0x04, 0x00, 0x01, 0x00, 0x02);   // 1개를 요청했는데 2개가 옴
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusProtocolException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }

    [Test]
    public async Task WriteSingle_response_that_does_not_echo_is_protocol_error()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyAsync(0x06, 0x00, 0x0B, 0x00, 0x00);          // 값이 다름
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusProtocolException>(() => client.WriteSingleRegisterAsync(11, 700));
    }

    [Test]
    public async Task Caller_cancellation_is_not_reported_as_timeout_and_closes_connection()
    {
        await using var server = new FakeModbusServer();
        server.Handler = async r => { await Task.Delay(3000); };
        await using var client = NewClient(server, timeoutMs: 5000);
        using var cts = new CancellationTokenSource(100);

        await Check.ThrowsAsync<OperationCanceledException>(() => client.ReadHoldingRegistersAsync(0, 1, cts.Token));
        Check.False(client.Connected, "취소하면 응답이 오는 중일 수 있어 연결을 닫는다");
    }

    [Test]
    public async Task Connect_to_closed_port_fails_cleanly()
    {
        var client = new ModbusTcpClient("127.0.0.1", FakeModbusServer.UnusedPort(), TimeSpan.FromMilliseconds(400));
        await using (client)
        {
            var e = await Check.ThrowsAsync<ModbusException>(() => client.ReadHoldingRegistersAsync(0, 1));
            Check.True(e is ModbusConnectionException or ModbusTimeoutException, $"예상 밖 형식: {e.GetType().Name}");
            Check.False(client.Connected);
        }
    }

    // ---- 재접속 -----------------------------------------------------------------
    [Test]
    public async Task Reconnects_only_after_backoff_elapsed()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ConnectionNumber == 1 ? Task.Run(r.Drop) : FakeModbusServer.DefaultHandlerAsync(r);
        var time = new ManualTimeProvider();
        await using var client = NewClient(server, time: time);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));   // 끊김
        Check.Equal(1, server.ConnectionCount);

        // 곧바로 다시 부르면 접속을 시도하지 않고 "재접속 대기 중"으로 거절한다 (설비를 몰아붙이지 않는다)
        var waiting = await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.True(waiting.Message.Contains("재접속 대기"), waiting.Message);
        await Task.Delay(100);
        Check.Equal(1, server.ConnectionCount, "대기 중에는 새 접속이 없어야 한다");

        time.Advance(TimeSpan.FromMilliseconds(999));
        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.Equal(1, server.ConnectionCount, "999ms는 아직 대기 중");

        time.Advance(TimeSpan.FromMilliseconds(2));                                // 합계 1001ms
        Check.Sequence<ushort>([3], await client.ReadHoldingRegistersAsync(3, 1));
        Check.Equal(2, server.ConnectionCount, "대기가 끝나면 다시 접속");
    }

    [Test]
    public async Task Backoff_grows_on_repeated_failures_and_resets_after_success()
    {
        var port = FakeModbusServer.UnusedPort();                    // 아무도 듣지 않는 포트
        var time = new ManualTimeProvider();
        await using var client = new ModbusTcpClient("127.0.0.1", port, TimeSpan.FromMilliseconds(300), 1, null, time);

        async Task<string> Attempt()
        {
            var e = await Check.ThrowsAsync<ModbusException>(() => client.ReadHoldingRegistersAsync(0, 1));
            return e.Message.Contains("재접속 대기") ? "대기" : "시도";
        }

        Check.Equal("시도", await Attempt());                        // 1번째 실패 -> 1초 대기
        time.Advance(TimeSpan.FromMilliseconds(1000));
        Check.Equal("시도", await Attempt());                        // 2번째 실패 -> 2초 대기
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Check.Equal("대기", await Attempt());                        // 아직 1ms 모자람
        time.Advance(TimeSpan.FromMilliseconds(1));
        Check.Equal("시도", await Attempt());                        // 3번째 실패 -> 4초 대기
        time.Advance(TimeSpan.FromMilliseconds(3999));
        Check.Equal("대기", await Attempt());
        time.Advance(TimeSpan.FromMilliseconds(1));
        Check.Equal("시도", await Attempt());                        // 4번째 실패 -> 최대 4초에서 멈춘다
        time.Advance(TimeSpan.FromMilliseconds(3999));
        Check.Equal("대기", await Attempt());
    }

    [Test]
    public async Task Successful_reply_resets_backoff()
    {
        await using var server = new FakeModbusServer();
        // 1번째 접속은 곧 끊김, 2번째 접속은 정상 응답 후 끊김, 3번째부터 정상
        server.Handler = r => r.ConnectionNumber switch
        {
            1 => Task.Run(r.Drop),
            2 when r.RequestNumber == 2 => FakeModbusServer.DefaultHandlerAsync(r).ContinueWith(_ => r.Drop()),
            _ => FakeModbusServer.DefaultHandlerAsync(r),
        };
        var time = new ManualTimeProvider();
        await using var client = NewClient(server, time: time);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));   // 실패 1 -> 대기 1초
        time.Advance(TimeSpan.FromSeconds(1));
        await client.ReadHoldingRegistersAsync(0, 1);                                                           // 성공 -> 대기 시간 처음으로
        // 이제 응답 직후 서버가 끊었으므로 다음 호출이 끊김을 맞는다
        await Check.ThrowsAsync<ModbusConnectionException>(() => client.ReadHoldingRegistersAsync(0, 1));
        // 성공 뒤의 실패이므로 대기는 2초가 아니라 처음 값인 1초여야 한다
        time.Advance(TimeSpan.FromMilliseconds(1001));
        Check.Sequence<ushort>([9], await client.ReadHoldingRegistersAsync(9, 1));
    }

    [Test]
    public void ReconnectBackoff_doubles_up_to_max_and_resets()
    {
        var b = new ReconnectBackoff();
        Check.Sequence<double>([1, 2, 4, 4, 4], Enumerable.Range(0, 5).Select(_ => b.NextDelay().TotalSeconds));
        b.Reset();
        Check.Equal(1.0, b.NextDelay().TotalSeconds, "리셋 뒤에는 처음부터");
    }

    [Test]
    public void ReconnectBackoff_validates_settings()
    {
        Check.Throws<ArgumentException>(() => new ReconnectBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Check.Throws<ArgumentException>(() => new ReconnectBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
        var b = new ReconnectBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300));
        Check.Sequence<double>([100, 200, 300, 300], Enumerable.Range(0, 4).Select(_ => b.NextDelay().TotalMilliseconds));
    }

    // ---- 쓰기는 자동 재시도하지 않는다 -----------------------------------------------
    [Test]
    public async Task Failed_write_is_never_retried_automatically()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => Task.Run(r.Drop);                        // 명령을 받았는지 알 수 없게 끊김
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.WriteSingleRegisterAsync(10, 1));
        await Task.Delay(300);                                          // 혹시 모를 재시도 시간을 준다

        Check.Equal(1, server.RequestCount, "같은 명령이 두 번 전달되면 안 된다");
    }

    [Test]
    public async Task Failed_write_is_not_retried_even_when_reconnecting_is_instant()
    {
        // 재접속 대기가 1ms라 "다시 접속해서 다시 보내기"를 막아 주는 것이 대기 시간이 아니라 설계 자체여야 한다
        await using var server = new FakeModbusServer();
        server.Handler = r => Task.Run(r.Drop);
        await using var client = new ModbusTcpClient("127.0.0.1", server.Port, TimeSpan.FromMilliseconds(500), 1,
            new ReconnectBackoff(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)));

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.WriteSingleRegisterAsync(10, 1));
        await Task.Delay(30);                                       // 1ms 대기가 지나도록 사람이 다시 누르는 것을 흉내 낸다
        await Check.ThrowsAsync<ModbusConnectionException>(() => client.WriteMultipleRegistersAsync(11, [600, 0]));
        await Task.Delay(300);                                      // 혹시 숨은 재시도가 있다면 나갈 시간

        Check.Equal(2, server.RequestCount, "쓰기 호출 2번에 요청도 정확히 2개");
    }

    [Test]
    public async Task Failed_write_exchange_is_recorded()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => Task.Run(r.Drop);
        await using var client = NewClient(server);

        await Check.ThrowsAsync<ModbusConnectionException>(() => client.WriteSingleRegisterAsync(10, 3));

        Check.Bytes(Convert.FromHexString("00010000000601 06000A0003".Replace(" ", "")), client.LastFailedExchange!.Request);
        Check.True(client.LastFailedExchange.Response is null, "응답이 없었다");
    }

    [Test]
    public async Task Close_then_use_reconnects_without_waiting()
    {
        await using var server = new FakeModbusServer();
        await using var client = NewClient(server, time: new ManualTimeProvider());

        await client.ReadHoldingRegistersAsync(0, 1);
        await client.CloseAsync();
        Check.False(client.Connected);

        await client.ReadHoldingRegistersAsync(0, 1);                   // 직접 닫은 것은 오류가 아니므로 기다리지 않는다
        Check.Equal(2, server.ConnectionCount);
    }

    // ---- "보내지 못함"과 "전달 여부 알 수 없음"의 구분 ---------------------------------------------
    [Test]
    public async Task Failure_before_connecting_is_marked_as_not_sent()
    {
        var client = new ModbusTcpClient("127.0.0.1", FakeModbusServer.UnusedPort(), TimeSpan.FromMilliseconds(500));
        await using (client)
        {
            var first = await Check.ThrowsAsync<ModbusException>(() => client.WriteSingleRegisterAsync(10, 1));
            Check.True(first.CommandNotSent, "연결이 안 됐으니 한 바이트도 나가지 않았다");

            var waiting = await Check.ThrowsAsync<ModbusException>(() => client.WriteSingleRegisterAsync(10, 1));
            Check.True(waiting.Message.Contains("재접속 대기"), waiting.Message);
            Check.True(waiting.CommandNotSent, "재접속 대기 중에도 나가지 않았다");
        }
    }

    [Test]
    public async Task Name_resolution_failure_is_marked_as_not_sent()
    {
        // 없는 호스트 이름: 연결 단계에서 바로 실패한다 (한 바이트도 나가지 않음)
        var client = new ModbusTcpClient("no-such-host.invalid", 5021, TimeSpan.FromSeconds(5));
        await using (client)
        {
            var e = await Check.ThrowsAsync<ModbusException>(() => client.WriteSingleRegisterAsync(10, 1));
            Check.True(e.CommandNotSent);
            Check.True(e is ModbusConnectionException or ModbusTimeoutException, e.GetType().Name);
        }
    }

    [Test]
    public async Task Failure_after_sending_is_not_marked_as_not_sent()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => Task.Run(r.Drop);                        // 요청을 받고 답 없이 끊김: 설비가 받았는지 알 수 없다
        await using var client = NewClient(server, timeoutMs: 400);

        var e = await Check.ThrowsAsync<ModbusConnectionException>(() => client.WriteSingleRegisterAsync(10, 1));

        Check.False(e.CommandNotSent, "보낸 뒤의 실패는 전달됐을 수도 있다");
    }

    [Test]
    public async Task Timeout_after_sending_is_not_marked_as_not_sent()
    {
        await using var server = new FakeModbusServer();
        server.Handler = async r => { await Task.Delay(600); };
        await using var client = NewClient(server, timeoutMs: 150);

        var e = await Check.ThrowsAsync<ModbusTimeoutException>(() => client.WriteSingleRegisterAsync(10, 1));

        Check.False(e.CommandNotSent);
        Check.Equal(1, server.RequestCount, "설비는 요청을 받았다");
    }

    [Test]
    public async Task Protocol_error_after_reply_is_not_marked_as_not_sent()
    {
        await using var server = new FakeModbusServer();
        server.Handler = r => r.ReplyHeaderAsync(r.Tid, 0x1234, 3, r.Unit, 0x00, 0x00);
        await using var client = NewClient(server);

        var e = await Check.ThrowsAsync<ModbusProtocolException>(() => client.WriteSingleRegisterAsync(10, 1));

        Check.False(e.CommandNotSent);
    }

    [Test]
    public async Task Dispose_twice_is_harmless()
    {
        await using var server = new FakeModbusServer();
        var client = NewClient(server);
        await client.ReadHoldingRegistersAsync(0, 1);

        await client.DisposeAsync();
        await client.DisposeAsync();                                    // 두 번째는 아무 일도 하지 않는다

        Check.False(client.Connected);
    }

    [Test]
    public async Task Server_shutdown_is_noticed_on_next_call()
    {
        var server = new FakeModbusServer();
        await using var client = NewClient(server, timeoutMs: 500);
        await client.ReadHoldingRegistersAsync(0, 1);

        await server.DisposeAsync();                                   // 설비 전원이 꺼짐
        await WaitUntil(() => false, 100);

        await Check.ThrowsAsync<ModbusException>(() => client.ReadHoldingRegistersAsync(0, 1));
        Check.False(client.Connected);
    }
}
