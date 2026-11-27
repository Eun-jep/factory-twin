using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace FactoryHmi.Operations;

/// <summary>수집기와 통신하다 생긴 문제 (접속 실패, 시간 초과, 형식이 맞지 않는 응답 등).</summary>
public sealed class CollectorException : Exception
{
    public CollectorException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>수집기가 알려 주는 알람 한 건. 시각은 수집기가 주는 초 단위 값을 시각으로 바꾼 것이다.</summary>
public sealed record AlarmInfo(
    int Id,
    string Device,
    string Kind,
    int Severity,
    string Message,
    DateTimeOffset RaisedAt,
    DateTimeOffset LastRaisedAt,
    DateTimeOffset? AckedAt,
    string? AckedBy,
    DateTimeOffset? ClearedAt,
    int RepeatCount,
    string State);

public sealed record AckResult(bool Ok, string? Reason);

/// <summary>
/// 수집기(Python)의 알람을 읽고 확인(ACK)하는 클라이언트. 외부 패키지 없이 기본 라이브러리만 쓴다.
///  - 알람 읽기: HTTP GET /api/alarms
///  - 알람 확인: WebSocket /ws 로 {"type":"ack","id":N,"by":"이름"} 를 보내고 ack_result를 기다린다
/// 수집기가 보내는 값은 믿지 않고 모양을 검사한다 (형식이 틀리면 CollectorException).
/// </summary>
public sealed class CollectorClient : IDisposable
{
    public const int MaxNameLength = 30;                    // 수집기가 받는 확인자 이름의 최대 길이
    private const int MaxResponseBytes = 2 * 1024 * 1024;   // 이보다 큰 응답은 받지 않는다

    private readonly Uri _baseUri;
    private readonly TimeSpan _timeout;
    private readonly HttpClient _http;

    public CollectorClient(Uri baseUri, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
    {
        if (baseUri.Scheme is not ("http" or "https"))
            throw new ArgumentException("수집기 주소는 http:// 또는 https:// 로 시작해야 합니다.", nameof(baseUri));
        _baseUri = baseUri;
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.MaxResponseContentBufferSize = MaxResponseBytes;
        _http.Timeout = Timeout.InfiniteTimeSpan;            // 제한 시간은 호출마다 직접 건다
    }

    public Uri BaseUri => _baseUri;

    // ---- 알람 읽기 -------------------------------------------------------------------------
    public async Task<IReadOnlyList<AlarmInfo>> GetOpenAlarmsAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        string body;
        try
        {
            using var response = await _http.GetAsync(new Uri(_baseUri, "/api/alarms?limit=50"), cts.Token);
            if (!response.IsSuccessStatusCode)
                throw new CollectorException($"수집기가 오류로 응답했습니다 (HTTP {(int)response.StatusCode}).");
            body = await response.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CollectorException($"수집기 응답 시간 초과 ({_timeout.TotalSeconds:0.#}초).");
        }
        catch (HttpRequestException e)
        {
            throw new CollectorException($"수집기에 접속하지 못했습니다: {e.Message}", e);
        }
        return ParseAlarms(body);
    }

