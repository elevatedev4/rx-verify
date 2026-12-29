using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// The `\` hotkey that hid the overlay was removed: RegisterHotKey reserves a
/// key for the whole PC, so `\` could not be typed in any program. The WPF
/// window can't be built in a test, so these read the app's source and XAML.
/// </summary>
public class HideOverlayNoHotkeyTests
{
    [Fact]
    public void OnlyDiagnoseRegistersAGlobalHotkey()
    {
        var registering = AppFiles("*.cs")
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"\bRegisterHotKey\s*\("))
            .Select(path => Path.GetFileName(path))
            .ToArray();

        Assert.Equal(new[] { "DiagnoseController.cs" }, registering);
    }

    [Fact]
    public void NoSourceRefersToTheBackslashKey()
    {
        var referring = AppFiles("*.cs").Concat(AppFiles("*.xaml"))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"VkOem5|VK_OEM_5|0xDC\b|Oem5|OemPipe|OemBackslash|\(\\\)", RegexOptions.IgnoreCase))
            .Select(path => Path.GetFileName(path))
            .ToArray();

        Assert.Empty(referring);
    }

    [Fact]
    public void TheHideCheckboxDoesNotNameAKey()
    {
        var xaml = File.ReadAllText(Path.Combine(AppDirectory(), "Integrated", "ControlBoxWindow.xaml"));
        var checkbox = Regex.Match(xaml, "<CheckBox x:Name=\"HideOverlayCheckBox\"[^>]*>").Value;

        Assert.Contains("Content=\"Hide\"", checkbox);
        Assert.Contains("ToolTip=\"Hide overlay\"", checkbox);
        Assert.Contains("Checked=\"OnHideOverlayToggled\"", checkbox);
        Assert.Contains("Unchecked=\"OnHideOverlayToggled\"", checkbox);
    }

    private static string[] AppFiles(string pattern)
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.GetFiles(AppDirectory(), pattern, SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}bin{separator}") && !path.Contains($"{separator}obj{separator}"))
            .ToArray();
    }

    private static string AppDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "RxVerifyOverlay"));
}
