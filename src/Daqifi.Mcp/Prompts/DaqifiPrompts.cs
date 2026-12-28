using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Daqifi.Mcp.Prompts;

/// <summary>
/// The measurements people actually ask a DAQ for, as MCP prompts.
/// </summary>
/// <remarks>
/// <para>
/// Each one returns the request a user would have typed, with the tool order spelled out. The
/// tool descriptions already say what each tool does in isolation; what they cannot say is which
/// four to call, in what order, to answer "is this signal noisy?". A client lists these as
/// ready-made starting points, so the common jobs do not have to be assembled from scratch —
/// correctly — by every user on their first session.
/// </para>
/// <para>
/// They are deliberately parameterized thinly: the channel and the duration, which is what
/// differs between two runs of the same job. Anything else the agent works out from the device,
/// as it would have anyway.
/// </para>
/// </remarks>
[McpServerPromptType]
public static class DaqifiPrompts
{
    [McpServerPrompt(Name = "check_for_noise", Title = "Check a signal for noise")]
    [Description("Capture a block of live data from a DAQiFi device and report whether any channel looks noisy.")]
    public static string CheckForNoise(
        [Description("Analog channels to look at, e.g. '0-3' or '0,2,5'. Defaults to 0-3.")] string channels = "0-3",
        [Description("How long to capture for, in milliseconds (default 2000).")] int durationMs = 2000)
        => $"""
            Capture {durationMs} ms off analog channels {channels} on my DAQiFi and tell me if anything looks noisy.

            Discover the device and connect to it first, then enable exactly those analog channels, set a
            sample rate that comfortably covers what you expect to see, and call capture_samples with
            exportCsv so that the whole {durationMs} ms is captured. Report per channel, from the statistics
            in the result and not from the rows: the mean, the peak-to-peak (maximum minus minimum) and the
            standardDeviation, which is the noise. Then look in the csvPath file for anything periodic (mains
            hum at 50/60 Hz is the usual suspect); if you cannot open files, capture again without exportCsv
            and use the rows. Compare measuredRateHz and deviceClockRateHz with the rate you asked for
            before you trust a frequency you read out of the data. If the result has a warning, the data
            stopped before the capture ended: tell me.
            """;

    [McpServerPrompt(Name = "start_sd_log", Title = "Log to the SD card")]
    [Description("Discover a DAQiFi device, configure channels and rate, and start on-device SD-card logging.")]
    public static string StartSdLog(
        [Description("Analog channels to log, e.g. '0-3' or '0,2,5'. Defaults to 0-3.")] string channels = "0-3",
        [Description("Sample rate in Hz (default 1000).")] int sampleRateHz = 1000)
        => $"""
            Discover my DAQiFi, connect, enable analog channels {channels} at {sampleRateHz} Hz, and start logging to the SD card.

            SD logging needs the USB/serial connection, not WiFi — the card and the radio share a bus — so
            connect over USB. Check the card has room before you start, and tell me the log file name the
            device is writing to, because I will need it to download the log later. Tell me also that the
            log ends when I close this app.
            """;

    [McpServerPrompt(Name = "read_voltage_now", Title = "Read a voltage now")]
    [Description("Read the voltage currently on one analog input of a DAQiFi device.")]
    public static string ReadVoltageNow(
        [Description("The analog input channel number (default 0).")] int channel = 0)
        => $"""
            What voltage is on analog channel {channel} right now?

            Discover and connect, enable that one channel, and read its latest value. A channel that comes
            back null is one that went silent — say that, rather than reporting it as 0 V. Leave the device
            as you found it when you are done.
            """;

    [McpServerPrompt(Name = "drive_and_measure", Title = "Drive an output and measure the response")]
    [Description("Drive a digital output on a DAQiFi device and capture an analog input across the edge to see what happened.")]
    public static string DriveAndMeasure(
        [Description("The digital channel to drive (default 3).")] int digitalChannel = 3,
        [Description("The analog channel to measure (default 0).")] int analogChannel = 0,
        [Description("How long to measure for, in milliseconds (default 1000).")] int durationMs = 1000)
        => $"""
            Drive digital channel {digitalChannel} high while capturing analog channel {analogChannel} for {durationMs} ms, so I can see what the output did to it.

            Enable analog channel {analogChannel} and digital channel {digitalChannel}, set a sample rate fast enough to
            resolve the response, then use drive_and_capture: it starts the capture, drives the pin
            part-way through and returns the rows, so the edge and the response are in one capture. Tell
            me the level before and after, and how long the response took, measured from the transition
            in the DIO{digitalChannel} column — edgeIssuedAtMs is only when the command was issued by this machine, not
            when the pin moved, so do not time the response from it. Drive the digital channel low again afterwards unless I say otherwise —
            leaving an output asserted is a surprise for whatever is wired to it.
            """;

    [McpServerPrompt(Name = "run_bench_test", Title = "Run a test and write a report")]
    [Description("Describe a bench test in words. The agent plans it, runs it on a DAQiFi device, checks the limits and writes a pass/fail report.")]
    public static string RunBenchTest(
        [Description("The test in your words: what is wired where, what to do, and what counts as a pass.")]
        string test = "The voltage on analog channel 0 stays between 4.75 and 5.25 V for 10 seconds.")
        => $"""
            Run this test on my DAQiFi and give me a report:

            {test}

            Plan it first and show me the plan in a few lines: the channels and what is wired to them, the
            sample rate, how long, every output you will drive and the level it has during and after the test, and each limit
            with its unit.
            If I did not say what counts as a pass, ask me; do not make up a limit. Wait for my yes before you
            drive an output, because something is wired to it.

            Then discover the device, connect, configure the channels, give an input its unit with
            label_analog_channel when it has a sensor, and set the rate. Record to a file: capture_samples or
            drive_and_capture with exportCsv, or start_capture for more than a minute. Then call test_capture with
            the limits from the plan. Do not change a limit after you have seen the data, and do not repeat a test
            that failed until it passes; if you repeat one, say so and report each run.

            Tell me the verdict first, then what failed and when, every warning, and where the report is.
            Incomplete is not a pass. Leave each output that you drove at the level the plan gives for after the
            test, also when the test failed or stopped.
            """;
}
