using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TDPdf.Services
{
    /// <summary>
    /// Keeps the command line from writing over a file it was asked to read. Two names can be one file
    /// (a hard link, a symbolic link, a folder junction, an 8.3 short name, a mapped or substituted
    /// drive), so files are compared by what the file system says they are, not by path text alone.
    /// </summary>
    internal static class OutputGuard
    {
        /// <summary>
        /// What a path leads to: the volume and file number (the same for every hard link), and the path
        /// with every link resolved, for file systems that report no usable number.
        /// </summary>
        internal readonly record struct FileIdentity(string? Id, string? FinalPath);

        /// <summary>
        /// Refuses a run in which an output is also an input: prints which one, and returns true so the
        /// command exits with 2 before it has written anything. The caller passes every file it is going to write.
        /// </summary>
        internal static bool Refuse(TextWriter con, IEnumerable<string> inputs, IEnumerable<string> outputs,
                                    Func<string, FileIdentity>? identify = null)
        {
            if (FindOverwrittenInput(inputs, outputs, identify) is not { } hit) return false;
            con.WriteLine($"The output is also an input file: {hit}");
            con.WriteLine("Nothing was written. Choose a different output.");
            return true;
        }

        /// <summary>
        /// Refuses to replace files that are already there: prints how many, and returns true so the
        /// command exits with 1 before it has written anything.
        /// </summary>
        internal static bool RefuseExisting(TextWriter con, IReadOnlyCollection<string> outputs)
        {
            var there = outputs.Where(File.Exists).ToList();
            if (there.Count == 0) return false;
            con.WriteLine(there.Count == 1
                ? $"{there[0]} already exists."
                : $"{there.Count} of the {outputs.Count} output files already exist, for example {there[0]}");
            con.WriteLine("Nothing was written. Use --overwrite to replace existing files.");
            return true;
        }

        /// <summary>The first output that is the same file as one of the inputs, or null.</summary>
        internal static string? FindOverwrittenInput(IEnumerable<string> inputs, IEnumerable<string> outputs,
                                                     Func<string, FileIdentity>? identify = null)
        {
            identify ??= Identify;
            var sources = inputs.ToList();
            var texts = new HashSet<string>(sources.Select(p => FilePathPolicy.Normalize(p) ?? p), StringComparer.OrdinalIgnoreCase);
            HashSet<string>? ids = null, finals = null;
            foreach (var output in outputs)
            {
                if (texts.Contains(FilePathPolicy.Normalize(output) ?? output)) return output;
                if (!File.Exists(output)) continue;   // a file that is not there yet cannot be an input
                if (ids is null || finals is null)
                {
                    // Looked up only once some output exists: the usual run writes to new names.
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    finals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var source in sources)
                    {
                        var s = identify(source);
                        if (s.Id is not null) ids.Add(s.Id);
                        if (s.FinalPath is not null) finals.Add(s.FinalPath);
                    }
                }
                var o = identify(output);
                if (o.Id is not null && ids.Contains(o.Id)) return output;
                if (o.FinalPath is not null && finals.Contains(o.FinalPath)) return output;
            }
            return null;
        }

        /// <summary>Identifies the file at <paramref name="path"/>, following links. Never throws.</summary>
        internal static FileIdentity Identify(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                try { return IdentifyOnWindows(path); }
                catch { /* fall through to the managed lookup */ }
            }
            return new FileIdentity(null, ResolveLinks(path));
        }

        /// <summary>The path with a link at any level replaced by what it points to.</summary>
        internal static string? ResolveLinks(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string? parent = Path.GetDirectoryName(full);
                if (parent is null) return full;   // a root
                string here = Path.Combine(ResolveLinks(parent) ?? parent, Path.GetFileName(full));
                FileSystemInfo info = Directory.Exists(here) ? new DirectoryInfo(here) : new FileInfo(here);
                return info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? ResolveLinks(target.FullName) : here;
            }
            catch { return null; }
        }

        private static FileIdentity IdentifyOnWindows(string path)
        {
            // Attribute access only, sharing everything, so a file another program has open can be
            // identified too. Links are followed because FILE_FLAG_OPEN_REPARSE_POINT is not given.
            using var handle = CreateFile(path, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

            string? id = null;
            if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out FileIdInfo info, (uint)Marshal.SizeOf<FileIdInfo>())
                && (info.IdLow | info.IdHigh) != 0)
                id = $"{info.Volume:x16}:{info.IdHigh:x16}{info.IdLow:x16}";
            else if (GetFileInformationByHandle(handle, out var basic) && (basic.IndexHigh | basic.IndexLow) != 0)
                id = $"{basic.Volume:x8}:{basic.IndexHigh:x8}{basic.IndexLow:x8}";

            var buffer = new char[32768];
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            string? final = length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : null;
            return new FileIdentity(id, final);
        }

        private const uint FileReadAttributes = 0x80;
        private const uint FileShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const int FileIdInfoClass = 18;

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdInfo
        {
            public ulong Volume;
            public ulong IdLow;
            public ulong IdHigh;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh;
            public uint AccessLow, AccessHigh;
            public uint WriteLow, WriteHigh;
            public uint Volume;
            public uint SizeHigh, SizeLow;
            public uint Links;
            public uint IndexHigh, IndexLow;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileIdInfo info, uint size);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
    }
}
