namespace AInauten.Voice.Tests;

public class InputTests
{
    private const int Ctrl = 0xA2, Alt = 0xA4, Space = 0x20, C = 0x43, Escape = 0x1B;

    [Fact]
    public void Hold_records_until_all_modifiers_are_released()
    {
        var m = new ShortcutMatcher { Enabled = true };
        Assert.False(m.Handle(Ctrl, true, 0).Swallow);
        Assert.False(m.Handle(Alt, true, 0).Swallow);
        Assert.Equal(new(true, Gesture.Start), m.Handle(Space, true, 0.1));
        Assert.Equal(new(true), m.Handle(Space, true, 0.3));
        Assert.Equal(new(true), m.Handle(Space, false, 0.6));
        Assert.Null(m.Handle(Alt, false, 1).Gesture);
        Assert.Equal(Gesture.Stop, m.Handle(Ctrl, false, 1.1).Gesture);
    }

    [Fact]
    public void Double_tap_switches_to_hands_free()
    {
        var m = new ShortcutMatcher { Enabled = true };
        m.Handle(Ctrl, true, 0); m.Handle(Alt, true, 0);
        Assert.Equal(Gesture.Start, m.Handle(Space, true, 0).Gesture);
        m.Handle(Space, false, 0.05); m.Handle(Alt, false, 0.06);
        Assert.Null(m.Handle(Ctrl, false, 0.07).Gesture);
        Assert.True(m.AwaitingSecondTap);
        Assert.Null(m.Expire(0.3));
        m.Handle(Ctrl, true, 0.3); m.Handle(Alt, true, 0.3);
        Assert.Equal(Gesture.HandsFree, m.Handle(Space, true, 0.31).Gesture);
        m.Handle(Space, false, 0.4); m.Handle(Alt, false, 0.4); Assert.Null(m.Handle(Ctrl, false, 0.4).Gesture);
        m.Handle(Ctrl, true, 5); m.Handle(Alt, true, 5);
        Assert.Equal(Gesture.Stop, m.Handle(Space, true, 5).Gesture);
    }

    [Fact]
    public void Single_tap_ends_after_the_double_tap_window()
    {
        var m = new ShortcutMatcher { Enabled = true };
        m.Handle(Ctrl, true, 0); m.Handle(Alt, true, 0); m.Handle(Space, true, 0);
        m.Handle(Space, false, 0.1); m.Handle(Alt, false, 0.1); m.Handle(Ctrl, false, 0.1);
        Assert.Equal(Gesture.Stop, m.Expire(0.51));
    }

    [Fact]
    public void Escape_is_only_taken_while_something_can_be_cancelled()
    {
        var m = new ShortcutMatcher { Enabled = true };
        Assert.False(m.Handle(Escape, true, 0).Swallow);
        m.Handle(Escape, false, 0);
        m.CancelEnabled = true;
        Assert.Equal(new(true, Gesture.Cancel), m.Handle(Escape, true, 1));
        Assert.True(m.Handle(Escape, false, 1).Swallow);
    }

    [Fact]
    public void Escape_cancels_while_the_shortcut_is_held()
    {
        var m = new ShortcutMatcher { Enabled = true };
        m.Handle(Ctrl, true, 0); m.Handle(Alt, true, 0); m.Handle(Space, true, 0);
        m.CancelEnabled = true;
        Assert.Equal(new(true, Gesture.Cancel), m.Handle(Escape, true, 1));
        Assert.True(m.Handle(Escape, false, 1).Swallow);
        Assert.Null(m.Handle(Space, false, 1.1).Gesture);
        Assert.Null(m.Handle(Alt, false, 1.1).Gesture);
        Assert.Null(m.Handle(Ctrl, false, 1.1).Gesture);
    }

    [Fact]
    public void Modifier_only_shortcut_yields_to_other_shortcuts()
    {
        var m = new ShortcutMatcher { Enabled = true, Shortcuts = new() { Hold = [new(null, Modifiers.Control)] } };
        Assert.Equal(new(false, Gesture.Start), m.Handle(Ctrl, true, 0));
        Assert.Equal(new(false, Gesture.Cancel), m.Handle(C, true, 0.1));
    }

    [Fact]
    public void Other_keys_pass_and_paused_shortcuts_do_nothing()
    {
        var m = new ShortcutMatcher();
        m.Handle(Ctrl, true, 0); m.Handle(Alt, true, 0);
        Assert.Equal(new(false), m.Handle(Space, true, 0));
    }

    [Fact]
    public void Missed_release_ends_the_recording()
    {
        var m = new ShortcutMatcher { Enabled = true };
        m.Handle(Ctrl, true, 0); m.Handle(Alt, true, 0); m.Handle(Space, true, 0);
        Assert.Null(m.Resync(_ => true, 1));
        Assert.Equal(Gesture.Stop, m.Resync(_ => false, 2));
    }

    [Fact]
    public void Unsafe_shortcuts_are_refused()
    {
        Assert.Null(Shortcut.Default.Problem());
        Assert.Null(new Shortcut(0x70, Modifiers.None).Problem());
        Assert.NotNull(new Shortcut(C, Modifiers.Control).Problem());
        Assert.NotNull(new Shortcut(C, Modifiers.None).Problem());
        Assert.NotNull(new Shortcut(null, Modifiers.Control | Modifiers.Alt).Problem());
    }

    [Fact]
    public void Spectrum_follows_the_voice()
    {
        var meter = new SpectrumMeter();
        Assert.All(meter.Levels(new float[1024]), x => Assert.Equal(0, x));
        var tone = Enumerable.Range(0, 1024).Select(i => 0.3f * MathF.Sin(2 * MathF.PI * 200 * i / Audio.Rate)).ToArray();
        Assert.True(meter.Levels(tone).Max() > 0.7);
    }

    [Fact]
    public void Practice_stops_after_a_pause()
    {
        var pause = new PracticePause();
        Assert.False(pause.ShouldStop(0.5f, 2.5));
        Assert.False(pause.ShouldStop(0, 4));
        Assert.True(pause.ShouldStop(0, 4.6));
        Assert.True(new PracticePause().ShouldStop(0, 15));
    }

    [Fact]
    public void Modifier_only_cancel_does_not_block_the_key_afterwards()
    {
        var m = new ShortcutMatcher { Enabled = true, CancelEnabled = true, Shortcuts = new() { Cancel = [new(null, Modifiers.Control | Modifiers.Shift)] } };
        m.Handle(Ctrl, true, 0);
        Assert.Equal(new(false, Gesture.Cancel), m.Handle(0xA0, true, 0));
        Assert.False(m.Handle(0xA0, false, 0.1).Swallow);
    }

    [Fact]
    public void Repeats_of_a_held_single_key_never_reach_the_app()
    {
        var m = new ShortcutMatcher { Enabled = true, Shortcuts = new() { Hold = [new(0x78, Modifiers.None)] } };
        Assert.Equal(new(true, Gesture.Start), m.Handle(0x78, true, 0));
        Assert.Equal(new(true), m.Handle(0x78, true, 0.5));
        Assert.Equal(new(true, Gesture.Stop), m.Handle(0x78, false, 1));
    }

    [Fact]
    public void Lock_screen_ends_a_held_recording_and_forgets_all_keys()
    {
        var m = new ShortcutMatcher { Enabled = true, Shortcuts = new() { Hold = [new(0x78, Modifiers.None)] } };
        m.Handle(0x78, true, 0);
        Assert.Equal(Gesture.Stop, m.Forget(2));
        Assert.Equal(new(true, Gesture.Start), m.Handle(0x78, true, 5));
    }
}
