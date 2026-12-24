namespace AInauten.Voice;

public enum Gesture { Start, Stop, HandsFree, Cancel, CopyLast, PasteLast }

/// <summary>Hold to talk, or tap twice for hands-free. Times are monotonic seconds.</summary>
public sealed class GestureMachine
{
    private enum Mode { None, Hold, Toggle }
    private Mode mode;
    private double? downAt;
    private double? firstTap;
    public bool AwaitingSecondTap => firstTap is not null;
    public bool Recording => mode != Mode.None;

    public Gesture? Down(double time)
    {
        if (downAt is not null) return null;
        downAt = time;
        if (mode == Mode.Toggle) { mode = Mode.None; return Gesture.Stop; }
        if (firstTap is { } tap && time - tap <= 0.5 && mode == Mode.Hold) { firstTap = null; mode = Mode.Toggle; return Gesture.HandsFree; }
        firstTap = null;
        if (mode != Mode.None) return null;
        mode = Mode.Hold;
        return Gesture.Start;
    }

    public Gesture? Up(double time)
    {
        if (downAt is not { } start) return null;
        downAt = null;
        if (mode != Mode.Hold) return null;
        if (time - start < 0.18) { firstTap = start; return null; }
        mode = Mode.None;
        return Gesture.Stop;
    }

    /// <summary>A single short tap ends its recording when no second tap follows.</summary>
    public Gesture? Expire(double time)
    {
        if (firstTap is not { } tap || time - tap < 0.5 || downAt is not null) return null;
        firstTap = null;
        if (mode != Mode.Hold) return null;
        mode = Mode.None;
        return Gesture.Stop;
    }

    public Gesture ToggleHandsFree()
    {
        var before = mode;
        Reset();
        if (before == Mode.Toggle) return Gesture.Stop;
        mode = Mode.Toggle;
        return Gesture.HandsFree;
    }

    public void Reset() { mode = Mode.None; downAt = null; firstTap = null; }
}

/// <summary>Matches raw key events against the configured combinations. Contains no Windows calls, so it can be tested anywhere.</summary>
public sealed class ShortcutMatcher
{
    private readonly GestureMachine machine = new();
    private readonly HashSet<int> captured = [];
    private readonly HashSet<int> down = [];
    private Shortcut? held;
    private double chordDeadline;
    public ShortcutSet Shortcuts { get; set; } = new();
    public bool Enabled { get; set { field = value; if (!value) { machine.Reset(); held = null; } } }
    /// <summary>Esc and the cancel shortcut work only while something can be cancelled. Esc also counts while the shortcut is still held.</summary>
    public bool CancelEnabled { get; set; }
    public bool AwaitingSecondTap => machine.AwaitingSecondTap;

    public readonly record struct Result(bool Swallow, Gesture? Gesture = null);

    private static Modifiers Modifier(int key) => key switch
    {
        0x10 or 0xA0 or 0xA1 => Modifiers.Shift,
        0x11 or 0xA2 or 0xA3 => Modifiers.Control,
        0x12 or 0xA4 or 0xA5 => Modifiers.Alt,
        0x5B or 0x5C => Modifiers.Win,
        _ => Modifiers.None,
    };
    private Modifiers Current => down.Aggregate(Modifiers.None, (all, key) => all | Modifier(key));

