using Daqifi.Core.Tests.Device.SdCard;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Over WiFi, the last frames of a stream can come in after the stop, and the answer to "do you still stream?"
/// more than half a second after them (seen on a board with firmware 3.10.0).
/// </summary>
public class StopAmongLateFramesTests
{
    private const string Question = "SYSTem:StreamData?";

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(3, 700)]
    public async Task FramesAheadOfTheAnswer_AreNotTakenForIt(int lateFrames, int answerDelayMs)
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        board.Answers = command =>
        {
            if (command == Question)
            {
                board.FramesThatWait = lateFrames;
            }

            return null;
        };
        board.DelayAnswers(Question, answerDelayMs, answerDelayMs);

        await device.StopStreamingAsync();

        Assert.False(device.IsStreaming);
        Assert.Single(board.Commands, command => command == Question);
    }
}
