using System;

namespace UnityLeanMcp
{
    /// <summary>
    /// Publishes a non-authoritative history snapshot without making the
    /// operation result depend on a shared file being replaceable.
    /// </summary>
    internal static class UnityLeanMcpStaticHistoryWriter
    {
        internal static bool TryWrite(string path, string content, out Exception failure)
        {
            return AtomicFileWriter.TryWrite(path, content, "history", out failure);
        }
    }
}
