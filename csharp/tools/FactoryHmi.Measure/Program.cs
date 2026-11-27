using System.Diagnostics;
using FactoryHmi.Measure;
using FactoryHmi.Modbus;
using FactoryHmi.Operations;

// 사용법: dotnet run --project tools/FactoryHmi.Measure -c Release [-- --only M3,M5] [--out 결과.md]
// 실제 Python 시뮬레이터를 직접 띄우고 끄면서 잰다 (빈 포트를 쓰고, 이 프로그램이 띄운 것만 끈다).

var argv = args.ToList();
string? only = argv.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault();
string? outPath = argv.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault();
var wanted = only?.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim().ToUpperInvariant()).ToHashSet();
bool Run(string id) => wanted is null || wanted.Contains(id);

var report = new Report();
report.Line($"실측 환경: {Environment.OSVersion.VersionString}, 논리 코어 {Environment.ProcessorCount}개, .NET {Environment.Version}, 같은 PC의 루프백, 측정 {DateTime.Now:yyyy-MM-dd HH:mm}");

var scenarios = new (string Id, Func<Report, Task> Run)[]
{
    ("M1", Scenarios.ReadLatency),
    ("M2", Scenarios.CommandRoundTrip),
    ("M3", Scenarios.EmergencyStopAll),
    ("M4", Scenarios.PowerOffDetectionAndRecovery),
    ("M5", Scenarios.HmiClosedSafeStop),
    ("M6", Scenarios.FaultInjection),
    ("M7", Scenarios.ConcurrentControl),
    ("M8", Scenarios.InvalidCommands),
    ("M9", Scenarios.Load),
};

foreach (var (id, run) in scenarios)
{
    if (!Run(id)) continue;
    var sw = Stopwatch.StartNew();
    try
    {
        await run(report);
    }
    catch (Exception e)
    {
        report.Line($"**{id} 실패**: {e.GetType().Name}: {e.Message}");
    }
    Console.WriteLine($"({id} 소요 {sw.Elapsed.TotalSeconds:F0}초)");
}

if (outPath is not null)
{
    await File.WriteAllTextAsync(outPath, report.ToString());
    Console.WriteLine($"\n결과를 저장했습니다: {outPath}");
}

return 0;

/// <summary>시나리오들. 각 시나리오는 시뮬레이터를 스스로 띄우고 끝나면 모두 끈다.</summary>
internal static class Scenarios
{
    // ---- M1: 정상 상태 읽기 지연 ---------------------------------------------------------------
    public static async Task ReadLatency(Report r)
    {
        r.Section("M1. 정상 상태의 읽기 지연 (레지스터 16개를 한 번에 읽는 요청, 연속 300번)");
        await using var sim = await Sim.StartAsync();
        await using var client = sim.NewClient();
        var eq = new EquipmentClient(client);
        await eq.ReadStatusAsync();                                      // 첫 접속은 제외
        var ms = new List<double>();
        for (int i = 0; i < 300; i++)
        {
            var sw = Stopwatch.StartNew();
            await eq.ReadStatusAsync();
            ms.Add(sw.Elapsed.TotalMilliseconds);
        }
        r.Line(Stats.Summary(ms));
    }