    public static IReadOnlyList<AlarmInfo> ParseAlarms(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("alarms", out var list)
                || list.ValueKind != JsonValueKind.Array)
                throw new CollectorException("응답 형식이 올바르지 않습니다: 'alarms' 목록이 없습니다.");
            return list.EnumerateArray().Select(ParseAlarm).ToList();
        }
        catch (JsonException e)
        {
            throw new CollectorException($"응답이 JSON이 아닙니다: {e.Message}", e);
        }
    }

    private static AlarmInfo ParseAlarm(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object) throw Bad("알람 항목이 객체가 아닙니다");
        var raised = Time(a, "raised_at", required: true)!.Value;
        return new AlarmInfo(
            Int(a, "id"),
            Str(a, "device", required: true)!,
            Str(a, "kind", required: true)!,
            Int(a, "severity"),
            Str(a, "message", required: false) ?? "",
            raised,
            Time(a, "last_raised_at", required: false) ?? raised,
            Time(a, "acked_at", required: false),
            Str(a, "acked_by", required: false),
            Time(a, "cleared_at", required: false),
            a.TryGetProperty("repeat_count", out var rc) && rc.ValueKind == JsonValueKind.Number ? Math.Max(1, rc.GetInt32()) : 1,
            Str(a, "state", required: false) ?? "");
    }

    private static CollectorException Bad(string what) => new($"응답 형식이 올바르지 않습니다: {what}.");

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)
            ? i : throw Bad($"'{name}'이(가) 정수가 아닙니다");

    private static string? Str(JsonElement e, string name, bool required)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return required ? throw Bad($"'{name}'이(가) 없습니다") : null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : throw Bad($"'{name}'이(가) 글자가 아닙니다");
    }

    private static DateTimeOffset? Time(JsonElement e, string name, bool required)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return required ? throw Bad($"'{name}'이(가) 없습니다") : null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double seconds) || seconds < 0 || seconds > 4_102_444_800)
            throw Bad($"'{name}'이(가) 올바른 시각이 아닙니다");
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    }

    // ---- 알람 확인 -------------------------------------------------------------------------
    /// <summary>알람 하나를 확인한다. 설비가 아니라 수집기 쪽 기록이 바뀐다 (누가 확인했는지 이름이 남는다).</summary>
    public async Task<AckResult> AckAsync(int alarmId, string by, CancellationToken ct = default)
    {
        // 수집기가 거절할 값은 아예 보내지 않는다 (접속하기 전에 막는다)
        if (alarmId < 1) throw new ArgumentOutOfRangeException(nameof(alarmId), "알람 번호는 1 이상이어야 합니다.");
        if (string.IsNullOrWhiteSpace(by) || by.Length > MaxNameLength || by.Any(char.IsControl))
            throw new ArgumentException($"확인자 이름은 1~{MaxNameLength}자이고 제어 문자가 없어야 합니다.", nameof(by));

        var wsUri = new UriBuilder(_baseUri) { Scheme = _baseUri.Scheme == "https" ? "wss" : "ws", Path = "/ws", Query = "" }.Uri;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout + TimeSpan.FromSeconds(1));      // 접속 + 답을 기다리는 시간
        using var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(wsUri, cts.Token);
            var request = JsonSerializer.SerializeToUtf8Bytes(new { type = "ack", id = alarmId, by });
            await socket.SendAsync(request, WebSocketMessageType.Text, true, cts.Token);

            // 수집기는 확인 답 말고도 상태 메시지를 계속 보내므로, 내 요청에 대한 답이 올 때까지 읽는다
            while (true)
            {
                string? text = await ReceiveTextAsync(socket, cts.Token);
                if (text is null) throw new CollectorException("수집기가 답하기 전에 연결을 닫았습니다.");
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)) continue;
                switch (type.GetString())
                {
                    case "ack_result" when root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                                           && id.TryGetInt32(out int got) && got == alarmId:
                        bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                        string? reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                        return new AckResult(ok, reason);
                    case "error":
                        string message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                            ? m.GetString() ?? "" : "";
                        throw new CollectorException($"수집기가 명령을 거절했습니다: {message}");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CollectorException("수집기 응답 시간 초과 (알람 확인이 전달됐는지 알 수 없습니다).");
        }
        catch (WebSocketException e)
        {
            throw new CollectorException($"수집기에 접속하지 못했습니다: {e.Message}", e);
        }
        catch (JsonException e)
        {
            throw new CollectorException($"수집기가 보낸 메시지를 읽을 수 없습니다: {e.Message}", e);
        }
        finally
        {
            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception) { /* 닫는 중 오류는 무시 */ }
            }
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxResponseBytes) throw new CollectorException("수집기 메시지가 너무 큽니다.");
            if (result.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
    }

    public void Dispose() => _http.Dispose();
}
