namespace TDPdf.Services
{
    /// <summary>
    /// Gives the keyboard back after an operation that disabled the whole window.
    /// </summary>
    /// <remarks>
    /// WPF checks the focused element again shortly after it was disabled. If the window is still disabled
    /// then, no ancestor can take the focus either, so the focus becomes nothing, and WPF does not look
    /// again when the window is enabled. Every shortcut is dead until the next click: Ctrl+Shift+S right
    /// after a redaction did nothing, without a word. Whether it happens depends on which comes first, the
    /// check or the end of the operation. Generic, so tests/PdfCore can run it without a window.
    /// </remarks>
    internal sealed class BusyFocus<T> where T : class
    {
        private T? _before;

        /// <summary>Call before the window is disabled.</summary>
        internal void Begin(T? focused) => _before = focused;

        /// <summary>
        /// Call after the window is enabled again. Returns what must be focused now, or null to leave the
        /// focus alone: it was not lost, or another window is in front (Windows restores it on return).
        /// </summary>
        internal T? End(T? focused, bool windowActive, T window, Func<T, bool> canTake)
        {
            var before = _before;
            _before = null;
            if (focused is not null || !windowActive) return null;
            return before is not null && canTake(before) ? before : window;
        }
    }
}
