using System;
using System.IO;

namespace UnityLeanMcp
{
    internal static class PortFileStore
    {
        internal const int AnyAvailablePort = 0;

        internal static bool Write(int port)
        {
            try
            {
                string path = UnityLeanMcpPaths.PortFile;
                if (string.IsNullOrEmpty(path))
                {
                    return false;
                }

                AtomicFileWriter.Write(path, port.ToString(), "port");
                return true;
            }
            catch (Exception e)
            {
                WorkerDiagnosticsLogger.Error(
                    UnityLeanMcpPaths.LogFile,
                    $"Failed to write port file: {e}");
                return false;
            }
        }

        internal static void Delete()
        {
            try
            {
                if (File.Exists(UnityLeanMcpPaths.PortFile))
                {
                    File.Delete(UnityLeanMcpPaths.PortFile);
                }
            }
            catch (Exception e)
            {
                WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile, $"Failed to remove port file: {e}");
            }
        }
    }
}
