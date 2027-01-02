using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Daqifi.Mcp.Prompts;

/// <summary>
/// The jobs a <c>--read-only</c> server can still carry out, so they are the only prompts it
/// offers.
/// </summary>
/// <remarks>
/// Retrieving a log is the one job that survives read-only: <c>list_sd_files</c> and
/// <c>download_sd_file</c> are both allowed. Only the opening stop is not — a log can already be
/// running because something else started it (the desktop app, another client, or a session before
/// this server launched), and read-only refuses <c>stop_sd_logging</c>. It also refuses to read the
/// card then, because that would end the log, so the prompt has the agent say so. Everything in <see cref="DaqifiPrompts"/> opens by enabling channels or setting a
/// rate, which read-only refuses outright, so a read-only server that listed them would be
/// advertising four jobs it will not do. That is the same reasoning
/// <see cref="ServerOptions.Instructions"/> applies to the read-only rule itself.
/// </remarks>
[McpServerPromptType]
public static class ReadOnlyPrompts
{
    [McpServerPrompt(Name = "summarize_sd_log", Title = "Download and summarize an SD log")]
    [Description("Stop SD-card logging if it is running, download a log file, and summarize the data in it.")]
    public static string SummarizeSdLog(
        [Description("The log file on the card. Leave empty to list the card and use the most recent one.")] string fileName = "",
        [Description("The channel to summarize, e.g. 'AI0'. Leave empty to summarize every channel.")] string channel = "")
    {
        var which = string.IsNullOrWhiteSpace(fileName)
            ? "list the files on the card and take the most recent one"
            : $"download '{fileName}'";
        var what = string.IsNullOrWhiteSpace(channel)
            ? "every channel in it"
            : channel;

        return $"""
            If the device is still logging, stop it first so the file is complete. A read-only server
            refuses to stop it, and to read the card before it has ended: in that case say so and stop
            there.

            Then {which} and tell me the average on {what}.

            Download with the CSV export on, then call measure_capture with the captureId you get back: it has
            the average, and you do not have to read the rows. Say what csvError says, if there is one. Also tell me how many samples
            arrived versus how many the duration and sample rate imply, and say so plainly if the file came
            back empty rather than reporting an average of nothing.
            """;
    }
}
