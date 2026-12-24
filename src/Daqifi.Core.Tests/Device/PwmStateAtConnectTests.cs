using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A connect asks the board which pins have PWM running, because the board keeps PWM running when
/// only the link ends.
/// </summary>
public class PwmStateAtConnectTests
{
    private const string Question = "PWM:CHannel:ENable? ";

    /// <summary>What the board was asked and told about PWM, in order.</summary>
    private readonly List<string> _pwmCommands = [];

    [Fact]
    public async Task PinsThatRunPwm_AreInPwmModeAfterAConnect()
    {
        var board = BoardThatAnswers(pin => pin is 0 or 4 ? "1" : "0");
        using var device = board.ConnectDevice();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal([0, 4], PinsInPwm(device));

        device.Disconnect();
        Assert.Empty(PinsInPwm(device));

        // Pin 4 was stopped by somebody else meanwhile.
        board.Answers = Answer(pin => pin == 0 ? "1" : "0");
        await device.ConnectAsync();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal([0], PinsInPwm(device));

        // Only the capable pins were asked, and nothing was set.
        string[] questions = [.. new[] { 0, 3, 4, 5, 6, 7 }.Select(pin => Question + pin)];
        Assert.Equal([.. questions, .. questions], _pwmCommands);
    }

    [Theory]
    [InlineData("**ERROR: -113, \"Undefined header\"")]
    [InlineData("")]
    [InlineData("7")]
    public async Task ABoardWithoutAUsableAnswer_ConnectsWithPwmOff(string answer)
    {
        var board = BoardThatAnswers(pin => pin == 0 ? "1" : answer);
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Empty(PinsInPwm(device));
        Assert.Equal(0, board.QueuedErrors);
        Assert.Equal(6, _pwmCommands.Count);
    }

    [Fact]
    public async Task ABoardThatGoesSilentOnTheQuestion_StillConnects()
    {
        var board = new SdBoardDouble { DigitalPorts = 8 };
        var asked = false;
        board.Answers = command => (asked |= command.StartsWith(Question, StringComparison.Ordinal)) ? "" : null;
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(asked);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Empty(PinsInPwm(device));
    }

    [Fact]
    public async Task PwmStoppedWhileTheBoardIsAsked_StaysOff()
    {
        SdBoardDevice? device = null;
        var stopped = false;
        var board = BoardThatAnswers(pin =>
        {
            if (!stopped)
            {
                stopped = true;
                Task.Run(() => device!.SetPwmEnabled(Pins(device).First(p => p.ChannelNumber == 0), false))
                    .WaitAsync(SdBoardDouble.Bound).GetAwaiter().GetResult();
            }

            return pin == 0 ? "1" : "0";
        });
        using (device = board.ConnectDevice())
        {
            await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

            Assert.True(stopped);
            Assert.Empty(PinsInPwm(device));
            Assert.Equal("PWM:CHannel:ENable 0,0", _pwmCommands.Last());
        }
    }

    [Fact]
    public async Task AnObservingConnect_AsksNothing()
    {
        // The exchange would cost the other session's stream its frames, and take its errors.
        var board = BoardThatAnswers(_ => "1");
        using var device = board.ConnectDevice();
        device.PreserveActiveStream = true;

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Empty(_pwmCommands);
        Assert.Empty(PinsInPwm(device));
    }

    private SdBoardDouble BoardThatAnswers(Func<int, string> answer) =>
        new() { DigitalPorts = 8, Answers = Answer(answer) };

    private Func<string, string?> Answer(Func<int, string> answer) => command =>
    {
        if (!command.StartsWith("PWM:", StringComparison.Ordinal))
        {
            return null;
        }

        _pwmCommands.Add(command);
        return command.StartsWith(Question, StringComparison.Ordinal)
            ? answer(int.Parse(command[Question.Length..], System.Globalization.CultureInfo.InvariantCulture))
            : "";
    };

    private static IEnumerable<IDigitalChannel> Pins(DaqifiDevice device) =>
        device.GetChannelsSnapshot().OfType<IDigitalChannel>();

    private static int[] PinsInPwm(DaqifiDevice device) =>
        [.. Pins(device).Where(pin => pin.IsPwmEnabled).Select(pin => pin.ChannelNumber).Order()];
}
