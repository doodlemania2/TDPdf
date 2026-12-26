using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TDPdf.Services
{
    /// <summary>
    /// The decisions <see cref="UpdateCheck"/> makes that need no registry, network or file:
    /// whether enough time has passed since the last check, whether the file on disk is newer
    /// than the running build, and what a downloaded version.json says. Separate so tests/PdfCore
    /// can pin them off Windows.
    /// </summary>
    internal static class UpdateCheckPolicy
    {
        /// <summary>
        /// True when a check is due: there is no usable stamp, it is at least
        /// <paramref name="interval"/> old, or it lies in the future.
        /// </summary>
        /// <param name="stamp">The stored round-trip ("O") UTC timestamp, or null when none is stored.</param>
        internal static bool IntervalElapsed(string? stamp, DateTime nowUtc, TimeSpan interval)
        {
            if (stamp is null) return true;
            if (!DateTime.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var last)) return true;
            // A stamp in the future means the clock moved backwards; treat it as due rather
            // than letting a bad clock disable checking until it catches up.
            return nowUtc - last >= interval || last > nowUtc;
        }

        /// <summary>
        /// True when <paramref name="fileVersion"/> (the EXE's file version string) parses and is
        /// newer than <paramref name="running"/>.
        /// </summary>
        internal static bool IsNewerThanRunning(string? fileVersion, Version running) =>
            Version.TryParse(fileVersion, out var onDisk) && onDisk > running;

        /// <summary>version.json is under 200 bytes; anything much larger is not it.</summary>
        internal const int MaxResponseBytes = 16 * 1024;

        /// <summary>The whole stream, or null when it holds more than <see cref="MaxResponseBytes"/>.</summary>
        internal static async Task<byte[]?> ReadCappedAsync(Stream body, CancellationToken cancel = default)
        {
            var buffer = new byte[MaxResponseBytes + 1];
            int total = 0, read;
            while (total < buffer.Length
                   && (read = await body.ReadAsync(buffer.AsMemory(total), cancel).ConfigureAwait(false)) > 0)
            {
                total += read;
            }
            return total > MaxResponseBytes ? null : buffer.AsSpan(0, total).ToArray();
        }

        /// <summary>
        /// The "version" of a version.json body, or null for anything but a plain four-part version
        /// that a Windows file could carry. Every other field is ignored.
        /// </summary>
        internal static Version? ParseLatestVersion(byte[]? body)
        {
            if (body is null) return null;
            var json = body.AsMemory();
            if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("version", out var field)
                    || field.ValueKind != JsonValueKind.String) return null;

                string text = field.GetString() ?? "";
                if (!Regex.IsMatch(text, @"\A[0-9]{1,5}(\.[0-9]{1,5}){3}\z")) return null;
                var version = Version.Parse(text);
                return Math.Max(Math.Max(version.Major, version.Minor), Math.Max(version.Build, version.Revision)) <= ushort.MaxValue
                    ? version
                    : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
        }
    }
}