    public Result Handle(int key, bool pressed, double time)
    {
        var repeat = pressed && down.Contains(key);
        var before = Current;
        if (pressed) down.Add(key); else down.Remove(key);
        var modifiers = Current;
        var isModifier = Modifier(key) != Modifiers.None;

        bool Activated(Shortcut x) => pressed && !repeat && (x.Key is { } k ? k == key && modifiers == x.Modifiers : isModifier && modifiers == x.Modifiers && before != modifiers);

        if (CancelEnabled && pressed && !repeat && (key == 0x1B && (modifiers == Modifiers.None || held is not null) || Shortcuts.Cancel.Any(Activated)))
        {
            Reset();
            if (!isModifier) captured.Add(key);
            return new(!isModifier, Gesture.Cancel);
        }
        // A key that belonged to a shortcut stays hidden from other apps until it is released.
        if (captured.Contains(key) && (repeat || !pressed))
        {
            if (repeat) return new(true);
            captured.Remove(key);
            if (held is null || held.Key != key || HoldsByModifiers(held)) return new(true);
        }
        if (!Enabled) return new(false);
        if (Shortcuts.CopyLast.Any(Activated)) return Take(Gesture.CopyLast);
        if (Shortcuts.PasteLast.Any(Activated)) return Take(Gesture.PasteLast);
        if (Shortcuts.HandsFree.Any(Activated)) { held = null; return Take(machine.ToggleHandsFree()); }

        if (held is { } active)
        {
            var released = HoldsByModifiers(active) ? (modifiers & active.Modifiers & ~Modifiers.Shift) == 0
                : active.Key is { } k ? key == k && !pressed
                : modifiers != active.Modifiers;
            if (released)
            {
                held = null;
                // Ctrl+C right after a modifier-only shortcut: another app's shortcut began, so this was no dictation.
                return new(active.Key == key, machine.Up(time));
            }
            if (active.Key is null && pressed && !isModifier && time <= chordDeadline)
            {
                machine.Reset(); held = null;
                return new(false, Gesture.Cancel);
            }
        }
        if (Shortcuts.Hold.FirstOrDefault(Activated) is { } match)
        {
            held = match;
            chordDeadline = time + 0.5;
            return Take(machine.Down(time));
        }
        return new(false);

        Result Take(Gesture? gesture) { if (!isModifier) captured.Add(key); return new(!isModifier, gesture); }
    }

    /// <summary>With Ctrl, Alt or Win in the combination, the extra key may be let go while speaking.</summary>
    private static bool HoldsByModifiers(Shortcut x) => x.Key is not null && (x.Modifiers & ~Modifiers.Shift) != 0;

    public Gesture? Expire(double time) => Enabled ? machine.Expire(time) : null;
    public void Reset() { machine.Reset(); held = null; }
    /// <summary>After the lock screen or sleep no key state can be trusted. A held shortcut counts as released.</summary>
    public Gesture? Forget(double time)
    {
        down.Clear(); captured.Clear();
        if (held is null) return null;
        held = null;
        return machine.Up(time);
    }
    /// <summary>Forgets keys whose release was missed, for example on the lock screen.</summary>
    public Gesture? Resync(Func<int, bool> isDown, double time)
    {
        down.RemoveWhere(x => !isDown(x));
        captured.RemoveWhere(x => !isDown(x));
        if (held is not { } active || HoldsByModifiers(active) && (Current & active.Modifiers & ~Modifiers.Shift) != 0
            || !HoldsByModifiers(active) && (active.Key is { } k ? down.Contains(k) : Current == active.Modifiers)) return null;
        held = null;
        return machine.Up(time);
    }
}

/// <summary>Display-only levels for the recording pill.</summary>
public sealed class SpectrumMeter
{
    public const int Bands = 9;
    private const int Size = 512;
    private static readonly double[] Edges = [.. new[] { 60.0, 140, 230, 340, 480, 650, 900, 1250, 1750, 2500 }.Select(x => 40 * Math.Pow(500.0 / 40, Math.Log(x / 60) / Math.Log(2500.0 / 60)))];
    private readonly float[] recent = new float[Size];

    public float[] Levels(float[] chunk)
    {
        var take = Math.Min(Size, chunk.Length);
        Array.Copy(recent, take, recent, 0, Size - take);
        Array.Copy(chunk, chunk.Length - take, recent, Size - take, take);
        var levels = new float[Bands];
        for (var band = 0; band < Bands; band++)
        {
            double power = 0;
            for (var bin = (int)Math.Ceiling(Edges[band] * Size / Audio.Rate); bin < (int)Math.Ceiling(Edges[band + 1] * Size / Audio.Rate); bin++)
            {
                double real = 0, imaginary = 0;
                for (var i = 0; i < Size; i++)
                {
                    var value = recent[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size));
                    var angle = 2 * Math.PI * bin * i / Size;
                    real += value * Math.Cos(angle);
                    imaginary -= value * Math.Sin(angle);
                }
                power += real * real + imaginary * imaginary;
            }
            var decibels = 20 * Math.Log10(Math.Max(1e-9, 2 * Math.Sqrt(power) / (Size / 2.0))) - 8 * Math.Pow(1 - band / 8.0, 2);
            levels[band] = (float)Math.Clamp((decibels + 60) / 36, 0, 1);
        }
        return levels;
    }
}
