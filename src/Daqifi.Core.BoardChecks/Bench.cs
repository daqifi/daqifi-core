using System.Net;
using System.Text;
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
internal sealed class Bench(RunOptions options)
{
    /// <summary>Over WiFi a board refuses connections for some seconds after quick ones.</summary>
    public TimeSpan BetweenConnections { get; } = options.IsTcp && !options.Target.StartsWith("tcp:127.", StringComparison.Ordinal)
        ? TimeSpan.FromSeconds(3)
        : TimeSpan.FromMilliseconds(300);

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

    private IStreamTransport Open()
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
