using System.Runtime.InteropServices;

namespace AInauten.Voice.App.Platform;

internal static class WindowsClipboard
{
    private const uint UnicodeText = 13;
    private const long MaximumBackup = 64L << 20;
    public sealed record Backup(List<(uint Format, byte[] Data)> Formats);

    private static bool Open()
    {
        for (var i = 0; i < 10; i++) { if (Native.OpenClipboard(0)) return true; Thread.Sleep(20); }
        return false;
    }

    /// <summary>Complete copy of the clipboard, or null when it holds something that cannot be put back.</summary>
    public static Backup? Save()
    {
        if (!Open()) return null;
        try
        {
            var formats = new List<(uint, byte[])>();
            long total = 0;
            for (uint format = Native.EnumClipboardFormats(0); format != 0; format = Native.EnumClipboardFormats(format))
            {
                // Windows creates these again from the bitmap or metafile that is stored next to them.
                if (format is 2 or 9 or 3 or 14 or 0x80 or 0x82 or 0x83 or 0x8E) continue;
                var memory = Native.GetClipboardData(format);
                if (memory == 0) return null;
                var size = Native.GlobalSize(memory);
                total += (long)size;
                if (total > MaximumBackup) return null;
                var pointer = Native.GlobalLock(memory);
                if (pointer == 0) { if (size == 0) continue; return null; }
                var data = new byte[size];
                Marshal.Copy(pointer, data, 0, data.Length);
                Native.GlobalUnlock(memory);
                formats.Add((format, data));
            }
            return new(formats);
        }
        finally { Native.CloseClipboard(); }
    }

    private static bool Put(uint format, ReadOnlySpan<byte> data)
    {
        var memory = Native.GlobalAlloc(2, (nuint)Math.Max(1, data.Length));
        if (memory == 0) return false;
        unsafe { data.CopyTo(new Span<byte>((void*)Native.GlobalLock(memory), data.Length)); }
        Native.GlobalUnlock(memory);
        if (Native.SetClipboardData(format, memory) != 0) return true;
        Native.GlobalFree(memory);
        return false;
    }

    /// <summary>Temporary text is kept out of the clipboard history (Win + V) and the cloud clipboard.</summary>
    public static uint? SetText(string text, bool temporary)
    {
        if (!Open()) return null;
        try
        {
            Native.EmptyClipboard();
            if (temporary)
            {
                Put(Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"), [0]);
                Put(Native.RegisterClipboardFormat("CanIncludeInClipboardHistory"), [0, 0, 0, 0]);
                Put(Native.RegisterClipboardFormat("CanUploadToCloudClipboard"), [0, 0, 0, 0]);
            }
            if (!Put(UnicodeText, MemoryMarshal.AsBytes((text.ReplaceLineEndings("\r\n") + "\0").AsSpan()))) return null;
        }
        finally { Native.CloseClipboard(); }
        return Native.GetClipboardSequenceNumber();
    }

    /// <summary>Does nothing when the person or another app copied something in the meantime.</summary>
    public static void Restore(Backup backup, uint expected)
    {
        if (!Open()) return;
        try
        {
            if (Native.GetClipboardSequenceNumber() != expected) return;
            Native.EmptyClipboard();
            foreach (var (format, data) in backup.Formats) Put(format, data);
        }
        finally { Native.CloseClipboard(); }
    }

    public static uint Sequence => Native.GetClipboardSequenceNumber();
}
