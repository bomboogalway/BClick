using System.Text;

namespace BClick.Core.Models;

public sealed class HotkeyBinding : IEquatable<HotkeyBinding>
{
    public KeyModifiers Modifiers { get; set; } = KeyModifiers.Control | KeyModifiers.Alt;
    public uint VirtualKey { get; set; } = 0x24; // VK_HOME

    public HotkeyBinding() { }

    public HotkeyBinding(KeyModifiers modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public bool IsValid => VirtualKey != 0;

    public bool Matches(KeyModifiers activeModifiers, uint vkCode)
    {
        return IsValid && Modifiers == activeModifiers && VirtualKey == vkCode;
    }

    public override string ToString()
    {
        if (!IsValid) return "None";

        var sb = new StringBuilder();
        if (Modifiers.HasFlag(KeyModifiers.Control)) sb.Append("Ctrl+");
        if (Modifiers.HasFlag(KeyModifiers.Alt)) sb.Append("Alt+");
        if (Modifiers.HasFlag(KeyModifiers.Shift)) sb.Append("Shift+");
        if (Modifiers.HasFlag(KeyModifiers.Win)) sb.Append("Win+");
        sb.Append(VirtualKeyToName(VirtualKey));
        return sb.ToString();
    }

    public static string VirtualKeyToName(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x2D => "Insert",
        0x2E => "Delete",
        0x1B => "Esc",
        0x91 => "ScrollLock",
        0x13 => "Pause",
        0x20 => "Space",
        0x09 => "Tab",
        0x0D => "Enter",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0xC0 => "`",
        _ => $"VK_0x{vk:X2}"
    };

    public bool Equals(HotkeyBinding? other)
    {
        if (other is null) return false;
        return Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;
    }

    public override bool Equals(object? obj) => Equals(obj as HotkeyBinding);
    public override int GetHashCode() => HashCode.Combine(Modifiers, VirtualKey);

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);
}
