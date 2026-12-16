using System;
using System.Diagnostics;
using System.IO;

namespace NoSleep
{
    /// <summary>
    /// Resolves the process behind the foreground window - the probe of the foreground watch
    /// mode (<see cref="AppMonitor"/>). Read on the UI thread by the monitor's timer.
    ///
    /// Cost model: one GetForegroundWindow call per poll while the same window stays in front;
    /// the process lookup (open + image path query, one string) runs only when the foreground
    /// window changes. Nothing here throws.
    /// </summary>
    internal static class ForegroundApp
    {
        /// <summary> Store/UWP apps are shown in a frame window owned by this process; the app's
        /// own process owns a child window inside the frame. </summary>
        private const string FrameHostExe = "ApplicationFrameHost.exe";
        private const uint GW_CHILD = 5;
        private const uint GW_HWNDNEXT = 2;

        private static readonly int OwnProcessId = CurrentProcessId();

        /// <summary> The foreground window the cached answer belongs to. </summary>
        private static IntPtr _hwnd;

        /// <summary> Full image path of the process owning the foreground window, or null: no
        /// foreground window (e.g. a locked session) or the process could not be resolved. Valid
        /// only after <see cref="Refresh"/>. </summary>
        public static string ImagePath { get; private set; }

        /// <summary> File name of <see cref="ImagePath"/> without extension - what the watched
        /// list matches by name, same as a process name. </summary>
        public static string ExeName { get; private set; }

        /// <summary> Whether NoSleep's own window is in front (tray menu, configure dialog). Valid
        /// only after <see cref="Refresh"/>. </summary>
        public static bool IsOwnProcess { get; private set; }

        private static int CurrentProcessId()
        {
            using (var process = Process.GetCurrentProcess())
                return process.Id;
        }

        /// <summary> Re-reads the foreground window and updates the properties above. Cheap while
        /// the same window stays in front (one API call); the process lookup runs only when the
        /// window changes. A lookup that fails is not cached, so it is retried on the next poll. </summary>
        public static void Refresh()
        {
            IntPtr hwnd = WinU.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                _hwnd = IntPtr.Zero;
                ImagePath = null;
                ExeName = null;
                IsOwnProcess = false;
                return;
            }
            if (hwnd == _hwnd)
                return;

            uint pid = WinU.GetWindowProcessId(hwnd);
            IsOwnProcess = pid == (uint)OwnProcessId;
            string path = ResolveImagePath(hwnd, pid);
            if (path is null)
            {
                // Not resolvable right now (process going away, access refused): drop the stale
                // answer, keep the old window identity so the next poll tries again.
                ImagePath = null;
                ExeName = null;
                return;
            }
            _hwnd = hwnd;
            ImagePath = path;
            ExeName = Path.GetFileNameWithoutExtension(path);
        }

        /// <summary> Full image path of the process that "is" the window: the owner of a regular
        /// window, or the app behind a Store/UWP frame. Null when the path cannot be read. </summary>
        private static string ResolveImagePath(IntPtr hwnd, uint pid)
        {
            string path = ProcessExtensions.TryGetExecutablePath((int)pid);

            // A Store/UWP frame: owned by ApplicationFrameHost.exe - or by a process that cannot be
            // identified at all - with the app's own process owning a child window inside it.
            if (path == null || IsFrameHost(path))
            {
                string hosted = ResolveHostedAppPath(hwnd, pid);
                if (hosted != null)
                    return hosted;
            }
            return path; // a regular window, or a frame with no app inside it (the shell's own)
        }

        /// <summary> Image path of the first child window that belongs to another process - the app
        /// inside a Store/UWP frame. Null when no such child resolves. </summary>
        private static string ResolveHostedAppPath(IntPtr hwnd, uint ownerPid)
        {
            for (IntPtr child = WinU.GetWindow(hwnd, GW_CHILD); child != IntPtr.Zero; child = WinU.GetWindow(child, GW_HWNDNEXT))
            {
                uint pid = WinU.GetWindowProcessId(child);
                if (pid == 0 || pid == ownerPid)
                    continue;
                string path = ProcessExtensions.TryGetExecutablePath((int)pid);
                if (path != null)
                    return path;
            }
            return null;
        }

        private static bool IsFrameHost(string path)
            => string.Equals(Path.GetFileName(path), FrameHostExe, StringComparison.OrdinalIgnoreCase);
    }
}
