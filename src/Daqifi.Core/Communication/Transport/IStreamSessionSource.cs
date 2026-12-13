namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// Binds a reader to its connection for the reader's entire lifetime. A retired stream
/// has no session, even if the transport has since connected again.
/// </summary>
internal interface IStreamSessionSource
{
    TransportConnectionWatchdog.Session? GetReaderSession(Stream stream);
}
