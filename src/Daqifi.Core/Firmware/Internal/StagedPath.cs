namespace Daqifi.Core.Firmware.Internal;

/// <summary>
/// Files and directories that are built under a temporary name and get their final name only once
/// they are complete.
/// </summary>
internal static class StagedPath
{
    internal const int MoveAttempts = 5;
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// A new name in the same directory, so the move to the final name stays on one volume. It does
    /// not end like the final name, so nobody takes the file for a finished one.
    /// </summary>
    internal static string For(string finalPath) => $"{finalPath}.{Path.GetRandomFileName()}.tmp";

    /// <summary>
    /// Moves <paramref name="stagedPath"/> to <paramref name="finalPath"/>. A directory cannot be
    /// moved over another one, so an earlier one is moved aside first and put back on failure.
    /// </summary>
    /// <remarks>
    /// The token is read once, before anything moves. From there on this finishes or rolls back,
    /// because stopping in the middle would leave no directory under the final name.
    /// </remarks>
    /// <param name="stagedPath">The complete directory. It stays where it is when this fails.</param>
    /// <param name="finalPath">Where the directory goes, whether or not one is there already.</param>
    /// <param name="cancellationToken">Cancels the replacement before it starts.</param>
    /// <param name="move">Moves a directory; <see cref="Directory.Move"/> except in tests.</param>
    /// <param name="delay">Waits between attempts; <see cref="Task.Delay(TimeSpan)"/> except in tests.</param>
    internal static async Task ReplaceDirectoryAsync(
        string stagedPath,
        string finalPath,
        CancellationToken cancellationToken,
        Action<string, string>? move = null,
        Func<TimeSpan, Task>? delay = null)
    {
        move ??= Directory.Move;
        delay ??= Task.Delay;

        cancellationToken.ThrowIfCancellationRequested();

        string? earlierPath = null;
        if (Directory.Exists(finalPath))
        {
            earlierPath = For(finalPath);
            move(finalPath, earlierPath);
        }

        try
        {
            await MoveWithRetryAsync(stagedPath, finalPath, move, delay).ConfigureAwait(false);
        }
        catch
        {
            if (earlierPath != null)
            {
                try
                {
                    await MoveWithRetryAsync(earlierPath, finalPath, move, delay).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    // The caller gets the error that stopped the replacement, not this one.
                }
            }

            throw;
        }

        if (earlierPath != null)
        {
            TryDeleteDirectory(earlierPath);
        }
    }

    // The two deletes run while an exception is on its way to the caller, or after the work has
    // succeeded. Neither outcome may be replaced by a file that would not go away.

    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
        }
    }

    private static async Task MoveWithRetryAsync(
        string sourcePath, string destinationPath, Action<string, string> move, Func<TimeSpan, Task> delay)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                move(sourcePath, destinationPath);
                return;
            }
            catch (Exception ex) when (attempt < MoveAttempts && IsFileError(ex))
            {
                // Windows refuses to move a directory while any file in it is open, and a virus
                // scanner opens files that were just written, for a moment.
                await delay(MoveRetryDelay).ConfigureAwait(false);
            }
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
