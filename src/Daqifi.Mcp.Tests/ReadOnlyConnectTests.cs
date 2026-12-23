using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Google.Protobuf;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// What <c>connect_device</c> and the ways out of a connection put on the wire (issue #1237). The
/// board is a TCP server on this machine, so the commands are the ones the real connect path sends,
/// from the registry down to the socket.
/// </summary>
public class ReadOnlyConnectTests
{
    private const string DeviceId = "wifi:77";

    /// <summary>
    /// Everything a read-only connect sends. All but the first only ask. The first switches off the
    /// echo of this connection's own console, without which its replies cannot be read.
    /// </summary>
    private static readonly string[] ReadOnlyConnect =
    [
        "SYSTem:ECHO -1",
        "SYSTem:SYSInfoPB?",
        "CONFigure:CAPabilities:APIVersion?",
        "CONFigure:CAPabilities:JSON?",
        "SYSTem:STReam:START?",
    ];

    [Fact]
    public async Task ReadOnly_ConnectingAndLeaving_OnlyAsksTheBoard()
    {
        await using var board = new LoopbackBoard();
        var agent = NewAgent(board, readOnly: true);

        // Twice, because a dropped or closed connection is only ever reopened by another
        // connect_device: this server does not switch Core's automatic reconnect on.
        for (var connection = 0; connection < 2; connection++)
        {
            await agent.ConnectAsync(DeviceId, CancellationToken.None);
            Assert.True((await agent.DisconnectAsync(DeviceId)).WasConnected);
            Assert.Equal(ReadOnlyConnect, await board.NextSessionAsync());
        }

        await agent.ConnectAsync(DeviceId, CancellationToken.None);
        await agent.ShutdownAsync();
        Assert.Equal(ReadOnlyConnect, await board.NextSessionAsync());
    }

    [Fact]
    public async Task Writable_Connecting_StillTakesControlOfTheBoard()
    {
        await using var board = new LoopbackBoard();
        var agent = NewAgent(board, readOnly: false);

        await agent.ConnectAsync(DeviceId, CancellationToken.None);
        await agent.DisconnectAsync(DeviceId);

        Assert.Equal(
            [
                "SYSTem:StopStreamData",
                "SYSTem:ERRor?",
                "SYSTem:ECHO -1",
                "SYSTem:POWer:STATe 1",
                "SYSTem:STReam:FORmat 0",
                "SYSTem:SYSInfoPB?",
                "CONFigure:CAPabilities:APIVersion?",
                "CONFigure:CAPabilities:JSON?",
                "SYSTem:STReam:START?",
            ],
            await board.NextSessionAsync());
    }

    // Firmware 3.10.0 describes itself to nobody while it streams or records (#1233).
    [Fact]
    public async Task ReadOnly_ABoardThatRefusesDuringASession_IsLeftAlone_AndTheErrorSaysWhatToDo()
    {
        await using var board = new LoopbackBoard { SessionIsLive = true };
        var agent = NewAgent(board, readOnly: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.ConnectAsync(DeviceId, CancellationToken.None));

        Assert.IsType<ScpiInitializationErrorException>(ex.InnerException);
        Assert.Contains("streaming or recording", ex.Message);
        Assert.Contains("--read-only", ex.Message);
        Assert.Contains("connect again", ex.Message);
        Assert.Empty(agent.ListConnected().Devices);
        Assert.Equal(["SYSTem:ECHO -1"], await board.NextSessionAsync());
    }

    // The same refusal on the connection that carries the stream, where that firmware is silent
    // about it and the connect only runs out of time.
    [Fact]
    public void ReadOnly_ABoardThatNeverDescribesItself_GetsTheSameAdvice()
    {
        var ex = DaqifiAgent.ReadOnlyConnectRefused(new ChannelPopulationTimeoutException("No answer."));

        Assert.StartsWith("No answer.", ex.Message);
        Assert.Contains("--read-only", ex.Message);
        Assert.Contains("connect again", ex.Message);
    }

    private static DaqifiAgent NewAgent(LoopbackBoard board, bool readOnly)
    {
        var agent = new DaqifiAgent(new ServerOptions { ReadOnly = readOnly });
        agent.AddDiscovered(DeviceId, new DeviceInfo
        {
            Name = "Loopback board",
            SerialNumber = "77",
            ConnectionType = ConnectionType.Wifi,
            IpAddress = IPAddress.Loopback,
            Port = board.Port,
        });
        return agent;
    }

    /// <summary>A Nyquist 1 on firmware 3.9.1, as far as a connect can tell.</summary>
    private sealed class LoopbackBoard : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly System.Threading.Channels.Channel<IReadOnlyList<string>> _sessions =
            System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<string>>();
        private readonly CancellationTokenSource _disposing = new();
        private readonly Task _serving;

        public LoopbackBoard()
        {
            _listener.Start();
            _serving = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Whether a stream or recording runs, which firmware 3.10.0 refuses setters for.</summary>
        public bool SessionIsLive { get; init; }

        /// <summary>
        /// The commands of the next connection, complete because it is only reported once the other
        /// side has closed it. A command sent again, because a slow machine was late to read the
        /// reply, is listed once.
        /// </summary>
        public async Task<IReadOnlyList<string>> NextSessionAsync() =>
            await _sessions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));

        public async ValueTask DisposeAsync()
        {
            // Ends a connection that a failed test left open, too.
            await _disposing.CancelAsync();
            await _serving;
            _listener.Stop();
            _disposing.Dispose();
        }

        private async Task ServeAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_disposing.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                using (client)
                {
                    var commands = new List<string>();
                    try
                    {
                        var stream = client.GetStream();
                        using var reader = new StreamReader(stream, Encoding.ASCII);
                        while (await reader.ReadLineAsync(_disposing.Token) is { } line)
                        {
                            var command = line.Trim();
                            if (command.Length == 0)
                            {
                                continue;
                            }

                            commands.Add(command);
                            if (Reply(command) is { } reply)
                            {
                                await stream.WriteAsync(reply);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException)
                    {
                        // The host closed the connection with a reply still on its way, or the test
                        // is over.
                    }

                    _sessions.Writer.TryWrite(commands.Distinct().ToList());
                }
            }
        }

        private byte[]? Reply(string command)
        {
            if (command == "SYSTem:SYSInfoPB?")
            {
                using var status = new MemoryStream();
                new DaqifiOutMessage
                {
                    DevicePn = "Nq1",
                    DeviceSn = 77,
                    DeviceFwRev = "3.9.1",
                    AnalogInPortNum = 2,
                    DigitalPortNum = 2,
                }.WriteDelimitedTo(status);
                return status.ToArray();
            }

            var text = command switch
            {
                "SYSTem:ECHO -1" when SessionIsLive => "**ERROR: -221, \"Settings conflict\"",
                "SYSTem:ERRor?" => "0,\"No error\"",
                "CONFigure:CAPabilities:APIVersion?" => "1",
                "CONFigure:CAPabilities:JSON?" => "{\"schema_version\":1}",
                "SYSTem:STReam:START?" => "100",
                _ => null,
            };
            return text is null ? null : Encoding.ASCII.GetBytes(text + "\r\n");
        }
    }
}
