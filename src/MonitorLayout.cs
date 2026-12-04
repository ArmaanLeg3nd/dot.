using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace DotWidget
{
    internal struct MonitorLayout
    {
        internal readonly Rect Bounds, WorkArea;
        internal readonly double ScaleX, ScaleY;

        internal MonitorLayout(Rect bounds, Rect workArea, double scaleX, double scaleY)
        {
            Bounds = bounds;
            WorkArea = workArea;
            ScaleX = scaleX;
            ScaleY = scaleY;
        }

        internal Size LogicalWorkSize
        {
            get { return new Size(WorkArea.Width / ScaleX, WorkArea.Height / ScaleY); }
        }

        internal Point WorkPosition(double left, double top)
        {
            return new Point(WorkArea.Left + left * ScaleX, WorkArea.Top + top * ScaleY);
        }

        internal static MonitorLayout Primary()
        {
            return Read(MonitorFromPoint(new NativePoint(), 1));
        }

        internal static MonitorLayout ForWindow(IntPtr hwnd)
        {
            return hwnd == IntPtr.Zero ? Primary() : Read(MonitorFromWindow(hwnd, 2));
        }

        internal static MonitorLayout AtPoint(int x, int y)
        {
            return Read(MonitorFromPoint(new NativePoint { X = x, Y = y }, 2));
        }

        private static MonitorLayout Read(IntPtr monitor)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(monitor, ref info))
                return new MonitorLayout(SystemParameters.WorkArea, SystemParameters.WorkArea, 1, 1);
            uint x, y;
            // A destination monitor may have a different scale before the HWND moves there.
            if (GetDpiForMonitor(monitor, 0, out x, out y) != 0 || x == 0 || y == 0)
                x = y = 96;
            return new MonitorLayout(info.Bounds.Rectangle, info.Work.Rectangle, x / 96.0, y / 96.0);
        }

        internal static void MoveWindow(IntPtr hwnd, Point position)
        {
            SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(position.X), (int)Math.Round(position.Y), 0, 0,
                0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            internal int Left, Top, Right, Bottom;
            internal Rect Rectangle { get { return new Rect(Left, Top, Right - Left, Bottom - Top); } }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { internal int Size; internal NativeRect Bounds, Work; internal uint Flags; }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
