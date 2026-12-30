using Daqifi.Core.Communication;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// <see cref="DaqifiStreamingDevice.GetStreamOwnerAsync"/> on a connection that is not initialized: a
/// program can ask whose stream the board runs, and only then take the board over or leave it.
/// </summary>
public class StreamOwnerAtConnectTests
{
    [Theory]
    [InlineData(true, false, StreamInterface.Usb, DeviceStreamOwner.None)]
    [InlineData(true, true, StreamInterface.Usb, DeviceStreamOwner.ThisConnection)]
    [InlineData(true, true, StreamInterface.Wifi, DeviceStreamOwner.OtherClient)]
    [InlineData(true, true, StreamInterface.SdCard, DeviceStreamOwner.SdCard)]
    [InlineData(true, true, StreamInterface.All, DeviceStreamOwner.SdCard)]
    [InlineData(false, false, StreamInterface.Wifi, DeviceStreamOwner.None)]
    [InlineData(false, true, StreamInterface.Wifi, DeviceStreamOwner.ThisConnection)]
    [InlineData(false, true, StreamInterface.Usb, DeviceStreamOwner.OtherClient)]
    [InlineData(false, true, StreamInterface.SdCard, DeviceStreamOwner.SdCard)]
    public async Task AskedAndLeft_TheBoardIsNotChanged(
        bool overUsb, bool isStreaming, StreamInterface streamsTo, DeviceStreamOwner expected)
    {
        var board = BoardOf(overUsb, isStreaming, streamsTo);
        var device = board.ConnectDevice();

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        await device.DisposeAsync();

        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.Equal(isStreaming, board.IsStreaming);
        Assert.Equal(streamsTo, board.Interface);
    }

