using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RaidDesk.GameData;
using RaidDesk.Planning;
using RaidDesk.Stash;

namespace RaidDesk.Live;

/// <summary>One item check: what was under the mouse and what RaidDesk knows about it (null Report: not found).</summary>
public sealed record ItemCheckResult(DateTimeOffset At, ItemReport? Report, string? How, string? Text, string? Error, double Seconds);

/// <summary>
/// "Shift + left click an item in game to see what it's worth and what needs it", like RatScanner.
/// A low-level mouse hook (the same kind push-to-talk and hotkey tools use) notices the click; nothing is sent to
/// the game, the click goes on to it unchanged, and the game's process is never opened. Only while Tarkov (or
/// Arena) is the window in front: a picture of the screen around the mouse is read with Windows' text recognition,
/// the item is found by its label and size, and the result goes to the page on your other monitor.
/// Works with the game in borderless or windowed mode (a picture of exclusive fullscreen can come out black).
/// </summary>
public sealed class ItemCheckService : BackgroundService
{
    private static readonly string[] GameProcesses = ["EscapeFromTarkov", "EscapeFromTarkovArena"];

    private readonly SettingsStore _settings;
    private readonly GameDataService _data;
    private readonly ProgressStore _progress;
    private readonly StashStore _stash;
    private readonly StoryData _story;
    private readonly LiveState _live;
    private readonly EventHub _hub;
    private readonly AppPaths _paths;
    private readonly ILogger<ItemCheckService> _log;
    private readonly Channel<(int X, int Y, IntPtr Window, DateTimeOffset At)> _clicks = Channel.CreateBounded<(int, int, IntPtr, DateTimeOffset)>(
        new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest });
    private Thread? _hookThread;
    private uint _hookThreadId;
    private Native.LowLevelMouseProc? _proc; // kept alive: the hook calls it
    private (GameDataSnapshot Data, ShortNameIndex Short, FullNameIndex Full)? _index;

    public ItemCheckService(SettingsStore settings, GameDataService data, ProgressStore progress, StashStore stash, StoryData story,
        LiveState live, EventHub hub, AppPaths paths, ILogger<ItemCheckService> log)
    {
        (_settings, _data, _progress, _stash, _story, _live, _hub, _paths, _log) = (settings, data, progress, stash, story, live, hub, paths, log);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        _hookThread = new Thread(HookLoop) { IsBackground = true, Name = "item-check hook" };
        _hookThread.Start();
        ct.Register(() => { if (_hookThreadId != 0) Native.PostThreadMessageW(_hookThreadId, Native.WM_QUIT, 0, 0); });

        await foreach (var click in _clicks.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (!_settings.Current.ItemCheck || !IsGame(click.Window)) continue;
                var result = await CheckAtAsync(click.X, click.Y, click.At, ct);
                _live.AddItemCheck(result);
                _hub.Publish("itemcheck");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                _log.LogWarning(e, "Item check failed");
                _live.AddItemCheck(new ItemCheckResult(click.At, null, null, null, e.Message, 0));
                _hub.Publish("itemcheck");
            }
        }
    }

    /// <summary>Picture the screen around a point, read it, and find the item there.</summary>
    private async Task<ItemCheckResult> CheckAtAsync(int x, int y, DateTimeOffset at, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var monitor = Native.MonitorAt(x, y);
        var cell = StashMatcher.CellSize(monitor.Height);
        // Labels are at an item's top-right corner, so look up and to the right; a little below and left for the tooltip.
        var left = Math.Max(monitor.Left, (int)(x - cell * 1.5));
        var top = Math.Max(monitor.Top, (int)(y - cell * 6));
        var right = Math.Min(monitor.Left + monitor.Width, (int)(x + cell * 7.5));
        var bottom = Math.Min(monitor.Top + monitor.Height, (int)(y + cell * 2));
        var dir = Path.Combine(_paths.DataDir, "cache", "itemcheck");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "last.bmp");
        Native.CaptureToBmp(left, top, right - left, bottom - top, file);
        return await IdentifyAsync(file, x - monitor.Left, y - monitor.Top, left - monitor.Left, top - monitor.Top, monitor.Width, monitor.Height, at, watch, ct);
    }

    /// <summary>
    /// Read a picture of part of the screen and find the item at the mouse. The picture's top-left is at
    /// (<paramref name="offsetX"/>, <paramref name="offsetY"/>) on a screen of the given size; the mouse is in screen pixels.
    /// </summary>
    public async Task<ItemCheckResult> IdentifyAsync(string file, double mouseX, double mouseY, double offsetX, double offsetY,
        int screenWidth, int screenHeight, DateTimeOffset at, Stopwatch? watch, CancellationToken ct)
    {
        watch ??= Stopwatch.StartNew();
        if (_data.Current is not { } d) return new ItemCheckResult(at, null, null, null, "Game data isn't loaded yet.", 0);
        var (shortNames, fullNames) = Index(d);
        var pages = await OcrRunner.ReadPassesAsync(file, ct);
        LocatedItem? found = null;
        foreach (var raw in pages)
        {
            var page = new OcrPage(screenWidth, screenHeight, [.. raw.Lines.Select(l => new OcrLine([.. l.Words.Select(w => w with { X = w.X + offsetX, Y = w.Y + offsetY })]))]);
            found = ItemLocator.Find(page, mouseX, mouseY, shortNames, fullNames);
            if (found is { How: "name" or "label" }) break;
        }
        if (found == null) return new ItemCheckResult(at, null, null, null, "No item label found at the mouse.", watch.Elapsed.TotalSeconds);
        var report = Report(d, found.Item.Id);
        return new ItemCheckResult(at, report, found.How, found.Text, null, Math.Round(watch.Elapsed.TotalSeconds, 2));
    }

    public ItemReport? Report(GameDataSnapshot d, string itemId)
    {
        var p = _progress.Snapshot(_live.Mode);
        var needs = ItemReports.Needs(d, p, _story.NeedsFor(d, p));
        return ItemReports.For(d, itemId, needs, _stash.Snapshot(_live.Mode).Items);
    }

    private (ShortNameIndex, FullNameIndex) Index(GameDataSnapshot d)
    {
        if (_index is { } i && ReferenceEquals(i.Data, d)) return (i.Short, i.Full);
        var made = (d, new ShortNameIndex(d.Items.Values), new FullNameIndex(d.Items.Values));
        _index = made;
        return (made.Item2, made.Item3);
    }

    private static readonly Dictionary<uint, string> ProcessNames = new();

    private static bool IsGame(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(window, out var pid);
        if (!ProcessNames.TryGetValue(pid, out var name))
        {
            try { name = Process.GetProcessById((int)pid).ProcessName; } catch { name = ""; }
            ProcessNames[pid] = name;
        }
        return GameProcesses.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private void HookLoop()
    {
        try
        {
            // Screen pixels, not scaled ones, so the mouse position and the picture line up on a scaled display.
            Native.SetProcessDpiAwarenessContext(Native.PerMonitorAwareV2);
            _hookThreadId = Native.GetCurrentThreadId();
            _proc = OnMouse;
            var hook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _proc, Native.GetModuleHandleW(null), 0);
            if (hook == IntPtr.Zero)
            {
                _log.LogWarning("Item check: couldn't watch for Shift + click (error {Error})", Marshal.GetLastWin32Error());
                return;
            }
            while (Native.GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Item check hook stopped");
        }
    }

    // Runs for every mouse event on the PC, so it only looks at two numbers and hands the rest to the reader.
    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && message == Native.WM_LBUTTONDOWN && (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0)
        {
            var info = Marshal.PtrToStructure<Native.MouseInfo>(data);
            _clicks.Writer.TryWrite((info.X, info.Y, Native.GetForegroundWindow(), DateTimeOffset.Now));
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    /// <summary>Windows calls for the hook and the screen picture (user32 and gdi32, part of Windows).</summary>
    internal static class Native
    {
        public const int WH_MOUSE_LL = 14;
        public const uint WM_QUIT = 0x0012;
        public static readonly IntPtr WM_LBUTTONDOWN = 0x0201;
        public const int VK_SHIFT = 0x10;
        public static readonly IntPtr PerMonitorAwareV2 = -4;

        public delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        public struct MouseInfo { public int X, Y; public uint MouseData, Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct Msg { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookExW(int id, LowLevelMouseProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern int GetMessageW(out Msg msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool PostThreadMessageW(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(long point, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string? name);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

        public static (int Left, int Top, int Width, int Height) MonitorAt(int x, int y)
        {
            var handle = MonitorFromPoint(((long)y << 32) | (uint)x, 2 /* nearest */);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (handle == IntPtr.Zero || !GetMonitorInfoW(handle, ref info)) return (0, 0, 2560, 1440);
            return (info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
        }

        /// <summary>Copy part of the screen into a 24-bit BMP file.</summary>
        public static void CaptureToBmp(int x, int y, int w, int h, string file)
        {
            var screen = GetDC(IntPtr.Zero);
            var mem = CreateCompatibleDC(screen);
            var header = new BitmapInfoHeader { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(mem, ref header, 0, out var bits, IntPtr.Zero, 0);
            try
            {
                var old = SelectObject(mem, bitmap);
                BitBlt(mem, 0, 0, w, h, screen, x, y, 0x00CC0020 /* SRCCOPY */ | 0x40000000 /* CAPTUREBLT */);
                var bgra = new byte[w * h * 4];
                Marshal.Copy(bits, bgra, 0, bgra.Length);
                SelectObject(mem, old);
                WriteBmp(file, bgra, w, h);
            }
            finally
            {
                DeleteObject(bitmap);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        /// <summary>Top-down BGRA pixels to a bottom-up 24-bit BMP.</summary>
        public static void WriteBmp(string file, byte[] bgra, int w, int h)
        {
            var stride = (w * 3 + 3) & ~3;
            var size = 54 + stride * h;
            using var fs = new FileStream(file, FileMode.Create, FileAccess.Write);
            using var bw = new BinaryWriter(fs);
            bw.Write((byte)'B'); bw.Write((byte)'M'); bw.Write(size); bw.Write(0); bw.Write(54);
            bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((short)1); bw.Write((short)24); bw.Write(0); bw.Write(stride * h);
            bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
            var row = new byte[stride];
            for (var r = h - 1; r >= 0; r--)
            {
                for (var c = 0; c < w; c++)
                {
                    var s = (r * w + c) * 4;
                    row[c * 3] = bgra[s]; row[c * 3 + 1] = bgra[s + 1]; row[c * 3 + 2] = bgra[s + 2];
                }
                bw.Write(row);
            }
        }
    }
}
