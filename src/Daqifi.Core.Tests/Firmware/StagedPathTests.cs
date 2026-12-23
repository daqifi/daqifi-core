using Daqifi.Core.Firmware.Internal;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// Putting a complete directory in place of an earlier one (#1254). The moves are real; a test only
/// decides which of them fail first.
/// </summary>
public sealed class StagedPathTests : IDisposable
{
    private readonly string _root;
    private readonly string _staged;
    private readonly string _final;
    private int _delays;

    public StagedPathTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-tests-" + Guid.NewGuid().ToString("N"));
        _staged = Path.Combine(_root, "package.staged.tmp");
        _final = Path.Combine(_root, "package");
        WriteDirectory(_staged, "new");
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceDirectoryAsync_WhenTheMoveIsRefusedForAMoment_TriesAgain(bool hasEarlier)
    {
        CreateEarlier(hasEarlier);
        var refusals = 0;

        await ReplaceAsync((source, destination) =>
        {
            if (source == _staged && refusals < StagedPath.MoveAttempts - 1)
            {
                // Both kinds of error a directory with an open file can give.
                throw ++refusals % 2 == 0 ? new IOException() : new UnauthorizedAccessException();
            }

            Directory.Move(source, destination);
        });

        Assert.Equal(StagedPath.MoveAttempts - 1, _delays);
        AssertOnlyDirectories((_final, "new"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceDirectoryAsync_WhenTheMoveNeverSucceeds_PutsTheEarlierDirectoryBack(bool hasEarlier)
    {
        CreateEarlier(hasEarlier);
        var refusal = new IOException("in use");
        var restoreRefused = false;

        var error = await Record.ExceptionAsync(() => ReplaceAsync((source, destination) =>
        {
            if (source == _staged)
            {
                throw refusal;
            }

            // The way back is refused once as well, by the same scanner.
            if (destination == _final && !restoreRefused)
            {
                restoreRefused = true;
                throw new UnauthorizedAccessException();
            }

            Directory.Move(source, destination);
        }));

        Assert.Same(refusal, error);
        Assert.Equal(hasEarlier, restoreRefused);
        AssertOnlyDirectories(hasEarlier ? [(_staged, "new"), (_final, "earlier")] : [(_staged, "new")]);
    }

    [Fact]
    public async Task ReplaceDirectoryAsync_WhenTheEarlierDirectoryCannotGoBackEither_KeepsItAndTheFirstError()
    {
        CreateEarlier(true);
        var refusal = new IOException("in use");

        var error = await Record.ExceptionAsync(() => ReplaceAsync((source, destination) =>
        {
            if (destination == _final)
            {
                throw source == _staged ? refusal : new UnauthorizedAccessException();
            }

            Directory.Move(source, destination);
        }));

        Assert.Same(refusal, error);
        var aside = Assert.Single(Directory.GetDirectories(_root), path => path != _staged);
        Assert.Equal("earlier", File.ReadAllText(Path.Combine(aside, "content")));
    }

    [Fact]
    public async Task ReplaceDirectoryAsync_WhenTheEarlierDirectoryCannotBeMovedAside_ChangesNothing()
    {
        CreateEarlier(true);
        var refusal = new IOException("in use");

        var error = await Record.ExceptionAsync(() => ReplaceAsync((_, _) => throw refusal));

        Assert.Same(refusal, error);
        AssertOnlyDirectories((_staged, "new"), (_final, "earlier"));
    }

    [Fact]
    public async Task ReplaceDirectoryAsync_WhenCancelledBeforehand_MovesNothing()
    {
        CreateEarlier(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StagedPath.ReplaceDirectoryAsync(_staged, _final, new CancellationToken(canceled: true)));

        AssertOnlyDirectories((_staged, "new"), (_final, "earlier"));
    }

    [Fact]
    public async Task ReplaceDirectoryAsync_WhenCancelledAfterTheFirstMove_StillFinishes()
    {
        CreateEarlier(true);
        using var cancellation = new CancellationTokenSource();
        var refused = false;

        await ReplaceAsync(
            (source, destination) =>
            {
                cancellation.Cancel();
                if (source == _staged && !refused)
                {
                    refused = true;
                    throw new IOException();
                }

                Directory.Move(source, destination);
            },
            cancellation.Token);

        Assert.True(refused);
        AssertOnlyDirectories((_final, "new"));
    }

    private Task ReplaceAsync(Action<string, string> move, CancellationToken cancellationToken = default) =>
        StagedPath.ReplaceDirectoryAsync(_staged, _final, cancellationToken, move, _ =>
        {
            _delays++;
            return Task.CompletedTask;
        });

    private void CreateEarlier(bool create)
    {
        if (create)
        {
            WriteDirectory(_final, "earlier");
        }
    }

    private static void WriteDirectory(string path, string content)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "content"), content);
    }

    private void AssertOnlyDirectories(params (string Path, string Content)[] expected)
    {
        Assert.Equal(expected.Select(item => item.Path).Order(), Directory.GetFileSystemEntries(_root).Order());
        Assert.All(expected, item => Assert.Equal(item.Content, File.ReadAllText(Path.Combine(item.Path, "content"))));
    }
}
