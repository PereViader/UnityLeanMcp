using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace UnityLeanMcp.Mcp.Worktree;

public enum FileCloneMethod
{
    CopyOnWrite,
    StandardCopy
}

public sealed record FileCloneOutcome(FileCloneMethod Method, string Mechanism);

public interface IFileCloner
{
    FileCloneOutcome CloneFile(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);
}

public sealed class NativeCopyOnWriteFileCloner : IFileCloner
{
    internal const string MacOsMechanism = "macOS APFS clonefile";
    internal const string LinuxMechanism = "Linux FICLONE reflink";
    internal const string WindowsMechanism = "Windows ReFS block clone";
    internal const string FallbackMechanism = "standard file copy";

    internal const long MaxReFsCloneChunkBytes = 1L << 30; // 1 GiB (< 4 GiB ReFS limit)
    private const int CopyBufferSize = 128 * 1024;

    private const uint CloneNoFollow = 0x0001u;
    private const nuint LinuxFiClone = 0x40049409u;

    private const uint FileSupportsBlockRefcounting = 0x08000000u;
    private const uint FsctlGetIntegrityInformation = 0x0009027Cu;
    private const uint FsctlSetIntegrityInformation = 0x0009C280u;
    private const uint FsctlSetSparse = 0x000900C4u;
    private const uint FsctlDuplicateExtentsToFile = 0x00098344u;

    private volatile bool _cowDisabled;
    private volatile bool _windowsVolumeProbed;

    public FileCloneOutcome CloneFile(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path cannot be null or empty.", nameof(sourcePath));
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("Destination path cannot be null or empty.", nameof(destinationPath));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (OperatingSystem.IsMacOS())
        {
            return CloneFileMacOs(sourcePath, destinationPath, cancellationToken);
        }

        if (OperatingSystem.IsLinux())
        {
            return CloneFileLinux(sourcePath, destinationPath, cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            return CloneFileWindows(sourcePath, destinationPath, cancellationToken);
        }

        return CopyFileFallback(sourcePath, destinationPath, cancellationToken);
    }

    internal static long ComputeAlignedLength(long fileLength, long clusterSize)
    {
        if (fileLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileLength), fileLength, "File length must be non-negative.");
        }

