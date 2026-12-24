using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// The whole messages, and what happens between the questions. <c>DaqifiDeviceInitializeTests</c>
/// covers the same diagnosis through a connect.
/// </summary>
public class ChannelPopulationDiagnosisTests
{
    private const string Identity = "DAQiFi,Nq1,7E2815916200E898,01-02";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2.5);

    [Fact]
    public async Task NoStatus_FromADeviceThatAnswers_SaysWhatItIsAndWhereItsOutputGoes()
    {
        var board = new Board([Identity], ["1"]);

        var ex = await board.Diagnosis.NoStatusAsync(Timeout, CancellationToken.None);

        Assert.Equal(
            "Device 'Bench' did not report its channel configuration within 2.5s. The device is responding — it "
            + $"answered *IDN? with '{Identity}' — but sent no status this connection could read. It reports stream "
            + "interface 1, which is where it sends its output (0 = USB, 1 = WiFi, 2 = SD card).",
            ex.Message);
        Assert.Equal(["*IDN?", "SYSTem:STReam:INTerface?"], board.Asked);
    }

    [Fact]
    public async Task UnidentifiedStatus_FromADeviceThatAnswers_SaysTheStatusMessageIsTheProblem()
    {
        var board = new Board([Identity]);

        var ex = await board.Diagnosis.UnidentifiedStatusAsync(
            Timeout, 16, 8, "no part number", CancellationToken.None);

        Assert.Equal(
            "Device 'Bench' reported channels but never identified itself within 2.5s. Its last status message "
            + "carried 16 analog and 8 digital channel(s), and no part number. Core will not report a device it "
            + "cannot identify: the channel resolution, the digital channels and the sample-rate ceiling would all "
            + $"be assumptions. The device does know what it is — it answered *IDN? with '{Identity}' — so its status "
            + "message is the problem, not the connection. Reboot or power-cycle the device, then connect again.",
            ex.Message);
        Assert.Equal(["*IDN?"], board.Asked);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NoStatus_WhenTheConnectionEndsDuringAQuestion_ReportsThatAndAsksNoMore(int question)
    {
        var board = new Board([Identity], ["1"]) { ConnectionEndsAtQuestion = question };

        await Assert.ThrowsAsync<ConnectionEndedException>(
            () => board.Diagnosis.NoStatusAsync(Timeout, CancellationToken.None));

        Assert.Equal(question, board.Asked.Count);
    }

    /// <summary>Answers each question with the next of <paramref name="replies"/>.</summary>
    private sealed class Board(params string[][] replies)
    {
        public List<string> Asked { get; } = [];

        public int ConnectionEndsAtQuestion { get; init; }

        public ChannelPopulationDiagnosis Diagnosis => new(
            "Bench",
            NullLogger.Instance,
            (query, _) =>
            {
                Asked.Add(query.Data);
                return Task.FromResult<IReadOnlyList<string>>(replies[Asked.Count - 1]);
            },
            () =>
            {
                if (Asked.Count == ConnectionEndsAtQuestion)
                {
                    throw new ConnectionEndedException();
                }
            });
    }

    private sealed class ConnectionEndedException : Exception;
}
