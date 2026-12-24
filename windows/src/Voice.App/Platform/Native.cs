using System.Runtime.InteropServices;
using System.Text;

namespace AInauten.Voice.App.Platform;

internal static partial class Native
{
    /// <summary>Marks our own simulated input, so the shortcut hook ignores it.</summary>
    public const nuint InputMark = 0xA1_4A_07;

    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Message { public nint Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public Point Point; }
    [StructLayout(LayoutKind.Sequential)] public struct KeyboardHook { public uint Key, Scan, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] public struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public nuint Extra; }
    // The union of the Windows structure is as large as its mouse variant.
    [StructLayout(LayoutKind.Explicit, Size = 40)] public struct Input { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] public struct GuiThreadInfo { public int Size, Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)] public struct Rectangle { public int Left, Top, Right, Bottom; }
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetWindowRect(nint window, out Rectangle bounds);

    public delegate nint HookProcedure(int code, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] public static partial nint SetWindowsHookEx(int id, nint procedure, nint module, uint thread);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32.dll")] public static partial nint CallNextHookEx(nint hook, int code, nuint wParam, nint lParam);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")] public static partial int GetMessage(out Message message, nint window, uint first, uint last);
    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PostThreadMessage(uint thread, uint id, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] public static partial nuint SetTimer(nint window, nuint id, uint interval, nint callback);
    [LibraryImport("kernel32.dll")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)] public static partial nint GetModuleHandle(string? name);
    [LibraryImport("user32.dll")] public static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial uint SendInput(uint count, [In] Input[] inputs, int size);
    [LibraryImport("user32.dll")] public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindow(nint window);
    [LibraryImport("user32.dll")] public static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static partial nint SetWindowLongPtr(nint window, int index, nint value);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* name, ref uint size);

    // Clipboard
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool OpenClipboard(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseClipboard();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool EmptyClipboard();
    [LibraryImport("user32.dll")] public static partial uint EnumClipboardFormats(uint format);
    [LibraryImport("user32.dll")] public static partial nint GetClipboardData(uint format);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32.dll")] public static partial uint GetClipboardSequenceNumber();
    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("kernel32.dll")] public static partial nint GlobalAlloc(uint flags, nuint size);
    [LibraryImport("kernel32.dll")] public static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GlobalUnlock(nint memory);
    [LibraryImport("kernel32.dll")] public static partial nuint GlobalSize(nint memory);
    [LibraryImport("kernel32.dll")] public static partial nint GlobalFree(nint memory);

    [LibraryImport("gdi32.dll")] public static partial uint GetEnhMetaFileBits(nint picture, uint size, [Out] byte[]? data);
    [LibraryImport("gdi32.dll")] public static partial nint SetEnhMetaFileBits(uint size, [In] byte[] data);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteEnhMetaFile(nint picture);
    [LibraryImport("user32.dll")] private static partial nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseDesktop(nint desktop);

    /// <summary>True on the lock screen, at a UAC prompt and at the sign-in screen, where no key reaches the hook.</summary>
    public static bool DesktopLocked()
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return true;
        CloseDesktop(desktop);
        return false;
    }

    public static unsafe string? ProcessPath(uint process)
    {
        var handle = OpenProcess(0x1000, false, process);
        if (handle == 0) return null;
        try
        {
            var buffer = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new(buffer, 0, (int)size) : null;
        }
        finally { CloseHandle(handle); }
    }

    public static Input Key(int key, bool up) => new() { Type = 1, Keyboard = new() { Key = (ushort)key, Flags = up ? 2u : 0, Extra = InputMark } };
    public static Input Unit(char value, bool up) => new() { Type = 1, Keyboard = new() { Scan = value, Flags = up ? 6u : 4u, Extra = InputMark } };
    public static bool Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    public static bool IsDown(int key) => GetAsyncKeyState(key) < 0;
}
