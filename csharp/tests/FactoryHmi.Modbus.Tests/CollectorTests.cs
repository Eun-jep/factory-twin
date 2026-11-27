using System.Text.Json;
using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>수집기와의 통신(알람 읽기, 확인): 응답 모양 검사, 오류 처리, 확인 메시지.</summary>
public sealed class CollectorTests
{
    private static CollectorClient NewClient(FakeCollector server, int timeoutMs = 1500) =>
        new(server.BaseUri, TimeSpan.FromMilliseconds(timeoutMs));

    // ---- 응답 해석 (순수 함수) ---------------------------------------------------------------
    [Test]
    public void Parses_a_full_alarm()
    {
        var json = FakeCollector.Alarms(FakeCollector.Alarm(7, "ARM-03", "TEMP_WARNING", 2, 1_700_000_000.5,
            ackedAt: 1_700_000_100.25, ackedBy: "홍길동", repeat: 4, message: "65도 넘음"));

        var a = CollectorClient.ParseAlarms(json).Single();

        Check.Equal(7, a.Id);
        Check.Equal("ARM-03", a.Device);
        Check.Equal("TEMP_WARNING", a.Kind);
        Check.Equal(2, a.Severity);
        Check.Equal("65도 넘음", a.Message);
        Check.Equal(1_700_000_000_500L, a.RaisedAt.ToUnixTimeMilliseconds());
        Check.Equal(1_700_000_100_250L, a.AckedAt!.Value.ToUnixTimeMilliseconds());
        Check.Equal("홍길동", a.AckedBy);
        Check.Equal(4, a.RepeatCount);
        Check.Equal("활성·확인됨", a.State);
    }

    [Test]
    public void Optional_fields_may_be_missing_or_null()
    {
        var a = CollectorClient.ParseAlarms("{\"alarms\":[{\"id\":1,\"device\":\"ARM-01\",\"kind\":\"COMM_LOST\",\"severity\":1,\"raised_at\":1700000000}]}").Single();

        Check.Equal("", a.Message);
        Check.Equal(a.RaisedAt, a.LastRaisedAt, "마지막 발생 시각이 없으면 처음 발생 시각");
        Check.True(a.AckedAt is null && a.AckedBy is null && a.ClearedAt is null);
        Check.Equal(1, a.RepeatCount);
        Check.Equal("", a.State);
    }

    [Test]
    public void Repeat_count_below_one_is_treated_as_one_and_unknown_fields_are_ignored()
    {
        var a = CollectorClient.ParseAlarms("{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":3,\"raised_at\":1,\"repeat_count\":0,\"앞으로_생길_항목\":[1,2]}],\"extra\":true}").Single();
        Check.Equal(1, a.RepeatCount);
    }

    [Test]
    public void Empty_list_is_fine()
    {
        Check.Equal(0, CollectorClient.ParseAlarms("{\"alarms\":[]}").Count);
    }

