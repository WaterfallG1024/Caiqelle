using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Caiqelle.Services.Actions
{
    /// <summary>
    /// 現在のフォアグラウンドウィンドウでの直近のキー入力（最大 64 文字・揮発メモリのみ）を追跡し、
    /// UI Automation でテキストを公開しないアプリ（ブラウザ・Electron・独自エディタ等）でも
    /// プロンプトトリガーを確実に即時検知するための軽量トラッカー
    /// </summary>
    public sealed class PromptTypingTracker
    {
        private const int MaxBufferLength = 64;
        private static readonly TimeSpan InactivityResetTimeout = TimeSpan.FromSeconds(15);

        private readonly object _lock = new();
        private readonly StringBuilder _buffer = new(MaxBufferLength);
        private IntPtr _lastHwnd = IntPtr.Zero;
        private DateTime _lastInputUtc = DateTime.MinValue;

        /// <summary>
        /// 低レベルフックから通知された生キー入力を処理し、バッファが更新された場合は最新の末尾テキストを返す
        /// </summary>
        public string? ProcessRawKey(
            IntPtr foregroundHwnd,
            int vkCode,
            uint scanCode,
            bool isShift,
            bool isCtrl,
            bool isAlt,
            bool isWin)
        {
            if (foregroundHwnd == IntPtr.Zero)
            {
                Clear();
                return null;
            }

            // 修飾キー単体は何もしない
            if (vkCode is 0x10 or 0xA0 or 0xA1 // Shift
                       or 0x11 or 0xA2 or 0xA3 // Ctrl
                       or 0x12 or 0xA4 or 0xA5 // Alt
                       or 0x5B or 0x5C         // Win
                       or 0x14 or 0x90 or 0x91) // Caps/Num/ScrollLock
            {
                return null;
            }

            // ショートカット操作（Ctrl / Alt / Win 併用）はカーソル移動・貼付等の可能性があるためリセット
            if (isCtrl || isAlt || isWin)
            {
                Clear();
                return null;
            }

            // ナビゲーション・確定系キーはトリガー入力区切りとしてリセット
            if (vkCode is 0x0D // Enter
                       or 0x1B // Esc
                       or 0x09 // Tab
                       or 0x21 or 0x22 or 0x23 or 0x24 // PageUp/Down/End/Home
                       or 0x25 or 0x26 or 0x27 or 0x28 // Arrow keys
                       or 0x2E) // Delete
            {
                Clear();
                return null;
            }

            // Backspace は末尾 1 文字を削除
            if (vkCode == 0x08)
            {
                return FeedBackspace(foregroundHwnd);
            }

            string? chars = TryTranslateVirtualKey(foregroundHwnd, vkCode, scanCode, isShift);
            if (string.IsNullOrEmpty(chars))
            {
                return null;
            }

            string? latest = null;
            foreach (char ch in chars)
            {
                if (!char.IsControl(ch))
                {
                    latest = FeedCharacter(foregroundHwnd, ch);
                }
            }
            return latest;
        }

        public string FeedCharacter(IntPtr hwnd, char ch)
        {
            lock (_lock)
            {
                ResetIfContextExpiredLocked(hwnd);
                _buffer.Append(ch);
                if (_buffer.Length > MaxBufferLength)
                {
                    _buffer.Remove(0, _buffer.Length - MaxBufferLength);
                }
                _lastInputUtc = DateTime.UtcNow;
                return _buffer.ToString();
            }
        }

        public string FeedBackspace(IntPtr hwnd)
        {
            lock (_lock)
            {
                ResetIfContextExpiredLocked(hwnd);
                if (_buffer.Length > 0)
                {
                    _buffer.Length--;
                }
                _lastInputUtc = DateTime.UtcNow;
                return _buffer.ToString();
            }
        }

        public string GetCurrentText(IntPtr hwnd)
        {
            lock (_lock)
            {
                ResetIfContextExpiredLocked(hwnd);
                return _buffer.ToString();
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _buffer.Clear();
                _lastHwnd = IntPtr.Zero;
                _lastInputUtc = DateTime.MinValue;
            }
        }

        private void ResetIfContextExpiredLocked(IntPtr hwnd)
        {
            DateTime now = DateTime.UtcNow;
            if (_lastHwnd != hwnd || (_lastInputUtc != DateTime.MinValue && (now - _lastInputUtc) > InactivityResetTimeout))
            {
                _buffer.Clear();
                _lastHwnd = hwnd;
            }
        }

        private static string? TryTranslateVirtualKey(IntPtr foregroundHwnd, int vkCode, uint scanCode, bool isShift)
        {
            try
            {
                uint tid = GetWindowThreadProcessId(foregroundHwnd, IntPtr.Zero);
                IntPtr hkl = GetKeyboardLayout(tid);

                byte[] keyState = new byte[256];
                if (isShift)
                {
                    keyState[0x10] = 0x80; // VK_SHIFT
                    keyState[0xA0] = 0x80; // VK_LSHIFT
                }
                if ((GetKeyState(0x14) & 0x0001) != 0)
                {
                    keyState[0x14] = 0x01; // VK_CAPITAL toggle
                }

                var sb = new StringBuilder(8);
                // wFlags = 0x04 (Windows 10 1607+): キーボードのデッドキー状態を変更せずに安全に文字変換する
                int count = ToUnicodeEx((uint)vkCode, scanCode, keyState, sb, sb.Capacity, 0x04, hkl);
                if (count > 0)
                {
                    return sb.ToString(0, Math.Min(count, sb.Length));
                }
            }
            catch { }
            return null;
        }

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ToUnicodeEx(
            uint wVirtKey,
            uint wScanCode,
            byte[] lpKeyState,
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pwszBuff,
            int cchBuff,
            uint wFlags,
            IntPtr dwhkl);
    }
}
