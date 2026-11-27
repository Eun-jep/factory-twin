using System.Diagnostics;

namespace FactoryHmi.Modbus.Tests;

/// <summary>시험이 직접 띄우고 끄는 실제 Python 시뮬레이터 1대. 다른 사람이 쓰는 포트에는 붙지 않는다(빈 포트를 새로 받는다).</summary>
public sealed class SimProcess : IAsyncDisposable
{
    private readonly Process _process;

    private SimProcess(Process process, int port)
    {
        _process = process;
        Port = port;
    }

    public int Port { get; }

    public static async Task<SimProcess> StartAsync(int? port = null, params string[] extraArgs)
    {
        string script = FindSimulatorScript();
        int p = port ?? FakeModbusServer.UnusedPort();
        var info = new ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-X", "utf8", script, "--name", "IT", "--port", p.ToString(), "--seed", "1" })
            info.ArgumentList.Add(arg);
        foreach (var arg in extraArgs)
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException("python을 시작하지 못했습니다.");
        process.OutputDataReceived += (_, _) => { };      // 출력 버퍼가 차서 멈추는 일을 막으려고 비워 준다
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // 접속이 될 때까지 기다린다
        var end = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < end)
        {
            if (process.HasExited)
                throw new InvalidOperationException("시뮬레이터가 바로 종료되었습니다(포트 사용 중일 수 있음).");
            try
            {
                using var probe = new System.Net.Sockets.TcpClient();
                await probe.ConnectAsync("127.0.0.1", p, new CancellationTokenSource(300).Token);
                return new SimProcess(process, p);
            }
            catch (Exception)
            {
                await Task.Delay(50);
            }
        }
        process.Kill(true);
        throw new TimeoutException("시뮬레이터가 10초 안에 준비되지 않았습니다.");
    }

    private static string FindSimulatorScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "simulator", "modbus_sim.py");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("simulator/modbus_sim.py를 찾지 못했습니다.");
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(true);
            _process.WaitForExit(2000);
        }
        catch (Exception)
        {
            // 이미 끝난 프로세스
        }
        _process.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 시험이 직접 띄우고 끄는 실제 Python 수집기 1대. 닫혀 있는 포트의 설비 1대를 읽도록 해서
/// (아무도 듣지 않는 포트) 통신 끊김 알람(COMM_LOST)이 실제로 생기게 한다.
/// </summary>
public sealed class CollectorProcess : IAsyncDisposable
{
    private readonly Process _process;

    private CollectorProcess(Process process, int port)
    {
        _process = process;
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
    }

    public Uri BaseUri { get; }

    public static async Task<CollectorProcess> StartAsync()
    {
        string root = FindRepoRoot();
        int webPort = FakeModbusServer.UnusedPort();
        int deadPort = FakeModbusServer.UnusedPort();
        var info = new ProcessStartInfo("python")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-X", "utf8", "-m", "collector", "--devices", $"ARM-01:127.0.0.1:{deadPort}", "--db", ":memory:",
            "--web-port", webPort.ToString(), "--backoff-max", "1", "--interval", "0.3",
        })
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException("python을 시작하지 못했습니다.");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var end = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < end)
        {
            if (process.HasExited) throw new InvalidOperationException("수집기가 바로 종료되었습니다.");
            try
            {
                using var probe = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
                using var r = await probe.GetAsync(new Uri($"http://127.0.0.1:{webPort}/api/alarms"));
                if (r.IsSuccessStatusCode) return new CollectorProcess(process, webPort);
            }
            catch (Exception)
            {
                await Task.Delay(100);
            }
        }
        process.Kill(true);
        throw new TimeoutException("수집기가 15초 안에 준비되지 않았습니다.");
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "collector", "__main__.py"))) return dir.FullName;
        throw new FileNotFoundException("collector/__main__.py를 찾지 못했습니다.");
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(true);
            _process.WaitForExit(2000);
        }
        catch (Exception) { /* 이미 끝난 프로세스 */ }
        _process.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>C#이 실제 Python 시뮬레이터와 Modbus TCP로 통신해, 읽기·쓰기·인터록·하트비트가 끝에서 끝까지 되는지 본다.</summary>
