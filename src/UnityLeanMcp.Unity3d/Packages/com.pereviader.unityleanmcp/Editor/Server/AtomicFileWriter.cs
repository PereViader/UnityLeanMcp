using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace UnityLeanMcp
{
    internal static class AtomicFileWriter
    {
        private const int MoveFileReplaceExisting = 1;
        private static readonly UTF8Encoding s_Utf8NoBom = new UTF8Encoding(false);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

        [DllImport("libc", EntryPoint = "rename", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern int Rename(string oldPath, string newPath);

        internal static void Write(
            string path,
            string content,
            string tempToken = null,
            int attempts = 5,
            int retryDelayMs = 10)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string token = string.IsNullOrEmpty(tempToken) ? Guid.NewGuid().ToString("N") : tempToken;
            string tempPath = path + "." + token + ".tmp";
            bool moved = false;
            try
            {
                File.WriteAllText(tempPath, content, s_Utf8NoBom);
                int maxAttempts = Math.Max(1, attempts);
                Exception lastException = null;
                for (int i = 0; i < maxAttempts; i++)
                {
                    try
                    {
                        MoveWithOverwrite(tempPath, path);
                        moved = true;
                        return;
                    }
                    catch (IOException ex)
                    {
                        lastException = ex;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        lastException = ex;
                    }

                    if (i < maxAttempts - 1 && retryDelayMs > 0)
                    {
                        Thread.Sleep(retryDelayMs);
                    }
                }

                throw new IOException($"Failed to atomically write '{path}' after {maxAttempts} attempts.", lastException);
            }
            finally
            {
                if (!moved && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        internal static bool TryWrite(string path, string content, string tempToken, out Exception failure)
        {
            failure = null;
            try
            {
                Write(path, content, tempToken, attempts: 1, retryDelayMs: 0);
                return true;
            }
            catch (Exception ex)
            {
                failure = ex;
                return false;
            }
        }

        internal static void MoveWithOverwrite(string sourcePath, string destinationPath)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (!MoveFileEx(sourcePath, destinationPath, MoveFileReplaceExisting))
                {
                    throw new IOException(
                        $"MoveFileEx failed to replace '{destinationPath}' (error {Marshal.GetLastWin32Error()}).");
                }

                return;
            }

            if (Rename(sourcePath, destinationPath) != 0)
            {
                throw new IOException(
                    $"rename failed to replace '{destinationPath}' (error {Marshal.GetLastWin32Error()}).");
            }
        }
    }
}
