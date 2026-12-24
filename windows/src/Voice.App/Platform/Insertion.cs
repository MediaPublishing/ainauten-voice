namespace AInauten.Voice.App.Platform;

/// <summary>Puts text at the cursor, but only when the field from the start of the dictation still has the focus.</summary>
internal static class Insertion
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly int[] ModifierKeys = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];

    public static async Task<DeliveryOutcome> InsertAsync(string text, FocusTarget? target, bool useClipboard)
    {
        await Gate.WaitAsync();
        try { return await Task.Run(() => InsertCore(text, target, useClipboard)); }
        finally { Gate.Release(); }
    }

    private static DeliveryOutcome NotAttempted(string german, string english) => new(DeliveryStatus.NotAttempted, L10n.T(german, english));

    private static async Task<DeliveryOutcome> InsertCore(string text, FocusTarget? target, bool useClipboard)
    {
        if (target is null) return NotAttempted("Beim Start war kein Textfeld aktiv.", "No text field was active at the start.");
        if (target.Password) return NotAttempted("In Passwortfelder wird nie eingefügt.", "Text is never inserted into password fields.");
        if (!target.Reachable) return NotAttempted($"{target.AppName ?? "Diese App"} läuft als Administrator. Windows lässt das Einfügen dort nicht zu.", $"{target.AppName ?? "This app"} runs as administrator. Windows does not allow insertion there.");
        for (var i = 0; i < 75 && ModifierKeys.Any(Native.IsDown); i++) await Task.Delay(20);
        if (ModifierKeys.Any(Native.IsDown)) return NotAttempted("Eine Taste wurde noch gedrückt gehalten.", "A key was still held down.");
        var now = Automation.Capture();
        if (now is null || now.Window != target.Window || now.Process != target.Process || target.Element is not null && now.Element != target.Element)
            return NotAttempted("Das Textfeld ist nicht mehr aktiv.", "The text field is no longer active.");
        if (now.Password) return NotAttempted("In Passwortfelder wird nie eingefügt.", "Text is never inserted into password fields.");

        var before = Automation.FocusedText();
        var backup = useClipboard ? WindowsClipboard.Save() : null;
        if (Native.GetForegroundWindow() != target.Window) return NotAttempted("Das Textfeld ist nicht mehr aktiv.", "The text field is no longer active.");
        bool sent;
        uint? sequence = null;
        if (backup is not null && (sequence = WindowsClipboard.SetText(text, true)) is not null)
            sent = Native.Send(Native.Key(0xA2, false), Native.Key(0x56, false), Native.Key(0x56, true), Native.Key(0xA2, true));
        else
        {
            // Windows may have emptied the clipboard before it refused the text.
            if (backup is not null) WindowsClipboard.Restore(backup, WindowsClipboard.Sequence);
            sent = await TypeAsync(text, target.Window);
        }
        if (!sent)
        {
            if (sequence is { } unused) WindowsClipboard.Restore(backup!, unused);
            return new(DeliveryStatus.Failed, L10n.T("Windows hat die Eingabe nicht angenommen.", "Windows did not accept the input."));
        }

        var confirmed = false;
        // A slow app reads the clipboard late. Restoring it too early would paste the old content.
        for (var i = 0; i < 8 && !confirmed; i++)
        {
            await Task.Delay(i < 4 ? 60 : 200);
            confirmed = before is not null && Automation.FocusedText() is { } after && Confirms(before, after, text);
        }
        if (sequence is { } own) WindowsClipboard.Restore(backup!, own);
        return confirmed ? new(DeliveryStatus.Confirmed, "", true)
            : new(DeliveryStatus.Uncertain, L10n.T("Der Text wurde gesendet. Die App bestätigt das Einfügen nicht.", "The text was sent. The app does not confirm the insertion."), true);
    }

    /// <summary>The inserted text must appear once more than before. Fields may change line breaks and spaces.</summary>
    internal static bool Confirms(string before, string after, string text)
    {
        static string Compact(string x) => new([.. x.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\u200B' && c != '\uFFFC')]);
        static int Count(string all, string part)
        {
            var count = 0;
            for (var i = all.IndexOf(part, StringComparison.Ordinal); i >= 0; i = all.IndexOf(part, i + 1, StringComparison.Ordinal)) count++;
            return count;
        }
        var needle = Compact(text);
        return needle.Length > 0 && Count(Compact(after), needle) > Count(Compact(before), needle);
    }

    private static async Task<bool> TypeAsync(string text, nint window)
    {
        var inputs = new List<Native.Input>();
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            // Shift + Enter starts a new line without sending a chat message.
            if (c == '\n') inputs.AddRange([Native.Key(0xA0, false), Native.Key(0x0D, false), Native.Key(0x0D, true), Native.Key(0xA0, true)]);
            else inputs.AddRange([Native.Unit(c, false), Native.Unit(c, true)]);
        }
        foreach (var chunk in inputs.Chunk(80))
        {
            if (Native.GetForegroundWindow() != window || !Native.Send(chunk)) return false;
            await Task.Delay(5);
        }
        return true;
    }
}