public sealed class IntegrationTests
{
    private static ModbusTcpClient NewClient(SimProcess sim, int timeoutMs = 1000) =>
        new("127.0.0.1", sim.Port, TimeSpan.FromMilliseconds(timeoutMs));

    [Test(Integration = true)]
    public async Task Reads_real_simulator_status()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);

        var s = await new EquipmentClient(modbus).ReadStatusAsync();

        Check.Equal(Health.Normal, s.Health);
        Check.Equal(OperatingMode.Auto, s.Mode);
        Check.Equal(500, s.SpeedSetpoint);
        Check.Equal(RejectReason.None, s.LastRejectReason);
        Check.True(s.TemperatureCelsius is >= 35 and < 65, $"온도 {s.TemperatureCelsius}");
        Check.True(s.Joint1Degrees is >= 50 and <= 130, $"관절1 {s.Joint1Degrees}");
    }

    [Test(Integration = true)]
    public async Task Emergency_stop_then_interlock_then_reset_then_start()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        await eq.EmergencyStopAsync();
        var stopped = await eq.ReadStatusAsync();
        Check.Equal(0, stopped.ConveyorSpeed, "비상정지 중 컨베이어는 0");
        Check.Equal(RobotPhase.Idle, stopped.Phase);
        Check.Equal(MachineState.EmergencyStop, stopped.MachineState, "설비가 비상정지 상태를 직접 알려 준다");

        var refused = await Check.ThrowsAsync<CommandRejectedException>(() => eq.StartAsync());
        Check.Equal(RejectReason.EmergencyStopActive, refused.Reason);
        Check.Equal(RejectReason.EmergencyStopActive, (await eq.ReadStatusAsync()).LastRejectReason, "사유가 레지스터 13에도 남는다");

        await eq.ResetAsync();
        await eq.StartAsync();                                              // 리셋 뒤에는 시작할 수 있다
        var running = await eq.ReadStatusAsync();
        Check.Equal(500, running.ConveyorSpeed);
        Check.Equal(MachineState.Running, running.MachineState);
        Check.Equal(RejectReason.None, running.LastRejectReason, "성공한 명령은 거절 사유를 지운다");
    }

    [Test(Integration = true)]
    public async Task Reset_without_emergency_stop_is_refused()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => new EquipmentClient(modbus).ResetAsync());

        Check.Equal(RejectReason.NotInEmergencyStop, e.Reason);
    }

    [Test(Integration = true)]
    public async Task Speed_setpoint_and_step_limit()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        await eq.SetSpeedAsync(700);
        var s = await eq.ReadStatusAsync();
        Check.Equal(700, s.SpeedSetpoint);
        Check.Equal(700, s.ConveyorSpeed);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => eq.SetSpeedAsync(100));   // 700 -> 100 = -600
        Check.Equal(RejectReason.SpeedStepTooLarge, e.Reason);
        Check.Equal(700, (await eq.ReadStatusAsync()).SpeedSetpoint, "거절되면 값이 바뀌지 않는다");
    }

    [Test(Integration = true)]
    public async Task Value_out_of_range_and_read_only_address_come_back_as_modbus_exceptions()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);

        var range = await Check.ThrowsAsync<ModbusExceptionResponse>(
            () => modbus.WriteSingleRegisterAsync(Registers.SpeedSetpoint, 9000));
        Check.Equal((byte)0x03, range.Code);
        var readOnly = await Check.ThrowsAsync<ModbusExceptionResponse>(
            () => modbus.WriteSingleRegisterAsync(Registers.Temperature, 1));
        Check.Equal((byte)0x02, readOnly.Code);
        Check.True(modbus.Connected, "예외 응답 뒤에도 연결 유지");
        Check.Equal(Health.Normal, (await new EquipmentClient(modbus).ReadStatusAsync()).Health);
    }

    [Test(Integration = true)]
    public async Task Manual_mode_refuses_start()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        await eq.SetModeAsync(OperatingMode.Manual);

        var e = await Check.ThrowsAsync<CommandRejectedException>(() => eq.StartAsync());
        Check.Equal(RejectReason.ManualMode, e.Reason);
        Check.Equal(OperatingMode.Manual, (await eq.ReadStatusAsync()).Mode);
    }

    [Test(Integration = true)]
    public async Task Write_multiple_validates_everything_first()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        await modbus.WriteMultipleRegistersAsync(Registers.SpeedSetpoint, [600, 0]);          // 속도 600, 자동 모드
        Check.Equal(600, (await eq.ReadStatusAsync()).SpeedSetpoint);

        // 비상정지(정상 값) + 속도 9000(범위 밖): 앞 값도 적용되면 안 된다
        var e = await Check.ThrowsAsync<ModbusExceptionResponse>(
            () => modbus.WriteMultipleRegistersAsync(Registers.Command, [(ushort)Command.EmergencyStop, 9000]));
        Check.Equal((byte)0x03, e.Code);
        Check.Equal(600, (await eq.ReadStatusAsync()).ConveyorSpeed, "비상정지가 적용되지 않았다면 컨베이어는 계속 돈다");
    }

    [Test(Integration = true)]
    public async Task Silent_hmi_makes_equipment_stop_safely_and_it_must_be_restarted()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        await eq.SendHeartbeatAsync(1);                   // 감시 시작
        await Task.Delay(TimeSpan.FromSeconds(4.5));      // 이후 하트비트를 보내지 않는다 (HMI가 멈춘 것)

        var s = await eq.ReadStatusAsync();
        Check.Equal(RejectReason.HeartbeatLost, s.LastRejectReason, "하트비트 끊김이 기록되어야 한다");
        Check.Equal(RobotPhase.Idle, s.Phase);
        var refused = await Check.ThrowsAsync<CommandRejectedException>(() => eq.StartAsync());
        Check.Equal(RejectReason.HeartbeatLost, refused.Reason);

        await eq.SendHeartbeatAsync(2);                   // 살아났다
        await eq.StartAsync();                            // 이제 시작 명령이 받아들여진다
    }

    [Test(Integration = true)]
    public async Task Changing_heartbeat_keeps_equipment_running()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var modbus = NewClient(sim);
        var eq = new EquipmentClient(modbus);

        for (ushort beat = 1; beat <= 8; beat++)
        {
            await eq.SendHeartbeatAsync(beat);
            await Task.Delay(500);
        }

        var s = await eq.ReadStatusAsync();
        Check.Equal(RejectReason.None, s.LastRejectReason);
        Check.Equal((ushort)8, s.Heartbeat);
        Check.Equal(500, s.ConveyorSpeed);
    }

    [Test(Integration = true)]
    public async Task Two_clients_control_the_same_machine()
    {
        await using var sim = await SimProcess.StartAsync();
        await using var a = NewClient(sim);
        await using var b = NewClient(sim);

        await new EquipmentClient(a).SetSpeedAsync(650);

        Check.Equal(650, (await new EquipmentClient(b).ReadStatusAsync()).SpeedSetpoint);
    }

    [Test(Integration = true)]
    public async Task Survives_simulator_power_cycle()
    {
        var sim = await SimProcess.StartAsync();
        int port = sim.Port;
        var time = new ManualTimeProvider();
        await using var modbus = new ModbusTcpClient("127.0.0.1", port, TimeSpan.FromMilliseconds(800), 1, null, time);
        var eq = new EquipmentClient(modbus);
        await eq.ReadStatusAsync();

        await sim.DisposeAsync();                                          // 설비 전원 꺼짐
        await Check.ThrowsAsync<ModbusException>(() => eq.ReadStatusAsync());
        Check.False(modbus.Connected);

        await using var again = await SimProcess.StartAsync(port);         // 같은 포트로 설비가 다시 켜짐
        time.Advance(TimeSpan.FromSeconds(5));                             // 재접속 대기 시간이 지남
        var s = await eq.ReadStatusAsync();
        Check.Equal(Health.Normal, s.Health);
        Check.True(modbus.Connected);
    }
}