    // ---- M2: 명령 왕복 ---------------------------------------------------------------------------
    public static async Task CommandRoundTrip(Report r)
    {
        r.Section("M2. 명령 왕복 시간 (정지/시작 버튼을 눌러 설비가 받고, 화면이 바뀐 상태를 다시 읽을 때까지)");
        await using var sim = await Sim.StartAsync();
        await using var slot = Make.Slot(sim, "M");
        await slot.RefreshOnceAsync();
        var stop = new List<double>();
        var start = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            var sw = Stopwatch.StartNew();
            await slot.StopCommand.ExecuteAsync();
            stop.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            await slot.StartCommand.ExecuteAsync();
            start.Add(sw.Elapsed.TotalMilliseconds);
        }
        r.Line("정지: " + Stats.Summary(stop));
        r.Line("");
        r.Line("시작: " + Stats.Summary(start));
    }

    // ---- M3: 전체 비상정지 ---------------------------------------------------------------------------
    public static async Task EmergencyStopAll(Report r)
    {
        r.Section("M3. 전체 비상정지가 설비 6대에 닿는 시간");
        var sims = new List<Sim>();
        try
        {
            for (int i = 0; i < 6; i++) sims.Add(await Sim.StartAsync(seed: i + 1));
            var slots = sims.Select((s, i) => Make.Slot(s, $"ARM-0{i + 1}")).ToList();
            await using var fleet = new Fleet(slots);
            foreach (var s in slots) await s.RefreshOnceAsync();

            var totals = new List<double>();
            var lastSlot = new List<double>();
            var spread = new List<double>();
            int allStopped = 0;
            const int trials = 15;
            for (int t = 0; t < trials; t++)
            {
                foreach (var s in slots)
                {
                    await s.ResetCommand.ExecuteAsync();                  // 이미 비상정지가 아니면 설비가 거절한다 (무해)
                    await s.StartCommand.ExecuteAsync();
                }
                var done = new double[slots.Count];
                var sw = Stopwatch.StartNew();
                bool measuring = true;
                for (int i = 0; i < slots.Count; i++)
                {
                    int idx = i;
                    slots[i].PropertyChanged += (_, e) =>
                    {
                        if (measuring && e.PropertyName == nameof(EquipmentSlot.Message) && done[idx] == 0)
                            done[idx] = sw.Elapsed.TotalMilliseconds;
                    };
                }
                var results = await fleet.EmergencyStopAllAsync();
                measuring = false;
                totals.Add(sw.Elapsed.TotalMilliseconds);
                lastSlot.Add(done.Max());
                spread.Add(done.Max() - done.Min());
                foreach (var s in slots) await s.RefreshOnceAsync();
                if (results.All(x => x.Delivered) && slots.All(s => s.IsEmergencyStopped)) allStopped++;
            }
            r.Line($"버튼을 누른 순간부터 6대 모두 정지 응답을 받을 때까지: {Stats.Summary(totals)}");
            r.Line("");
            r.Line($"가장 먼저 닿은 설비와 가장 늦게 닿은 설비의 차이: {Stats.Summary(spread)}");
            r.Line("");
            r.Line($"6대 모두 비상정지 상태가 된 횟수: {allStopped}/{trials}");
        }
        finally
        {
            foreach (var s in sims) await s.DisposeAsync();
        }

        // 한 대의 응답이 아주 느려도 나머지에는 영향이 없는지
        r.Line("");
        r.Line("**한 대(ARM-06)의 응답이 1.5초 늦고 화면의 제한 시간은 1초일 때** (나머지 5대는 정상):");
        var sims2 = new List<Sim>();
        try
        {
            for (int i = 0; i < 5; i++) sims2.Add(await Sim.StartAsync(seed: i + 1));
            sims2.Add(await Sim.StartAsync(6, "--delay-ms", "1500"));
            var slots = sims2.Select((s, i) => Make.Slot(s, $"ARM-0{i + 1}", timeoutMs: 1000)).ToList();
            await using var fleet = new Fleet(slots);
            var done = new double[6];
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 6; i++)
            {
                int idx = i;
                slots[i].PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(EquipmentSlot.Message) && done[idx] == 0) done[idx] = sw.Elapsed.TotalMilliseconds;
                };
            }
            var results = await fleet.EmergencyStopAllAsync();
            double total = sw.Elapsed.TotalMilliseconds;
            r.Line("");
            r.Line($"- 정상 5대가 정지 응답을 받은 시간(가장 늦은 것): **{done.Take(5).Max():F0}ms** — 느린 한 대를 기다리지 않는다");
            r.Line($"- 느린 1대의 결과: 전달 {(results[5].Delivered ? "성공" : "실패")} (화면은 {done[5]:F0}ms 만에 포기), 전체 소요 {total:F0}ms");
            await Task.Delay(2500);                                       // 느린 설비가 뒤늦게라도 처리할 시간
            await using var probe = sims2[5].NewClient(3000);
            var late = await new EquipmentClient(probe).ReadStatusAsync();
            r.Line($"- 2.5초 뒤 느린 설비의 실제 상태: **{late.MachineState}** — 화면은 실패라고 했지만 설비는 뒤늦게 명령을 처리했다 " +
                   "(시간 초과가 \"안 갔다\"는 뜻이 아니라 \"모른다\"는 뜻인 이유)");
        }
        finally
        {
            foreach (var s in sims2) await s.DisposeAsync();
        }
    }

    // ---- M4: 전원 꺼짐 인지와 복구 -----------------------------------------------------------------------
    public static async Task PowerOffDetectionAndRecovery(Report r)
    {
        r.Section("M4. 설비 전원이 꺼졌을 때 화면이 알아채는 시간, 켜졌을 때 되돌아오는 시간");
        await using var sim = await Sim.StartAsync();
        // 실제 화면의 기본 설정(읽기 주기 500ms)과 같게 잰다
        await using var slot = Make.Slot(sim, "M", options: new SlotOptions { HeartbeatInterval = TimeSpan.Zero });
        slot.StartPolling();
        await Make.WaitAsync(() => slot.Link == LinkState.Online, "온라인");
        var rows = new List<string[]>();
        foreach (double extraOffSeconds in new[] { 0.0, 6.0 })
        {
            var detect = new List<double>();
            var recover = new List<double>();
            for (int t = 0; t < 3; t++)
            {
                var sw = Stopwatch.StartNew();
                sim.PowerOff();
                await Make.WaitAsync(() => slot.Link == LinkState.Offline, "끊김 표시", 30000);
                detect.Add(sw.Elapsed.TotalMilliseconds);
                await Task.Delay(TimeSpan.FromSeconds(extraOffSeconds));    // 끊김이 표시된 뒤에도 한참 꺼져 있는 경우
                await sim.StartProcessAsync();                              // 전원이 다시 켜지고 접속을 받을 수 있게 된 시점
                sw.Restart();
                await Make.WaitAsync(() => slot.Link == LinkState.Online, "온라인 복귀", 30000);
                recover.Add(sw.Elapsed.TotalMilliseconds);
            }
            rows.Add([extraOffSeconds == 0 ? "끊김 표시 직후 바로 켬" : $"끊김 표시 뒤 {extraOffSeconds:F0}초 더 꺼 둠",
                      $"평균 {detect.Average() / 1000:F1}초 (최대 {detect.Max() / 1000:F1}초)",
                      $"평균 {recover.Average() / 1000:F1}초 (최대 {recover.Max() / 1000:F1}초)"]);
        }
        r.Table(["상황", "전원이 꺼진 뒤 '통신 끊김' 표시까지", "설비가 다시 켜진 뒤 '온라인' 복귀까지"], rows);
        r.Line("끊김 표시는 접속을 실제로 시도한 실패가 연속 3번일 때 나타난다. 재접속은 1→2→4초 간격이라 그 3번에 약 3초가 든다. " +
               "복귀까지의 시간은 재접속 대기(최대 4초)가 어느 시점에서 끝나는지에 따라 0~4초 사이로 달라진다.");
    }

    // ---- M5: 운전 화면이 닫히면 설비가 스스로 정지 ------------------------------------------------------------
    public static async Task HmiClosedSafeStop(Report r)
    {
        r.Section("M5. 운전 화면이 갑자기 닫혔을 때 설비가 스스로 정지하는 시간");
        var stopAfter = new List<double>();
        for (int t = 0; t < 3; t++)
        {
            await using var sim = await Sim.StartAsync();
            var options = new SlotOptions { PollInterval = TimeSpan.FromMilliseconds(250), HeartbeatInterval = TimeSpan.FromSeconds(1) };
            var slot = Make.Slot(sim, "M", options: options);
            slot.StartPolling();
            await Make.WaitAsync(() => slot.Link == LinkState.Online && slot.HeartbeatOk == true, "온라인과 하트비트");
            await Task.Delay(2200);                                         // 하트비트를 몇 번 보낸 뒤
            Check(slot.StateText == "운전 중", "닫기 전에는 운전 중이어야 한다");

            var sw = Stopwatch.StartNew();
            await slot.DisposeAsync();                                      // 화면이 닫힌다 (하트비트가 멈춘다)
            await using var probeClient = sim.NewClient(500);
            var probe = new EquipmentClient(probeClient);
            while (true)
            {
                var s = await probe.ReadStatusAsync();
                if (s.MachineState == MachineState.Stopped && s.LastRejectReason == RejectReason.HeartbeatLost) break;
                if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("10초 안에 안전 정지하지 않았습니다.");
                await Task.Delay(50);
            }
            stopAfter.Add(sw.Elapsed.TotalMilliseconds);
        }
        r.Line("화면이 닫힌 뒤 설비가 정지 상태(사유: 하트비트 끊김)가 될 때까지: " + Stats.Summary(stopAfter));
        r.Line("");
        r.Line("설비의 감시 시간은 마지막 하트비트로부터 3초이고, 화면은 1초마다 보내므로 닫힌 시점에서 정지까지는 약 2~3.2초다.");
    }

    // ---- M6: 통신 장애 주입 ---------------------------------------------------------------------------------
    public static async Task FaultInjection(Report r)
    {
        r.Section("M6. 통신 장애를 일부러 넣었을 때 (읽기 주기 500ms로 15초, 화면의 제한 시간 1초)");
        var cases = new (string Name, string[] Extra)[]
        {
            ("정상", []),
            ("응답 300ms 지연", ["--delay-ms", "300"]),
            ("응답 800ms 지연", ["--delay-ms", "800"]),
            ("응답 1500ms 지연 (제한 시간 초과)", ["--delay-ms", "1500"]),
            ("3번째 요청마다 연결 끊김", ["--drop-every", "3"]),
            ("3번째 요청마다 깨진 응답", ["--garbage-every", "3"]),
        };
        var rows = new List<string[]>();
        foreach (var (name, extra) in cases)
        {
            await using var sim = await Sim.StartAsync(1, extra);
            await using var client = sim.NewClient(1000);
            var eq = new EquipmentClient(client);
            int ok = 0, timeout = 0, conn = 0, notSent = 0, proto = 0, other = 0, offlineEvents = 0;
            var clock = Stopwatch.StartNew();
            var next = TimeSpan.Zero;
            var lastSuccess = TimeSpan.Zero;
            var maxGap = TimeSpan.Zero;
            bool offline = false;
            int attempts = 0;
            var offlineAfter = new SlotOptions().OfflineAfter;                 // 화면 로직의 기준과 같다: 마지막 정상 응답 후 3초
            while (clock.Elapsed < TimeSpan.FromSeconds(15))
            {
                attempts++;
                try
                {
                    await eq.ReadStatusAsync();
                    ok++;
                    maxGap = TimeSpan.FromTicks(Math.Max(maxGap.Ticks, (clock.Elapsed - lastSuccess).Ticks));
                    lastSuccess = clock.Elapsed;
                    offline = false;
                }
                catch (ModbusException e)
                {
                    if (e.CommandNotSent) notSent++;
                    else if (e is ModbusTimeoutException) timeout++;
                    else if (e is ModbusConnectionException) conn++;
                    else if (e is ModbusProtocolException) proto++;
                    else other++;
                    var gap = clock.Elapsed - lastSuccess;
                    maxGap = TimeSpan.FromTicks(Math.Max(maxGap.Ticks, gap.Ticks));
                    if (!offline && gap >= offlineAfter)
                    {
                        offline = true;
                        offlineEvents++;                                       // 화면이 "통신 끊김"으로 바꾸는 순간
                    }
                }
                next += TimeSpan.FromMilliseconds(500);
                var delay = next - clock.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay); else next = clock.Elapsed;
            }
            rows.Add([name, attempts.ToString(), $"{100.0 * ok / attempts:F0}%", timeout.ToString(), conn.ToString(),
                      notSent.ToString(), proto.ToString(), $"{maxGap.TotalSeconds:F1}초", offlineEvents.ToString()]);
        }
        r.Table(["상황", "읽기 시도", "성공", "시간 초과", "연결 끊김", "재접속 대기(보내지 않음)", "깨진 응답", "정상 응답이 없던 최장 시간", "'통신 끊김' 표시 횟수"], rows);
        r.Line("'통신 끊김' 표시는 마지막 정상 응답으로부터 3초가 지나도록 응답이 없을 때 나타난다(화면 로직과 같은 기준으로 계산). " +
               "끊김이나 깨진 응답이 가끔 섞여도 재접속으로 3초 안에 회복되면 화면은 정상으로 남는다.");
    }

    // ---- M7: 동시 제어 ------------------------------------------------------------------------------------------
    public static async Task ConcurrentControl(Report r)
    {
        r.Section("M7. 운전 화면 두 대가 같은 설비를 동시에 제어할 때");
        await using var sim = await Sim.StartAsync();
        await using var a = Make.Slot(sim, "A");
        await using var b = Make.Slot(sim, "B");
        await a.RefreshOnceAsync();
        await b.RefreshOnceAsync();

        // (1) 한쪽은 비상정지, 다른 쪽은 시작을 연타
        int estopWins = 0;
        const int trials = 20;
        for (int t = 0; t < trials; t++)
        {
            await a.ResetCommand.ExecuteAsync();
            await a.StartCommand.ExecuteAsync();
            await Task.WhenAll(
                a.EmergencyStopCommand.ExecuteAsync(),
                Task.Run(async () => { for (int k = 0; k < 5; k++) await b.StartCommand.ExecuteAsync(); }));
            await a.RefreshOnceAsync();
            if (a.IsEmergencyStopped) estopWins++;
        }
        r.Line($"- 비상정지(A) 대 시작 연타(B) {trials}번: 마지막 상태가 비상정지인 횟수 **{estopWins}/{trials}** " +
               "(비상정지가 먼저 닿으면 이후 시작은 거절되고, 시작이 먼저 닿으면 곧바로 비상정지가 덮는다)");

        // (2) 속도를 동시에 서로 다른 값으로
        int bad = 0;
        var seen = new HashSet<int>();
        for (int t = 0; t < trials; t++)
        {
            a.SpeedInput = 500;
            await a.ApplySpeedCommand.ExecuteAsync();
            b.SpeedInput = 500;
            a.SpeedInput = 700;
            b.SpeedInput = 400;
            await Task.WhenAll(a.ApplySpeedCommand.ExecuteAsync(), b.ApplySpeedCommand.ExecuteAsync());
            await a.RefreshOnceAsync();
            int v = a.Status!.SpeedSetpoint;
            seen.Add(v);
            if (v is not (700 or 400)) bad++;
        }
        r.Line($"- 속도 700(A)과 400(B)을 동시에 {trials}번: 두 값이 아닌 엉뚱한 값이 된 횟수 **{bad}/{trials}** (나온 값: {string.Join(", ", seen.OrderBy(x => x))})");

        // (3) 정지/시작을 서로 번갈아 연타
        int errors = 0;
        foreach (var s in new[] { a, b })
            s.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(EquipmentSlot.Message) && ((EquipmentSlot)_!).Message?.Level == MessageLevel.Error)
                    Interlocked.Increment(ref errors);
            };
        await a.ResetCommand.ExecuteAsync();
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(
            Task.Run(async () => { for (int k = 0; k < 50; k++) { await a.StopCommand.ExecuteAsync(); await a.StartCommand.ExecuteAsync(); } }),
            Task.Run(async () => { for (int k = 0; k < 50; k++) { await b.StartCommand.ExecuteAsync(); await b.StopCommand.ExecuteAsync(); } }));
        r.Line($"- 두 화면이 정지/시작을 각각 100번씩 번갈아 연타(합계 {sw.Elapsed.TotalMilliseconds:F0}ms): 통신 오류·깨진 응답 **{errors}건**");
    }

    // ---- M8: 잘못된 명령 -------------------------------------------------------------------------------------------
    public static async Task InvalidCommands(Report r)
    {
        r.Section("M8. 잘못된 명령은 어떻게 막히나");
        var rows = new List<string[]>();
        await using var sim = await Sim.StartAsync();
        var op = new OperatorSession(OperatorSession.PinCheck("1234"));
        var admin = new OperatorSession(OperatorSession.PinCheck("1234"));
        admin.TryLoginAdmin("1234");
        await using var slotOp = Make.Slot(sim, "운전자", op);
        await using var slotAdmin = Make.Slot(sim, "관리자", admin);
        await slotOp.RefreshOnceAsync();
        await slotAdmin.RefreshOnceAsync();
        await using var raw = sim.NewClient();
        var eq = new EquipmentClient(raw);

        string Last(EquipmentSlot s) => s.Message?.Text ?? "(메시지 없음)";

        // 1. 운전자가 관리자 전용 조작
        bool canReset = slotOp.ResetCommand.CanExecute(null);
        await slotOp.RunCommandAsync("리셋", OperatorAction.Reset, () => Task.CompletedTask);
        rows.Add(["운전자가 리셋", $"버튼 {(canReset ? "활성" : "비활성")}, 실행 지점에서도 거절", Last(slotOp)]);

        // 2. 비상정지 중 시작
        await slotOp.EmergencyStopCommand.ExecuteAsync();
        await slotOp.StartCommand.ExecuteAsync();
        rows.Add(["비상정지 중 시작", "설비가 거절(인터록)", Last(slotOp)]);

        // 3. 비상정지가 아닌데 리셋: 먼저 정상으로 되돌린 뒤
        await slotAdmin.ResetCommand.ExecuteAsync();
        await slotAdmin.StartCommand.ExecuteAsync();
        await slotAdmin.ResetCommand.ExecuteAsync();
        rows.Add(["비상정지 상태가 아닌데 리셋", "설비가 거절", Last(slotAdmin)]);

        // 4. 속도를 한 번에 크게
        slotAdmin.SpeedInput = 800;
        await slotAdmin.ApplySpeedCommand.ExecuteAsync();           // 500 → 800 (+300, 허용)
        slotAdmin.SpeedInput = 400;
        await slotAdmin.ApplySpeedCommand.ExecuteAsync();           // 800 → 400 (−400, 거절)
        rows.Add(["속도를 한 번에 400 내리기", "설비가 거절", Last(slotAdmin)]);

        // 5~8. 모듈 수준의 잘못된 쓰기
        async Task<string> Raw(Func<Task> action)
        {
            try { await action(); return "받아들여짐(문제!)"; }
            catch (ModbusExceptionResponse e) { return e.Message; }
        }
        rows.Add(["속도 9000 직접 쓰기", "설비가 범위 밖으로 거절", await Raw(() => raw.WriteSingleRegisterAsync(Registers.SpeedSetpoint, 9000))]);
        rows.Add(["읽기 전용(온도) 레지스터에 쓰기", "설비가 거절", await Raw(() => raw.WriteSingleRegisterAsync(Registers.Temperature, 1))]);
        rows.Add(["없는 명령 코드(9) 쓰기", "설비가 범위 밖으로 거절", await Raw(() => raw.WriteSingleRegisterAsync(Registers.Command, 9))]);
        string multi = await Raw(() => raw.WriteMultipleRegistersAsync(Registers.Command, [(ushort)Command.EmergencyStop, 9000]));
        var afterMulti = await eq.ReadStatusAsync();
        rows.Add(["다중 쓰기 [비상정지, 속도 9000] (뒤 값이 틀림)", $"전부 거절, 앞 값도 적용 안 됨 (상태: {afterMulti.MachineState})", multi]);

        // 9. 수동 모드에서 시작
        await slotAdmin.ToggleModeCommand.ExecuteAsync();
        await slotAdmin.StartCommand.ExecuteAsync();
        rows.Add(["수동 모드에서 시작", "설비가 거절", Last(slotAdmin)]);
        await slotAdmin.ToggleModeCommand.ExecuteAsync();

        r.Table(["상황", "막은 곳", "화면·설비가 알려 준 내용"], rows);

        // 10. 과열 중 시작 (실제로 과열시켜서)
        r.Line("");
        r.Line("**과열 중 시작** (시뮬레이터를 빨리 달궈 80도를 넘기게 함):");
        await using var hot = await Sim.StartAsync(2, "--heat-rate", "8");
        await using var hotSlot = Make.Slot(hot, "과열", admin);
        hotSlot.StartPolling();
        var t0 = Stopwatch.StartNew();
        await Make.WaitAsync(() => hotSlot.Tone == Tone.Fault, "과열 이상", 60000);
        double toFault = t0.Elapsed.TotalSeconds;
        await hotSlot.StartCommand.ExecuteAsync();
        r.Line("");
        r.Line($"- {toFault:F0}초 만에 화면이 \"{hotSlot.StateText}\"로 바뀜, 시작을 누르면: {Last(hotSlot)}");
    }

    // ---- M9: 부하 ----------------------------------------------------------------------------------------------------------
    public static async Task Load(Report r)
    {
        r.Section("M9. 설비 대수에 따른 운전 화면 로직의 부하 (읽기 500ms + 하트비트 1초, 20초)");
        var rows = new List<string[]>();
        foreach (int count in new[] { 6, 30 })
        {
            var sims = new List<Sim>();
            try
            {
                var started = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Sim.StartAsync(i + 1)));
                sims.AddRange(started);
                var session = OperatorSession.Unrestricted();
                var slots = sims.Select((s, i) => new EquipmentSlot($"ARM-{i + 1:00}", s.NewClient(1000),
                    new SlotOptions(), session)).ToList();
                await using var fleet = new Fleet(slots, session);
                int refreshes = 0;
                foreach (var s in slots)
                    s.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EquipmentSlot.Status)) Interlocked.Increment(ref refreshes); };
                fleet.StartPolling();
                await Make.WaitAsync(() => fleet.OnlineCount == count, $"{count}대 온라인", 30000);

                var proc = Process.GetCurrentProcess();
                var cpu0 = proc.TotalProcessorTime;
                int r0 = Volatile.Read(ref refreshes);
                var sw = Stopwatch.StartNew();
                await Task.Delay(TimeSpan.FromSeconds(20));
                proc.Refresh();
                double wall = sw.Elapsed.TotalSeconds;
                double cpuSec = (proc.TotalProcessorTime - cpu0).TotalSeconds;
                int reads = Volatile.Read(ref refreshes) - r0;
                int hbOk = slots.Count(s => s.HeartbeatOk == true);
                rows.Add([count.ToString(), $"{100 * cpuSec / wall / Environment.ProcessorCount:F2}%",
                          $"{100 * cpuSec / wall:F2}% (CPU 시간 {cpuSec * 1000:F0}ms / 20초)", $"{proc.WorkingSet64 / 1024.0 / 1024.0:F0}MB",
                          $"{reads / wall:F1}/초 (기대 {count * 2.0:F0})", $"{fleet.OnlineCount}/{count}", $"{hbOk}/{count}"]);
            }
            finally
            {
                foreach (var s in sims) await s.DisposeAsync();
            }
        }
        r.Table(["설비 수", "CPU (전체 코어 대비)", "CPU (1코어 대비)", "메모리", "읽기 처리량", "온라인", "하트비트 정상"], rows);
        r.Line("이 프로그램(운전 화면 로직) 프로세스만 잰 값이다. 시뮬레이터(Python) 프로세스의 부하는 포함하지 않는다.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
