using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop.Tests;

public sealed class AsyncRelayCommandTests
{
    [Fact]
    public void Execute_RunsAction_NotifiesCanExecute_AndRestoresState()
    {
        var ran = 0;
        var notifications = 0;
        var command = new AsyncRelayCommand(
            () =>
            {
                ran++;
                return Task.CompletedTask;
            },
            () => true,
            _ => { });
        command.CanExecuteChanged += (_, _) => notifications++;

        command.Execute(null);

        Assert.Equal(1, ran);
        Assert.Equal(2, notifications);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task Execute_RoutesExceptionsToHandler_AndBecomesRunnableAgain()
    {
        var captured = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        var command = new AsyncRelayCommand(
            () => Task.FromException(new InvalidOperationException("boom")),
            () => true,
            ex => captured.TrySetResult(ex));
        command.CanExecuteChanged += (_, _) => notifications++;

        command.Execute(null);
        var error = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal("boom", error.Message);
        Assert.Equal(2, notifications);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task Execute_IgnoresReentry_WhileRunning()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = 0;
        var command = new AsyncRelayCommand(
            async () =>
            {
                ran++;
                started.TrySetResult();
                await gate.Task;
            },
            () => true,
            _ => { });
        command.CanExecuteChanged += (_, _) =>
        {
            if (command.CanExecute(null))
            {
                completed.TrySetResult();
            }
        };

        command.Execute(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(command.CanExecute(null));

        command.Execute(null);
        Assert.Equal(1, ran);

        gate.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(command.CanExecute(null));
        Assert.Equal(1, ran);
    }

    [Fact]
    public void Execute_DoesNothing_WhenCanExecuteIsFalse()
    {
        var ran = 0;
        var command = new AsyncRelayCommand(
            () =>
            {
                ran++;
                return Task.CompletedTask;
            },
            () => false,
            _ => { });

        command.Execute(null);

        Assert.Equal(0, ran);
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new AsyncRelayCommand(null!, null, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new AsyncRelayCommand(() => Task.CompletedTask, null, null!));
    }
}
