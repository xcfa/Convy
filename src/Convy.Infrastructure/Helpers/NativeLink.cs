using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Convy.Infrastructure.Helpers
{
    /// <summary>
    /// Thin P/Invoke wrapper over the POSIX <c>link(2)</c> syscall for creating
    /// hard links and OS file-identity helpers. Used to place a torrent's
    /// already-downloaded files into the routed output directory without copying
    /// their content.
    /// </summary>
    public static partial class NativeLink
    {
        private const int AtFdCwd = -100;
        private const uint StatxIno = 0x00000100u;
        private const int ErrnoNoEnt = 2;
        private const int ErrnoNotDir = 20;
        private const int ErrnoNoSys = 38;
        private const int ErrnoOpNotSupp = 95;

        // SetLastError is required so Marshal.GetLastPInvokeError() returns the real
        // errno; without it the value is meaningless (often 0).
        [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int Link(string existing, string @new);

        [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int Statx(int dirfd, string pathname, int flags, uint mask, StatxBuffer* statxbuf);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        public static void CreateHardLink(string source, string dest)
        {
            if (Link(source, dest) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                var detail = errno switch
                {
                    18 => " (EXDEV: source and destination are on different filesystems; hard links cannot cross filesystems)",
                    17 => " (EEXIST: destination already exists)",
                    13 => " (EACCES: permission denied)",
                    2 => " (ENOENT: source path does not exist)",
                    _ => string.Empty,
                };

                throw new IOException($"link() failed with errno {errno}{detail} for '{source}' -> '{dest}'");
            }
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="source"/> and <paramref name="destination"/>
        /// refer to the same underlying file (same device/inode on Linux, same volume/file index
        /// on Windows, or same byte size when OS file-identity lookup is unavailable).
        /// </summary>
        public static bool IsSameFile(string source, string destination)
        {
            if (!File.Exists(source) || !File.Exists(destination))
            {
                return false;
            }

            var sourceResult = TryGetFileIdentity(source, out var sourceId);
            var destResult = TryGetFileIdentity(destination, out var destId);

            if (sourceResult == FileIdentityLookup.NotFound || destResult == FileIdentityLookup.NotFound)
            {
                return false;
            }

            if (sourceResult == FileIdentityLookup.Found && destResult == FileIdentityLookup.Found)
            {
                return sourceId == destId;
            }

            // Fallback when OS file-identity lookup is unavailable.
            try
            {
                var sourceInfo = new FileInfo(source);
                var destInfo = new FileInfo(destination);
                return sourceInfo.Exists && destInfo.Exists && sourceInfo.Length == destInfo.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static FileIdentityLookup TryGetFileIdentity(string path, out FileIdentity identity)
        {
            identity = default;

            if (OperatingSystem.IsWindows())
            {
                return TryGetWindowsFileIdentity(path, out identity);
            }

            if (OperatingSystem.IsLinux())
            {
                return TryGetLinuxFileIdentity(path, out identity);
            }

            return FileIdentityLookup.Unavailable;
        }

        private static FileIdentityLookup TryGetWindowsFileIdentity(string path, out FileIdentity identity)
        {
            identity = default;
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var info))
                {
                    return FileIdentityLookup.Unavailable;
                }

                var fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                identity = new FileIdentity(info.VolumeSerialNumber, fileIndex);
                return FileIdentityLookup.Found;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return FileIdentityLookup.NotFound;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
            {
                return FileIdentityLookup.Unavailable;
            }
        }

        private static unsafe FileIdentityLookup TryGetLinuxFileIdentity(string path, out FileIdentity identity)
        {
            identity = default;
            try
            {
                StatxBuffer buffer = default;
                if (Statx(AtFdCwd, path, 0, StatxIno, &buffer) != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    return errno is ErrnoNoEnt or ErrnoNotDir
                        ? FileIdentityLookup.NotFound
                        : errno is ErrnoNoSys or ErrnoOpNotSupp
                            ? FileIdentityLookup.Unavailable
                            : FileIdentityLookup.Unavailable;
                }

                if ((buffer.Mask & StatxIno) == 0)
                {
                    return FileIdentityLookup.Unavailable;
                }

                var device = ((ulong)buffer.DevMajor << 32) | buffer.DevMinor;
                identity = new FileIdentity(device, buffer.Ino);
                return FileIdentityLookup.Found;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return FileIdentityLookup.Unavailable;
            }
        }

        private enum FileIdentityLookup
        {
            Found,
            NotFound,
            Unavailable,
        }

        private readonly record struct FileIdentity(ulong Device, ulong FileId);

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        // Fixed Linux UAPI layout of struct statx (256 bytes across all Linux architectures).
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct StatxBuffer
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(32)] public ulong Ino;
            [FieldOffset(136)] public uint DevMajor;
            [FieldOffset(140)] public uint DevMinor;
        }
    }
}
