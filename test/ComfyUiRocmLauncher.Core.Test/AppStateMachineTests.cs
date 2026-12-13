using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class AppStateMachineTests
{
    [Fact]
    public void EnvBusy_Wins_HidesLaunchState_ThenRestores()
    {
        var machine = new AppStateMachine();
        var seen = new List<LaunchState>();
        machine.StateChanged += seen.Add;

        machine.ReportEnvBusy(true);
        machine.ReportLaunch(LaunchState.Running); // 环境任务进行中：只记录启动流程状态
        Assert.Equal(LaunchState.BusyEnv, machine.State);

        machine.ReportEnvBusy(false); // 释放后回到启动流程状态
        Assert.Equal(LaunchState.Running, machine.State);
        Assert.Equal(new[] { LaunchState.BusyEnv, LaunchState.Running }, seen);
    }

    [Fact]
    public void ReportLaunch_PublishesOnlyOnChange()
    {
        var machine = new AppStateMachine();
        var count = 0;
        machine.StateChanged += _ => count++;

        machine.ReportLaunch(LaunchState.Starting);
        machine.ReportLaunch(LaunchState.Running);
        machine.ReportLaunch(LaunchState.Running);

        Assert.Equal(2, count);
        Assert.Equal(LaunchState.Running, machine.State);
    }

    [Fact]
    public void ReportEnvBusy_IgnoresDuplicateSignals()
    {
        var machine = new AppStateMachine();
        var count = 0;
        machine.StateChanged += _ => count++;

        machine.ReportEnvBusy(true);
        machine.ReportEnvBusy(true);

        Assert.Equal(1, count);
    }
}

public class TaskRunnerTests
{
    private static TaskRunner CreateRunner(AppStateMachine? machine = null) =>
        new(machine ?? new AppStateMachine(), new LogService(Path.GetTempPath()), new AppConfig());

    [Fact]
    public void TryStart_EnforcesSingleSlotAndBusyFlagMatches()
    {
        var runner = CreateRunner();

        Assert.True(runner.TryStart());
        Assert.True(runner.IsBusy);
        Assert.False(runner.TryStart()); // 第二个任务不得并行

        runner.Complete();
        Assert.False(runner.IsBusy);
        Assert.True(runner.TryStart()); // 槽位已释放
        runner.Complete();
    }

    [Fact]
    public void Complete_WithoutStart_DoesNotLeakSlot()
    {
        var runner = CreateRunner();

        runner.Complete(); // 未占用时为空操作，不得重复 Release
        Assert.False(runner.IsBusy);
        Assert.True(runner.TryStart());
        runner.Complete();
    }

    [Fact]
    public void StateChanged_FiresOnStartAndComplete()
    {
        var machine = new AppStateMachine();
        var runner = CreateRunner(machine);
        var seen = new List<LaunchState>();
        machine.StateChanged += seen.Add;

        runner.TryStart();
        runner.Complete();

        Assert.Equal(new[] { LaunchState.BusyEnv, LaunchState.Idle }, seen);
    }

    [Fact]
    public async Task CancelAndWait_WaitsForWholeOperationCleanup()
    {
        var runner = CreateRunner();
        Assert.True(runner.TryStart());
        var token = runner.Token;
        var waiting = runner.CancelAndWaitAsync();
        Assert.True(token.IsCancellationRequested);
        Assert.False(waiting.IsCompleted);
        Assert.True(runner.IsBusy);

        runner.Complete();
        await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(runner.IsBusy);
        Assert.Equal(CancellationToken.None, runner.Token);
    }

    [Fact]
    public async Task ConcurrentCompleteAndCancelDoNotDoubleReleaseOrReadDisposedToken()
    {
        var runner = CreateRunner();
        Assert.True(runner.TryStart());
        var waiting = runner.CancelAndWaitAsync();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
        {
            if (i % 3 == 0) runner.Complete();
            else if (i % 3 == 1) runner.Cancel();
            else _ = runner.Token;
        })));
        await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(runner.IsBusy);
        Assert.True(runner.TryStart());
        runner.Complete();
    }

    [Fact]
    public async Task CancelAndWait_WithoutAnOperationCompletesImmediately()
    {
        var runner = CreateRunner();
        await runner.CancelAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(runner.IsBusy);
    }
}
