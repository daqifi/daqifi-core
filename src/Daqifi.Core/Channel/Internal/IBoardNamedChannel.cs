namespace Daqifi.Core.Channel.Internal;

/// <summary>A channel that takes its name from the board until somebody gives it another one.</summary>
internal interface IBoardNamedChannel
{
    /// <summary>
    /// Takes the name the board states for this channel, unless the current name is somebody's choice.
    /// </summary>
    /// <param name="name">The board's name, or <c>null</c> when it states none.</param>
    void ApplyBoardName(string? name);
}
