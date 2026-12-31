using System.Net;

namespace Daqifi.Mcp;

/// <summary>
/// Launch-time configuration for the MCP server, parsed from CLI flags.
/// </summary>
public sealed class ServerOptions
{
    /// <summary>
    /// When true, mutating tools (configure, set sample rate, start/stop logging) are refused, and
    /// connecting only observes the board (<c>DeviceConnectionOptions.Observing</c>).
    /// Discovery, connection, and read-only introspection remain available.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Optional upper bound enforced by <c>set_sample_rate</c>; requests above it are rejected.
    /// Null means only the device's hardware ceiling applies.
    /// </summary>
    public int? MaxSampleRateHz { get; init; }

    /// <summary>
    /// When true (the default), the server asks nuget.org once at startup whether a newer
    /// <c>Daqifi.Mcp</c> has been published, logs a one-line notice to stderr if so, and reports
    /// it from <c>get_server_info</c> (issue #727).
    /// </summary>
    /// <remarks>
    /// On by default because the failure it catches is silent: an install several releases behind
    /// exposes fewer tools than the current one, and neither the user nor the agent has any other
    /// signal that this is what they are looking at. It is one anonymous request to a static
    /// nuget.org index at startup, carrying no device data, and <c>--no-version-check</c> turns it
    /// off for anyone who would rather the server made no network call at all.
    /// </remarks>
    public bool VersionCheck { get; init; } = true;

    /// <summary>
    /// The serial ports discovery may open (<c>--serial-port</c>, repeatable); empty means every port
    /// a DAQiFi device could be on. See <see cref="RestrictsDiscovery"/>.
    /// </summary>
    public IReadOnlyList<string> SerialPorts { get; init; } = [];

    /// <summary>
    /// The addresses WiFi discovery asks (<c>--wifi-host</c>, repeatable); empty means a broadcast on
    /// every network. See <see cref="RestrictsDiscovery"/>.
    /// </summary>
    public IReadOnlyList<IPAddress> WifiHosts { get; init; } = [];

    /// <summary>
    /// Whether discovery is limited to named ports or addresses. Then it looks at nothing else: with
    /// only a port named there is no WiFi discovery, and with only an address no port is opened.
    /// Opening a port asserts DTR and asks the device a question, which can disturb another
    /// program's session on a bench with several units (issue #1231).
    /// </summary>
    public bool RestrictsDiscovery => SerialPorts.Count > 0 || WifiHosts.Count > 0;

    /// <summary>
    /// Parses MCP server launch flags.
    /// </summary>
    /// <param name="args">Process arguments, excluding the executable name.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="args"/> contains an unrecognized token, or <c>--max-sample-rate-hz</c>
    /// is not followed by a value: it is the last argument, or the next token starts with
    /// <c>-</c> and is not a number. Any other non-numeric or non-positive rate is ignored.
    /// Also when <c>--serial-port</c> or <c>--wifi-host</c> has no value, or the latter's is not an
    /// IP address.
    /// </exception>
    public static ServerOptions Parse(string[] args)
    {
        var readOnly = false;
        var versionCheck = true;
        int? maxRate = null;
        var serialPorts = new List<string>();
        var wifiHosts = new List<IPAddress>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--read-only":
                    readOnly = true;
                    break;
                case "--no-version-check":
                    versionCheck = false;
                    break;
                case "--max-sample-rate-hz":
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException("Option '--max-sample-rate-hz' requires a value.");
                    }

                    var value = args[++i];
                    var isNumber = int.TryParse(value, out var rate);

                    // A dash-led token that is not a number is an option, so the value is missing.
                    // Consuming it as a malformed rate would drop it unparsed: "--read-only", or
                    // the typo "-read-only", after this flag would start the server with writes
                    // enabled. A negative number such as "-5" is a value, ignored below.
                    if (!isNumber && value.StartsWith('-'))
                    {
                        throw new ArgumentException(
                            $"Option '--max-sample-rate-hz' requires a value, but was followed by '{value}'.");
                    }

