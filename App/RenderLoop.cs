using System.Diagnostics;
using System.Runtime.InteropServices;
using JipperKeyViewer.App;

namespace JipperKeyViewer;


internal static partial class Program
{
    private static readonly PerformanceMonitor Perf = new();

    private const uint QS_ALLINPUT = 0x04FF;
    private const uint MWMO_INPUTAVAILABLE = 0x0004;

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint nCount, nint[] pHandles,
        uint dwMilliseconds, uint dwWakeMask, uint dwFlags);

    private static void RunMainLoop()
    {

        int frameCount = 0;
        long fpsLogTick = Environment.TickCount64;
        long lastRenderedTick = 0;
        long lastHookEvent = 0;
        long activeUntil = 0;

        while (true)
        {
            bool hadMessage = false;
            while (PeekMessageW(out MSG msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) return;
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
                hadMessage = true;
            }


            if (_captureArmed && _hook != null)
            {
                var cap = _hook.TakeCaptureResult(out int capVk);
                if (cap != null)
                {
                    _captureArmed = false;
                    if (cap == true) ApplyCapture(capVk);
                    else NotifySettingsCapture(false, 0);
                }
            }


            long now = Environment.TickCount64;
            _hook?.TrimKps();
            long hookEvent = _hook?.LastEventTick ?? 0;
            if (hookEvent != lastHookEvent)
            {
                lastHookEvent = hookEvent;

                // KPS/每键KPS 需要展示 1 秒衰减窗口；只看总数时只要覆盖文本刷新间隔即可。
                bool kpsShown = _cfg != null && (_cfg.ShowKps || _cfg.PerKeyKps);
                activeUntil = now + (kpsShown ? 1100 : 220);
            }

            // 只在画面确实会变化时绘制；空闲时等待输入事件或消息，避免 60fps 空转。
            bool minimized = !_overlayOn && _hwnd != IntPtr.Zero && IsIconic(_hwnd);
            bool occluded = _renderer?.Occluded ?? false;
            bool keepAlive = now - lastRenderedTick >= (occluded ? 250 : 1000);
            bool active = !minimized && (occluded
                ? keepAlive
                : (hadMessage || now < activeUntil || keepAlive
                   || (_keyRenderer?.HasActiveVisualState ?? false)));

            if (active)
            {
                long frameStart = Stopwatch.GetTimestamp();
                RenderFrame();
                frameCount++;
                lastRenderedTick = now;
                Perf.Frame(_hook);

                // Present 未能跟随 vsync（窗口被遮挡/最小化）时补一个软件限帧，防止主循环满速空转。
                long frameMs = (Stopwatch.GetTimestamp() - frameStart) * 1000 / Stopwatch.Frequency;
                if (frameMs < 4) Thread.Sleep(12);
            }
            else
            {
                nint inputHandle = _hook?.InputHandle ?? IntPtr.Zero;
                if (inputHandle != IntPtr.Zero)
                {
                    _ = MsgWaitForMultipleObjectsEx(1, new[] { inputHandle }, 1000,
                        QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                }
                else
                {
                    Thread.Sleep(1000);
                }
            }


            now = Environment.TickCount64;
            if (now - fpsLogTick >= 60000)
            {
                int fps = (int)Math.Round(frameCount * 1000.0 / (now - fpsLogTick));
                Graphics.GraphicsLog.Write($"主循环实际渲染帧率：{fps} fps，窗口客户区 {Window.ClientW}x{Window.ClientH}");
                frameCount = 0;
                fpsLogTick = now;
            }
        }

    }


    private static void RenderFrame()
    {
        if (_cfg == null || _renderer == null || !_renderer.Initialized || _keyRenderer == null) return;
        _keyRenderer.Render(_renderer, _cfg.Opacity);
        _renderer?.Present();
    }

}