        if (clusterSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clusterSize), clusterSize, "Cluster size must be positive.");
        }

        if (fileLength == 0)
        {
            return 0;
        }

        long remainder = fileLength % clusterSize;
        if (remainder == 0)
        {
            return fileLength;
        }

        return checked(fileLength + (clusterSize - remainder));
    }

    internal static IReadOnlyList<(long Offset, long ByteCount)> ComputeExtentChunks(long alignedLength, long maxChunkBytes = MaxReFsCloneChunkBytes)
    {
        if (alignedLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignedLength), alignedLength, "Aligned length must be non-negative.");
        }

        if (maxChunkBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), maxChunkBytes, "Max chunk size must be positive.");
        }

        if (alignedLength == 0)
        {
            return Array.Empty<(long Offset, long ByteCount)>();
        }

        var chunks = new List<(long Offset, long ByteCount)>();
        long offset = 0;
        while (offset < alignedLength)
        {
            long remaining = alignedLength - offset;
            long count = Math.Min(remaining, maxChunkBytes);
            chunks.Add((offset, count));
            offset += count;
        }

        return chunks;
    }

    internal static bool IsCowUnsupportedErrno(int errorCode, OSPlatform platform)
    {
        if (platform == OSPlatform.OSX)
        {
            // ENOTSUP = 45, EOPNOTSUPP = 102, EXDEV = 18, ENOSYS = 78
            return errorCode is 45 or 102 or 18 or 78;
        }

        if (platform == OSPlatform.Linux)
        {
            // EOPNOTSUPP = 95, EXDEV = 18, ENOSYS = 38
            return errorCode is 95 or 18 or 38;
        }

        if (platform == OSPlatform.Windows)
        {
            // ERROR_INVALID_FUNCTION = 1, ERROR_NOT_SAME_DEVICE = 17, ERROR_NOT_SUPPORTED = 50
            return errorCode is 1 or 17 or 50;
        }

        return false;
    }

    [SupportedOSPlatform("macos")]
    private FileCloneOutcome CloneFileMacOs(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        if (!_cowDisabled)
        {
            int result = MacOsCloneFile(sourcePath, destinationPath, CloneNoFollow);
            if (result == 0)
            {
                return new FileCloneOutcome(FileCloneMethod.CopyOnWrite, MacOsMechanism);
            }

            int errno = Marshal.GetLastPInvokeError();
            if (IsCowUnsupportedErrno(errno, OSPlatform.OSX))
            {
                _cowDisabled = true;
            }
            else if (File.Exists(destinationPath))
            {
                // Avoid hiding unrelated destination errors (e.g., EEXIST).
                throw new IOException($"clonefile failed for '{sourcePath}' -> '{destinationPath}' (errno {errno}).");
            }
        }

        return CopyFileFallback(sourcePath, destinationPath, cancellationToken);
    }

    [SupportedOSPlatform("linux")]
    private FileCloneOutcome CloneFileLinux(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        bool createdDestination = false;
        try
        {
            using var srcStream = OpenSourceStream(sourcePath);
            using var dstStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: CopyBufferSize,
                options: FileOptions.SequentialScan);
            createdDestination = true;

            bool cloned = false;
            if (!_cowDisabled)
            {
                bool refAdded = false;
                SafeFileHandle srcHandle = srcStream.SafeFileHandle;
                try
                {
                    srcHandle.DangerousAddRef(ref refAdded);
                    int result = LinuxIoctlFiClone(dstStream.SafeFileHandle, LinuxFiClone, srcHandle.DangerousGetHandle());
                    if (result == 0)
                    {
                        cloned = true;
                    }
                    else
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (IsCowUnsupportedErrno(errno, OSPlatform.Linux))
                        {
                            _cowDisabled = true;
                        }
                    }
                }
                finally
                {
                    if (refAdded)
                    {
                        srcHandle.DangerousRelease();
                    }
                }
            }

            if (!cloned)
            {
                dstStream.SetLength(0);
                dstStream.Position = 0;
                srcStream.Position = 0;
                CopyStream(srcStream, dstStream, cancellationToken);
            }

            dstStream.Dispose();
            srcStream.Dispose();
            CopyFileMetadata(sourcePath, destinationPath);

            return cloned
                ? new FileCloneOutcome(FileCloneMethod.CopyOnWrite, LinuxMechanism)
                : new FileCloneOutcome(FileCloneMethod.StandardCopy, FallbackMechanism);
        }
        catch
        {
            if (createdDestination)
            {
                TryDeleteFile(destinationPath);
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private FileCloneOutcome CloneFileWindows(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        if (!_cowDisabled && !_windowsVolumeProbed)
        {
            if (!SupportsWindowsBlockCloning(sourcePath, destinationPath))
            {
                _cowDisabled = true;
            }
            _windowsVolumeProbed = true;
        }

        bool createdDestination = false;
        try
        {
            using var srcStream = OpenSourceStream(sourcePath);
            using var dstStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: CopyBufferSize,
                options: FileOptions.SequentialScan);
            createdDestination = true;

            long fileLength = srcStream.Length;
            bool cloned = false;
            bool markedSparse = false;
            bool sourceIsSparse = false;

            if (fileLength == 0)
            {
                cloned = !_cowDisabled;
            }
            else if (!_cowDisabled)
            {
                sourceIsSparse = (File.GetAttributes(sourcePath) & FileAttributes.SparseFile) != 0;
                cloned = TryBlockCloneWindows(srcStream, dstStream, fileLength, sourceIsSparse, out markedSparse, out bool cowUnsupported, cancellationToken);
                if (!cloned && cowUnsupported)
                {
                    _cowDisabled = true;
                }
            }

            if (!cloned)
            {
                dstStream.SetLength(0);
                dstStream.Position = 0;
                srcStream.Position = 0;
                if (markedSparse)
                {
                    TrySetSparseWindows(dstStream.SafeFileHandle, isSparse: false);
                }
                CopyStream(srcStream, dstStream, cancellationToken);
            }
            else if (markedSparse && !sourceIsSparse)
            {
                TrySetSparseWindows(dstStream.SafeFileHandle, isSparse: false);
            }

            dstStream.Dispose();
            srcStream.Dispose();
            CopyFileMetadata(sourcePath, destinationPath);

            return cloned
                ? new FileCloneOutcome(FileCloneMethod.CopyOnWrite, WindowsMechanism)
                : new FileCloneOutcome(FileCloneMethod.StandardCopy, FallbackMechanism);
        }
        catch
        {
            if (createdDestination)
            {
                TryDeleteFile(destinationPath);
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool SupportsWindowsBlockCloning(string sourcePath, string destinationPath)
    {
        try
        {
            string? srcVolume = GetVolumePathName(sourcePath);
            string? dstVolume = GetVolumePathName(destinationPath);
            if (string.IsNullOrEmpty(srcVolume) || string.IsNullOrEmpty(dstVolume))
            {
                return false;
            }

            if (!string.Equals(srcVolume, dstVolume, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!GetVolumeInformationW(srcVolume, null, 0, out _, out _, out uint fileSystemFlags, null, 0))
            {
                return false;
            }

            return (fileSystemFlags & FileSupportsBlockRefcounting) != 0;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? GetVolumePathName(string path)
    {
        string fullPath = Path.GetFullPath(path);
        var buffer = new StringBuilder(Math.Max(260, fullPath.Length + 16));
        if (!GetVolumePathNameW(fullPath, buffer, (uint)buffer.Capacity))
        {
            return null;
        }

        return buffer.ToString();
    }

    [SupportedOSPlatform("windows")]
    private static bool TryBlockCloneWindows(
        FileStream srcStream,
        FileStream dstStream,
        long fileLength,
        bool sourceIsSparse,
        out bool markedSparse,
        out bool cowUnsupported,
        CancellationToken cancellationToken)
    {
        markedSparse = false;
        cowUnsupported = false;

        SafeFileHandle srcHandle = srcStream.SafeFileHandle;
        SafeFileHandle dstHandle = dstStream.SafeFileHandle;

        if (!TryGetIntegrityInformation(srcHandle, out IntegrityInformationGet getInfo, out int getErr))
        {
            cowUnsupported = IsCowUnsupportedErrno(getErr, OSPlatform.Windows);
            return false;
        }

        var setInfo = new IntegrityInformationSet
        {
            ChecksumAlgorithm = getInfo.ChecksumAlgorithm,
            Reserved = 0,
            Flags = getInfo.Flags
        };
        if (!TrySetIntegrityInformation(dstHandle, ref setInfo, out int setErr))
        {
            cowUnsupported = IsCowUnsupportedErrno(setErr, OSPlatform.Windows);
            return false;
        }

        long clusterSize = getInfo.ClusterSizeInBytes;
        if (clusterSize <= 0)
        {
            string? volume = GetVolumePathName(srcStream.Name);
            if (!string.IsNullOrEmpty(volume) &&
                GetDiskFreeSpaceW(volume, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _) &&
                sectorsPerCluster > 0 && bytesPerSector > 0)
            {
                clusterSize = (long)sectorsPerCluster * bytesPerSector;
            }
            else
            {
                clusterSize = 4096;
            }
        }

        long alignedLength = ComputeAlignedLength(fileLength, clusterSize);
        if (alignedLength > fileLength || sourceIsSparse)
        {
            if (TrySetSparseWindows(dstHandle, isSparse: true))
            {
                markedSparse = true;
            }
            else if (sourceIsSparse)
            {
                // ReFS requires target to be sparse when source is sparse.
                return false;
            }
        }

        dstStream.SetLength(alignedLength);

        // Keep chunk size aligned down to a multiple of clusterSize and strictly < 4 GiB.
        long maxChunkBytes = (MaxReFsCloneChunkBytes / clusterSize) * clusterSize;
        if (maxChunkBytes <= 0)
        {
            maxChunkBytes = clusterSize;
        }

        bool refAdded = false;
        try
        {
            srcHandle.DangerousAddRef(ref refAdded);
            nint rawSrcHandle = srcHandle.DangerousGetHandle();
            int dupSize = Marshal.SizeOf<DuplicateExtentsData>();

            foreach ((long offset, long byteCount) in ComputeExtentChunks(alignedLength, maxChunkBytes))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var dup = new DuplicateExtentsData
                {
                    FileHandle = rawSrcHandle,
                    SourceFileOffset = offset,
                    TargetFileOffset = offset,
                    ByteCount = byteCount
                };

                if (!DeviceIoControlDuplicateExtents(dstHandle, FsctlDuplicateExtentsToFile, ref dup, (uint)dupSize, nint.Zero, 0, out _, nint.Zero))
                {
                    int err = Marshal.GetLastPInvokeError();
                    cowUnsupported = IsCowUnsupportedErrno(err, OSPlatform.Windows);
                    return false;
                }
            }
        }
        finally
        {
            if (refAdded)
            {
                srcHandle.DangerousRelease();
            }
        }

        dstStream.SetLength(fileLength);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryGetIntegrityInformation(SafeFileHandle handle, out IntegrityInformationGet info, out int error)
    {
        info = default;
        error = 0;
        int size = Marshal.SizeOf<IntegrityInformationGet>();
        if (!DeviceIoControlGetIntegrity(handle, FsctlGetIntegrityInformation, nint.Zero, 0, out info, (uint)size, out _, nint.Zero))
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool TrySetIntegrityInformation(SafeFileHandle handle, ref IntegrityInformationSet info, out int error)
    {
        error = 0;
        int size = Marshal.SizeOf<IntegrityInformationSet>();
        if (!DeviceIoControlSetIntegrity(handle, FsctlSetIntegrityInformation, ref info, (uint)size, nint.Zero, 0, out _, nint.Zero))
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool TrySetSparseWindows(SafeFileHandle handle, bool isSparse)
    {
        var sparseBuffer = new FileSetSparseBuffer { SetSparse = isSparse ? (byte)1 : (byte)0 };
        return DeviceIoControlSetSparse(
            handle,
            FsctlSetSparse,
            ref sparseBuffer,
            (uint)Marshal.SizeOf<FileSetSparseBuffer>(),
            nint.Zero,
            0,
            out _,
            nint.Zero);
    }

    private static FileCloneOutcome CopyFileFallback(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        bool createdDestination = false;
        try
        {
            using (var srcStream = OpenSourceStream(sourcePath))
            using (var dstStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: CopyBufferSize,
                options: FileOptions.SequentialScan))
            {
                createdDestination = true;
                CopyStream(srcStream, dstStream, cancellationToken);
            }

            CopyFileMetadata(sourcePath, destinationPath);
            return new FileCloneOutcome(FileCloneMethod.StandardCopy, FallbackMechanism);
        }
        catch
        {
            if (createdDestination)
            {
                TryDeleteFile(destinationPath);
            }
            throw;
        }
    }

    private static FileStream OpenSourceStream(string sourcePath)
    {
        return new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: CopyBufferSize,
            options: FileOptions.SequentialScan);
    }

    private static void CopyStream(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[CopyBufferSize];
        int bytesRead;
        while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, bytesRead);
        }
    }

    private static void CopyFileMetadata(string sourcePath, string destinationPath)
    {
        try
        {
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourcePath);
            File.SetLastWriteTimeUtc(destinationPath, lastWriteUtc);
        }
        catch
        {
            // Best-effort timestamp preservation.
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                UnixFileMode mode = File.GetUnixFileMode(sourcePath);
                File.SetUnixFileMode(destinationPath, mode);
            }
            catch
            {
                // Best-effort POSIX mode preservation (applied after timestamps so read-only files succeed).
            }
        }
        else
        {
            try
            {
                FileAttributes sourceAttrs = File.GetAttributes(sourcePath);
                FileAttributes preserved = sourceAttrs & (FileAttributes.Hidden | FileAttributes.ReadOnly);
                if (preserved != 0)
                {
                    FileAttributes dstAttrs = File.GetAttributes(destinationPath);
                    File.SetAttributes(destinationPath, dstAttrs | preserved);
                }
            }
            catch
            {
                // Best-effort attribute preservation (applied after timestamps so read-only files succeed).
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of partial destination file.
        }
    }

    [DllImport("libSystem", EntryPoint = "clonefile", SetLastError = true)]
    private static extern int MacOsCloneFile(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string src,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dst,
        uint flags);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctlFiClone(SafeFileHandle destFd, nuint request, nint srcFd);

    [StructLayout(LayoutKind.Sequential)]
    private struct IntegrityInformationGet
    {
        public ushort ChecksumAlgorithm;
        public ushort Reserved;
        public uint Flags;
        public uint ChecksumChunkSizeInBytes;
        public uint ClusterSizeInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IntegrityInformationSet
    {
        public ushort ChecksumAlgorithm;
        public ushort Reserved;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileSetSparseBuffer
    {
        public byte SetSparse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicateExtentsData
    {
        public nint FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        StringBuilder lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlGetIntegrity(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        out IntegrityInformationGet lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlSetIntegrity(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref IntegrityInformationSet lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlSetSparse(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref FileSetSparseBuffer lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlDuplicateExtents(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref DuplicateExtentsData lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);
}
