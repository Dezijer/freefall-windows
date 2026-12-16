using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Freefall.Desktop;

internal static class Skin
{
    public static void Apply()
    {
        bool dark = false;
        try
        {
            dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { }

        // OnboardingStyle.swift's contrast-tested palette, plus Theme.swift.
        bool hc = SystemParameters.HighContrast;
        var resources = Application.Current.Resources;
        void Set(string key, string day, string night, Brush contrast)
            => resources[key] = hc ? contrast : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : day));
        Set("Ink", "#15171C", "#F3F4F7", SystemColors.WindowTextBrush);
        Set("Muted", "#50555F", "#B4B9C4", SystemColors.WindowTextBrush);
        Set("Surface", "#FFFFFF", "#17191F", SystemColors.WindowBrush);
        Set("Card", "#F6F7F9", "#22252D", SystemColors.WindowBrush);
        Set("Sunken", "#F2F3F5", "#15171C", SystemColors.WindowBrush);
        Set("Popover", "#FFFFFF", "#1D1F26", SystemColors.WindowBrush);
        Set("Line", "#D5D8DE", "#3A3E48", SystemColors.WindowTextBrush);
        Set("Accent", "#B33A10", "#FF9A78", SystemColors.HotTrackBrush);
        Set("Action", "#C93C12", "#C93C12", SystemColors.HighlightBrush);
        Set("ActionText", "#FFFFFF", "#FFFFFF", SystemColors.HighlightTextBrush);
        Set("Canopy", "#FF6233", "#FF7246", SystemColors.WindowTextBrush);
        Set("Landed", "#1FA971", "#38C98B", SystemColors.WindowTextBrush);
        Set("Hold", "#F2A600", "#FFBB2E", SystemColors.WindowTextBrush);
        Set("Error", "#E3365A", "#FF5577", SystemColors.WindowTextBrush);
        var sky = new LinearGradientBrush { EndPoint = new Point(0, 1) };
        string[] ramp = dark ? ["#121A33", "#1E2747", "#3B2E4A", "#5A3542"]
            : ["#A9C6F2", "#D3DCEF", "#F8D9C2", "#F6BE9E"];
        for (int i = 0; i < ramp.Length; i++)
            sky.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(ramp[i]), i / 3.0));
        resources["Sky"] = hc ? SystemColors.WindowBrush : sky;
    }
}
