using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The integrity manifests (<c>&lt;recording&gt;.mfst</c>) firmware v3.10.0 and later writes in the
/// log directory (issue #1235, daqifi-nyquist-firmware#1124). A manifest is not a log file, and one
/// that outlives its recording makes the firmware refuse a new recording of that name. It is deleted
/// with the last part it describes, and only after its contents were read: the name alone proves
/// nothing about a file.
/// </summary>
public partial class SdCardOperationsCollaboratorTests
{
    [Fact]
    public async Task GetSdCardFilesAsync_ManifestsOfListedRecordings_AreLeftOut()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst", "exp-1.csv", "LOG.BIN", "log.bin.MFST", "P001/deep.bin", "deep.bin.mfst",
            "P002/part-7.csv", "part.csv.mfst");

        var files = await card.Ops.GetSdCardFilesAsync();

        var expected = new[] { "exp.csv", "exp-1.csv", "LOG.BIN", "P001/deep.bin", "P002/part-7.csv" };
        Assert.Equal(expected, files.Select(f => f.RelativePath));
        Assert.Equal(expected, card.Ops.SdCardFiles.Select(f => f.RelativePath));
    }

    [Theory]
    [InlineData("gone.csv.mfst")]
    [InlineData("exp.mfst")]
    [InlineData("exp-1.csv.mfst")]
    [InlineData("exp-01.csv.mfst")]
    [InlineData("P002/exp.csv.mfst")]
    [InlineData("sub/exp.csv.mfst")]
    [InlineData(".mfst")]
    public async Task GetSdCardFilesAsync_ManifestWithoutItsRecording_IsListed(string orphan)
    {
        var card = new FakeCard("exp.csv", orphan);

        var files = await card.Ops.GetSdCardFilesAsync();

        Assert.Equal(new[] { "exp.csv", orphan }, files.Select(f => f.RelativePath));
    }

    [Theory]
    [InlineData("exp.csv", "exp.csv.mfst")]
    [InlineData("exp.csv", "EXP.CSV.MFST")]
    [InlineData("exp-1.csv", "exp.csv.mfst")]
    [InlineData("P001/exp-1.csv", "exp.csv.mfst")]
    [InlineData("P001/exp.csv", "exp.csv.mfst")]
    [InlineData("P001/exp.csv", "P001/exp.csv.mfst")]
    [InlineData("sub/exp.csv", "sub/exp.csv.mfst")]
    public async Task DeleteSdCardFileAsync_Recording_DeletesItsManifestToo(string recording, string manifest)
    {
        var card = new FakeCard(recording, manifest, "other.csv", "other.csv.mfst");
        card.Contents[manifest] = Record(recording);

        await card.Ops.DeleteSdCardFileAsync(recording);

        Assert.Equal(new[] { recording, manifest }, card.Deletes);
        Assert.Equal(new[] { "other.csv", "other.csv.mfst" }, card.Files);
        Assert.Equal("other.csv", Assert.Single(card.Ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_LastRecordingOnTheCard_LeavesTheCardEmpty()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Empty(card.Files);
        Assert.Empty(card.Ops.SdCardFiles);
    }

    [Theory]
    [InlineData("exp.csv", "exp.mfst")]
    [InlineData("exp.csv", "exp.csv.mfst.bak")]
    [InlineData("exp.csv", "myexp.csv.mfst")]
    [InlineData("exp.csv", "sub/exp.csv.mfst")]
    [InlineData("sub/exp.csv", "exp.csv.mfst")]
    [InlineData("exp.csv.mfst", "exp.csv.mfst.mfst")]
    public async Task DeleteSdCardFileAsync_NameThatOnlyResemblesTheManifest_IsKept(string recording, string lookalike)
    {
        var card = new FakeCard(recording, lookalike);
        card.Contents[lookalike] = Record(recording);

        await card.Ops.DeleteSdCardFileAsync(recording);

        Assert.Equal(new[] { recording }, card.Deletes);
        Assert.Equal(new[] { lookalike }, card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_NoManifestOnTheCard_SendsOneDelete()
    {
        // Firmware below v3.10.0 writes no manifests; a delete of an absent one is an error.
        var card = new FakeCard("exp.csv", "other.csv");

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv" }, card.Deletes);
    }

    [Theory]
    [InlineData("exp.csv", "exp-1.csv", "exp-2.csv")]
    [InlineData("P001/exp.csv", "P001/exp-1.csv", "P002/exp-2.csv")]
    public async Task DeleteSdCardFileAsync_SplitRecording_KeepsTheManifestUntilTheLastPartGoes(params string[] parts)
    {
        var card = new FakeCard([.. parts, "exp.csv.mfst"]);
        card.Contents["exp.csv.mfst"] = string.Concat(parts.Select(Record));

        foreach (var part in parts.SkipLast(1))
        {
            await card.Ops.DeleteSdCardFileAsync(part);

            Assert.Contains("exp.csv.mfst", card.Files);
            Assert.DoesNotContain(card.Ops.SdCardFiles, f => f.FileName == "exp.csv.mfst");
        }

        await card.Ops.DeleteSdCardFileAsync(parts[^1]);

        Assert.Empty(card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_SameNameElsewhere_DeletesTheManifestThatDescribesTheDeletedFile()
    {
        // Two files share the name; the manifest's contents say which one it is about.
        var card = new FakeCard("exp.csv", "P001/exp.csv", "exp.csv.mfst");
        card.Contents["exp.csv.mfst"] = Record("P001/exp.csv");

        await card.Ops.DeleteSdCardFileAsync("exp.csv");
        Assert.Equal(new[] { "P001/exp.csv", "exp.csv.mfst" }, card.Files);

        await card.Ops.DeleteSdCardFileAsync("P001/exp.csv");
        Assert.Empty(card.Files);
    }

    [Theory]
    [InlineData("")]
    [InlineData("shopping list\n")]
    [InlineData("DAQiFi/exp.csv,20480,0x1A2B3C4D\nmy own note\n")]
    [InlineData("DAQiFi/exp.csv,20480,0x1A2B3C4D")]
    [InlineData("DAQiFi/other.csv,20480,0x1A2B3C4D\n")]
    [InlineData("exp.csv,20480,0x1A2B3C4D\n")]
    public async Task DeleteSdCardFileAsync_FileWithTheManifestsNameThatDoesNotDescribeTheRecording_IsKeptAndListed(string contents)
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Contents["exp.csv.mfst"] = contents;

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv" }, card.Deletes);
        Assert.Equal("exp.csv.mfst", Assert.Single(card.Ops.SdCardFiles).RelativePath);
    }

    [Theory]
    [InlineData("Lab", "Lab")]
    [InlineData("Lab", "LAB")]
    [InlineData("Lab/", "Lab")]
    [InlineData("Lab/run1", "Lab/run1")]
    [InlineData("P001", "P001")]
    [InlineData("DAQiFi", "daqifi")]
    public async Task DeleteSdCardFileAsync_AnyLogDirectory_DeletesTheManifestThatNamesTheRecordingInIt(string directory, string recorded)
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst") { Directory = directory };
        card.Contents["exp.csv.mfst"] = Record("exp.csv", recorded);
        Assert.Equal("exp.csv", Assert.Single(await card.Ops.GetSdCardFilesAsync()).RelativePath);

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Empty(card.Files);
    }

    [Theory]
    [InlineData("Lab", "DAQiFi")]
    [InlineData("DAQiFi", "Lab")]
    [InlineData("Lab/run1", "Lab")]
    [InlineData("Lab/run1", "run1")]
    [InlineData("Lab", "Lab/run1")]
    [InlineData("Lab", "Lab/P001")]
    public async Task DeleteSdCardFileAsync_ManifestOfAFileInAnotherDirectory_IsKept(string directory, string recorded)
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst") { Directory = directory };
        card.Contents["exp.csv.mfst"] = Record("exp.csv", recorded);

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv.mfst" }, card.Files);
    }

    [Theory]
    [InlineData("Lab")]
    [InlineData("Lab/run1")]
    public async Task DeleteSdCardFileAsync_SplitRecordingInAnotherLogDirectory_KeepsTheManifestUntilTheLastPartGoes(string directory)
    {
        var card = new FakeCard("exp.csv", "P001/exp-1.csv", "exp.csv.mfst") { Directory = directory };
        card.Contents["exp.csv.mfst"] = Record("exp.csv", directory) + Record("P001/exp-1.csv", directory);

        await card.Ops.DeleteSdCardFileAsync("exp.csv");
        Assert.Equal(new[] { "P001/exp-1.csv", "exp.csv.mfst" }, card.Files);
        Assert.Equal("exp-1.csv", Assert.Single(card.Ops.SdCardFiles).FileName);

        await card.Ops.DeleteSdCardFileAsync("P001/exp-1.csv");
        Assert.Empty(card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_LogDirectoryNamedLikeABucket_KeepsAManifestWhosePartsAreStillThere()
    {
        // The firmware takes its directory off the name, so this deletes P001/exp.csv and not
        // P001/P001/exp.csv, and Core cannot tell.
        var card = new FakeCard("exp.csv", "P001/exp.csv", "exp.csv.mfst") { Directory = "P001" };
        card.Contents["exp.csv.mfst"] = Record("P001/exp.csv", "P001");

        await card.Ops.DeleteSdCardFileAsync("P001/exp.csv");

        Assert.Equal(new[] { "P001/exp.csv", "exp.csv.mfst" }, card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_TwoManifestsWithTheNameInAnotherLogDirectory_KeepsBoth()
    {
        // Below a directory other than DAQiFi a listing does not say where the log directory ends.
        var card = new FakeCard("exp.csv", "exp.csv.mfst", "run1/exp.csv.mfst") { Directory = "Lab" };

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv.mfst", "run1/exp.csv.mfst" }, card.Files);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_AnotherLogDirectory_PairsWithinOneFolderOnly()
    {
        var card = new FakeCard("exp.csv.mfst", "run1/exp.csv") { Directory = "Lab" };

        var files = await card.Ops.GetSdCardFilesAsync();

        Assert.Equal(new[] { "exp.csv.mfst", "exp.csv" }, files.Select(f => f.RelativePath));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_FileFarTooLargeForAManifest_IsKeptWithoutBeingRead()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Contents["exp.csv.mfst"] = string.Concat(Enumerable.Repeat(Record("exp.csv"), 40_000));

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv.mfst" }, card.Files);
        Assert.Equal(0, card.Host.RawCaptureCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_PartialRecord_IsStillAManifest()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Contents["exp.csv.mfst"] = "DAQiFi/exp.csv,4096,0xDEADBEEF,PARTIAL\n";

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Empty(card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ListingThatCannotProveTheRecordingIsGone_KeepsTheManifest()
    {
        // No end marker: firmware below v3.8.0, whose listing may have stopped short.
        var card = new FakeCard("exp.csv", "exp.csv.mfst") { EndMarker = null };

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Equal(new[] { "exp.csv" }, card.Deletes);
        Assert.Equal("exp.csv.mfst", Assert.Single(card.Ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_RefusedRecording_KeepsTheManifest()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Undeletable.Add("exp.csv");

        await Assert.ThrowsAsync<SdCardOperationException>(() => card.Ops.DeleteSdCardFileAsync("exp.csv"));

        Assert.DoesNotContain("exp.csv.mfst", card.Deletes);
        Assert.Equal(new[] { "exp.csv", "exp.csv.mfst" }, card.Files);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("undeletable")]
    [InlineData("card drops out before the read")]
    [InlineData("card drops out before the delete")]
    [InlineData("cancelled")]
    public async Task DeleteSdCardFileAsync_ManifestCannotBeRemoved_TheRecordingsDeleteStillSucceeds(string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        switch (failure)
        {
            case "unreadable":
                card.OnGet = () => card.Contents["exp.csv.mfst"] = "";
                break;
            case "undeletable":
                card.Undeletable.Add("exp.csv.mfst");
                break;
            case "card drops out before the read":
                card.OnGet = () => throw new SdCardNotPresentException([]);
                break;
            case "card drops out before the delete":
                card.OnGet = () => card.Present = false;
                break;
            default:
                card.OnGet = cancellation.Cancel;
                break;
        }

        await card.Ops.DeleteSdCardFileAsync("exp.csv", cancellation.Token);

        Assert.Equal(new[] { "exp.csv.mfst" }, card.Files);
        Assert.Equal("exp.csv.mfst", Assert.Single(card.Ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WhileStreaming_ResumesTheStreamOnceTheManifestIsGone()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Host.IsStreaming = true;

        await card.Ops.DeleteSdCardFileAsync("exp.csv");

        Assert.Empty(card.Files);
        Assert.Equal(1, card.Host.StartStreamingCallCount);
        Assert.StartsWith("send:SYSTem:StartStreamData", card.Host.Calls[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ManifestReadGivenUpOnWhileItHoldsTheLink_DoesNotResumeTheStreamOverIt()
    {
        using var cancellation = new CancellationTokenSource();
        var parked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Host.IsStreaming = true;
        card.Host.RawCaptureStreamFactory = () => new ParkedStream(parked, release.Task);

        var delete = card.Ops.DeleteSdCardFileAsync("exp.csv", cancellation.Token);
        await parked.Task;
        cancellation.Cancel();
        await delete;

        Assert.Equal(0, card.Host.StartStreamingCallCount);
        release.SetResult(true);
    }

    [Theory]
    [InlineData("exp.csv")]
    [InlineData("exp.csv.mfst")]
    public async Task DeleteSdCardFileAsync_LeftoverManifest_GoesByEitherName(string fileName)
    {
        // What an earlier delete left behind. The device refuses the delete of the recording that
        // is no longer there; the listing shows that it is gone.
        var card = new FakeCard("exp.csv.mfst", "other.csv");

        await card.Ops.DeleteSdCardFileAsync(fileName);

        Assert.Equal(new[] { "other.csv" }, card.Files);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ManifestNamedExplicitly_DeletesOnlyIt()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");

        await card.Ops.DeleteSdCardFileAsync("exp.csv.mfst");

        Assert.Equal(new[] { "exp.csv.mfst" }, card.Deletes);
        Assert.Equal(new[] { "exp.csv" }, card.Files);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ManifestLeftOutOfTheListing_StillUsesItsListedPathAndSize()
    {
        // An empty reply downloads as an empty file only because the listing said 0 bytes.
        var card = new FakeCard("sub/exp.csv", "sub/exp.csv.mfst");
        card.Contents["sub/exp.csv.mfst"] = "";
        await card.Ops.GetSdCardFilesAsync();
        using var destination = new MemoryStream();

        var result = await card.Ops.DownloadSdCardFileAsync("exp.csv.mfst", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Contains("send:SYSTem:STORage:SD:GET \"sub/exp.csv.mfst\"", card.Host.Calls);
    }

    /// <summary>One line of a manifest, as firmware 3.10.0 writes it.</summary>
    private static string Record(string relativePath, string directory) => $"{directory}/{relativePath},15001,0x2E393DE0\n";

    private static string Record(string relativePath) => Record(relativePath, "DAQiFi");

    /// <summary>
    /// A card behind a <see cref="FakeHost"/>: it lists its files, a delete removes one, and a
    /// delete of a file that is not there is refused, as the firmware does it.
    /// </summary>
    private sealed class FakeCard
    {
        private const string DeleteCommand = "send:SYSTem:STORage:SD:DELete ";
        private const string GetCommand = "SYSTem:STORage:SD:GET ";
        private int _callsAnswered;
        private MemoryStream _reply = new();

        public FakeCard(params string[] files)
        {
            Files = files.ToList();
            Host.SdInterfaceSettleDelay = TimeSpan.Zero;
            Host.Responder = Answer;
            Host.RawCaptureStreamFactory = () => _reply = new MemoryStream();
            Host.AfterSend = AnswerGet;
            Ops = new SdCardOperations(Host);
        }

        public FakeHost Host { get; } = new();
        public SdCardOperations Ops { get; }
        public List<string> Files { get; }
        public HashSet<string> Undeletable { get; } = new();

        /// <summary>A file's contents; a manifest without any here describes the recording it is named after.</summary>
        public Dictionary<string, string> Contents { get; } = new();

        /// <summary>Runs when a file is asked for, before the card answers.</summary>
        public Action? OnGet { get; set; }

        public bool Present { get; set; } = true;

        /// <summary>The log directory (<c>SD:DIRectory</c>), which the listing puts ahead of every path.</summary>
        public string Directory { get; init; } = "DAQiFi";
        private const int Size = 40;
        public string? EndMarker { get; init; } = "__END_OF_LIST__ OK";

        /// <summary>Every name a delete was sent for, in order.</summary>
        public IEnumerable<string> Deletes => Host.Calls
            .Where(c => c.StartsWith(DeleteCommand, StringComparison.Ordinal))
            .Select(c => c[DeleteCommand.Length..].Trim('"'));

        private string? ContentsOf(string file) => Contents.TryGetValue(file, out var contents)
            ? contents
            : file.EndsWith(".mfst", StringComparison.OrdinalIgnoreCase) ? Record(file[..^".mfst".Length], Directory) : null;

        /// <summary>The path in the log directory, which the firmware takes off if it is there (#747).</summary>
        private string Operand(string argument)
        {
            var name = argument.Trim('"');
            var prefix = Directory.TrimEnd('/') + "/";
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
        }

        private void AnswerGet(string command)
        {
            if (command.StartsWith(GetCommand, StringComparison.Ordinal))
            {
                OnGet?.Invoke();
                var name = Operand(command[GetCommand.Length..]);
                _reply.Write(Encoding.ASCII.GetBytes(Files.Contains(name) ? ContentsOf(name) ?? "" : ""));
                _reply.Write(EofMarker);
                _reply.Position = 0;
            }
        }

        private List<string> Answer()
        {
            if (!Present)
            {
                return ["No SD Card Detected", NoErrorTerminator];
            }

            var reply = new List<string>();
            var error = NoErrorTerminator;
            var calls = Host.Calls;
            foreach (var call in calls.Skip(_callsAnswered))
            {
                if (call.StartsWith(DeleteCommand, StringComparison.Ordinal))
                {
                    var name = Operand(call[DeleteCommand.Length..]);
                    if (Undeletable.Contains(name)
                        || Files.RemoveAll(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)) == 0)
                    {
                        error = "-200,\"Execution error\"";
                        reply.Add("**ERROR: " + error);
                    }
                }
                else if (call == "send:SYSTem:STORage:SD:LIST?")
                {
                    reply.AddRange(Files.Select(f => $"{Directory}/{f} {ContentsOf(f)?.Length ?? Size}"));
                    if (EndMarker != null)
                    {
                        reply.Add(EndMarker);
                    }
                }
            }

            _callsAnswered = calls.Count;
            reply.Add(error);
            return reply;
        }
    }
}
