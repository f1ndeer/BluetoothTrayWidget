using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;

namespace BluetoothTrayWidget.Services;

public static class ThemeService
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsLightSystemTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            if (key?.GetValue("SystemUsesLightTheme") is int val)
                return val != 0;
        }
        catch { }

        return false;
    }

    public static void ApplyModernDarkTheme(ResourceDictionary resources)
    {
        // Clean, calm, native dark + white monochrome palette (no neon/blue clutter)
        SetBrush(resources, "SurfaceBrush", MediaColor.FromRgb(28, 28, 30));            // #1C1C1E matte dark charcoal
        SetBrush(resources, "SectionCardBrush", MediaColor.FromRgb(38, 38, 41));        // #262629 clean subtle card
        SetBrush(resources, "CardHoverBrush", MediaColor.FromRgb(48, 48, 52));          // #303034 calm hover
        SetBrush(resources, "CardPressedBrush", MediaColor.FromRgb(58, 58, 63));        // #3A3A3F pressed
        SetBrush(resources, "BorderHairlineBrush", MediaColor.FromRgb(54, 54, 59));     // #36363B crisp hairline border
        SetBrush(resources, "DividerBrush", MediaColor.FromRgb(44, 44, 48));            // #2C2C30 quiet divider
        SetBrush(resources, "PrimaryTextBrush", MediaColor.FromRgb(242, 242, 244));     // #F2F2F4 clean white
        SetBrush(resources, "SecondaryTextBrush", MediaColor.FromRgb(152, 152, 160));   // #9898A0 balanced neutral gray
        SetBrush(resources, "AccentBrush", MediaColor.FromRgb(242, 242, 244));          // #F2F2F4 crisp white accent
        SetBrush(resources, "AccentSoftBrush", MediaColor.FromRgb(54, 54, 60));         // #36363C active icon circle
        SetBrush(resources, "NeutralIconBgBrush", MediaColor.FromRgb(38, 38, 42));      // #26262A idle icon circle
        SetBrush(resources, "ConnectedDotBrush", MediaColor.FromRgb(52, 199, 89));      // #34C759 calm green status dot
        SetBrush(resources, "DisconnectedDotBrush", MediaColor.FromRgb(94, 94, 102));   // #5E5E66 idle dot
        SetBrush(resources, "BatteryPillBgBrush", MediaColor.FromRgb(31, 31, 34));      // #1F1F22 battery capsule
        SetBrush(resources, "BatteryFillBrush", MediaColor.FromRgb(236, 236, 240));     // #ECECF0 clean white battery fill
        SetBrush(resources, "BatteryLowBrush", MediaColor.FromRgb(255, 95, 86));        // #FF5F56 low battery <= 20%
        SetBrush(resources, "ToggleOffTrackBrush", MediaColor.FromRgb(58, 58, 64));     // #3A3A40 off track
        SetBrush(resources, "ToggleThumbOnBrush", MediaColor.FromRgb(28, 28, 30));      // #1C1C1E dark thumb on white
        SetBrush(resources, "ToggleThumbOffBrush", MediaColor.FromRgb(174, 174, 182));  // #AEAEB6 gray thumb off
    }

    private static void SetBrush(ResourceDictionary resources, string key, MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }
}