    [Test]
    public void Malformed_responses_are_rejected_with_a_clear_exception()
    {
        string One(string field, string value) =>
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":1," + $"\"{field}\":{value}" + "}]}";
        var bad = new[]
        {
            "이건 JSON이 아님",
            "",
            "[]",
            "{}",
            "{\"alarms\":{}}",
            "{\"alarms\":[1]}",
            "{\"alarms\":[{\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":1}]}",                     // id 없음
            "{\"alarms\":[{\"id\":\"1\",\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":1}]}",         // id가 글자
            "{\"alarms\":[{\"id\":1,\"kind\":\"K\",\"severity\":1,\"raised_at\":1}]}",                             // device 없음
            "{\"alarms\":[{\"id\":1,\"device\":5,\"kind\":\"K\",\"severity\":1,\"raised_at\":1}]}",                // device가 숫자
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1.5,\"raised_at\":1}]}",          // severity가 소수
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1}]}",                            // raised_at 없음
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":\"어제\"}]}",      // 시각이 글자
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":-5}]}",           // 음수 시각
            "{\"alarms\":[{\"id\":1,\"device\":\"A\",\"kind\":\"K\",\"severity\":1,\"raised_at\":9999999999999}]}", // 말이 안 되는 먼 미래
            One("acked_by", "5"),
            One("message", "[]"),
        };
        foreach (var json in bad)
            Check.Throws<CollectorException>(() => CollectorClient.ParseAlarms(json));
    }

    // ---- HTTP: 알람 읽기 ----------------------------------------------------------------------
    [Test]
    public async Task Gets_open_alarms_from_the_collector()
    {
        await using var server = new FakeCollector();
        server.AlarmsJson = FakeCollector.Alarms(FakeCollector.Alarm(1), FakeCollector.Alarm(2, "ARM-02", "EQUIPMENT_FAULT"));
        using var client = NewClient(server);

        var alarms = await client.GetOpenAlarmsAsync();

        Check.Equal(2, alarms.Count);
        Check.Equal("ARM-02", alarms[1].Device);
        Check.Equal("/api/alarms?limit=50", server.LastAlarmsRequest, "열린 알람 50건까지만 요청한다");
    }

    [Test]
    public async Task Http_error_status_becomes_a_collector_exception()
    {
        await using var server = new FakeCollector();
        server.AlarmsStatus = 500;
        using var client = NewClient(server);

        var e = await Check.ThrowsAsync<CollectorException>(() => client.GetOpenAlarmsAsync());
        Check.True(e.Message.Contains("500"), e.Message);
    }

    [Test]
    public async Task Unreachable_collector_becomes_a_collector_exception()
    {
        int port = FakeModbusServer.UnusedPort();
        using var client = new CollectorClient(new Uri($"http://127.0.0.1:{port}/"), TimeSpan.FromMilliseconds(800));

        var e = await Check.ThrowsAsync<CollectorException>(() => client.GetOpenAlarmsAsync());
        Check.True(e.Message.Contains("접속") || e.Message.Contains("시간 초과"), e.Message);
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(error);
    }

    [Test]
    public async Task Immediate_network_error_becomes_a_collector_exception()
    {
        // 이 PC에서는 닫힌 포트가 즉시 거절되지 않고 시간 초과로 나타나므로, 접속 오류 경로를 직접 만들어 확인한다
        using var client = new CollectorClient(new Uri("http://127.0.0.1:8000/"), TimeSpan.FromSeconds(2),
            new ThrowingHandler(new HttpRequestException("연결이 거부되었습니다")));

        var e = await Check.ThrowsAsync<CollectorException>(() => client.GetOpenAlarmsAsync());

        Check.True(e.Message.Contains("접속하지 못했습니다") && e.Message.Contains("거부"), e.Message);
        Check.True(e.InnerException is HttpRequestException);
    }

    [Test]
    public async Task Slow_collector_times_out()
    {
        await using var server = new FakeCollector();
        server.AlarmsDelay = TimeSpan.FromMilliseconds(800);
        using var client = NewClient(server, timeoutMs: 200);

        var e = await Check.ThrowsAsync<CollectorException>(() => client.GetOpenAlarmsAsync());
        Check.True(e.Message.Contains("시간 초과"), e.Message);
    }

    [Test]
    public async Task Caller_cancellation_is_not_reported_as_a_collector_problem()
    {
        await using var server = new FakeCollector();
        server.AlarmsDelay = TimeSpan.FromSeconds(2);
        using var client = NewClient(server, timeoutMs: 5000);
        using var cts = new CancellationTokenSource(150);

        await Check.ThrowsAsync<OperationCanceledException>(() => client.GetOpenAlarmsAsync(cts.Token));
    }

    [Test]
    public void Only_http_and_https_addresses_are_accepted()
    {
        Check.Throws<ArgumentException>(() => new CollectorClient(new Uri("ftp://127.0.0.1/")));
        Check.Throws<ArgumentException>(() => new CollectorClient(new Uri("ws://127.0.0.1/")));
        new CollectorClient(new Uri("http://127.0.0.1:8000/")).Dispose();
        new CollectorClient(new Uri("https://example.test/")).Dispose();
    }

    // ---- WebSocket: 알람 확인 ------------------------------------------------------------------
    [Test]
    public async Task Ack_sends_the_exact_command_and_returns_ok()
    {
        await using var server = new FakeCollector();
        using var client = NewClient(server);

        var result = await client.AckAsync(7, "홍길동");

        Check.True(result.Ok);
        // 글자 모양(한글이 \u 코드로 바뀌었는지 등)이 아니라 내용으로 본다: 항목은 정확히 type·id·by 세 개
        using var doc = JsonDocument.Parse(server.Acks.Single());
        var props = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        Check.Sequence(["by", "id", "type"], props.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Check.Equal("ack", props["type"].GetString());
        Check.Equal(7, props["id"].GetInt32());
        Check.Equal("홍길동", props["by"].GetString());
    }

    [Test]
    public async Task Ack_refused_by_the_collector_returns_the_reason()
    {
        await using var server = new FakeCollector();
        server.OnAck = m => [$"{{\"type\":\"ack_result\",\"id\":{m.GetProperty("id").GetInt32()},\"ok\":false,\"reason\":\"이미 확인된 알람입니다\"}}"];
        using var client = NewClient(server);

        var result = await client.AckAsync(3, "홍길동");

        Check.False(result.Ok);
        Check.Equal("이미 확인된 알람입니다", result.Reason);
    }

    [Test]
    public async Task Ack_finds_its_answer_among_other_messages()
    {
        await using var server = new FakeCollector { SendNoiseOnConnect = true };      // 36KB hello + 상태 메시지가 먼저 온다
        server.OnAck = m =>
        [
            "{\"type\":\"alarm\",\"action\":\"raised\"}",
            "{\"type\":\"ack_result\",\"id\":99,\"ok\":true,\"reason\":null}",           // 다른 알람에 대한 답
            $"{{\"type\":\"ack_result\",\"id\":{m.GetProperty("id").GetInt32()},\"ok\":true,\"reason\":null}}",
        ];
        using var client = NewClient(server);

        var result = await client.AckAsync(7, "홍길동");

        Check.True(result.Ok);
    }

    [Test]
    public async Task Answer_for_a_different_alarm_is_not_mistaken_for_mine()
    {
        await using var server = new FakeCollector { SendNoiseOnConnect = false };
        server.OnAck = _ => ["{\"type\":\"ack_result\",\"id\":99,\"ok\":true,\"reason\":null}"];   // 내 번호(7)에 대한 답이 끝내 안 옴
        using var client = NewClient(server, timeoutMs: 300);

        var e = await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
        Check.True(e.Message.Contains("시간 초과"), e.Message);
    }

    [Test]
    public async Task Error_message_from_the_collector_becomes_an_exception()
    {
        await using var server = new FakeCollector();
        server.OnAck = _ => ["{\"type\":\"error\",\"message\":\"알람 번호가 올바르지 않습니다\"}"];
        using var client = NewClient(server);

        var e = await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
        Check.True(e.Message.Contains("알람 번호가 올바르지 않습니다"), e.Message);
    }

    [Test]
    public async Task Silent_collector_makes_ack_time_out_and_say_delivery_is_unknown()
    {
        await using var server = new FakeCollector { StaySilent = true };
        using var client = NewClient(server, timeoutMs: 300);

        var e = await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
        Check.True(e.Message.Contains("시간 초과") && e.Message.Contains("알 수 없"), e.Message);
    }

    [Test]
    public async Task Collector_closing_without_an_answer_is_reported()
    {
        await using var server = new FakeCollector { CloseOnAck = true };
        using var client = NewClient(server, timeoutMs: 1000);

        await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
    }

    [Test]
    public async Task Garbage_message_from_the_collector_is_reported()
    {
        await using var server = new FakeCollector { SendNoiseOnConnect = false };
        server.OnAck = _ => ["이건 JSON이 아닙니다"];
        using var client = NewClient(server);

        await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
    }

    [Test]
    public async Task Ack_to_an_unreachable_collector_is_reported()
    {
        using var client = new CollectorClient(new Uri($"http://127.0.0.1:{FakeModbusServer.UnusedPort()}/"), TimeSpan.FromMilliseconds(500));
        await Check.ThrowsAsync<CollectorException>(() => client.AckAsync(7, "홍길동"));
    }

    [Test]
    public async Task Invalid_arguments_are_refused_before_connecting()
    {
        await using var server = new FakeCollector();
        using var client = NewClient(server);

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AckAsync(0, "홍길동"));
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AckAsync(-3, "홍길동"));
        await Check.ThrowsAsync<ArgumentException>(() => client.AckAsync(1, ""));
        await Check.ThrowsAsync<ArgumentException>(() => client.AckAsync(1, "   "));
        await Check.ThrowsAsync<ArgumentException>(() => client.AckAsync(1, new string('가', 31)));
        await Check.ThrowsAsync<ArgumentException>(() => client.AckAsync(1, "줄\n바꿈"));
        await Check.ThrowsAsync<ArgumentException>(() => client.AckAsync(1, "벨\u0007"));

        Check.Equal(0, server.WebSocketConnections, "수집기가 거절할 값은 접속조차 하지 않는다");
    }

    [Test]
    public async Task Name_length_boundary_is_thirty()
    {
        await using var server = new FakeCollector();
        using var client = NewClient(server);

        var result = await client.AckAsync(1, new string('가', 30));      // 30자는 허용 (수집기의 한도와 같다)

        Check.True(result.Ok);
    }

    [Test]
    public async Task Name_with_quotes_and_unicode_is_sent_safely_as_json()
    {
        await using var server = new FakeCollector();
        using var client = NewClient(server);

        await client.AckAsync(5, "이름 \"따옴표\" \\ 😀");

        using var doc = JsonDocument.Parse(server.Acks.Single());
        Check.Equal("이름 \"따옴표\" \\ 😀", doc.RootElement.GetProperty("by").GetString());
        Check.Equal(5, doc.RootElement.GetProperty("id").GetInt32());
    }
}
