using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Every way a held-back message can leave the backlog. It goes out, or its sender is told once that
/// it will not: a sender that recorded the message as sent has no other way to find out.
/// </summary>
public class OperationSerializerHeldBackSendTests
{
    [Fact]
    public async Task ItsTurnComes_IsSent()
    {
        var (_, message, end) = await HoldBackAsync();

        await end();

        Assert.Equal(1, message.Sent);
        Assert.Empty(message.NotSent);
    }

    [Fact]
    public async Task TheBacklogOverflows_IsReportedWithTheReason()
    {
        var (serializer, message, end) = await HoldBackAsync(cap: 1);

        Assert.True(serializer.TryDeferSend(new ScpiMessage("NEWER")));

        Assert.Contains("backlog", Assert.Single(message.NotSent)!.Message, StringComparison.Ordinal);
        await end();
        Assert.Equal(0, message.Sent);
        Assert.Single(message.NotSent);
    }

    [Fact]
    public async Task TheConnectionIsTornDown_IsReported()
    {
        var (serializer, message, end) = await HoldBackAsync();

        serializer.ResetDeferralState();

        Assert.Null(Assert.Single(message.NotSent));
        await end();
        Assert.Equal(0, message.Sent);
        Assert.Single(message.NotSent);
    }

    [Fact]
    public async Task TheSendFailsWhenItsTurnComes_IsReportedWithTheFailure()
    {
        var failure = new InvalidOperationException("gone");
        var (_, message, end) = await HoldBackAsync(onSend: _ => throw failure);

        await end();

        Assert.Same(failure, Assert.Single(message.NotSent));
    }

    [Fact]
    public async Task TheDeviceIsDisposedBeforeTheRestOfTheBacklogIsReplayed_IsReported()
    {
        // Past 64 messages the operation hands the rest to a flush of its own, which needs the lock.
        OperationSerializer? disposing = null;
        var message = new HeldBackMessage();
        var host = new StubHost(1024, text =>
        {
            if (text == "63")
            {
                disposing!.Dispose();
            }
        });
        var serializer = disposing = new OperationSerializer(host);
        var end = await HoldAsync(serializer);
        for (var i = 0; i < 64; i++)
        {
            serializer.TryDeferSend(new ScpiMessage($"{i}"));
        }

        Assert.True(serializer.TryDeferSend(new ScpiMessage("LAST"), message));
        await end();

        Assert.True(SpinWait.SpinUntil(() => message.NotSent.Count > 0, TimeSpan.FromSeconds(15)));
        Assert.Null(Assert.Single(message.NotSent));
        Assert.Equal(0, message.Sent);
    }

