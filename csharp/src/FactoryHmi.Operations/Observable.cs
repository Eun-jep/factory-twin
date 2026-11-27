using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace FactoryHmi.Operations;

/// <summary>화면이 값 변화를 알 수 있게 해 주는 기본 클래스 (MVVM의 INotifyPropertyChanged).</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>
/// 버튼에 연결하는 비동기 명령. 실행 중에는 다시 실행되지 않아(두 번 눌러도 한 번만) 같은 명령이 두 번 나가는 일을 막는다.
/// 예외는 호출한 쪽(버튼)으로 새지 않고 onError로 넘긴다 — 화면이 죽으면 운전자가 설비를 못 끈다.
/// </summary>
public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool> _canExecute;
    private readonly Action<Exception> _onError;
    private readonly bool _blockWhileRunning;
    private readonly SynchronizationContext? _context;
    private int _running;

    public AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null,
                        bool blockWhileRunning = true)
    {
        _execute = execute;
        _canExecute = canExecute ?? (() => true);
        _onError = onError ?? (_ => { });
        _blockWhileRunning = blockWhileRunning;
        _context = SynchronizationContext.Current;      // 화면 스레드에서 만들어지면 그 스레드를 기억한다
    }

    public event EventHandler? CanExecuteChanged;

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    public bool CanExecute(object? parameter) => _canExecute() && !(_blockWhileRunning && IsRunning);

    public async void Execute(object? parameter) => await ExecuteAsync();

    /// <summary>시험이 끝날 때까지 기다릴 수 있도록 Task를 돌려주는 실행.</summary>
    public async Task ExecuteAsync()
    {
        if (!CanExecute(null)) return;
        if (_blockWhileRunning && Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        if (!_blockWhileRunning) Interlocked.Increment(ref _running);
        RaiseCanExecuteChanged();
        try
        {
            await _execute();
        }
        catch (Exception e)
        {
            _onError(e);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 버튼에 "활성 상태가 바뀌었다"고 알린다. 버튼은 화면(UI) 스레드에서만 고칠 수 있는데 상태는 읽기 루프(다른 스레드)에서
    /// 바뀌므로, 만들어진 스레드가 있으면 거기로 옮겨서 알린다. 그러지 않으면 버튼이 갱신되지 않는다.
    /// </summary>
    public void RaiseCanExecuteChanged()
    {
        var handler = CanExecuteChanged;
        if (handler is null) return;
        if (_context is not null && SynchronizationContext.Current != _context)
            _context.Post(_ => handler(this, EventArgs.Empty), null);
        else
            handler(this, EventArgs.Empty);
    }
}
