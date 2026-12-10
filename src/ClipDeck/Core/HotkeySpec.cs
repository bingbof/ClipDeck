using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ClipDeck.Core;

/// <summary>Win32 modifier flags for RegisterHotKey.</summary>
[Flags]
public enum HotkeyMods : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008,
    NoRepeat = 0x4000,
}

/// <summary>
/// A global hotkey as RegisterHotKey wants it: modifier flags plus a virtual-key code.
/// Stored in settings.json and rendered for the UI as e.g. "Ctrl + Alt + S".
/// </summary>
public sealed class HotkeySpec
{
    public HotkeyMods Mods { get; set; } = HotkeyMods.None;

    /// <summary>Win32 virtual-key code (VK_*). 0 means "unassigned".</summary>
    public uint Key { get; set; }

    [JsonIgnore]
    public bool IsAssigned => Key != 0;

    public HotkeySpec() { }

    public HotkeySpec(HotkeyMods mods, uint key)
    {
        Mods = mods;
        Key = key;
    }

    public HotkeySpec Clone() => new(Mods, Key);

    public override string ToString()
    {
        if (!IsAssigned) return "(none)";
        var parts = new List<string>(4);
        if (Mods.HasFlag(HotkeyMods.Control)) parts.Add("Ctrl");
        if (Mods.HasFlag(HotkeyMods.Alt)) parts.Add("Alt");
        if (Mods.HasFlag(HotkeyMods.Shift)) parts.Add("Shift");
        if (Mods.HasFlag(HotkeyMods.Win)) parts.Add("Win");
        parts.Add(VirtualKeyName(Key));
        return string.Join(" + ", parts);
    }

    /// <summary>Human-readable name for a virtual-key code, without dragging in WinForms Keys naming quirks.</summary>
    public static string VirtualKeyName(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),              // 0-9
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),              // A-Z
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),                  // F1-F24
        >= 0x60 and <= 0x69 => "Num" + (vk - 0x60),                // Numpad 0-9
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "CapsLock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2C => "PrintScreen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x6A => "Num*",
        0x6B => "Num+",
        0x6D => "Num-",
        0x6E => "Num.",
        0x6F => "Num/",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => "VK_0x" + vk.ToString("X2"),
    };
}
