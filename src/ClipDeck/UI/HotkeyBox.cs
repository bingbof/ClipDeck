using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipDeck.Core;

namespace ClipDeck.UI;

/// <summary>
/// A read-only text box that captures the next key combination pressed into it.
/// Escape clears the binding; a bare modifier is ignored until a real key joins it.
/// </summary>
public sealed class HotkeyBox : TextBox
{
    private HotkeySpec _value = new();

    public HotkeyBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        TextAlignment = TextAlignment.Center;
        ToolTip = "click, then press the combination you want. escape clears it.";
        UpdateText();
    }

    public event Action<HotkeySpec>? ValueChanged;

    public HotkeySpec Value
    {
        get => _value;
        set
        {
            _value = value ?? new HotkeySpec();
            UpdateText();
        }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        Text = "press a combination...";
        SelectionLength = 0;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        UpdateText();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        e.Handled = true;

        // System keys arrive as Key.System with the intent in SystemKey.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _value = new HotkeySpec();
            UpdateText();
            ValueChanged?.Invoke(_value);
            Keyboard.ClearFocus();
            return;
        }

        if (IsModifierKey(key)) return;   // wait for the non-modifier

        var mods = HotkeyMods.None;
        var active = Keyboard.Modifiers;
        if (active.HasFlag(ModifierKeys.Control)) mods |= HotkeyMods.Control;
        if (active.HasFlag(ModifierKeys.Alt)) mods |= HotkeyMods.Alt;
        if (active.HasFlag(ModifierKeys.Shift)) mods |= HotkeyMods.Shift;
        if (active.HasFlag(ModifierKeys.Windows)) mods |= HotkeyMods.Win;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        // A naked letter would swallow that key everywhere on the system.
        if (mods == HotkeyMods.None && !IsSafeUnmodified(key))
        {
            Text = "add ctrl, alt or shift";
            return;
        }

        _value = new HotkeySpec(mods, vk);
        UpdateText();
        ValueChanged?.Invoke(_value);
        Keyboard.ClearFocus();
    }

    private static bool IsModifierKey(Key k) => k is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    /// <summary>Function keys and the media/print keys are reasonable to bind on their own.</summary>
    private static bool IsSafeUnmodified(Key k) =>
        (k >= Key.F1 && k <= Key.F24) || k is Key.PrintScreen or Key.Pause or Key.Insert;

    private void UpdateText() => Text = _value.ToString().ToLowerInvariant();
}
