using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;

namespace Daqifi.Core.BoardChecks;

/// <summary>A device that can also ask the board a question in text.</summary>
internal sealed class Board(IStreamTransport link) : DaqifiStreamingDevice("nightly", link)
{
    public async Task<string> AskAsync(string question)
    {
        var lines = await ExecuteTextCommandAsync(() => Send(new ScpiMessage(question)));
        return string.Join(" | ", lines.Select(l => l.Trim()).Where(l => l.Length > 0));
    }
}

/// <summary>Opens the board of this run, and no other.</summary>
internal sealed partial class Bench(RunOptions options, Action claim)
{
    /// <summary>Over WiFi a board refuses connections for some seconds after quick ones.</summary>
    public TimeSpan BetweenConnections { get; } = options.IsTcp && !options.Target.StartsWith("tcp:127.", StringComparison.Ordinal)
        ? TimeSpan.FromSeconds(3)
        : TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Whether the board may be busy when the next connection opens: a check of this run failed, or it left a stream
    /// running to see what happens. At any other time a busy board works for somebody else, and is left alone.
    /// </summary>
    public bool MayBeBusy { get; set; }

    /// <summary>Whether another board was there, or one that is busy or silent without our doing. Nothing may follow then.</summary>
    public bool WasRefused { get; private set; }

    public async Task<Board> ConnectAsync()
    {
        var board = new Board(Open()) { ExpectedSerialNumber = options.Serial };
        try
        {
            await board.ConnectAsync();
            await board.InitializeAsync();
            return board;
        }
        catch
        {
            await board.DisposeAsync();
            throw;
        }
    }

    /// <summary>Sends commands without Core's device in between, as another program would.</summary>
    public async Task SendRawAsync(params string[] commands)
    {
        using var link = Open();
        await link.ConnectAsync();
        foreach (var command in commands)
        {
            await link.Stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"));
            await Task.Delay(100);
        }

        await link.DisconnectAsync();
        await Task.Delay(BetweenConnections);
    }

    private CheckedLink Open() => new(OpenUnchecked(), this);

    private NotOurBoardException Refuse(string why)
    {
        WasRefused = true;
        return new NotOurBoardException(why);
    }

    private void Examine(Match? answer)
    {
        if (answer is null)
        {
            // A board that one of our checks made silent is a result like any other.
            throw MayBeBusy ? new CheckFailedException("the board does not answer") : Refuse("the board does not say who it is");
        }

        if (ulong.Parse(answer.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) != options.Serial)
        {
            throw Refuse("another board is there, so nothing was sent to it");
        }

        if (!MayBeBusy && (answer.Groups[2].Value != "0" || answer.Groups[3].Value != "0"))
        {
            throw Refuse("the board streams or records for another program, so it was left alone");
        }

        claim();
    }

    private IStreamTransport OpenUnchecked()
    {
        var isSimulatedCable = options.Target.StartsWith("sim:", StringComparison.Ordinal);
        if (!options.IsTcp && !isSimulatedCable)
        {
            return new SerialStreamTransport(options.Target);
        }

        var end = IPEndPoint.Parse(options.Target[4..]);
        var link = new TcpStreamTransport(end.Address, end.Port == 0 ? DaqifiDeviceFactory.DefaultTcpDataPort : end.Port);
        return isSimulatedCable ? new SimulatedCable(link) : link;
    }

    /// <summary>
    /// A link that is open only when the right board has answered on it. Core asks for the serial number too, but it
    /// has sent other commands by then, and a WiFi address can belong to another board since yesterday.
    /// </summary>
    private sealed partial class CheckedLink(IStreamTransport inner, Bench bench) : IStreamTransport
    {
        private static readonly byte[] s_question = "\r\n*IDN?;:SYST:StreamData?;:SYST:STOR:SD:ENA?\r\n"u8.ToArray();

        public event EventHandler<TransportStatusEventArgs>? StatusChanged
        {
            add => inner.StatusChanged += value;
            remove => inner.StatusChanged -= value;
        }

        public Stream Stream => inner.Stream;
        public bool IsConnected => inner.IsConnected;
        public string ConnectionInfo => inner.ConnectionInfo;
        public bool IsUsbConnection => inner.IsUsbConnection;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => inner.DisconnectAsync(cancellationToken);
        public void Dispose() => inner.Dispose();

        public async Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            await inner.ConnectAsync(retryOptions, cancellationToken);
            try
            {
                bench.Examine(await Task.Run(Ask, cancellationToken));
            }
            catch
            {
                await inner.DisconnectAsync(CancellationToken.None);
                throw;
            }
        }

        [GeneratedRegex(@"DAQiFi,[^,;\r\n]*,([0-9A-Fa-f]{1,16}),[^;\r\n]*;\s*(\d)\s*;\s*(\d)")]
        private static partial Regex Answer();

        private Match? Ask()
        {
            var got = "";
            var buffer = new byte[4096];
            for (var i = 0; i < 3; i++)
            {
                inner.Stream.Write(s_question);
                for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2);)
                {
                    try
                    {
                        // The links give up a read after a moment. The answer can be between the frames of a stream.
                        got = got[Math.Max(0, got.Length - 4096)..] + Encoding.Latin1.GetString(buffer, 0, inner.Stream.Read(buffer));
                    }
                    catch (TimeoutException)
                    {
                    }
                    catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
                    {
                    }

                    if (Answer().Match(got) is { Success: true } answer)
                    {
                        return answer;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>A link to the simulated board that Core takes for a USB cable, so that the SD card can be tried too.</summary>
    private sealed class SimulatedCable(TcpStreamTransport inner) : IStreamTransport
    {
        public event EventHandler<TransportStatusEventArgs>? StatusChanged
        {
            add => inner.StatusChanged += value;
            remove => inner.StatusChanged -= value;
        }

        public Stream Stream => inner.Stream;
        public bool IsConnected => inner.IsConnected;
        public string ConnectionInfo => inner.ConnectionInfo;
        public bool IsUsbConnection => true;
        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default) =>
            inner.ConnectAsync(retryOptions, cancellationToken);
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => inner.DisconnectAsync(cancellationToken);
        public void Dispose() => inner.Dispose();
    }
}

/// <summary>The samples of some channels while it lives, in the order of their arrival.</summary>
internal sealed class Recorder : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<IChannel, List<Sample>> _samples;

    public Recorder(IEnumerable<IChannel> channels)
    {
        _samples = channels.ToDictionary(c => c, _ => new List<Sample>());
        foreach (var channel in _samples.Keys)
        {
            channel.SampleReceived += Add;
        }
    }

    /// <param name="Tick">The clock of the board.</param>
    /// <param name="At">The clock of this computer, as <see cref="System.Diagnostics.Stopwatch"/> gives it.</param>
    public readonly record struct Sample(uint Tick, long At, double Value);

    public Sample[] Of(IChannel channel)
    {
        lock (_gate)
        {
            return [.. _samples[channel]];
        }
    }

    public void Dispose()
    {
        foreach (var channel in _samples.Keys)
        {
            channel.SampleReceived -= Add;
        }
    }

    private void Add(object? sender, SampleReceivedEventArgs e)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _samples[(IChannel)sender!].Add(new Sample(e.Sample.DeviceTimestamp ?? 0, now, e.Sample.Value));
        }
    }
}
