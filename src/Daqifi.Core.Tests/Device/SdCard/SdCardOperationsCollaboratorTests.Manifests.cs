using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The integrity manifests (<c>&lt;recording&gt;.mfst</c>) firmware v3.10.0 and later writes in the
/// log directory (issue #1235, daqifi-nyquist-firmware#1124). A manifest is not a log file, and one
/// that outlives its recording makes the firmware refuse a new recording of that name.
/// </summary>
public partial class SdCardOperationsCollaboratorTests
{
    [Fact]
    public async Task GetSdCardFilesAsync_ManifestsOfListedRecordings_AreLeftOut()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst", "exp-1.csv", "LOG.BIN", "log.bin.MFST", "P001/deep.bin", "deep.bin.mfst");

        var files = await card.Ops.GetSdCardFilesAsync();

        var expected = new[] { "exp.csv", "exp-1.csv", "LOG.BIN", "P001/deep.bin" };
        Assert.Equal(expected, files.Select(f => f.RelativePath));
        Assert.Equal(expected, card.Ops.SdCardFiles.Select(f => f.RelativePath));
    }

    [Theory]
    [InlineData("gone.csv.mfst")]
    [InlineData("exp.mfst")]
    [InlineData("exp-1.csv.mfst")]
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
    [InlineData("P001/exp.csv", "exp.csv.mfst")]
    [InlineData("P001/exp.csv", "P001/exp.csv.mfst")]
    [InlineData("sub/exp.csv", "sub/exp.csv.mfst")]
    public async Task DeleteSdCardFileAsync_Recording_DeletesItsManifestToo(string recording, string manifest)
    {
        var card = new FakeCard(recording, manifest, "other.csv", "other.csv.mfst");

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
    [InlineData("exp-1.csv", "exp.csv.mfst")]
    [InlineData("exp.csv.mfst", "exp.csv.mfst.mfst")]
    public async Task DeleteSdCardFileAsync_NameThatOnlyResemblesTheManifest_IsKept(string recording, string lookalike)
    {
        var card = new FakeCard(recording, lookalike);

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

    [Fact]
    public async Task DeleteSdCardFileAsync_SameNameElsewhere_KeepsTheManifestUntilTheLastOneGoes()
    {
        // The one manifest in the log directory may describe either file.
        var card = new FakeCard("exp.csv", "P001/exp.csv", "exp.csv.mfst");

        await card.Ops.DeleteSdCardFileAsync("exp.csv");
        Assert.Equal(new[] { "P001/exp.csv", "exp.csv.mfst" }, card.Files);

        await card.Ops.DeleteSdCardFileAsync("P001/exp.csv");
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

    [Fact]
    public async Task DeleteSdCardFileAsync_ManifestRefused_SaysTheRecordingIsGoneAndListsTheManifest()
    {
        var card = new FakeCard("exp.csv", "exp.csv.mfst");
        card.Undeletable.Add("exp.csv.mfst");

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => card.Ops.DeleteSdCardFileAsync("exp.csv"));

        Assert.StartsWith("'exp.csv' was deleted, but the removal of its manifest 'exp.csv.mfst' did not complete.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-200", ex.LastScpiError, StringComparison.Ordinal);
        Assert.Equal("exp.csv.mfst", Assert.Single(card.Ops.SdCardFiles).RelativePath);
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
        var card = new FakeCard("sub/exp.csv", "sub/exp.csv.mfst") { Size = 0 };
        await card.Ops.GetSdCardFilesAsync();
        card.Host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        using var destination = new MemoryStream();

        var result = await card.Ops.DownloadSdCardFileAsync("exp.csv.mfst", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Contains("send:SYSTem:STORage:SD:GET \"sub/exp.csv.mfst\"", card.Host.Calls);
    }

    /// <summary>
    /// A card behind a <see cref="FakeHost"/>: it lists its files, a delete removes one, and a
    /// delete of a file that is not there is refused, as the firmware does it.
    /// </summary>
    private sealed class FakeCard
    {
        private const string DeleteCommand = "send:SYSTem:STORage:SD:DELete ";
        private int _callsAnswered;

        public FakeCard(params string[] files)
        {
            Files = files.ToList();
            Host.SdInterfaceSettleDelay = TimeSpan.Zero;
            Host.Responder = Answer;
            Ops = new SdCardOperations(Host);
        }

        public FakeHost Host { get; } = new();
        public SdCardOperations Ops { get; }
        public List<string> Files { get; }
        public HashSet<string> Undeletable { get; } = new();
        public int Size { get; init; } = 40;
        public string? EndMarker { get; init; } = "__END_OF_LIST__ OK";

        /// <summary>Every name a delete was sent for, in order.</summary>
        public IEnumerable<string> Deletes => Host.Calls
            .Where(c => c.StartsWith(DeleteCommand, StringComparison.Ordinal))
            .Select(c => c[DeleteCommand.Length..].Trim('"'));

        private List<string> Answer()
        {
            var reply = new List<string>();
            var error = NoErrorTerminator;
            var calls = Host.Calls;
            foreach (var call in calls.Skip(_callsAnswered))
            {
                if (call.StartsWith(DeleteCommand, StringComparison.Ordinal))
                {
                    var name = call[DeleteCommand.Length..].Trim('"');
                    if (Undeletable.Contains(name)
                        || Files.RemoveAll(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)) == 0)
                    {
                        error = "-200,\"Execution error\"";
                        reply.Add("**ERROR: " + error);
                    }
                }
                else if (call == "send:SYSTem:STORage:SD:LIST?")
                {
                    reply.AddRange(Files.Select(f => $"DAQiFi/{f} {Size}"));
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
