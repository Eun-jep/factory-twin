using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>C# 화면이 실제 Python 수집기와 알람을 주고받는지: 실제 알람, 한글 이름으로 확인, 중복 확인, 수집기 종료.</summary>
public sealed class CollectorIntegrationTests
{
    private static async Task<(CollectorProcess Collector, AlarmFeed Feed, AuditLog Audit, TempDir Dir)> StartAsync(string userName)
    {
        var collector = await CollectorProcess.StartAsync();
        var dir = new TempDir();
        var audit = AuditLog.Open(dir.File("audit.jsonl"));
        var session = new OperatorSession(OperatorSession.PinCheck("1234")) { Name = userName };
        var feed = new AlarmFeed(new CollectorClient(collector.BaseUri, TimeSpan.FromSeconds(2)), session, audit, TimeSpan.FromMilliseconds(200));
        return (collector, feed, audit, dir);
    }

    [Test(Integration = true)]
    public async Task Real_comm_lost_alarm_is_shown_and_acknowledged_with_a_korean_name()
    {
        var (collector, feed, audit, dir) = await StartAsync("홍길동");
        await using var _c = collector;
        await using var _f = feed;
        using var _d = dir;

        // 닫힌 포트의 설비를 읽는 수집기는 몇 초 안에 통신 끊김(COMM_LOST, P1) 알람을 만든다
        AlarmRow? row = null;
        await Wait.UntilAsync(() =>
        {
            feed.RefreshOnceAsync().GetAwaiter().GetResult();
            row = feed.Rows.FirstOrDefault(r => r.Info.Kind == "COMM_LOST");
            return row is not null;
        }, "통신 끊김 알람이 생김", 25000);

        Check.Equal("P1", row!.SeverityText);
        Check.Equal("ARM-01", row.Device);
        Check.Equal("통신 끊김", row.KindText);
        Check.True(row.CanAck);
        Check.True(feed.Connected == true);

        await row.AckCommand.ExecuteAsync();

        Check.False(row.CanAck, "확인한 알람은 다시 확인할 수 없다");
        Check.Equal("확인: 홍길동", row.AckedByText);

        // 수집기 쪽 기록에 한글 이름이 깨지지 않고 남았는지 직접 읽어 본다
        using var direct = new CollectorClient(collector.BaseUri);
        var onServer = (await direct.GetOpenAlarmsAsync()).Single(a => a.Id == row.Id);
        Check.Equal("홍길동", onServer.AckedBy, "수집기 DB에 확인자 이름이 그대로 남는다");
        Check.True(onServer.AckedAt is not null);

        var record = audit.ReadRecent(10).Single();
        Check.Equal(AuditOutcome.Success, record.Outcome);
        Check.Equal("알람 확인", record.Action);
        Check.Equal("ARM-01", record.Equipment);
    }

    [Test(Integration = true)]
    public async Task Second_ack_of_the_same_alarm_is_refused_by_the_real_collector()
    {
        var (collector, feed, audit, dir) = await StartAsync("김철수");
        await using var _c = collector;
        await using var _f = feed;
        using var _d = dir;
        AlarmRow? row = null;
        await Wait.UntilAsync(() =>
        {
            feed.RefreshOnceAsync().GetAwaiter().GetResult();
            row = feed.Rows.FirstOrDefault();
            return row is not null;
        }, "알람이 생김", 25000);

        await feed.AckAsync(row!);                                       // 처음: 성공
        using var direct = new CollectorClient(collector.BaseUri);
        var second = await direct.AckAsync(row!.Id, "다른사람");          // 같은 알람을 다시 확인

        Check.False(second.Ok);
        Check.Equal("이미 확인된 알람입니다", second.Reason);
        var onServer = (await direct.GetOpenAlarmsAsync()).Single(a => a.Id == row.Id);
        Check.Equal("김철수", onServer.AckedBy, "먼저 확인한 사람이 그대로 남는다 (덮어써지지 않는다)");
    }

    [Test(Integration = true)]
    public async Task Unknown_alarm_number_is_reported_by_the_real_collector()
    {
        var (collector, feed, audit, dir) = await StartAsync("홍길동");
        await using var _c = collector;
        await using var _f = feed;
        using var _d = dir;
        using var direct = new CollectorClient(collector.BaseUri);

        var result = await direct.AckAsync(99999, "홍길동");

        Check.False(result.Ok);
        Check.Equal("없는 알람입니다", result.Reason);
    }

    [Test(Integration = true)]
    public async Task Collector_shutdown_keeps_the_last_alarms_and_marks_them_stale()
    {
        var (collector, feed, audit, dir) = await StartAsync("홍길동");
        await using var _f = feed;
        using var _d = dir;
        await Wait.UntilAsync(() =>
        {
            feed.RefreshOnceAsync().GetAwaiter().GetResult();
            return feed.Rows.Count > 0;
        }, "알람이 생김", 25000);

        await collector.DisposeAsync();                                   // 수집기가 꺼짐
        await feed.RefreshOnceAsync();

        Check.True(feed.Connected == false);
        Check.True(feed.StatusText.Contains("오래된 것"), feed.StatusText);
        Check.True(feed.Rows.Count > 0, "수집기가 꺼졌다고 알람이 사라진 것처럼 보이면 안 된다");
    }
}
