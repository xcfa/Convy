using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Convy.Infrastructure.Helpers
{
    /// <summary>
    /// Thin P/Invoke wrapper over POSIX <c>link(2)</c> (hard links) and Linux <c>ioctl(FICLONE)</c>
    /// (copy-on-write reflinks with copy fallback).
    /// </summary>
    public static partial class NativeLink
    {
        // Linux _IOW(0x94, 9, int) — identical on x86_64 and arm64.
        private const nuint FiClone = 0x40049409;

        private const int ErrnoEperm = 1;
        private const int ErrnoExdev = 18;
        private const int ErrnoEisdir = 21;
        private const int ErrnoEinval = 22;
        private const int ErrnoEnosys = 38;
        private const int ErrnoEopnotsupp = 95;

        // SetLastError is required so Marshal.GetLastPInvokeError() returns the real
        // errno; without it the value is meaningless (often 0).
        [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int Link(string existing, string @new);

        [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static partial int Ioctl(int fd, nuint request, int arg);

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
        /// Clones <paramref name="source"/> to <paramref name="dest"/> via Linux <c>ioctl(FICLONE)</c>
        /// when supported, falling back to a streaming file copy when reflinks are unsupported,
        /// cross-filesystem, or on non-Linux hosts. Removes any partial destination file on failure.
        /// </summary>
        public static void CloneOrCopyFile(string source, string dest)
        {
            var createdDest = false;
            try
            {
                using var srcHandle = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var dstHandle = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                createdDest = true;

                if (OperatingSystem.IsLinux())
                {
                    var srcRef = false;
                    var dstRef = false;
                    try
                    {
                        srcHandle.DangerousAddRef(ref srcRef);
                        dstHandle.DangerousAddRef(ref dstRef);

                        if (Ioctl((int)dstHandle.DangerousGetHandle(), FiClone, (int)srcHandle.DangerousGetHandle()) == 0)
                        {
                            return;
                        }

                        var errno = Marshal.GetLastPInvokeError();
                        if (!IsReflinkUnsupported(errno))
                        {
                            throw new IOException(
                                $"ioctl(FICLONE) failed with errno {errno} for '{source}' -> '{dest}'");
                        }
                    }
                    finally
                    {
                        if (dstRef) dstHandle.DangerousRelease();
                        if (srcRef) srcHandle.DangerousRelease();
                    }
                }

                // Fallback to streaming copy using the already-opened handles.
                using var srcStream = new FileStream(srcHandle, FileAccess.Read);
                using var dstStream = new FileStream(dstHandle, FileAccess.Write);
                srcStream.CopyTo(dstStream);
            }
            catch
            {
                if (createdDest)
                {
                    try
                    {
                        File.Delete(dest);
                    }
                    catch
                    {
                        // Best-effort cleanup of a partial destination file.
                    }
                }

                throw;
            }
        }

        private static bool IsReflinkUnsupported(int errno) => errno is
            ErrnoEopnotsupp or ErrnoExdev or ErrnoEinval or ErrnoEnosys or ErrnoEperm or ErrnoEisdir;
    }
}
