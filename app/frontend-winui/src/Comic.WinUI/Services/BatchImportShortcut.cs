using System;
using System.Globalization;
using System.Linq;

namespace Comic.WinUI.Services;

internal readonly record struct BatchImportShortcut(uint Modifiers, uint Key)
{
    public const string Suggested = "Ctrl+Alt+J";
    private const uint Alt = 1;
    private const uint Ctrl = 2;
    private const uint Shift = 4;

    public static bool TryParse(string? text, out BatchImportShortcut shortcut)
    {
        shortcut = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 4) return false;

        uint modifiers = 0;
        foreach (var part in parts.SkipLast(1))
        {
            var bit = part.ToUpperInvariant() switch
            {
                "CTRL" => Ctrl,
                "ALT" => Alt,
                "SHIFT" => Shift,
                _ => 0u,
            };
            if (bit == 0 || (modifiers & bit) != 0) return false;
            modifiers |= bit;
        }

        if ((modifiers & (Alt | Ctrl)) == 0) return false;
        var key = parts[^1].ToUpperInvariant();
        if (key.Length == 1 && (char.IsAsciiLetterUpper(key[0]) || char.IsAsciiDigit(key[0])))
        {
            shortcut = new(modifiers, key[0]);
            return true;
        }

        if (key.Length is < 2 or > 3 || key[0] != 'F' ||
            !int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var function) ||
            function is < 1 or > 12) return false;

        shortcut = new(modifiers, (uint)(0x6F + function));
        return true;
    }

    public override string ToString()
    {
        var key = Key >= 0x70 ? $"F{Key - 0x6F}" : ((char)Key).ToString();
        return $"{((Modifiers & Ctrl) != 0 ? "Ctrl+" : "")}{((Modifiers & Alt) != 0 ? "Alt+" : "")}" +
            $"{((Modifiers & Shift) != 0 ? "Shift+" : "")}{key}";
    }
}
