using System.Runtime.InteropServices;

namespace AInauten.Voice.App.Platform;

/// <summary>The few parts of Windows UI Automation that insertion needs. Method order follows UIAutomationClient.h.</summary>
[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement ElementFromHandle(nint window);
    void ElementFromPoint();
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement GetFocusedElement();
}

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    void SetFocus();
    [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId();
    void FindFirst(); void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
    [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int property);
    void GetCurrentPropertyValueEx(); void GetCachedPropertyValue(); void GetCachedPropertyValueEx(); void GetCurrentPatternAs(); void GetCachedPatternAs();
    [return: MarshalAs(UnmanagedType.IUnknown)] object? GetCurrentPattern(int pattern);
}

[ComImport, Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextPattern
{
    void RangeFromPoint(); void RangeFromChild(); void GetSelection(); void GetVisibleRanges();
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationTextRange GetDocumentRange();
}

[ComImport, Guid("a543cc6a-f4ae-494b-8239-c814481187a8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextRange
{
    void Clone(); void Compare(); void CompareEndpoints(); void ExpandToEnclosingUnit(); void FindAttribute(); void FindText();
    void GetAttributeValue(); void GetBoundingRectangles(); void GetEnclosingElement();
    [return: MarshalAs(UnmanagedType.BStr)] string GetText(int maximum);
}

/// <summary>What had the keyboard focus when a dictation began.</summary>
internal sealed record FocusTarget(nint Window, uint Process, string? App, string? AppName, string? Element, bool Password, bool Reachable)
{
    /// <summary>False when Windows could not say which field has the focus. It could be a password field, so nothing is inserted.</summary>
    public bool Known => Element is not null;
}

internal static class Automation
{
    private static int waiting;
    private const int MaximumText = 500_000;
    private static IUIAutomation Create() => (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new("ff48dba4-60ef-4201-aa87-54103eef594e"))!)!;

    /// <summary>A hanging app must not hang the dictation, so each request has a time limit.</summary>
    private static T? Limited<T>(Func<T?> work, int milliseconds = 700)
    {
        // Requests to a hanging app keep their thread until it answers. Never let them pile up.
        if (Volatile.Read(ref waiting) >= 8) return default;
        Interlocked.Increment(ref waiting);
        var task = Task.Run(() => { try { return work(); } catch (Exception) { return default; } finally { Interlocked.Decrement(ref waiting); } });
        return task.Wait(milliseconds) ? task.Result : default;
    }

    /// <summary>The first request to a browser can be slow, because it prepares its accessibility data only then.</summary>
    public static FocusTarget? Capture(int milliseconds = 2000)
    {
        var window = Native.GetForegroundWindow();
        if (window == 0) return null;
        Native.GetWindowThreadProcessId(window, out var process);
        var path = Native.ProcessPath(process);
        var focus = Limited(() =>
        {
            var element = Create().GetFocusedElement();
            return ((string Id, bool Password)?)(string.Join('.', element.GetRuntimeId()), element.GetCurrentPropertyValue(30019) is not false);
        }, milliseconds);
        var app = path is null ? null : Path.GetFileName(path).ToLowerInvariant();
        return new(window, process, app, path is null ? null : AppNames.Display(path), focus?.Id, focus?.Password ?? false, Reachable(process));
    }

    /// <summary>Windows drops simulated input to a program that runs as administrator when we do not.</summary>
    private static bool Reachable(uint process)
    {
        if (Environment.IsPrivilegedProcess) return true;
        var handle = Native.OpenProcess(0x400, false, process);
        if (handle == 0) return false;
        Native.CloseHandle(handle);
        return true;
    }

    /// <summary>The same field still has the focus and is no password field. Anything unclear counts as no.</summary>
    public static bool StillFocused(FocusTarget target) => Native.GetForegroundWindow() == target.Window && Limited(() =>
    {
        var element = Create().GetFocusedElement();
        return string.Join('.', element.GetRuntimeId()) == target.Element && element.GetCurrentPropertyValue(30019) is false;
    }, 1500);

    /// <summary>Text of the focused field, or null when the app does not expose it.</summary>
    public static string? FocusedText() => Limited(() =>
    {
        var element = Create().GetFocusedElement();
        if (element.GetCurrentPropertyValue(30019) is true) return null;
        if (element.GetCurrentPattern(10014) is IUIAutomationTextPattern text) return text.GetDocumentRange().GetText(MaximumText);
        return element.GetCurrentPropertyValue(30043) is true ? element.GetCurrentPropertyValue(30045) as string : null;
    });
}

internal static class AppNames
{
    public static string Display(string path)
    {
        try
        {
            var name = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(name) && name.Length <= 60) return name.Trim();
        }
        catch (IOException) { }
        return Path.GetFileNameWithoutExtension(path);
    }
}
