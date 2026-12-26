using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace TDPdf.Services
{
    /// <summary>Whether the TDPdf that wrote a working copy is still running.</summary>
    internal enum TempOwnerState
    {
        /// <summary>The name does not say (an older TDPdf's file, or one handed to another window), or it cannot be found out.</summary>
        Unknown,

        /// <summary>That process is still running, so the file is in use.</summary>
        Running,

        /// <summary>That process has ended (closed, crashed or killed), so nobody uses the file.</summary>
        Gone
    }

    /// <summary>
    /// The 32 hex digits in a working copy's name. They say which process wrote it, so the start-up sweep
    /// can delete a crashed TDPdf's decrypted copies at once and never touch a running one's, instead of
    /// guessing from the file's age.
    /// </summary>
    /// <remarks>
    /// Layout: process id (8), computer (4), 'e', random (3), process start time in Unix seconds (8),
    /// random (8). An ordinary GUID always has '4' where the 'e' is, so the two can't be confused, and an
    /// older TDPdf still recognises the name as its own kind.
    /// </remarks>
    internal static class TempFileOwner
    {
        private const char Marker = 'e';
        private const int MarkerAt = 12;

        private static readonly uint s_startedAt = StartOf(null) ?? 0;

        /// <summary>Digits naming this process. A GUID when its start time cannot be read.</summary>
        internal static string NewId() =>
            s_startedAt == 0 ? Guid.NewGuid().ToString("N") : Format(Environment.ProcessId, s_startedAt);

        /// <summary>Digits naming the given process.</summary>
        internal static string Format(int processId, uint startedAt)
        {
            string random = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            return $"{(uint)processId:x8}{Computer():x4}{Marker}{random[..3]}{startedAt:x8}{random[4..]}";
        }

        /// <summary>The process named by 32 digits made on this computer, or null for a GUID or another computer's.</summary>
        internal static (int ProcessId, uint StartedAt)? Parse(string id)
        {
            if (id.Length != 32 || id[MarkerAt] != Marker) return null;
            if (!TryHex(id[..8], out uint pid) || !TryHex(id[8..12], out uint computer) || !TryHex(id[16..24], out uint started)) return null;
            return computer == Computer() ? ((int)pid, started) : null;
        }

        /// <summary>Whether the process that made <paramref name="id"/> is still running.</summary>
        internal static TempOwnerState StateOf(string id)
        {
            if (Parse(id) is not { } owner) return TempOwnerState.Unknown;
            try
            {
                using var process = Process.GetProcessById(owner.ProcessId);
                if (StartOf(process) is not { } started) return TempOwnerState.Unknown;
                // Windows reuses process ids; the start time tells the owner from a later process.
                return Math.Abs((long)started - owner.StartedAt) <= 2 ? TempOwnerState.Running : TempOwnerState.Gone;
            }
            catch (ArgumentException) { return TempOwnerState.Gone; }   // no such process
            catch { return TempOwnerState.Unknown; }
        }

        private static uint? StartOf(Process? process)
        {
            try
            {
                using var self = process is null ? Process.GetCurrentProcess() : null;
                return (uint)new DateTimeOffset((process ?? self!).StartTime.ToUniversalTime()).ToUnixTimeSeconds();
            }
            catch { return null; }   // another account's process, or it ended meanwhile
        }

        // A temp folder can be shared between computers, where a process id means nothing.
        private static ushort Computer() =>
            BinaryPrimitives.ReadUInt16BigEndian(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Environment.MachineName.ToUpperInvariant())));

        private static bool TryHex(string digits, out uint value) =>
            uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
