using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// An answer that comes after its exchange has given up on it must not count for the next question. Over WiFi,
/// a board with firmware 3.10.0 now and then takes more than a second to answer.
/// </summary>
public class LateAnswerTests
{
    private const string ErrorCount = "SYSTem:ERRor:COUNt?";
    private const string Levels = "DIO:PORt:STATe?";
    private const string Identification = "*IDN?";

    /// <summary>A board with 5 errors and only terminal 3 high. As a mask of levels, 5 is terminals 0 and 2.</summary>
    private static SdBoardDouble NewBoard() => new()
    {
        DigitalPorts = 16,
        Answers = command => command switch { ErrorCount => "5", Levels => "8", _ => null },
    };

    [Fact]
    public async Task ALateAnswer_IsNotTakenForTheLevelsOfTheTerminals()
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer(ErrorCount);
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => device.GetSystemErrorCountAsync());

        var levels = device.GetHighDigitalChannelsAsync();
        await board.Received(Identification);
        board.ReleaseAnswer();

        Assert.Equal([3], await levels);
        Assert.Equal([ErrorCount, Identification, Levels], board.Commands);

        // The late answer is in, so nothing more is asked for its sake.
        Assert.Equal(5, await device.GetSystemErrorCountAsync());
        Assert.Equal([ErrorCount, Identification, Levels, ErrorCount], board.Commands);
    }

    [Fact]
    public async Task TheAnswerToACancelledQuestion_IsNotTakenForTheLevelsOfTheTerminals()
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer(ErrorCount);
        using var cancel = new CancellationTokenSource();
        var count = device.GetSystemErrorCountAsync(cancel.Token);
        await board.Received(ErrorCount);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => count);

        var levels = device.GetHighDigitalChannelsAsync();
        await board.Received(Identification);
        board.ReleaseAnswer();

        Assert.Equal([3], await levels);
    }

    /// <summary>It was already waiting for its turn when the question before it went unanswered.</summary>
    [Fact]
    public async Task ALateAnswer_IsNotTakenByACallerThatWaitedForItsTurn()
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer(ErrorCount);
        var count = device.GetSystemErrorCountAsync();
        await board.Received(ErrorCount);

        var levels = device.GetHighDigitalChannelsAsync();
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => count);
        await board.Received(Identification);
        board.ReleaseAnswer();

        Assert.Equal([3], await levels);
    }

    [Fact]
    public async Task WhenEveryQuestionIsAnswered_NothingElseIsAsked()
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();

        Assert.Equal(5, await device.GetSystemErrorCountAsync());
        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());

        Assert.Equal([ErrorCount, Levels], board.Commands);
    }

    /// <summary>A lost answer costs the next question one *IDN?, and the ones after it nothing.</summary>
    [Fact]
    public async Task AnAnswerThatNeverComes_IsWaitedForOnce()
    {
        var board = NewBoard();
        board.Answers = command => command == Levels ? "8" : null;
        using var device = await board.ConnectInitializedDeviceAsync();
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => device.GetSystemErrorCountAsync());

        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());
        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());

        Assert.Equal([ErrorCount, Identification, Levels, Levels], board.Commands);
    }

    /// <summary>
    /// The answer is so late that the wait for it is over too, and it comes in when the next question is out.
    /// That question gets no answer rather than a wrong one, and the one after it is right again.
    /// </summary>
    [Fact]
    public async Task AnAnswerLaterThanTheWaitForIt_IsNotTakenForTheLevelsOfTheTerminals()
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer(ErrorCount);
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => device.GetSystemErrorCountAsync());

        var levels = device.GetHighDigitalChannelsAsync();
        await board.Received(Identification);
        await board.Received(Levels);
        board.ReleaseAnswer();
        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => levels);

        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());
    }

    /// <summary>
    /// Without that reply, nothing shows that the late answer is in. The question goes out all the same, because
    /// it could be a command, but what comes in does not count.
    /// </summary>
    [Fact]
    public async Task ABoardThatDoesNotSayWhoItIs_IsStillAsked_ButNotTrusted()
    {
        var board = NewBoard();
        board.Answers = command => command == Levels ? "8" : null;
        using var device = await board.ConnectInitializedDeviceAsync();
        board.AnswersIdentification = false;
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => device.GetSystemErrorCountAsync());

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetHighDigitalChannelsAsync());
        Assert.Contains(Levels, board.Commands);

        board.AnswersIdentification = true;
        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());
    }

    /// <summary>
    /// A failed connect asks the board why, after questions that it did not answer. Each line counts then, whichever
    /// question it belongs to: a board that floods the link with unreadable data is not silent.
    /// </summary>
    [Fact]
    public async Task AConnectThatFails_SaysThatTheBoardSendsUnreadableData()
    {
        var board = NewBoard();
        board.Answers = command => command == Identification ? "\u0001\u0002\u0003" : "";
        using var device = board.ConnectDevice();

        var error = await Assert.ThrowsAsync<ChannelPopulationTimeoutException>(
            () => device.InitializeAsync(TimeSpan.FromMilliseconds(150)).WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(1, error.UnreadableResponseLines);
        Assert.DoesNotContain("may be unresponsive", error.Message);
    }

    /// <summary>
    /// The question of that diagnosis takes any line, but only for itself. The next caller still waits for the late answer.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDiagnosisOfAConnect_LeavesTheLateAnswerToTheNextCaller(bool isCancelled)
    {
        var board = NewBoard();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer(ErrorCount);
        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => device.GetSystemErrorCountAsync());
        var diagnosis = ((IInitializationWaitHost)device).AskAsync(ScpiMessageProducer.GetDeviceIdentity, new CancellationToken(isCancelled));
        if (isCancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => diagnosis);
        }
        else
        {
            await diagnosis;
        }

        var asked = board.Commands.Count(command => command == Identification);
        var levels = device.GetHighDigitalChannelsAsync();
        await WaitUntil.ThatAsync(
            () => board.Commands.Count(command => command == Identification) > asked, "the caller asks for the late answer first");
        board.ReleaseAnswer();

        Assert.Equal([3], await levels);
    }
}
