using System.Runtime.InteropServices;

namespace AInauten.Voice.App.Platform;

internal static class WindowsClipboard
{
    private const uint UnicodeText = 13;
    private const uint EnhancedMetafile = 14;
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
                // Windows creates these again: bitmap and palette from the DIB, the old metafile from the enhanced one.
                if (format is 2 or 9 or 3) continue;
                // Private to one program or a drawing handle: cannot be copied.
                if (format is 0x80 or 0x82 or 0x83 or 0x8E or (>= 0x200 and <= 0x3FF)) return null;
                var memory = Native.GetClipboardData(format);
                if (memory == 0) return null;
                if (format == EnhancedMetafile)
                {
                    var picture = new byte[Native.GetEnhMetaFileBits(memory, 0, null)];
                    if (picture.Length == 0 || (total += picture.Length) > MaximumBackup || Native.GetEnhMetaFileBits(memory, (uint)picture.Length, picture) == 0) return null;
                    formats.Add((format, picture));
                    continue;
                }
                var size = Native.GlobalSize(memory);
                total += (long)size;
                if (total > MaximumBackup) return null;
                var pointer = Native.GlobalLock(memory);
                // An empty format is a message of its own: password managers keep their text out of the history with one.
                if (pointer == 0) { if (size != 0) return null; formats.Add((format, [])); continue; }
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
        if (format == EnhancedMetafile)
        {
            var picture = Native.SetEnhMetaFileBits((uint)data.Length, data.ToArray());
            if (picture == 0 || Native.SetClipboardData(format, picture) != 0) return picture != 0;
            Native.DeleteEnhMetaFile(picture);
            return false;
        }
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
