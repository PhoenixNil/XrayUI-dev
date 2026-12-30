using System;
using System.Text;
using XrayUI.Models;

namespace XrayUI.Helpers
{
    /// <summary>
    /// Runtime store for the global hotkeys (start/stop, restore, routing mode, tray panel).
    /// Loaded from AppSettings at startup and updated live by the Personalize page, so MainWindow
    /// can re-register them before Done persists the change. There is no enabled flag: a hotkey is
    /// active whenever its VirtualKey is non-zero, as in PowerToys.
    /// </summary>
    public static class GlobalHotkeyStore
    {
        public const int ToggleId = 1;
        public const int RestoreId = 2;
        public const int RoutingId = 3;
        public const int TrayPanelId = 4;

        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;

        /// <summary>Win32 MOD_NOREPEAT: no repeated WM_HOTKEY while the combo is held. Added when
        /// registering only, never stored, because it isn't part of the combo the user picked.</summary>
        public const uint ModNoRepeat = 0x4000;

        public static uint ToggleModifiers { get; set; }
        public static uint ToggleVirtualKey { get; set; }

        public static uint RestoreModifiers { get; set; }
        public static uint RestoreVirtualKey { get; set; }

        public static uint RoutingModifiers { get; set; }
        public static uint RoutingVirtualKey { get; set; }

        public static uint TrayPanelModifiers { get; set; }
        public static uint TrayPanelVirtualKey { get; set; }

        public static event EventHandler? HotkeysChanged;
        public static void NotifyHotkeysChanged() => HotkeysChanged?.Invoke(null, EventArgs.Empty);

        public static (uint Mods, uint Vk) GetCombo(int id) => id switch
        {
            ToggleId => (ToggleModifiers, ToggleVirtualKey),
            RestoreId => (RestoreModifiers, RestoreVirtualKey),
            RoutingId => (RoutingModifiers, RoutingVirtualKey),
            TrayPanelId => (TrayPanelModifiers, TrayPanelVirtualKey),
            _ => (0, 0),
        };

        public static void SetCombo(int id, uint mods, uint vk)
        {
            if (id == ToggleId) { ToggleModifiers = mods; ToggleVirtualKey = vk; }
            else if (id == RestoreId) { RestoreModifiers = mods; RestoreVirtualKey = vk; }
            else if (id == RoutingId) { RoutingModifiers = mods; RoutingVirtualKey = vk; }
            else if (id == TrayPanelId) { TrayPanelModifiers = mods; TrayPanelVirtualKey = vk; }
        }

        public static void LoadFrom(AppSettings s)
        {
            (ToggleModifiers, ToggleVirtualKey) = ParseCombo(s.HotkeyToggleCombo);
            (RestoreModifiers, RestoreVirtualKey) = ParseCombo(s.HotkeyRestoreCombo);
            (RoutingModifiers, RoutingVirtualKey) = ParseCombo(s.HotkeyRoutingCombo);
            (TrayPanelModifiers, TrayPanelVirtualKey) = ParseCombo(s.HotkeyTrayPanelCombo);
        }

        public static void SaveTo(AppSettings s)
        {
            s.HotkeyToggleCombo = FormatCombo(ToggleModifiers, ToggleVirtualKey);
            s.HotkeyRestoreCombo = FormatCombo(RestoreModifiers, RestoreVirtualKey);
            s.HotkeyRoutingCombo = FormatCombo(RoutingModifiers, RoutingVirtualKey);
            s.HotkeyTrayPanelCombo = FormatCombo(TrayPanelModifiers, TrayPanelVirtualKey);
        }

        private static (uint mods, uint vk) ParseCombo(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return (0, 0);
            var parts = raw.Split(':');
            if (parts.Length == 2 &&
                uint.TryParse(parts[0], out var mods) &&
                uint.TryParse(parts[1], out var vk))
                return (mods, vk);
            return (0, 0);
        }

        private static string? FormatCombo(uint mods, uint vk) =>
            vk == 0 ? null : $"{mods}:{vk}";

        /// <summary>Friendly display like "Ctrl+Alt+S" — deliberately not localized; keyboard
        /// shortcuts are conventionally shown in Latin abbreviations even on non-English Windows.
        /// Returns "" when no key is set.</summary>
        public static string FormatDisplay(uint mods, uint vk)
        {
            if (vk == 0) return "";

            var sb = new StringBuilder();
            if ((mods & ModControl) != 0) sb.Append("Ctrl+");
            if ((mods & ModAlt) != 0) sb.Append("Alt+");
            if ((mods & ModShift) != 0) sb.Append("Shift+");
            if ((mods & ModWin) != 0) sb.Append("Win+");
            sb.Append(KeyName(vk));
            return sb.ToString();
        }

        // VK_OEM_* codes are positional, so these are the US QWERTY glyphs. A layout-correct label
        // would need MapVirtualKey/ToUnicode interop.
        private static string KeyName(uint vk) => vk switch
        {
            >= 0x30 and <= 0x39 => ((char)vk).ToString(), // 0-9
            >= 0x41 and <= 0x5A => ((char)vk).ToString(), // A-Z
            >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",        // F1-F24
            >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",      // Numpad 0-9
            0x6A => "Num*",
            0x6B => "Num+",
            0x6D => "Num-",
            0x6E => "Num.",
            0x6F => "Num/",
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x14 => "CapsLock",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrtScn",
            0x2D => "Insert",
            0x2E => "Delete",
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
            _ => $"Key{vk}"
        };
    }
}
