using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace FactoryHmi.Modbus.Tests;

/// <summary>
/// 시험용 가짜 수집기: /api/alarms(HTTP)와 /ws(WebSocket)를 흉내 낸다.
/// 실제 수집기처럼 접속하자마자 큰 hello와 상태 메시지를 먼저 보내서, 클라이언트가 그 사이에서 자기 답을 찾는지 본다.
/// </summary>
public sealed class FakeCollector : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly object _lock = new();
    private readonly List<string> _acks = [];
    private int _httpRequests;
    private int _wsConnections;
    private string? _lastAlarmsRequest;

    public FakeCollector()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        BaseUri = new Uri($"http://127.0.0.1:{Port}/");
        _ = LoopAsync();
    }

    public int Port { get; }
    public Uri BaseUri { get; }

    public string AlarmsJson { get; set; } = "{\"alarms\":[]}";
    public int AlarmsStatus { get; set; } = 200;
    public TimeSpan AlarmsDelay { get; set; }

    /// <summary>확인 요청을 받았을 때 돌려줄 메시지(JSON 글자)들. 기본은 요청한 번호에 "ok:true".</summary>
    public Func<JsonElement, IEnumerable<string>> OnAck { get; set; } =
        msg => [$"{{\"type\":\"ack_result\",\"id\":{msg.GetProperty("id").GetInt32()},\"ok\":true,\"reason\":null}}"];

    /// <summary>true면 접속 직후 큰 hello(16KB 넘는 여러 조각)와 상태 메시지를 먼저 보낸다.</summary>
    public bool SendNoiseOnConnect { get; set; } = true;

    /// <summary>true면 확인 요청을 받고도 답하지 않고 그냥 기다린다.</summary>
    public bool StaySilent { get; set; }

    /// <summary>true면 확인 요청을 받으면 답 없이 연결을 닫는다.</summary>
    public bool CloseOnAck { get; set; }

    public IReadOnlyList<string> Acks { get { lock (_lock) return [.. _acks]; } }
    public int HttpRequests => Volatile.Read(ref _httpRequests);
    public int WebSocketConnections => Volatile.Read(ref _wsConnections);
    public string? LastAlarmsRequest { get { lock (_lock) return _lastAlarmsRequest; } }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url!.AbsolutePath;
            if (path == "/ws" && ctx.Request.IsWebSocketRequest)
            {
                Interlocked.Increment(ref _wsConnections);
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                await ServeSocketAsync(wsCtx.WebSocket);
                return;
            }
            if (path == "/api/alarms")
            {
                Interlocked.Increment(ref _httpRequests);
                lock (_lock) _lastAlarmsRequest = ctx.Request.Url.PathAndQuery;
                if (AlarmsDelay > TimeSpan.Zero) await Task.Delay(AlarmsDelay);
                var body = Encoding.UTF8.GetBytes(AlarmsJson);
                ctx.Response.StatusCode = AlarmsStatus;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
                return;
            }
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }
        catch (Exception)
        {
            try { ctx.Response.Abort(); } catch (Exception) { /* 이미 닫힘 */ }
        }
    }

    private async Task ServeSocketAsync(WebSocket socket)
    {
        try
        {
            if (SendNoiseOnConnect)
            {
                string padding = new('가', 12_000);                  // UTF-8로 36KB: 16KB 버퍼로는 여러 조각이 된다
                await SendAsync(socket, "{\"type\":\"hello\",\"padding\":\"" + padding + "\"}");
                await SendAsync(socket, "{\"type\":\"state\",\"devices\":[]}");
            }
            var buffer = new byte[8192];
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                string text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                lock (_lock) _acks.Add(text);
                if (StaySilent) continue;
                if (CloseOnAck)
                {
                    socket.Abort();
                    return;
                }
                using var doc = JsonDocument.Parse(text);
                foreach (var reply in OnAck(doc.RootElement))
                    await SendAsync(socket, reply);
            }
        }
        catch (Exception)
        {
            // 클라이언트가 끊으면 여기로 온다
        }
        finally
        {
            socket.Dispose();
        }
    }

    private static Task SendAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>시험용 알람 JSON 한 건.</summary>
    public static string Alarm(int id, string device = "ARM-01", string kind = "COMM_LOST", int severity = 1,
                               double raisedAt = 1_700_000_000.5, double? ackedAt = null, string? ackedBy = null,
                               int repeat = 1, string message = "통신 실패 연속 3회") =>
        "{\"id\":" + id + ",\"device\":\"" + device + "\",\"kind\":\"" + kind + "\",\"severity\":" + severity +
        ",\"message\":\"" + message + "\",\"value\":null,\"last_value\":null,\"raised_at\":" + raisedAt.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"last_raised_at\":" + raisedAt.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"acked_at\":" + (ackedAt is null ? "null" : ackedAt.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) +
        ",\"acked_by\":" + (ackedBy is null ? "null" : "\"" + ackedBy + "\"") +
        ",\"cleared_at\":null,\"repeat_count\":" + repeat + ",\"state\":\"" + (ackedAt is null ? "활성·미확인" : "활성·확인됨") + "\"}";

    public static string Alarms(params string[] alarms) => "{\"alarms\":[" + string.Join(",", alarms) + "]}";

    public ValueTask DisposeAsync()
    {
        try { _listener.Stop(); _listener.Close(); }
        catch (Exception) { /* 이미 닫힘 */ }
        return ValueTask.CompletedTask;
    }
}
