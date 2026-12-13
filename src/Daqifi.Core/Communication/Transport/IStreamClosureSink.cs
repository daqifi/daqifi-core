namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// Reports definitive closure of a particular stream. Unlike a transient I/O fault, an EOF
/// does not need corroboration by further reads. A replaced stream must be ignored.
/// </summary>
internal interface IStreamClosureSink
{
    void ReportStreamClosed(Stream stream, Exception error);
}