    [Fact]
    public void Settled_WithNothingHeldBack_IsAlreadyComplete()
    {
        var serializer = new OperationSerializer(new StubHost(1024, null));

        Assert.True(serializer.WhenDeferredSendsSettledAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Settled_WhenOneOperationDoesNotSendTheWholeBacklog_WaitsForTheRest()
    {
        // One operation sends 64 on its way out. The rest waits behind the operation that is next.
        var serializer = new OperationSerializer(new StubHost(1024, null));
        var endFirst = await HoldAsync(serializer);
        var endSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = serializer.RunExclusiveAsync(
            async _ =>
            {
                inSecond.SetResult();
                await endSecond.Task;
                return true;
            },
            CancellationToken.None);
        for (var i = 0; i < 65; i++)
        {
            Assert.True(serializer.TryDeferSend(new ScpiMessage($"{i}")));
        }

        var settled = serializer.WhenDeferredSendsSettledAsync(CancellationToken.None);
        await endFirst();
        await inSecond.Task.WaitAsync(Limit);
        Assert.False(settled.IsCompleted);

        endSecond.SetResult();
        await second.WaitAsync(Limit);
        await settled.WaitAsync(Limit);
    }

    [Fact]
    public async Task Settled_WhenSomeOfTheBacklogWasDropped_StillCompletes()
    {
        var sent = 0;
        var (serializer, _, end) = await HoldBackAsync(cap: 3, onSend: _ => sent++);
        var first = serializer.WhenDeferredSendsSettledAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(serializer.TryDeferSend(new ScpiMessage($"{i}")));
        }

        // The only send the first wait is for was dropped to make room. The later ones are still there.
        await first.WaitAsync(Limit);
        var all = serializer.WhenDeferredSendsSettledAsync(CancellationToken.None);
        Assert.False(all.IsCompleted);

        await end();
        await all.WaitAsync(Limit);
        Assert.Equal(3, sent);
    }

    [Fact]
    public async Task Settled_WhileTheLastSendIsStillGoingOut_IsNotComplete()
    {
        using var sending = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var (serializer, _, end) = await HoldBackAsync(onSend: _ =>
        {
            sending.Set();
            goOn.Wait(Limit);
        });

        var ending = Task.Run(end);
        Assert.True(sending.Wait(Limit));
        var settled = serializer.WhenDeferredSendsSettledAsync(CancellationToken.None);
        Assert.False(settled.IsCompleted);

        goOn.Set();
        await settled.WaitAsync(Limit);
        await ending;
    }

    [Fact]
    public async Task Settled_WhenTheConnectionIsTornDown_Completes()
    {
        var (serializer, _, end) = await HoldBackAsync();
        var settled = serializer.WhenDeferredSendsSettledAsync(CancellationToken.None);
        Assert.False(settled.IsCompleted);

        serializer.ResetDeferralState();

        await settled.WaitAsync(Limit);
        await end();
    }

    [Fact]
    public async Task Settled_WhenTheWaitIsCancelled_LeavesTheSendHeldBack()
    {
        var (serializer, message, end) = await HoldBackAsync();
        using var cancel = new CancellationTokenSource();
        var settled = serializer.WhenDeferredSendsSettledAsync(cancel.Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settled);
        await end();
        Assert.Equal(1, message.Sent);
    }

    [Fact]
    public async Task Settled_InsideTheOperationTheSendIsHeldBackBehind_ThrowsInsteadOfWaitingForever()
    {
        var serializer = new OperationSerializer(new StubHost(1024, null));

        await serializer.RunExclusiveAsync(
            async _ =>
            {
                Task<bool> other;
                using (ExecutionContext.SuppressFlow())
                {
                    other = Task.Run(() => serializer.TryDeferSend(new ScpiMessage("HELD BACK")));
                }

                Assert.True(await other);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => serializer.WhenDeferredSendsSettledAsync(CancellationToken.None));
                return true;
            },
            CancellationToken.None);
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private static async Task<(OperationSerializer Serializer, HeldBackMessage Message, Func<Task> End)> HoldBackAsync(
        int cap = 1024, Action<string>? onSend = null)
    {
        var serializer = new OperationSerializer(new StubHost(cap, onSend));
        var message = new HeldBackMessage();
        var end = await HoldAsync(serializer);

        Assert.True(serializer.TryDeferSend(new ScpiMessage("HELD BACK"), message));

        return (serializer, message, end);
    }

    /// <summary>Has an operation on another flow own the device until the returned action is called.</summary>
    private static async Task<Func<Task>> HoldAsync(OperationSerializer serializer)
    {
        var inOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(() => serializer.RunExclusiveAsync(
            async _ =>
            {
                inOperation.SetResult();
                await endOperation.Task;
                return true;
            },
            CancellationToken.None));
        await inOperation.Task;

        return () =>
        {
            endOperation.SetResult();
            return operation.WaitAsync(TimeSpan.FromSeconds(10));
        };
    }

    private sealed class HeldBackMessage : ITrackedSend
    {
        public int Sent { get; private set; }

        public List<Exception?> NotSent { get; } = new();

        public void GoOut(Action send) => throw new NotSupportedException();

        public void Replay(Action send)
        {
            send();
            Sent++;
        }

        void ITrackedSend.NotSent(Exception? reason) => NotSent.Add(reason);
    }

    private sealed class StubHost(int cap, Action<string>? onSend) : IOperationSerializationHost
    {
        public ILogger Logger => NullLogger.Instance;

        public int MaxDeferredSends => cap;

        public TimeSpan OutboundDrainWait => TimeSpan.Zero;

        public IMessageProducer<string>? MessageProducer => null;

        public TimeProvider TimeProvider => TimeProvider.System;

        public void SendNow<T>(IOutboundMessage<T> message) => onSend?.Invoke((string)(object)message.Data!);
    }
}
