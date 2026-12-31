using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Discovery;
using Google.Protobuf;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// A Nyquist 1, on the first firmware whose SD card Core reads over WiFi, as far as the tools can
/// tell: a TCP server on this machine, so the commands are the ones the real path sends, from the
/// registry down to the socket.
/// </summary>
internal sealed class LoopbackBoard : IAsyncDisposable
{
    public const string DeviceId = "wifi:77";

    /// <summary>The question whether a stream or recording runs.</summary>
    public const string AskIfBusy = "SYSTem:StreamData?";

    /// <summary>Asked before a question whose late answer could be taken for another one's.</summary>
    public const string AskWhichBoard = "*IDN?";

    /// <summary>An agent that has discovered this board as <see cref="DeviceId"/>.</summary>
    public DaqifiAgent NewAgent(bool readOnly)
    {
        var agent = new DaqifiAgent(new ServerOptions { ReadOnly = readOnly });
        agent.AddDiscovered(DeviceId, new DeviceInfo
        {
            Name = "Loopback board",
            SerialNumber = "77",
            ConnectionType = ConnectionType.Wifi,
            IpAddress = IPAddress.Loopback,
            Port = Port,
        });
        return agent;
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly System.Threading.Channels.Channel<IReadOnlyList<string>> _sessions =
        System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<string>>();
    private readonly CancellationTokenSource _disposing = new();
    private readonly List<string> _commands = [];
    private readonly Task _serving;

    public LoopbackBoard()
    {
        _listener.Start();
        _serving = Task.Run(ServeAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The first one whose SD card Core reads over WiFi, unless a test needs another.</summary>
    public string Firmware { get; init; } = "3.10.1";

    /// <summary>Whether a stream or recording runs, which firmware 3.10.0 refuses setters for.</summary>
    public bool SessionIsLive { get; init; }

    /// <summary>The answer to <c>SYSTem:StreamData?</c>; none when null.</summary>
    public string? StreamingAnswer { get; set; }

    /// <summary>
    /// The answer to <c>SYSTem:STReam:INTerface?</c>: 0 is USB, 1 is WiFi, 2 is the SD card. By default
    /// USB, so another program: this server is on WiFi.
    /// </summary>
    public string StreamsTo { get; init; } = "0";

    /// <summary>
    /// What the board puts in its error queue instead of starting a stream; it then says that it is
    /// not streaming. Null for a board that takes the start and sends nothing.
    /// </summary>
    public string? StartRefusal { get; init; }

    private string? _queuedError;

    /// <summary>Whether another program starts a stream as soon as the card has been listed.</summary>
    public bool StreamsAfterListing { get; init; }

    /// <summary>Leaves what was sent so far out of <see cref="NextSessionAsync"/>.</summary>
    public void ForgetCommands()
    {
        lock (_commands)
        {
            _commands.Clear();
        }
    }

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
            catch (Exception ex) when (ex is OperationCanceledException or SocketException
                && _disposing.IsCancellationRequested)
            {
                // On Windows an accept cancelled just as it starts can end as an aborted socket
                // operation instead of a cancellation.
                return;
            }

            using (client)
            {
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

                        lock (_commands)
                        {
                            _commands.Add(command);
                        }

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

                lock (_commands)
                {
                    _sessions.Writer.TryWrite(_commands.Distinct().ToList());
                    _commands.Clear();
                }
            }
        }
    }

    private byte[]? Reply(string command)
    {
        if (command == "SYSTem:STORage:SD:LIST?" && StreamsAfterListing)
        {
            StreamingAnswer = "1";
        }

        if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
        {
            StreamingAnswer = StartRefusal is null ? "1" : "0";
            _queuedError = StartRefusal;
        }

        if (command == "SYSTem:ERRor?" && _queuedError is { } error)
        {
            _queuedError = null;
            return Encoding.ASCII.GetBytes(error + "\r\n");
        }

        if (command == "SYSTem:SYSInfoPB?")
        {
            using var status = new MemoryStream();
            new DaqifiOutMessage
            {
                DevicePn = "Nq1",
                DeviceSn = 77,
                DeviceFwRev = Firmware,
                AnalogInPortNum = 2,
                DigitalPortNum = 2,
            }.WriteDelimitedTo(status);
            return status.ToArray();
        }

        var text = command switch
        {
            AskIfBusy => StreamingAnswer,
            "SYSTem:STReam:INTerface?" => StreamsTo,
            AskWhichBoard => "DAQiFi,Nq1,000000000000004D,01-02",
            "SYSTem:ECHO?" => "-1",
            "SYSTem:STORage:SD:LIST?" => "Daqifi/log.bin 3\r\n__END_OF_LIST__ OK",
            "SYSTem:STORage:SD:SPACe?" => "750,1000",
            "SYSTem:STORage:SD:GET \"log.bin\"" => "abc__END_OF_FILE__",
            "SYSTem:ECHO -1" when SessionIsLive => "**ERROR: -221, \"Settings conflict\"",
            "SYSTem:ERRor?" => "0,\"No error\"",
            "CONFigure:CAPabilities:APIVersion?" => "1",
            "CONFigure:CAPabilities:JSON?" => "{\"schema_version\":1}",
            "SYSTem:STReam:START?" => "100",
            "PWM:CHannel:ENable? 0" => "0",
            _ => null,
        };
        return text is null ? null : Encoding.ASCII.GetBytes(text + "\r\n");
    }
}
