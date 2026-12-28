using System.Globalization;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A board that follows the rules of firmware 3.10.0, as read from its source (<c>SCPIDIO.c</c>,
/// <c>UserEdge.c</c>, <c>UserIC.c</c>). It counts on DIO 0, 3, 11 and 12, with one counter for each
/// pair, and has signals to measure. A refusal goes only into the error queue, and gives no reason.
/// </summary>
internal sealed class PulseBoardDouble
{
    public PulseBoardDouble(string firmware = "3.10.0") =>
        Board = new SdBoardDouble { DigitalPorts = 16, Firmware = firmware, Answers = Answer };

    public SdBoardDouble Board { get; }

    /// <summary>The count of each terminal that has a counter running.</summary>
    public Dictionary<int, long> Counts { get; } = [];

    /// <summary>The answer to each measurement. There is no signal for the others.</summary>
    public Dictionary<string, string> Signals { get; } = [];

    public Queue<string> Errors { get; } = new();

    /// <summary>Whether a measurement never ends. The board then answers nothing more.</summary>
    public bool MeasuresForever { get; init; }

    private bool _isStuck;

    public bool KnowsTheCommands { get; init; } = true;

    /// <summary>A reply to an earlier command, which comes in front of the next answer.</summary>
    public string? LateReply { get; set; }

    /// <summary>What happens while the board measures.</summary>
    public Action? Measuring { get; set; }

    public Task<SdBoardDevice> ConnectAsync() => Board.ConnectInitializedDeviceAsync();

    public static IDigitalChannel Pin(DaqifiStreamingDevice device, int number) =>
        device.GetChannelsSnapshot().OfType<IDigitalChannel>().First(pin => pin.ChannelNumber == number);

    public static bool IsAboutPulses(string command) =>
        command.StartsWith("DIO:COUNter", StringComparison.Ordinal)
        || command.StartsWith("DIO:MEASure", StringComparison.Ordinal);

    private string? Answer(string command)
    {
        if (_isStuck)
        {
            return "";
        }

        if (command == "SYSTem:ERRor?")
        {
            return Errors.TryDequeue(out var error) ? error : null;
        }

        if (!IsAboutPulses(command))
        {
            return null;
        }

        if (!KnowsTheCommands)
        {
            return Refuse("-113,\"Undefined header\"");
        }

        var late = LateReply is { } reply ? reply + "\r\n" : "";
        LateReply = null;
        return late + Run(command);
    }

    private string Run(string command)
    {
        var parts = command.Split(' ', ',');
        var pin = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var other = pin switch { 0 => 11, 11 => 0, 3 => 12, 12 => 3, _ => -1 };
        switch (parts[0])
        {
            case "DIO:COUNter?":
                return $"{Counts.GetValueOrDefault(pin)}";
            case "DIO:COUNter:ENAble?":
                return Counts.ContainsKey(pin) ? "1" : "0";
            case "DIO:COUNter:ENAble" when other < 0 || Counts.ContainsKey(other):
            case "DIO:COUNter:CLEar" when !Counts.ContainsKey(pin):
                return Refuse("-200,\"Execution error\"");
            case "DIO:COUNter:ENAble" when parts[2] == "1":
                Counts.TryAdd(pin, 0);
                return "";
            case "DIO:COUNter:ENAble":
                Counts.Remove(pin);
                return "";
            case "DIO:COUNter:CLEar":
                Counts[pin] = 0;
                return "";
            default:
                Measuring?.Invoke();
                if (MeasuresForever)
                {
                    _isStuck = true;
                    return "";
                }

                return Signals.TryGetValue(command, out var measured) ? measured : Refuse("-200,\"Execution error\"");
        }
    }

    private string Refuse(string error)
    {
        Errors.Enqueue(error);
        return "";
    }
}
