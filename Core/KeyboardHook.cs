using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace JipperKeyViewer.Core;


public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int LLKHF_INJECTED = 0x10;
    private const int LLKHF_UP = 0x80;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessageW(out MSG msg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? name);

    private const uint WM_QUIT = 0x0012;

    private readonly LowLevelKeyboardProc _proc;
    private nint _hook = 0;
    private volatile bool _enabled = true;

    private Thread? _hookThread;
    private uint _hookThreadId;


    private const int MaxVk = 256;

    // 钩子线程只写、渲染线程只读，用数组 + Volatile 替代 ConcurrentDictionary。
    private volatile bool[] _pressed = new bool[MaxVk];

    private long _lastEventTick;
    private readonly AutoResetEvent _inputEvent = new(false);


    private readonly ConcurrentQueue<long> _kpsTimes = new();
    private long _lastPerKeyTrim;


    private long _totalCount;


    private readonly ConcurrentDictionary<int, long> _keyCounts = new();


    private readonly ConcurrentDictionary<int, ConcurrentQueue<long>> _keyPressTimes = new();
    private volatile bool _trackPerKeyKps;


    public void SetPerKeyKpsEnabled(bool enabled)
    {
        _trackPerKeyKps = enabled;
        if (enabled) return;
        foreach (var q in _keyPressTimes.Values)
            while (q.TryDequeue(out _)) { }
        _keyPressTimes.Clear();
    }


    private volatile bool _capturing;
    private volatile bool _captureDone;
    private volatile bool _captureCancelled;
    private volatile int _captureVk;


    private volatile bool[] _registeredVks = new bool[MaxVk];


    public event Action<KeyCode>? KeyDown;
    public event Action<KeyCode>? KeyUp;


    public event Action<int, bool>? GhostKeyChanged;


    private volatile int[] _ghostVks = CreateGhostIndex();
    private readonly bool[] _ghostState = new bool[MaxVk];

    private static int[] CreateGhostIndex()
    {
        var arr = new int[MaxVk];
        Array.Fill(arr, -1);
        return arr;
    }


    public bool IsPressed(int vk)
    {
        var pressed = _pressed;
        return (uint)vk < (uint)pressed.Length && Volatile.Read(ref pressed[vk]);
    }


    // 渲染线程空闲时可以等待该事件，按键状态变化立即唤醒。
    public nint InputHandle => _inputEvent.SafeWaitHandle.DangerousGetHandle();

    public long LastEventTick => Volatile.Read(ref _lastEventTick);


    public void RegisterGhostKeys(IEnumerable<KeyCode> ghostKeys)
    {
        var map = CreateGhostIndex();
        int idx = 0;
        foreach (var k in ghostKeys)
        {
            int vk = k.ToVk();
            if (vk != 0 && (uint)vk < MaxVk && map[vk] < 0) map[vk] = idx;
            idx++;
        }
        _ghostVks = map;
        Array.Clear(_ghostState);
    }

    public KeyboardHook()
    {
        _proc = HookProc;
    }


    public void RegisterKeys(IEnumerable<KeyCode> keys)
    {
        var set = new bool[MaxVk];
        foreach (var k in keys)
        {
            int vk = k.ToVk();
            if (vk != 0 && (uint)vk < MaxVk) set[vk] = true;
        }
        _registeredVks = set;

        var pressed = _pressed;
        for (int vk = 0; vk < MaxVk; vk++)
            if (pressed[vk] && !set[vk]) Volatile.Write(ref pressed[vk], false);
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) _pressed = new bool[MaxVk];
        }
    }


    public bool Install()
    {
        if (_hook != 0) return true;
        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "KeyboardHook",
        };
        _hookThread.Start();

        for (int i = 0; i < 100 && _hook == 0 && _hookThread.IsAlive; i++)
            Thread.Sleep(10);
        return _hook != 0;
    }

    private void HookThreadMain()
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        _hookThreadId = GetCurrentThreadId();
        nint mod = GetModuleHandleW(null);
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, mod, 0);
        if (_hook == 0)
            return;


        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        _hook = 0;
    }

    public void Uninstall()
    {
        if (_hook != 0)
        {
            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
        if (_hookThread != null && _hookThreadId != 0)
        {
            PostThreadMessageW(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread = null;
            _hookThreadId = 0;
        }
        _pressed = new bool[MaxVk];
    }


    // Runs on the hook thread: keep it allocation-light and never render here.
    // Windows waits for this callback before delivering keys to the game.
    private nint HookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _enabled)
        {
            KBDLLHOOKSTRUCT kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool isUp = (kbd.flags & LLKHF_UP) != 0;
            int vk = (int)kbd.vkCode;


            if (_capturing)
            {
                if (!isUp)
                {
                    if (vk == 0x1B) { _captureCancelled = true; _captureDone = true; }
                    else { _captureVk = vk; _captureDone = true; }
                }
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            KeyCode kc = KeyCodeHelper.FromVk(vk);
            bool[] registeredVks = _registeredVks;
            bool registered = (uint)vk < (uint)registeredVks.Length && registeredVks[vk];
            bool[] pressed = _pressed;


            if (kc == KeyCode.None || !registered)
            {
                int[] ghosts = _ghostVks;
                int gi = (uint)vk < (uint)ghosts.Length ? ghosts[vk] : -1;
                if (gi >= 0 && (uint)vk < (uint)_ghostState.Length)
                {
                    bool nowGhost = !isUp;
                    bool prevGhost = _ghostState[vk];
                    if (nowGhost != prevGhost)
                    {
                        _ghostState[vk] = nowGhost;
                        Volatile.Write(ref _lastEventTick, Environment.TickCount64);
                        _inputEvent.Set();
                        GhostKeyChanged?.Invoke(gi, nowGhost);
                    }
                }
            }


            if (kc != KeyCode.None && registered && (uint)vk < (uint)pressed.Length)
            {
                bool nowPressed = !isUp;
                bool prev = Volatile.Read(ref pressed[vk]);
                if (nowPressed != prev)
                {
                    Volatile.Write(ref pressed[vk], nowPressed);
                    long now = Environment.TickCount64;
                    Volatile.Write(ref _lastEventTick, now);
                    _inputEvent.Set();
                    if (nowPressed)
                    {
                        _kpsTimes.Enqueue(now);
                        if (_trackPerKeyKps)
                            _keyPressTimes.GetOrAdd(vk, _ => new ConcurrentQueue<long>())
                                .Enqueue(now);
                        Interlocked.Increment(ref _totalCount);
                        _keyCounts.AddOrUpdate(vk, 1L, (_, c) => c + 1L);
                        KeyDown?.Invoke(kc);
                    }
                    else
                    {
                        KeyUp?.Invoke(kc);
                    }
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }


    public int Kps
    {
        get
        {
            TrimKps();
            return _kpsTimes.Count;
        }
    }


    // 主循环空闲跳帧时也定期调用，避免窗口最小化/遮挡时 KPS 队列无界增长。
    public void TrimKps()
    {
        long now = Environment.TickCount64;
        while (_kpsTimes.TryPeek(out long t) && now - t > 1000)
            _kpsTimes.TryDequeue(out _);

        if (!_trackPerKeyKps || now - Volatile.Read(ref _lastPerKeyTrim) < 1000) return;
        Volatile.Write(ref _lastPerKeyTrim, now);
        foreach (var q in _keyPressTimes.Values)
            while (q.TryPeek(out long t) && now - t > 1000) q.TryDequeue(out _);
    }


    public long TotalCount => Interlocked.Read(ref _totalCount);


    public int KpsQueueLength => _kpsTimes.Count;


    public int PerKeyQueueLength
    {
        get
        {
            int total = 0;
            foreach (var q in _keyPressTimes.Values) total += q.Count;
            return total;
        }
    }


    public long GetKeyCount(KeyCode key)
    {
        int vk = key.ToVk();
        if (vk == 0) return 0;
        return _keyCounts.TryGetValue(vk, out long c) ? c : 0L;
    }


    public int GetPerKeyKps(KeyCode key)
    {
        int vk = key.ToVk();
        if (vk == 0) return 0;
        if (_keyPressTimes.TryGetValue(vk, out var q))
        {
            long now = Environment.TickCount64;
            while (q.TryPeek(out long t) && now - t > 1000)
                q.TryDequeue(out _);
            return q.Count;
        }
        return 0;
    }


    public void RestoreCounts(Dictionary<int, long> counts, long total)
    {
        if (counts == null) return;
        foreach (var kv in counts)
        {
            if (kv.Value > 0) _keyCounts[kv.Key] = kv.Value;
        }
        Interlocked.Exchange(ref _totalCount, Math.Max(0L, total));
    }


    public void ResetCounts()
    {
        _keyCounts.Clear();
        Interlocked.Exchange(ref _totalCount, 0L);
    }


    public void ResetKeyCount(KeyCode key)
    {
        int vk = key.ToVk();
        if (vk == 0) return;
        if (_keyCounts.TryRemove(vk, out long removed) && removed > 0)
            Interlocked.Add(ref _totalCount, -removed);
    }


    public Dictionary<int, long> ExportKeyCounts()
    {
        var d = new Dictionary<int, long>();
        foreach (var kv in _keyCounts)
        {
            if (kv.Value > 0) d[kv.Key] = kv.Value;
        }
        return d;
    }


    public bool IsCapturing => _capturing;


    public void BeginCapture()
    {
        _captureVk = 0;
        _captureDone = false;
        _captureCancelled = false;
        _capturing = true;
    }


    public void CancelCapture()
    {
        _capturing = false;
        _captureDone = false;
    }


    public bool? TakeCaptureResult(out int vk)
    {
        vk = 0;
        if (!_captureDone) return null;
        _capturing = false;
        if (_captureCancelled) return false;
        vk = _captureVk;
        return true;
    }

    public void Dispose() => Uninstall();
}
