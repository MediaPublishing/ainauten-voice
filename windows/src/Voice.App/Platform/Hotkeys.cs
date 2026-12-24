using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AInauten.Voice.App.Platform;

/// <summary>Global shortcuts through a low-level keyboard hook on its own thread.
/// Only the configured combinations are compared; nothing that is typed is stored or logged.</summary>
internal sealed class Hotkeys : IDisposable
{
    private const uint Quit = 0x12, Timer = 0x113;
    private readonly ShortcutMatcher matcher = new();
    private readonly Lock gate = new();
    private readonly Action<Gesture> gesture;
    private readonly Native.HookProcedure procedure;
    private readonly Thread thread;
    private readonly TaskCompletionSource<bool> started = new();
    private uint threadId;
    private nint hook;
    private int ticks;
    private double lastTick;
    private bool locked;
    /// <summary>While set, key presses go to the shortcut editor instead of to any app.</summary>
    private Action<Shortcut, bool>? recorder;
    private Modifiers recorded;

    public Hotkeys(Action<Gesture> gesture)
    {
        this.gesture = gesture;
        procedure = Handle;
        thread = new(Run) { IsBackground = true, Name = "Shortcuts", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }
    public bool Active => started.Task.Wait(2000) && started.Task.Result;

    public void Configure(ShortcutSet shortcuts, bool enabled) { lock (gate) { matcher.Shortcuts = shortcuts.Copy(); matcher.Enabled = enabled; } }
    public bool CancelEnabled { set { lock (gate) matcher.CancelEnabled = value; } }
    public void Reset() { lock (gate) matcher.Reset(); }
    /// <summary>Reports the held combination; the flag is true when it is complete.</summary>
    public void Record(Action<Shortcut, bool>? target) { lock (gate) { recorder = target; recorded = Modifiers.None; matcher.Reset(); } }

    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void Run()
    {
        threadId = Native.GetCurrentThreadId();
        Install();
        started.SetResult(hook != 0);
        if (hook == 0) return;
        lastTick = Now;
        Native.SetTimer(0, 0, 100, 0);
        while (Native.GetMessage(out var message, 0, 0, 0) > 0)
        {
            if (message.Id != Timer) continue;
            Gesture? result;
            // No tick for a while means sleep. Windows may also have dropped the hook, so it is set again.
            var asleep = Now - lastTick > 10;
            lastTick = Now;
            var check = ++ticks % 3 == 0;
            var wasLocked = locked;
            if (check) locked = Native.DesktopLocked();
            if (asleep || wasLocked && !locked || hook == 0 && check) { Native.UnhookWindowsHookEx(hook); Install(); }
            lock (gate)
            {
                result = asleep || locked != wasLocked ? matcher.Forget(Now) : matcher.Expire(Now);
                // Swallowed keys never look pressed to Windows, so only modifiers can be checked here.
                if (result is null && check)
                    result = matcher.Resync(key => key is not ((>= 0xA0 and <= 0xA5) or 0x5B or 0x5C) || Native.IsDown(key), Now);
            }
            if (result is { } x) gesture(x);
        }
        Native.UnhookWindowsHookEx(hook);
    }

    private void Install() => hook = Native.SetWindowsHookEx(13, Marshal.GetFunctionPointerForDelegate(procedure), Native.GetModuleHandle(null), 0);

    private nint Handle(int code, nuint wParam, nint lParam)
    {
        if (code < 0) return Native.CallNextHookEx(hook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<Native.KeyboardHook>(lParam);
        if (data.Extra == Native.InputMark) return Native.CallNextHookEx(hook, code, wParam, lParam);
        var pressed = wParam is 0x100 or 0x104;
        ShortcutMatcher.Result result;
        lock (gate)
        {
            if (recorder is not null) { Capture(recorder, (int)data.Key, pressed); return 1; }
            result = matcher.Handle((int)data.Key, pressed, Now);
        }
        if (result.Gesture is { } x)
        {
            // A lone Alt or Win release would open a menu, because the app never saw the key in between.
            Native.Send(Native.Key(0xE8, false), Native.Key(0xE8, true));
            gesture(x);
        }
        return result.Swallow ? 1 : Native.CallNextHookEx(hook, code, wParam, lParam);
    }

    private void Capture(Action<Shortcut, bool> record, int key, bool pressed)
    {
        var modifier = key switch
        {
            0x10 or 0xA0 or 0xA1 => Modifiers.Shift, 0x11 or 0xA2 or 0xA3 => Modifiers.Control,
            0x12 or 0xA4 or 0xA5 => Modifiers.Alt, 0x5B or 0x5C => Modifiers.Win, _ => Modifiers.None,
        };
        if (modifier == Modifiers.None) { if (pressed) record(new(key, recorded), true); return; }
        if (pressed) { recorded |= modifier; record(new(null, recorded), false); }
        else if (recorded != Modifiers.None) { var complete = recorded; recorded = Modifiers.None; record(new(null, complete), true); }
    }

    public void Dispose()
    {
        if (threadId != 0) Native.PostThreadMessage(threadId, Quit, 0, 0);
        thread.Join(1000);
    }
}
