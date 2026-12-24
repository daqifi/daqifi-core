using Daqifi.Core.Communication;
using Daqifi.Core.Device;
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
        board.DelayAnswers("SYSTem:StreamData?", 1500);
        await using var device = board.ConnectDevice();

        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.False(board.IsStreaming);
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
    /// A program ended without a stop, and its stream still comes to this link. The frames mix with
    /// the answers, but only a stream to this link can send any behind the reply to <c>*IDN?</c>.
    /// </summary>
    [Theory]
    [InlineData(true, 10)] // A 10 in a frame is a line break to a text reader.
    [InlineData(true, 1)]
    [InlineData(false, 10)]
    [InlineData(false, 1)]
    public async Task FramesOfAStreamThatWasLeftOn_AreThisConnection(bool overUsb, int value)
    {
        var board = BoardOf(overUsb, isStreaming: true, overUsb ? StreamInterface.Usb : StreamInterface.Wifi);
        await using var device = board.ConnectDevice();
        await using var frames = new Frames(board, value);

        Assert.Equal(
            DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.False(board.IsStreaming);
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
        await using var frames = new Frames(board, value: 10);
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
    /// stream over WiFi since. They come ahead of the first answer, so they say nothing.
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
    [InlineData(false, DeviceStreamOwner.None)]
    [InlineData(true, DeviceStreamOwner.SdCard)]
    public async Task ABoardWithoutASerialNumberInItsIdentification_Answers(bool isStreaming, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble
        {
            Echoes = true,
            Identification = "DAQiFi,Nq1,0,01-02",
            IsStreaming = isStreaming,
            Interface = StreamInterface.SdCard
        };
        await using var device = board.ConnectDevice();

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task ABoardWithoutASerialNumberInItsIdentification_ListsItsCard()
    {
        var board = new SdBoardDouble { Identification = "DAQiFi,Nq1,0,01-02" };
        await using var device = await board.ConnectInitializedDeviceAsync();

        Assert.Single(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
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
