using System;
using System.IO;
using UnityEditor;

namespace UnityLeanMcp
{
    internal static class PortFileStore
    {
        internal const int AnyAvailablePort = 0;
        internal const string ActivePortSessionKey = "UnityLeanMcp_ActivePort";

        internal static int LoadPreferredPort()
        {
            try
            {
                return SessionState.GetInt(ActivePortSessionKey, AnyAvailablePort);
            }
            catch
            {
                return AnyAvailablePort;
            }
        }

        internal static void SavePreferredPort(int port)
        {
            try
            {
                SessionState.SetInt(ActivePortSessionKey, port);
            }
            catch { }
        }

        internal static void ClearPreferredPort()
        {
            try
            {
                SessionState.EraseInt(ActivePortSessionKey);
            }
            catch { }
        }

        internal static bool Write(int port)
        {
            try
            {
                string path = UnityLeanMcpPaths.PortFile;
                if (string.IsNullOrEmpty(path))
                {
                    return false;
                }

                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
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

        internal static int Read()
        {
            try
            {
                string path = UnityLeanMcpPaths.PortFile;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return AnyAvailablePort;
                }

                string portText = WorkerThreadSnapshots.ReadFileWithRetry(path);
                return int.TryParse(portText, out int port)
                    ? port
                    : AnyAvailablePort;
            }
            catch (Exception e)
            {
                WorkerDiagnosticsLogger.Warning(
                    UnityLeanMcpPaths.LogFile,
                    $"Failed to read port file: {e}");
                return AnyAvailablePort;
            }
        }
    }
}