                    // Ignore non-positive values; a cap of <= 0 would otherwise reject every rate.
                    if (isNumber && rate >= 1)
                    {
                        maxRate = rate;
                    }

                    break;
                case "--serial-port":
                    serialPorts.Add(RequireValue(args, ref i));
                    break;
                case "--wifi-host":
                    var host = RequireValue(args, ref i);
                    wifiHosts.Add(IPAddress.TryParse(host, out var address)
                        ? address
                        : throw new ArgumentException($"Option '--wifi-host' needs an IP address, not '{host}'."));
                    break;
                default:
                    throw new ArgumentException($"Unrecognized option '{args[i]}'.");
            }
        }

        return new ServerOptions
        {
            ReadOnly = readOnly,
            MaxSampleRateHz = maxRate,
            VersionCheck = versionCheck,
            SerialPorts = serialPorts,
            WifiHosts = wifiHosts,
        };
    }

    /// <summary>The token after the option at <paramref name="index"/>, which it moves on to.</summary>
    private static string RequireValue(string[] args, ref int index)
    {
        var option = args[index];
        if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]))
        {
            throw new ArgumentException($"Option '{option}' requires a value.");
        }

        // Neither a port nor an address starts with a dash, so this is the next option.
        return args[index].StartsWith('-')
            ? throw new ArgumentException($"Option '{option}' requires a value, but was followed by '{args[index]}'.")
            : args[index];
    }

    /// <summary>
    /// Handshake text sent as MCP <c>ServerInstructions</c>. The session rules already in the MCP
    /// README — not a second playbook.
    /// </summary>
    /// <remarks>
    /// The read-only rule is included only when the server is actually running read-only. Sent
    /// unconditionally it would be both noise and a hint that writes might be refused on a server
    /// where they will not be — and this text is paid on every session.
    /// </remarks>
    public string Instructions => ReadOnly ? $"{SessionRules}\n{ReadOnlyRule}" : SessionRules;

    private const string SessionRules =
        """
        - Discover first (`discover_devices`), then connect with a returned `deviceId`.
        - Retrieve before you stream, unless `discover_devices` reports a `firmwareVersion` of 3.7.3 or later (treat an empty or unknown version as older). On older firmware a live streaming session collapses the device's SD buffer (firmware #703), after which downloads come back empty until the device is power-cycled or another SD recording re-arms it.
        - Analog output is Nyquist 3 hardware. On any other board `set_analog_output` is refused outright.
        """;

    private const string ReadOnlyRule =
        "- This server is running with `--read-only`: tools that configure the device, drive an output, start or stop logging, or delete a file are refused. `connect_device` leaves the board as it is, and is refused for a board that does not describe itself while it streams or records. `read_channel_values`, `capture_samples` and `start_capture` are refused, because they would have to start the stream. `list_sd_files`, `get_sd_storage` and `download_sd_file` work, but are refused while the board is streaming or recording, because reading the card would end that.";

    public const string HelpText =
        """
        daqifi-mcp — Model Context Protocol server for DAQiFi devices

        Usage:
          daqifi-mcp [options]

        The server speaks MCP over stdio. Point an MCP-aware client (Claude Desktop,
        Claude Code, Cursor, Codex, ...) at the `daqifi-mcp` command.

        Options:
          --read-only               Block configuration, outputs and logging; connect without changing the board.
          --max-sample-rate-hz <n>  Reject set_sample_rate requests above <n> Hz.
          --serial-port <name>      Look for devices only on this USB port (COM5, /dev/ttyACM0). Repeatable.
          --wifi-host <ip>          Look for devices only at this IP address. Repeatable.
          --no-version-check        Do not ask nuget.org at startup whether a newer release exists.
          -h, --help                Show this help and exit.
        """;
}
