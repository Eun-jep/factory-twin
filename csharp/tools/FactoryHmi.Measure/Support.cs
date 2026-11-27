using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FactoryHmi.Modbus;
using FactoryHmi.Operations;

namespace FactoryHmi.Measure;

/// <summary>실측 중 직접 띄운 Python 시뮬레이터 1대. 끄고 같은 포트로 다시 켤 수 있다. 내가 띄운 것만 다룬다.</summary>
public sealed class Sim : IAsyncDisposable
{
    private Process? _process;
    private readonly string[] _extra;
    private readonly int _seed;

    private Sim(int port, int seed, string[] extra)
    {
        Port = port;
        _seed = seed;
        _extra = extra;
    }

    public int Port { get; }
    public bool Running => _process is { HasExited: false };

    public static async Task<Sim> StartAsync(int seed = 1, params string[] extra)
    {
        var sim = new Sim(UnusedPort(), seed, extra);
        await sim.StartProcessAsync();
        return sim;
    }

    public async Task StartProcessAsync()
    {
        string script = FindUp("simulator", "modbus_sim.py");
        var info = new ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-X", "utf8", script, "--name", "M", "--port", Port.ToString(), "--seed", _seed.ToString() })
            info.ArgumentList.Add(a);
        foreach (var a in _extra) info.ArgumentList.Add(a);
        var p = Process.Start(info) ?? throw new InvalidOperationException("python을 시작하지 못했습니다.");
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _process = p;

        var end = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < end)
        {
            if (p.HasExited) throw new InvalidOperationException("시뮬레이터가 바로 종료되었습니다.");
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync("127.0.0.1", Port, new CancellationTokenSource(300).Token);
                return;
            }
            catch (Exception) { await Task.Delay(50); }
        }
        throw new TimeoutException("시뮬레이터가 10초 안에 준비되지 않았습니다.");
    }

    /// <summary>전원을 끈다 (프로세스를 강제로 끝낸다).</summary>
    public void PowerOff()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(true);
            _process?.WaitForExit(2000);
        }
        catch (Exception) { /* 이미 끝남 */ }
    }

    public ModbusTcpClient NewClient(int timeoutMs = 1000) =>
        new("127.0.0.1", Port, TimeSpan.FromMilliseconds(timeoutMs));

    public ValueTask DisposeAsync()
    {
        PowerOff();
        _process?.Dispose();
        return ValueTask.CompletedTask;
    }

    public static int UnusedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string FindUp(string folder, string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string c = Path.Combine(dir.FullName, folder, file);
            if (File.Exists(c)) return c;
        }
        throw new FileNotFoundException($"{folder}/{file}를 찾지 못했습니다.");
    }
}

/// <summary>간단한 통계.</summary>
public static class Stats
{
    public static string Summary(IReadOnlyList<double> values, string unit = "ms")
    {
        if (values.Count == 0) return "측정 없음";
        var s = values.OrderBy(x => x).ToList();
        double p95 = s[Math.Min(s.Count - 1, (int)Math.Ceiling(s.Count * 0.95) - 1)];
        string f = s[^1] < 10 ? "F2" : "F0";             // 작은 값은 소수점 둘째 자리까지 보여 구분한다
        return $"평균 {s.Average().ToString(f)}{unit} · 중앙값 {s[s.Count / 2].ToString(f)}{unit} · p95 {p95.ToString(f)}{unit} · 최대 {s[^1].ToString(f)}{unit} (n={s.Count})";
    }
}

/// <summary>마크다운 보고서 모으기.</summary>
public sealed class Report
{
    private readonly StringBuilder _sb = new();

    public void Section(string title)
    {
        _sb.AppendLine().AppendLine($"### {title}").AppendLine();
        Console.WriteLine($"\n=== {title} ===");
    }

    public void Line(string text)
    {
        _sb.AppendLine(text);
        Console.WriteLine(text);
    }

    public void Table(string[] header, IEnumerable<string[]> rows)
    {
        Line("| " + string.Join(" | ", header) + " |");
        Line("|" + string.Join("|", header.Select(_ => "---")) + "|");
        foreach (var r in rows) Line("| " + string.Join(" | ", r.Select(c => c.Replace("|", "\\|").Replace("\n", " "))) + " |");
        _sb.AppendLine();
    }

    public override string ToString() => _sb.ToString();
}

public static class Make
{
    /// <summary>시뮬레이터 하나에 붙는 슬롯. 하트비트는 꺼 둔다(해당 시나리오에서만 켠다).</summary>
    public static EquipmentSlot Slot(Sim sim, string name, OperatorSession? session = null, SlotOptions? options = null,
                                     AuditLog? audit = null, int timeoutMs = 1000) =>
        new(name, sim.NewClient(timeoutMs),
            options ?? new SlotOptions { PollInterval = TimeSpan.FromMilliseconds(250), HeartbeatInterval = TimeSpan.Zero },
            session ?? OperatorSession.Unrestricted(), audit);

    public static async Task WaitAsync(Func<bool> condition, string what, int timeoutMs = 15000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException($"{timeoutMs} ms 안에 이루어지지 않았습니다: {what}");
            await Task.Delay(5);
        }
    }
}