    /// <summary>To take the board over is to go on with the connect: the same commands, on the same connection.</summary>
    [Theory]
    [InlineData(true, StreamInterface.Wifi)]
    [InlineData(true, StreamInterface.SdCard)]
    [InlineData(false, StreamInterface.Usb)]
    [InlineData(false, StreamInterface.SdCard)]
    public async Task AskedAndInitialized_TheBoardGetsTheCommandsOfAConnect(bool overUsb, StreamInterface streamsTo)
    {
        var plain = BoardOf(overUsb, isStreaming: true, streamsTo);
        await using (var device = plain.ConnectDevice())
        {
            await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        }

        var board = BoardOf(overUsb, isStreaming: true, streamsTo);
        await using var asking = board.ConnectDevice();
        await asking.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound);
        var questions = board.Commands.Count;
        await asking.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(DeviceState.Ready, asking.State);
        Assert.False(board.IsStreaming);
        await asking.DisposeAsync();
        Assert.Equal(plain.Commands, board.Commands.Skip(questions));
    }

    /// <summary>No answer in time is not an error, and it does not stand in the way of a connect.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateAnswer_IsUnknown_AndTheNextQuestionAndAConnectStillWork(bool overUsb)
    {
        var board = BoardOf(overUsb, isStreaming: true, StreamInterface.SdCard);
        board.StreamingStateAnswers = 0;
        await using var device = board.ConnectDevice();

        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        board.StreamingStateAnswers = int.MaxValue;
        board.DelayAnswers(SdBoardDouble.StreamStateQuestion, 1500);
        Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.False(board.IsStreaming);
    }

    /// <summary>The answer to a question that was cancelled is old. A recording can have started since.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerToACancelledQuestion_DoesNotCountForTheNext(bool overUsb)
    {
        var board = BoardOf(overUsb, isStreaming: false, StreamInterface.Usb);
        board.DelayAnswers(SdBoardDouble.StreamStateQuestion, 750, 950);
        await using var device = board.ConnectDevice();
        using var canceled = new CancellationTokenSource();
        var first = device.GetStreamOwnerAsync(canceled.Token);
        await board.Received(SdBoardDouble.StreamStateQuestion);
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(SdBoardDouble.Bound));

        board.SdEnabled = true;
        board.Interface = StreamInterface.SdCard;
        board.IsStreaming = true;

        Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
    }

    [Fact]
    public async Task ASilentBoard_IsUnknown_AndACancelOrALostLinkIsAnException()
    {
        var board = BoardOf(overUsb: true, isStreaming: true, StreamInterface.Wifi);
        board.AnswersIdentification = false;
        await using var device = board.ConnectDevice();

        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        using var canceled = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => device.GetStreamOwnerAsync(canceled.Token).WaitAsync(SdBoardDouble.Bound));

        board.Drop();
        await Assert.ThrowsAnyAsync<DeviceNotConnectedException>(
            () => device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
    }

    /// <summary>
    /// A Nyquist 1 left the first question and the <c>*IDN?</c> behind it without an answer, 2 times in 8 connects
    /// over WiFi. Another connect worked. A board that says nothing once more must not make the connect fail.
    /// </summary>
    [Theory]
    [InlineData(1)] // the question
    [InlineData(2)] // and the *IDN? behind it
    [InlineData(4)] // and the next two
    public async Task ABoardThatLosesTheFirstQuestions_IsAskedAgain(int lost)
    {
        var board = BoardOf(overUsb: false, isStreaming: true, StreamInterface.Usb);
        board.Answers = _ => Interlocked.Decrement(ref lost) >= 0 ? "" : null;
        await using var device = board.ConnectDevice();

        await AssertOwnerAsync(DeviceStreamOwner.OtherClient, board, device);

        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>
    /// After some questions without a reply, core asks nothing more for 30 s. The question about the stream must
    /// end at once then, not hold the device until its time is over.
    /// </summary>
    [Fact]
    public async Task ABoardThatStaysSilent_IsNotWaitedForWhenNothingCanBeAsked()
    {
        var board = BoardOf(overUsb: false, isStreaming: true, StreamInterface.Usb);
        board.AnswersIdentification = false;
        await using var device = board.ConnectDevice();
        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync());
        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync());
        var asked = board.Commands.Count;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync());

        Assert.Equal(asked, board.Commands.Count);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Firmware 3.0.0b1 throws away a line that is longer than its buffer of 64 bytes, and does not know the
    /// last two questions. A user must be able to connect to such a board, to update it.
    /// </summary>
    [Theory]
    [InlineData(true, false, DeviceStreamOwner.None)]
    [InlineData(false, false, DeviceStreamOwner.None)]
    [InlineData(true, true, DeviceStreamOwner.NotSupported)]
    public async Task ABoardWithTheFirstFirmware_AnswersAndCanBeInitialized(
        bool overUsb, bool isStreaming, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble
        {
            IsUsbConnection = overUsb,
            IsStreaming = isStreaming,
            Identification = "DAQiFi,Nq1,0,01-02",
            AnswersStreamInterface = false,
            IsBeforeFirmware320 = true,
            InputBufferLength = 64,
        };
        await using var device = board.ConnectDevice();

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(SdBoardDouble.StreamStateQuestion, Assert.Single(board.Commands));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
    }

    /// <summary>A program ended without a stop, and its frames still come to this link and mix with the answer.</summary>
    [Theory]
    [InlineData(true, 5)] // It is a byte 10 in the frame, a line break to a text reader.
    [InlineData(true, 1)]
    [InlineData(false, 5)]
    [InlineData(false, 1)]
    public async Task FramesOfAStreamThatWasLeftOn_AreThisConnection(bool overUsb, int value)
    {
        var board = BoardOf(overUsb, isStreaming: true, overUsb ? StreamInterface.Usb : StreamInterface.Wifi);
        await using var device = board.ConnectDevice();
        await using var frames = new Frames(board, value);

        await AssertOwnerAsync(DeviceStreamOwner.ThisConnection, board, device);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.False(board.IsStreaming);
    }

    /// <summary>
    /// The board can stream to this link and write to its card at the same time. The frames must not
    /// hide the recording, because to take the board over would end it.
    /// </summary>
    [Theory]
    [InlineData(StreamInterface.All, 5, true)]
    [InlineData(StreamInterface.All, 1, true)]
    [InlineData(StreamInterface.Usb, 5, true)]
    [InlineData(StreamInterface.Usb, 1, false)]
    public async Task AStreamToThisLinkAndToTheCard_IsSdCard(StreamInterface streamsTo, int value, bool withFrames)
    {
        var board = BoardOf(overUsb: true, isStreaming: true, streamsTo);
        board.SdEnabled = true;
        await using (var device = board.ConnectDevice())
        await using (var frames = withFrames ? new Frames(board, value) : null)
        {
            Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        }

        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>
    /// On a busy computer the answer is in before the send returns. The frames never pause, so to wait
    /// for a quiet line would wait until the time limit.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerThatIsInBeforeTheSendReturns_IsTakenAmongTheFrames(bool overUsb)
    {
        var board = BoardOf(overUsb, isStreaming: true, overUsb ? StreamInterface.Usb : StreamInterface.Wifi);
        await using var device = board.ConnectDevice();
        await using var frames = new Frames(board, value: 5);
        device.BeforeSendReturns = () => Thread.Sleep(200);

        await AssertOwnerAsync(DeviceStreamOwner.ThisConnection, board, device);
    }

    /// <summary>
    /// What a Nyquist 1 with firmware 3.10.0 sent over WiFi to a new connection, during the stream that an
    /// earlier connection had started. The serial number is not the real one.
    /// </summary>
    [Theory]
    [InlineData(RecordedAt1000Hz)]
    [InlineData(RecordedAt3000Hz)]
    public async Task ARecordedAnswerWithFramesBetweenItsParts_IsThisConnection_AtTheFirstQuestion(string recorded)
    {
        var board = BoardOf(overUsb: false, isStreaming: true, StreamInterface.Wifi);
        board.RecordedStreamState = Convert.FromHexString(recorded);
        await using var device = board.ConnectDevice();

        await AssertOwnerAsync(DeviceStreamOwner.ThisConnection, board, device);

        Assert.Equal(SdBoardDouble.StreamStateQuestion, Assert.Single(board.Commands));
    }

    internal const string RecordedAt1000Hz =
        "07120114090883F2CECA07120112090893BAD1CA071201164441516946692C4E71312C30313233343536373839414243" +
        "4445462C30312D30320908A382D4CA071201143B310908B3CAD6CA071201160908C392D9CA071201143B310908D3DADB" +
        "CA071201163B300D0A0908E3A2DECA071201140908F3EAE0CA07120114";

    internal const string RecordedAt3000Hz =
        "0C1201140908E7F1B19D0C120114090897DFB29D0C1201124441516946690908C7CCB39D0C1201142C4E71312C303132" +
        "333435363738394142434445462C30312D30320908F7B9B49D0C1201140908A7A7B59D0C1201140908D794B69D0C1201" +
        "1209088782B79D0C1201120908B7EFB79D0C1201123B310908E7DCB89D0C120112090897CAB99D0C1201140908C7B7BA" +
        "9D0C1201140908F7A4BB9D0C1201140908A792BC9D0C1201143B310908D7FFBC9D0C120114090887EDBD9D0C12011409" +
        "08B7DABE9D0C1201140908E7C7BF9D0C120112090897B5C09D0C1201160908C7A2C19D0C1201140908F78FC29D0C1201" +
        "143B300D0A0908A7FDC29D0C1201160908D7EAC39D0C120116";

    /// <summary>
    /// The firmware writes an answer in parts. A line of a stream in CSV between two of them must not change
    /// what it says. The board sends that line itself, always at the same place, and nothing else.
    /// </summary>
    [Theory]
    [InlineData(true, 0, StreamInterface.All, false)]
    [InlineData(true, 1, StreamInterface.All, false)]
    [InlineData(true, 2, StreamInterface.All, false)]
    [InlineData(true, 2, StreamInterface.Usb, true)] // Up to the cut, it says a stream to this link only.
    [InlineData(false, 0, StreamInterface.SdCard, true)]
    [InlineData(false, 2, StreamInterface.SdCard, true)]
    public async Task ALineOfAStreamInsideTheAnswer_IsAskedAgain(
        bool overUsb, int cutBehindPart, StreamInterface streamsTo, bool sdEnabled)
    {
        var board = BoardOf(overUsb, isStreaming: true, streamsTo);
        board.SdEnabled = sdEnabled;
        board.CutStreamStates = 3;
        board.CutBehindPart = cutBehindPart;
        await using var device = board.ConnectDevice();

        await AssertOwnerAsync(DeviceStreamOwner.SdCard, board, device);

        Assert.Equal(4, board.Commands.Count(command => command == SdBoardDouble.StreamStateQuestion));
        Assert.Equal(1, board.CompleteStreamStates);
    }

    /// <summary>No complete answer until the time is over never means that the board is free.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALineOfAStreamInsideEachAnswer_IsUnknown(bool overUsb)
    {
        var board = BoardOf(overUsb, isStreaming: true, overUsb ? StreamInterface.Usb : StreamInterface.Wifi);
        board.CutStreamStates = int.MaxValue;
        board.CutBehindPart = 2;
        await using var device = board.ConnectDevice();

        await AssertOwnerAsync(DeviceStreamOwner.Unknown, board, device);

        Assert.Equal(0, board.CompleteStreamStates);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>To connect again by itself, Core asks nothing. A program that asks first can leave such a board alone.</summary>
    [Fact]
    public async Task AReconnectThatAsks_LeavesARecordingWithFramesAlone()
    {
        var board = BoardOf(overUsb: true, isStreaming: false, StreamInterface.Usb);
        await using var device = await board.ConnectInitializedDeviceAsync();
        board.Drop();
        board.IsStreaming = true;
        board.SdEnabled = true;
        await using var frames = new Frames(board, value: 5);

        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        var sent = board.Commands.Count;
        Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        await device.DisposeAsync();

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>The link drops for a moment during a live stream of this object, and the board streams on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheStreamOfThisObject_AfterADropOfTheLink_IsThisConnection(bool overUsb)
    {
        var board = BoardOf(overUsb, isStreaming: false, overUsb ? StreamInterface.Usb : StreamInterface.Wifi);
        await using var device = await board.ConnectInitializedDeviceAsync();
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        await using var frames = new Frames(board, value: 5);
        board.Drop();

        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        var sent = board.Commands.Count;

        Assert.Equal(
            DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>
    /// The board still has frames for the program that was here before, but another one has started a
    /// stream over WiFi since. They do not count: the answer says where the stream goes.
    /// </summary>
    [Fact]
    public async Task OldFramesAheadOfTheAnswers_AreNoProof()
    {
        var board = BoardOf(overUsb: true, isStreaming: true, StreamInterface.Wifi);
        board.FramesThatWait = 1500;
        await using var device = board.ConnectDevice();

        Assert.Equal(DeviceStreamOwner.OtherClient, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
    }

    /// <summary>Firmware before 3.5.0 says 0 for its serial number. That is an answer too.</summary>
    [Theory]
    [InlineData(false, StreamInterface.Usb, DeviceStreamOwner.None)]
    [InlineData(true, StreamInterface.SdCard, DeviceStreamOwner.SdCard)]
    [InlineData(true, StreamInterface.Wifi, DeviceStreamOwner.OtherClient)]
    [InlineData(true, StreamInterface.Usb, DeviceStreamOwner.NotSupported)] // It can log to the card too, and does not say so.
    public async Task ABoardWithoutASerialNumberInItsIdentification_Answers(
        bool isStreaming, StreamInterface streamsTo, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble
        {
            Echoes = true,
            Identification = "DAQiFi,Nq1,0,01-02",
            IsStreaming = isStreaming,
            Interface = streamsTo
        };
        await using var device = board.ConnectDevice();

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
    }

    /// <summary>Firmware 3.0 and 3.1 do not know where a stream goes. That is an answer, not silence.</summary>
    [Theory]
    [InlineData(false, DeviceStreamOwner.None)]
    [InlineData(true, DeviceStreamOwner.NotSupported)]
    public async Task ABoardThatDoesNotKnowTheDestination_SaysSo_AndCanBeInitialized(
        bool isStreaming, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble
        {
            Echoes = true,
            Identification = "DAQiFi,Nq1,0,01-02",
            IsStreaming = isStreaming,
            AnswersStreamInterface = false
        };
        await using var device = board.ConnectDevice();

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.False(board.IsStreaming);
    }

    /// <summary>What an old board does not say can be a recording, so an operation on the card leaves it alone.</summary>
    [Fact]
    public async Task AnOperationOnTheCard_WhenTheFirmwareCannotSayWhereTheStreamGoes_IsRefused()
    {
        var board = new SdBoardDouble
        {
            Echoes = true,
            Identification = "DAQiFi,Nq1,0,01-02",
            IsStreaming = true,
            Interface = StreamInterface.Usb
        };
        await using var device = board.ConnectDevice();

        await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    [Fact]
    public async Task ABoardWithoutASerialNumberInItsIdentification_ListsItsCard()
    {
        var board = new SdBoardDouble { Identification = "DAQiFi,Nq1,0,01-02" };
        await using var device = await board.ConnectInitializedDeviceAsync();

        Assert.Single(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
    }

    /// <summary>Asks, and says on a failure whether the board gave an answer that could be read.</summary>
    private static async Task AssertOwnerAsync(DeviceStreamOwner expected, SdBoardDouble board, SdBoardDevice device)
    {
        var owner = await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound);

        var questions = board.Commands.Count(command => command == SdBoardDouble.StreamStateQuestion);
        Assert.True(
            owner == expected,
            $"Expected {expected}, got {owner} after {questions} question(s) and {board.CompleteStreamStates} complete answer(s).");
    }

    /// <summary>A board as a new connection finds it: it repeats what it gets.</summary>
    private static SdBoardDouble BoardOf(bool overUsb, bool isStreaming, StreamInterface streamsTo) => new()
    {
        IsUsbConnection = overUsb,
        Echoes = true,
        IsStreaming = isStreaming,
        Interface = streamsTo
    };

    /// <summary>The frames of a stream to this link, about 1,000 in a second, while the board streams.</summary>
    private sealed class Frames : IAsyncDisposable
    {
        private readonly CancellationTokenSource _ended = new();
        private readonly Task _sending;

        public Frames(SdBoardDouble board, int value) => _sending = Task.Run(async () =>
        {
            while (!_ended.IsCancellationRequested)
            {
                if (board.IsStreaming)
                {
                    board.SendSamples(value, count: 5);
                }

                await Task.Delay(5);
            }
        });

        public async ValueTask DisposeAsync()
        {
            await _ended.CancelAsync();
            await _sending;
            _ended.Dispose();
        }
    }
}
