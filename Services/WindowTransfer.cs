using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using TDPdf.Diagnostics;

namespace TDPdf.Services
{
    /// <summary>
    /// Names the per-account, per-session IPC objects (single-instance mutex and pipe, window
    /// transfer pipes). Built from the user SID and the Windows session id, not the user name:
    /// DOMAIN\bob and a local bob share a user name, and the same account signed in to two RDP
    /// sessions must not hand its files to the other session's window (upstream KillerPDF 1.9.0).
    /// </summary>
    internal static class InstanceIdentity
    {
        internal static readonly string Suffix = Build();

        private static string Build()
        {
            string? sid = null;
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                sid = identity.User?.Value;
            }
            catch { /* fall back to the user name below */ }
            int session = 0;
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                session = self.SessionId;
            }
            catch { /* session 0 is a harmless fallback */ }
            return (sid ?? Environment.UserName) + "." + session;
        }
    }

    /// <summary>
    /// Resolves which process owns the top-level window under a screen point, for dragging a tab
    /// out of one TDPdf window and onto (or off of) another. Deliberately Win32-based rather than
    /// WPF drag-and-drop: OLE DragDrop's own "where did this land" signal is ambiguous between a
    /// cancelled drag and a drop onto empty desktop, and TDPdf's custom chrome already leans on
    /// user32 P/Invoke elsewhere (see MainWindow's DwmSetWindowAttribute / SetWindowPos block), so
    /// this follows the same pattern rather than introducing a second interop style.
    /// </summary>
    internal static class WindowHitTest
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT p);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        private const uint GA_ROOT = 2;

        /// <summary>Process id owning the top-level window at the given screen point, or null if
        /// nothing is there (e.g. the point is over empty desktop).</summary>
        public static int? ProcessIdAtScreenPoint(Point screenPoint)
        {
            var pt = new POINT { X = (int)screenPoint.X, Y = (int)screenPoint.Y };
            IntPtr hwnd = WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return null;
            hwnd = GetAncestor(hwnd, GA_ROOT);
            if (hwnd == IntPtr.Zero) return null;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == 0 ? null : (int)pid;
        }

        /// <summary>True when the pid belongs to a currently-running TDPdf.exe process other than us.</summary>
        public static bool IsOtherTdpdfProcess(int pid)
        {
            if (pid == Environment.ProcessId) return false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return string.Equals(p.ProcessName, "TDPdf", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // Already exited, or access denied (a different user's session) — either way, not
                // a window we can hand a document to.
                return false;
            }
        }
    }

    /// <summary>
    /// Per-window named-pipe server that accepts a tab handed over by another TDPdf window's drag.
    /// Independent of App.xaml's "SingleInstanceTabs" pipe (that one folds a SECOND LAUNCH into the
    /// first window and only exists while that setting is on); this one exists for the lifetime of
    /// every window regardless of that setting, since cross-window drag has to work between any two
    /// windows the user has open, however they got there.
    /// </summary>
    internal sealed class WindowTransferServer : IDisposable
    {
        private readonly Func<string, string?, Task<bool>> _importHandler;
        /// <summary>Answers a CLOSEVIEW request: the window that opened this one as a read-only split view asks it to close.</summary>
        public Func<Task<bool>>? CloseViewHandler { get; set; }
        private readonly System.Windows.Threading.Dispatcher _dispatcher;
        private readonly Thread _thread;
        private volatile bool _stopping;

        public WindowTransferServer(System.Windows.Threading.Dispatcher dispatcher, Func<string, string?, Task<bool>> importHandler)
        {
            _dispatcher = dispatcher;
            _importHandler = importHandler;
            _thread = new Thread(ServerLoop) { IsBackground = true, Name = "TDPdf-WindowTransfer" };
            _thread.Start();
        }

        private static string PipeNameFor(int processId) =>
            "TDPdf.Window.Pipe." + InstanceIdentity.Suffix + "." + processId;

        // Set once per failure streak, not per retry — the loop backs off and re-tries every
        // 150ms, and a genuine outage (e.g. the pipe name colliding, or a permissions problem)
        // would otherwise write one crash record roughly seven times a second for as long as the
        // window stays open.
        private bool _loopFailureReported;

        private void ServerLoop()
        {
            string pipeName = PipeNameFor(Environment.ProcessId);
            while (!_stopping)
            {
                try
                {
                    // CurrentUserOnly: only this account can connect, so another user cannot hand
                    // us a path (or squat on the name and receive one).
                    using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    _loopFailureReported = false;   // a connection got through — the outage, if any, is over
                    using var reader = new StreamReader(server);
                    using var writer = new StreamWriter(server) { AutoFlush = true };
                    string? line = reader.ReadLine();
                    if (line is null) continue;

                    if (WindowHandover.TryParseImport(line, out string path, out string? name))
                    {
                        bool ok;
                        string? err = null;
                        try
                        {
                            // Block this background thread — not the UI thread — until the UI
                            // thread finishes actually opening the tab, so the reply only ever
                            // says OK once the document is genuinely up in the target window.
                            var op = _dispatcher.InvokeAsync(() => _importHandler(path, name));
                            ok = op.Task.Unwrap().GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            // The import handler itself (MainWindow.ImportTabFromAnotherWindowAsync)
                            // already tracks its own failures; reaching here means the DISPATCH
                            // failed — e.g. the UI dispatcher shutting down mid-request — which is
                            // a different, rarer fault worth its own record.
                            Telemetry.TrackCrash(ex, "TabDrag.ServerDispatch", recoverable: true);
                            err = ex.Message;
                            ok = false;
                        }
                        writer.WriteLine(ok ? "OK" : $"FAIL:{err ?? "the target window rejected it"}");
                    }
                    else if (line.Split('|', 2)[0] == "CLOSEVIEW")
                    {
                        bool ok = false;
                        var handler = CloseViewHandler;
                        if (handler is not null)
                        {
                            try { ok = _dispatcher.InvokeAsync(() => handler()).Task.Unwrap().GetAwaiter().GetResult(); }
                            catch { ok = false; }
                        }
                        writer.WriteLine(ok ? "OK" : "FAIL:not a split view window");
                    }
                    else
                    {
                        writer.WriteLine("FAIL:bad request");
                    }
                }
                catch (Exception ex)
                {
                    if (_stopping) break;
                    if (!_loopFailureReported)
                    {
                        _loopFailureReported = true;
                        Telemetry.TrackCrash(ex, "TabDrag.ServerLoop", recoverable: true);
                    }
                    try { Thread.Sleep(150); } catch { /* shutting down */ }
                }
            }
        }

        public void Dispose() => _stopping = true;

        /// <summary>Hands a file path, and the document's name, to the window running as <paramref name="destProcessId"/>.
        /// Returns false (with <paramref name="error"/> set) if that window never replies OK —
        /// closed mid-drag, busy, or it declined the file — so the caller can keep its own tab
        /// rather than losing the document.</summary>
        public static bool TryImport(int destProcessId, string path, string? name, out string? error, int timeoutMs = 5000)
            => TrySend(destProcessId, WindowHandover.ImportRequest(path, name), out error, timeoutMs);

        /// <summary>Asks the read-only split view window running as <paramref name="destProcessId"/> to close itself.</summary>
        public static bool TryCloseView(int destProcessId, out string? error, int timeoutMs = 3000)
            => TrySend(destProcessId, "CLOSEVIEW|", out error, timeoutMs);

        private static bool TrySend(int destProcessId, string request, out string? error, int timeoutMs)
        {
            error = null;
            try
            {
                // CurrentUserOnly on the client also checks that the server is owned by this
                // account, so a pipe pre-created under our name by someone else is refused.
                using var client = new NamedPipeClientStream(".", PipeNameFor(destProcessId), PipeDirection.InOut,
                    PipeOptions.CurrentUserOnly);
                client.Connect(timeoutMs);
                using var writer = new StreamWriter(client) { AutoFlush = true };
                using var reader = new StreamReader(client);
                writer.WriteLine(request);
                string? response = reader.ReadLine();
                if (response == "OK") return true;
                error = response ?? "no response";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// The small floating label that follows the cursor while a tab is being dragged, so there is
    /// some feedback before the drop is resolved. WS_EX_TRANSPARENT is essential, not cosmetic:
    /// without it this window itself would be the "top-level window under the cursor" that
    /// WindowHitTest.ProcessIdAtScreenPoint sees, misreporting every drag as landing on ourselves.
    /// </summary>
    internal sealed class TabDragGhost : Window
    {
        public TabDragGhost(string label)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = null;
            ShowInTaskbar = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Focusable = false;
            IsHitTestVisible = false;
            Content = new Border
            {
                Background = ThemedBrush("BgPanel", Color.FromRgb(30, 30, 30), 235),
                BorderBrush = ThemedBrush("AccentGreen", Color.FromRgb(0x4a, 0xde, 0x80), 255),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 6, 10, 6),
                Child = new TextBlock
                {
                    Text = label,
                    Foreground = ThemedBrush("TextPrimary", Colors.White, 255),
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 12
                }
            };
            SourceInitialized += (_, _) => MakeClickThrough();
        }

        /// <summary>A theme brush (re-resolved each time a ghost is built, so it follows the active theme)
        /// at the given alpha; the literal fallback is only for a theme dictionary that failed to load.</summary>
        private static SolidColorBrush ThemedBrush(string key, Color fallback, byte alpha)
            => ThemeBrushes.Wash(ThemeBrushes.Get(key, fallback).Color, alpha, freeze: true);

        private void MakeClickThrough()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        }

        public void MoveTo(Point screenTopLeft)
        {
            Left = screenTopLeft.X;
            Top = screenTopLeft.Y;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x80;
    }
}
