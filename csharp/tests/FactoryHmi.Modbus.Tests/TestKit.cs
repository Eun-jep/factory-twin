using System.Diagnostics;
using System.Reflection;

namespace FactoryHmi.Modbus.Tests;

/// <summary>시험 메서드 표시. Integration = 실제 Python 시뮬레이터를 띄우는 시험.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute
{
    public bool Integration { get; init; }
}

public sealed class AssertionFailedException(string message) : Exception(message);

public static class Check
{
    public static void True(bool condition, string message = "참이어야 합니다")
    {
        if (!condition) throw new AssertionFailedException(message);
    }

    public static void False(bool condition, string message = "거짓이어야 합니다") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string? what = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionFailedException($"{what ?? "값"}: 기대 {Show(expected)}, 실제 {Show(actual)}");
    }

    public static void Bytes(byte[] expected, byte[]? actual, string? what = null)
    {
        if (actual is null || !expected.AsSpan().SequenceEqual(actual))
            throw new AssertionFailedException(
                $"{what ?? "바이트"}: 기대 {Convert.ToHexString(expected)}, 실제 {(actual is null ? "null" : Convert.ToHexString(actual))}");
    }

    public static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string? what = null)
    {
        var e = expected.ToArray();
        var a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new AssertionFailedException($"{what ?? "목록"}: 기대 [{string.Join(", ", e)}], 실제 [{string.Join(", ", a)}]");
    }

    /// <summary>정확히 T 형식(또는 그 자식)의 예외가 나야 한다.</summary>
    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T e)
        {
            return e;
        }
        catch (Exception e)
        {
            throw new AssertionFailedException($"{typeof(T).Name} 예외를 기대했지만 {e.GetType().Name}: {e.Message}");
        }
        throw new AssertionFailedException($"{typeof(T).Name} 예외를 기대했지만 아무 예외도 나지 않았습니다");
    }

    public static T Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T e)
        {
            return e;
        }
        catch (Exception e)
        {
            throw new AssertionFailedException($"{typeof(T).Name} 예외를 기대했지만 {e.GetType().Name}: {e.Message}");
        }
        throw new AssertionFailedException($"{typeof(T).Name} 예외를 기대했지만 아무 예외도 나지 않았습니다");
    }

    private static string Show<T>(T v) => v is null ? "null" : v.ToString() ?? "";
}

public static class Wait
{
    /// <summary>조건이 참이 될 때까지 기다린다. 시간 안에 안 되면 시험을 실패시킨다.</summary>
    public static Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 3000) =>
        UntilAsync(condition, () => what, timeoutMs);

    /// <summary>실패했을 때 그 시점의 상태를 함께 알려 주려고, 설명을 실패 시점에 만든다.</summary>
    public static async Task UntilAsync(Func<bool> condition, Func<string> what, int timeoutMs = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new AssertionFailedException($"{timeoutMs} ms 안에 이루어지지 않았습니다: {what()}");
            await Task.Delay(5);
        }
    }
}

/// <summary>현재 시각을 시험이 직접 움직이는 시계 (재접속 대기 시간을 실제로 기다리지 않고 시험하기 위해).</summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public static class TestRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        bool skipIntegration = args.Contains("--no-integration");
        string? filter = args.SkipWhile(a => a != "--filter").Skip(1).FirstOrDefault();

        var tests = typeof(TestRunner).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Select(m => (Type: t, Method: m, Attr: m.GetCustomAttribute<TestAttribute>()))
                .Where(x => x.Attr is not null))
            .Where(x => !(skipIntegration && x.Attr!.Integration))
            .Where(x => filter is null || $"{x.Type.Name}.{x.Method.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Attr!.Integration).ThenBy(x => x.Type.Name).ThenBy(x => x.Method.MetadataToken)
            .ToList();

        int passed = 0;
        var failures = new List<string>();
        var total = Stopwatch.StartNew();
        foreach (var (type, method, _) in tests)
        {
            string name = $"{type.Name}.{method.Name}";
            var sw = Stopwatch.StartNew();
            try
            {
                object instance = Activator.CreateInstance(type)!;
                var run = Task.Run(async () =>
                {
                    try
                    {
                        if (method.Invoke(instance, null) is Task t) await t;
                    }
                    catch (TargetInvocationException e) when (e.InnerException is not null)
                    {
                        throw e.InnerException;
                    }
                });
                if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30))) != run)
                    throw new AssertionFailedException("30초 안에 끝나지 않았습니다(멈춤)");
                await run;
                passed++;
                Console.WriteLine($"  통과  {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception e)
            {
                failures.Add($"{name}: {e.GetType().Name}: {e.Message}");
                Console.WriteLine($"  실패  {name}: {e.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"시험 {tests.Count}개 중 통과 {passed}, 실패 {failures.Count} ({total.Elapsed.TotalSeconds:F1}초)");
        foreach (var f in failures) Console.WriteLine($" - {f}");
        return failures.Count == 0 ? 0 : 1;
    }
}
