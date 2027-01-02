using System.Globalization;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A board with the two calibration banks, by the rules of the firmware source (<c>SCPIADC.c</c>,
/// <c>daqifi_settings.c</c>, <c>app_freertos.c</c>). The queries read the live values only, a save takes the
/// live value of every channel, and a load of an empty bank is refused and changes nothing.
/// </summary>
internal sealed class CalibrationBoardDouble
{
    public const string ExecutionError = "-200,\"Execution error\"";
    public const string SettingsConflict = "-221,\"Settings conflict\"";

    private readonly string _firmware;
    private readonly Queue<string> _errors = new();

    public CalibrationBoardDouble(string firmware = "3.10.0")
    {
        _firmware = firmware;
        Channels = [0, 1, .. Enumerable.Range(248, 8)];
        Live = Uncalibrated();
        Board = new SdBoardDouble { Firmware = firmware, Answers = Answer };
    }

    public SdBoardDouble Board { get; }
    public IReadOnlyList<int> Channels { get; }
    public Dictionary<int, (double Slope, double Offset)> Live { get; private set; }
    public Dictionary<int, (double Slope, double Offset)>? Factory { get; set; }
    public Dictionary<int, (double Slope, double Offset)>? User { get; set; }

    /// <summary>The answer to <c>USECal?</c>: 0 factory, 1 user, 2 raw codes.</summary>
    public int Selected { get; set; }

    /// <summary>What <c>factory_slot</c> says, when it is not what the bank says.</summary>
    public string? FactorySlot { get; set; }

    /// <summary>What a second program that streams makes of each command that changes a value.</summary>
    public string? RefusesChangesWith { get; set; }

    /// <summary>What a command that starts with the key gets as an error.</summary>
    public Dictionary<string, string> Refusals { get; } = [];

    /// <summary>How often the board still takes a command before it refuses each further one.</summary>
    public Dictionary<string, int> TakenBeforeARefusal { get; } = [];

    /// <summary>How many answers to a value query are lost, after <see cref="AnswersBeforeTheLoss"/>.</summary>
    public int LostAnswers { get; set; }

    /// <summary>How many value queries get their answer before one is lost.</summary>
    public int AnswersBeforeTheLoss { get; set; }

    /// <summary>How often a bank or the choice was written to the flash memory.</summary>
    public int Writes { get; private set; }

    /// <summary>Whether a save stores something else than the live values.</summary>
    public bool SavesWrongValues { get; set; }

    public static Dictionary<int, (double Slope, double Offset)> Calibration(double seed) =>
        new CalibrationBoardDouble().Channels.ToDictionary(
            channel => channel, channel => (1 + (seed / 3) + (channel / 7000.0), (seed / 11) - (channel / 13000.0)));

    public Dictionary<int, (double Slope, double Offset)> Uncalibrated() =>
        Channels.ToDictionary(channel => channel, _ => (1.0, 0.0));

    /// <summary>A start of the board.</summary>
    public void Boot()
    {
        Live = Uncalibrated();
        if (Factory == null && Version.Parse(_firmware) < new Version(3, 9, 0))
        {
            Factory = Uncalibrated();
        }

        Live = new(Factory ?? Live);
        Live = new(Selected == 1 ? User ?? Live : Live);
    }

    /// <summary>An update over bootloader 1.4.</summary>
    public void UpdateWithErase()
    {
        Factory = User = null;
        Selected = 0;
        Boot();
        Writes = 0;
    }

    public async Task<SdBoardDevice> ConnectAsync()
    {
        Boot();
        return await Board.ConnectInitializedDeviceAsync();
    }

    private string? Answer(string command)
    {
        if (command == "SYSTem:ERRor?")
        {
            return _errors.TryDequeue(out var error) ? error : null;
        }

        if (command == "CONFigure:CAPabilities:JSON?")
        {
            return Document();
        }

        if (!command.StartsWith("CONFigure:ADC:", StringComparison.Ordinal))
        {
            return null;
        }

        if (TakenBeforeARefusal.TryGetValue(command, out var left))
        {
            TakenBeforeARefusal[command] = Math.Max(0, left - 1);
            if (left == 0)
            {
                return Refuse(SettingsConflict);
            }
        }

        var refusal = Refusals.FirstOrDefault(entry => command.StartsWith(entry.Key, StringComparison.Ordinal)).Value
            ?? (command.Contains('?') ? null : RefusesChangesWith);
        return refusal != null ? Refuse(refusal) : Run(command);
    }

    private string Run(string command)
    {
        var parts = command.Split(' ', ',');
        switch (parts[0])
        {
            case "CONFigure:ADC:chanCALM?" or "CONFigure:ADC:chanCALB?" when LostAnswers > 0 && AnswersBeforeTheLoss-- <= 0:
                LostAnswers--;
                return "";
            case "CONFigure:ADC:chanCALM?" or "CONFigure:ADC:chanCALB?" when !Live.ContainsKey(Number(parts[1])):
                return Refuse("-222,\"Data out of range\"");
            case "CONFigure:ADC:chanCALM?":
                return Text(Live[Number(parts[1])].Slope);
            case "CONFigure:ADC:chanCALB?":
                return Text(Live[Number(parts[1])].Offset);
            case "CONFigure:ADC:chanCALM":
                Live[Number(parts[1])] = (Value(parts[2]), Live[Number(parts[1])].Offset);
                return "";
            case "CONFigure:ADC:chanCALB":
                Live[Number(parts[1])] = (Live[Number(parts[1])].Slope, Value(parts[2]));
                return "";
            case "CONFigure:ADC:LOADFcal":
                return Load(Factory);
            case "CONFigure:ADC:LOADcal":
                return Load(User);
            case "CONFigure:ADC:SAVEFcal":
                Factory = Saved();
                return "";
            case "CONFigure:ADC:SAVEcal":
                User = Saved();
                return "";
            case "CONFigure:ADC:USECal?":
                return $"{Selected}";
            case "CONFigure:ADC:USECal":
                var bank = parts[1] == "1" ? User : Factory;
                if (bank != null)
                {
                    Selected = Number(parts[1]);
                    Writes++;
                }

                return Load(bank);
            default:
                return Refuse("-113,\"Undefined header\"");
        }
    }

    private Dictionary<int, (double Slope, double Offset)> Saved()
    {
        Writes++;
        return SavesWrongValues ? Uncalibrated() : new(Live);
    }

    private string Load(Dictionary<int, (double Slope, double Offset)>? bank)
    {
        if (bank == null)
        {
            return Refuse(ExecutionError);
        }

        Live = new(bank);
        return "";
    }

    private string Refuse(string error)
    {
        _errors.Enqueue(error);
        return "";
    }

    /// <summary>As the firmware prints a number: 15 digits, and from v3.9.0 as many as it needs.</summary>
    private string Text(double value) =>
        value.ToString(Version.Parse(_firmware) < new Version(3, 9, 0) ? "G15" : "R", CultureInfo.InvariantCulture);

    private string? Document()
    {
        var version = Version.Parse(_firmware);
        var present = Factory != null ? "true" : "false";
        var calibration = version < new Version(3, 9, 0) ? ""
            : version < new Version(3, 10, 0) ? $",\"cal\":{{\"factory_present\":{present},\"source\":\"none\"}}"
            : $",\"cal\":{{\"factory_present\":{present},\"factory_slot\":\"{FactorySlot ?? (Factory != null ? "valid" : "blank")}\","
              + $"\"source\":\"none\",\"cal_channel_ids\":[{string.Join(",", Channels)}]}}";
        return $"{{\"schema_version\":2,\"identity\":{{\"vendor\":\"DAQiFi\"{calibration}}},\"channels\":[]}}";
    }

    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);

    private static double Value(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
