using Guanlan.Models;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Guanlan.UI;

public sealed partial class HotkeyCaptureDialog : ContentDialog
{
    private readonly List<(string Owner, HotkeyConfig Config)> _existing;
    public HotkeyConfig? Result { get; private set; }
    public string DisplayText => Result?.Display ?? "";

    public HotkeyCaptureDialog(string actionName, HotkeyConfig current, IEnumerable<(string Owner, HotkeyConfig Config)> existingConflicts)
    {
        InitializeComponent();
        Title = $"设置快捷键 · {actionName}";
        _existing = existingConflicts.ToList();
        Result = current.Clone();
        CaptureText.Text = current.Display;
        Loaded += (_, _) => { try { CaptureBox.Focus(FocusState.Programmatic); } catch { } };
        Opened += (_, _) =>
        {
            Result = current.Clone();
            UpdateUi();
            try { CaptureBox.Focus(FocusState.Programmatic); } catch { }
        };
    }

    private void UpdateUi()
    {
        if (Result == null) return;
        CaptureText.Text = Result.IsValid ? Result.Display : "点击此处，然后按下组合键";
        IsPrimaryButtonEnabled = Result.IsValid;
    }

    private void CaptureBox_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try { CaptureBox.Focus(FocusState.Programmatic); } catch { }
    }

    private void CaptureBox_GotFocus(object sender, RoutedEventArgs e)
    {
        CaptureBox.BorderBrush = Ui.Accent;
        CaptureBox.BorderThickness = new Thickness(2);
    }

    private void CaptureBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CaptureBox.BorderBrush = Ui.GrayDot;
        CaptureBox.BorderThickness = new Thickness(1);
    }

    private static bool IsDown(int vk)
    {
        try
        {
            var st = InputKeyboardSource.GetKeyStateForCurrentThread((VirtualKey)vk);
            return (st & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
        }
        catch { return false; }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void CaptureBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        e.Handled = true;
        uint key = (uint)e.Key;
        if (key == 0) return;

        // 忽略单独的修饰键
        switch (key)
        {
            case 0x10: case 0x11: case 0x12: case 0x5B: case 0x5C:
                ClearError();
                SubText.Text = "已按下修饰键，请继续按下主键…";
                return;
        }

        int mods = 0;
        if (IsDown(0xA2) || IsDown(0xA3) || IsDown(0x11)) mods |= HotkeyUtil.ModControl;
        if (IsDown(0xA4) || IsDown(0xA5) || IsDown(0x12)) mods |= HotkeyUtil.ModAlt;
        if (IsDown(0xA0) || IsDown(0xA1) || IsDown(0x10)) mods |= HotkeyUtil.ModShift;
        if (IsDown(0x5B) || IsDown(0x5C)) mods |= HotkeyUtil.ModWin;

        // 对于 PrintScreen / Pause 等系统键，修饰键状态可能检测不到，做兜底
        if (mods == 0)
        {
            ShowError("快捷键必须包含 Ctrl / Alt / Shift / Win 中的至少一个修饰键。");
            return;
        }

        int vk = MapKey((int)key);
        if (vk == 0)
        {
            ShowError("不支持将该按键设置为快捷键，请换一个按键。");
            return;
        }

        foreach (var (owner, cfg) in _existing)
        {
            if (cfg != null && cfg.Modifiers == mods && cfg.Key == vk)
            {
                ShowError($"该组合键已被「{owner}」占用，请换一个组合键。");
                return;
            }
        }

        ClearError();
        Result = new HotkeyConfig(mods, vk);
        SubText.Text = "已记录，点击「确定」保存。";
        UpdateUi();
    }

    /// <summary>将 WinUI VirtualKey 转换为 Win32 虚拟键码</summary>
    private static int MapKey(int key)
    {
        // 字母、数字、F1-F24、小键盘数字、方向键、空格、Enter、Tab、Esc、Backspace、Insert、Delete、Home、End、PgUp、PgDn
        if (key >= 0x30 && key <= 0x5A) return key;       // 0-9, A-Z（含中间少量符号）
        if (key >= 0x60 && key <= 0x87) return key;       // 小键盘 0-9, 乘除加减, 分隔符, F1-F24
        if (key >= 0x08 && key <= 0x0D) return key;       // Backspace, Tab, Enter
        if (key >= 0x13 && key <= 0x14) return key;       // Pause, CapsLock
        if (key == 0x1B) return 0x1B;                     // Esc
        if (key >= 0x21 && key <= 0x2E) return key;       // PgUp, PgDn, End, Home, 方向键, Insert, Delete
        if (key == 0x2C) return 0x2C;                     // PrintScreen
        if (key == 0x90 || key == 0x91) return key;       // NumLock, ScrollLock
        if (key == 0x20) return 0x20;                     // Space
        if (key >= 0x6A && key <= 0x6F) return key;       // 小键盘运算符
        if (key >= 0xBA && key <= 0xC0) return key;       // OEM ; = , - . / `
        if (key >= 0xDB && key <= 0xDF) return key;       // OEM [ \ ] '
        return 0;
    }
}
