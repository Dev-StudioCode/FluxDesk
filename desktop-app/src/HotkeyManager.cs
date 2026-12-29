using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FluxDesk
{
    public class HotkeyManager : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_CYCLE_ID = 1;
        private const int HOTKEY_REFRESH_ID = 2;

        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_WIN = 0x0008;
        private const uint MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern short VkKeyScanExW(char ch, IntPtr dwhkl);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CharLowerW(IntPtr lpsz);

        private static readonly Dictionary<string, uint> NamedKeys = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            { "SPACE", 0x20 },
            { "SPACEBAR", 0x20 },
            { "ENTER", 0x0D },
            { "RETURN", 0x0D },
            { "TAB", 0x09 },
            { "BACKSPACE", 0x08 },
            { "BACK", 0x08 },
            { "ESC", 0x1B },
            { "ESCAPE", 0x1B },
            { "INSERT", 0x2D },
            { "INS", 0x2D },
            { "DELETE", 0x2E },
            { "DEL", 0x2E },
            { "HOME", 0x24 },
            { "END", 0x23 },
            { "PAGEUP", 0x21 },
            { "PGUP", 0x21 },
            { "PRIOR", 0x21 },
            { "PAGEDOWN", 0x22 },
            { "PGDN", 0x22 },
            { "NEXT", 0x22 },
            { "LEFT", 0x25 },
            { "UP", 0x26 },
            { "RIGHT", 0x27 },
            { "DOWN", 0x28 },
            { "PRINTSCREEN", 0x2C },
            { "PRTSC", 0x2C },
            { "SNAPSHOT", 0x2C },
            { "PAUSE", 0x13 },
            { "OEMPLUS", 0xBB },
            { "PLUS", 0xBB },
            { "=", 0xBB },
            { "OEMMINUS", 0xBD },
            { "MINUS", 0xBD },
            { "-", 0xBD },
            { "OEMCOMMA", 0xBC },
            { ",", 0xBC },
            { "OEMPERIOD", 0xBE },
            { ".", 0xBE },
            { "OEMQUESTION", 0xBF },
            { "/", 0xBF },
            { "OEMSEMICOLON", 0xBA },
            { ";", 0xBA },
            { "OEMTILDE", 0xC0 },
            { "`", 0xC0 },
            { "~", 0xC0 },
            { "OEMOPENBRACKETS", 0xDB },
            { "[", 0xDB },
            { "OEMPIPE", 0xDC },
            { "\\", 0xDC },
            { "OEMCLOSEBRACKETS", 0xDD },
            { "]", 0xDD },
            { "OEMQUOTES", 0xDE },
            { "'", 0xDE }
        };

        private bool _cycleRegistered;
        private bool _refreshRegistered;
        private bool _disposed;

        public event Action OnCycleTriggered;
        public event Action OnRefreshTriggered;

        public HotkeyManager()
        {
            var cp = new CreateParams();
            cp.Caption = "FluxDeskHotkeyWindow";
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE
            CreateHandle(cp);
        }

        public bool IsCycleRegistered
        {
            get { return _cycleRegistered; }
        }

        public bool IsRefreshRegistered
        {
            get { return _refreshRegistered; }
        }

        public static bool ParseHotkeyString(string raw, out uint modifiers, out uint vk, out string error)
        {
            modifiers = 0;
            vk = 0;
            error = "";

            if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(raw.Trim()))
            {
                return false;
            }

            string[] parts = raw.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                error = "Empty hotkey specification.";
                return false;
            }

            string keyToken = null;
            for (int i = 0; i < parts.Length; i++)
            {
                string tok = parts[i].Trim();
                if (string.IsNullOrEmpty(tok)) continue;

                string upper = tok.ToUpperInvariant();
                if (upper == "CTRL" || upper == "CONTROL")
                {
                    modifiers |= MOD_CONTROL;
                }
                else if (upper == "ALT")
                {
                    modifiers |= MOD_ALT;
                }
                else if (upper == "SHIFT")
                {
                    modifiers |= MOD_SHIFT;
                }
                else if (upper == "WIN" || upper == "WINDOWS" || upper == "SUPER")
                {
                    modifiers |= MOD_WIN;
                }
                else
                {
                    if (keyToken != null)
                    {
                        error = "Multiple key tokens specified.";
                        return false;
                    }
                    keyToken = tok;
                }
            }

            if (string.IsNullOrEmpty(keyToken))
            {
                error = "Missing main key in hotkey.";
                return false;
            }

            if (!ResolveVirtualKey(keyToken, out vk))
            {
                error = "Unrecognized key: " + keyToken;
                return false;
            }

            bool isExtendedFunctionKey = (vk >= 0x7C && vk <= 0x87); // F13..F24
            if (modifiers == 0 && !isExtendedFunctionKey)
            {
                error = "Hotkey requires at least one modifier (Ctrl, Alt, Shift, Win) unless using F13-F24.";
                return false;
            }

            return true;
        }

        private static bool ResolveVirtualKey(string token, out uint vk)
        {
            vk = 0;
            uint mapped;
            if (NamedKeys.TryGetValue(token, out mapped))
            {
                vk = mapped;
                return true;
            }

            string upper = token.ToUpperInvariant();
            if (upper.StartsWith("F") && upper.Length >= 2 && upper.Length <= 3)
            {
                int fn;
                if (int.TryParse(upper.Substring(1), out fn) && fn >= 1 && fn <= 24)
                {
                    vk = (uint)(0x70 + (fn - 1));
                    return true;
                }
            }

            if (token.Length == 1)
            {
                char ch = token[0];
                if (ch >= 'a' && ch <= 'z')
                {
                    vk = (uint)(ch - 'a' + 'A');
                    return true;
                }
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
                {
                    vk = (uint)ch;
                    return true;
                }

                // Locale-aware fallback for non-ASCII / keyboard characters
                IntPtr loweredPtr = CharLowerW((IntPtr)(ushort)ch);
                char lowered = (char)((int)loweredPtr & 0xFFFF);
                short res = VkKeyScanExW(lowered, GetKeyboardLayout(0));
                if (res != -1)
                {
                    byte baseVk = (byte)(res & 0xFF);
                    if (baseVk != 0 && baseVk != 0xFF)
                    {
                        vk = baseVk;
                        return true;
                    }
                }
            }

            return false;
        }

        public void UnregisterAll()
        {
            if (Handle != IntPtr.Zero)
            {
                if (_cycleRegistered)
                {
                    UnregisterHotKey(Handle, HOTKEY_CYCLE_ID);
                    _cycleRegistered = false;
                }
                if (_refreshRegistered)
                {
                    UnregisterHotKey(Handle, HOTKEY_REFRESH_ID);
                    _refreshRegistered = false;
                }
            }
        }

        public bool ApplyHotkeys(string cycleHotkey, string refreshHotkey, out string errorMessage)
        {
            errorMessage = "";
            UnregisterAll();

            bool hasCycle = !string.IsNullOrEmpty(cycleHotkey) && !string.IsNullOrEmpty(cycleHotkey.Trim());
            bool hasRefresh = !string.IsNullOrEmpty(refreshHotkey) && !string.IsNullOrEmpty(refreshHotkey.Trim());

            uint cycleMod = 0, cycleVk = 0;
            uint refreshMod = 0, refreshVk = 0;
            string parseErr;

            if (hasCycle && !ParseHotkeyString(cycleHotkey, out cycleMod, out cycleVk, out parseErr))
            {
                errorMessage = "Cycle hotkey invalid: " + parseErr;
                return false;
            }

            if (hasRefresh && !ParseHotkeyString(refreshHotkey, out refreshMod, out refreshVk, out parseErr))
            {
                errorMessage = "Refresh hotkey invalid: " + parseErr;
                return false;
            }

            if (hasCycle && hasRefresh && cycleMod == refreshMod && cycleVk == refreshVk)
            {
                errorMessage = "Cycle and Refresh hotkeys cannot be the same key combination.";
                return false;
            }

            if (Handle == IntPtr.Zero)
            {
                errorMessage = "Hotkey window handle is unavailable.";
                return false;
            }

            if (hasCycle)
            {
                if (!RegisterHotKey(Handle, HOTKEY_CYCLE_ID, cycleMod | MOD_NOREPEAT, cycleVk))
                {
                    int err = Marshal.GetLastWin32Error();
                    errorMessage = string.Format("Could not register Cycle hotkey '{0}' (Win32 error {1}).", cycleHotkey, err);
                    return false;
                }
                _cycleRegistered = true;
            }

            if (hasRefresh)
            {
                if (!RegisterHotKey(Handle, HOTKEY_REFRESH_ID, refreshMod | MOD_NOREPEAT, refreshVk))
                {
                    int err = Marshal.GetLastWin32Error();
                    UnregisterAll();
                    errorMessage = string.Format("Could not register Refresh hotkey '{0}' (Win32 error {1}).", refreshHotkey, err);
                    return false;
                }
                _refreshRegistered = true;
            }

            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HOTKEY_CYCLE_ID)
                {
                    var handler = OnCycleTriggered;
                    if (handler != null) handler();
                }
                else if (id == HOTKEY_REFRESH_ID)
                {
                    var handler = OnRefreshTriggered;
                    if (handler != null) handler();
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnregisterAll();
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
