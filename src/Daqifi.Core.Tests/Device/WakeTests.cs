using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The button of a board puts it in standby, and over USB it stays connected. It then refused the next
/// start, and nothing said why (daqifi-app#1641).
/// </summary>
public class WakeTests
{
    private const string PowerQuestion = "SYSTem:POWer:STATe?";

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task WakeAsync_WhenTheBoardIsOn_OnlyAsks(string power)
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, power);

        Assert.Equal(DeviceWakeResult.AlreadyOn, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        AssertOnlyQuestions(board);
        Assert.Single(board.Commands, PowerQuestion);
    }

    /// <summary>The board says that it is in standby for about 1 s after the power-on, and can miss a question then.</summary>
    [Fact]
    public async Task WakeAsync_WhenTheBoardIsInStandby_SwitchesItOnAndWaits()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, "0", "0", null, "99", "0", "1");
        // The unclear answers alone take half of the 4 s limit, and a busy build machine used up the rest.
        device.SetTimeProviderForTesting(new ClockWithoutTheWakeLimit());
        var powerOns = board.PowerOns;

        Assert.Equal(DeviceWakeResult.Woken, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(powerOns + 1, board.PowerOns);
        Assert.Equal(6, board.Commands.Count(command => command == PowerQuestion));
    }

    [Fact]
    public async Task WakeAsync_WhenTheBoardStaysInStandby_SaysSo()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, "0");
        var powerOns = board.PowerOns;

        Assert.Equal(DeviceWakeResult.StillInStandby, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(powerOns + 1, board.PowerOns);
        Assert.True(device.IsConnected);
    }

    /// <summary>No answer, two numbers, and firmware that does not know the question.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("0\r\n1")]
    [InlineData("99")]
    [InlineData("**ERROR: -113, \"Undefined header\"")]
    public async Task WakeAsync_WithoutAClearAnswer_ChangesNothing(string? answer)
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, answer);
        var powerOns = board.PowerOns;

        Assert.Equal(DeviceWakeResult.Unknown, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(powerOns, board.PowerOns);
    }

    /// <summary>The question would cost samples, and a board that streams is on.</summary>
    [Fact]
    public async Task WakeAsync_DuringOwnStream_AsksNothing()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, "0");
        device.StartStreaming();

        Assert.Equal(DeviceWakeResult.AlreadyOn, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.DoesNotContain(PowerQuestion, board.Commands);
    }

    /// <summary>A wake that runs much later than the caller expects can come at a bad time.</summary>
    [Fact]
    public async Task WakeAsync_WhileAnotherOperationHoldsTheDevice_GivesUpAndSendsNothing()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, "0");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var free = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = device.RunExclusiveAsync(async _ =>
        {
            held.SetResult();
            await free.Task;
        });
        await held.Task.WaitAsync(SdBoardDouble.Bound);

        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.WakeAsync(cancelled.Token).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(DeviceWakeResult.Unknown, await device.WakeAsync().WaitAsync(SdBoardDouble.Bound));

        free.SetResult();
        await other.WaitAsync(SdBoardDouble.Bound);
        Assert.DoesNotContain(PowerQuestion, board.Commands);
    }

    [Fact]
    public async Task WakeAsync_WhenDisconnected_Throws()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectAsync(board, "1");
        device.Disconnect();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.WakeAsync());
    }

    private static async Task<SdBoardDevice> ConnectAsync(SdBoardDouble board, params string?[] powerStates)
    {
        var device = await board.ConnectInitializedDeviceAsync();
        foreach (var power in powerStates)
        {
            board.PowerStates.Enqueue(power);
        }

        return device;
    }

    private static void AssertOnlyQuestions(SdBoardDouble board)
    {
        var asked = board.Commands.ToList();
        Assert.All(asked.Skip(asked.IndexOf(PowerQuestion)), command => Assert.EndsWith("?", command));
    }

    /// <summary>
    /// The real clock, on which a wait of 4 s or more never ends. Shorter waits are as they were, so a
    /// connected device can change to it.
    /// </summary>
    private sealed class ClockWithoutTheWakeLimit : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Timer(base.CreateTimer(callback, state, WithoutLimit(dueTime), period));

        private static TimeSpan WithoutLimit(TimeSpan dueTime) =>
            dueTime >= TimeSpan.FromSeconds(4) ? Timeout.InfiniteTimeSpan : dueTime;

        private sealed class Timer(ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(WithoutLimit(dueTime), period);

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }
}
