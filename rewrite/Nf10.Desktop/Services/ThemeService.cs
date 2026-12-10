using System;

using System.Collections.Generic;

using System.Windows;

using System.Windows.Media;


namespace Nf10.Desktop.Services;


public static class ThemeService

{

    // theme-audit-begin: Preset palettes, accent maps, and the brushes built from them. These are the theme tables, not one-off view colours.

    internal const string DefaultAccentHex = "#5F5F5F";

    // theme-audit: Reader gutter default is pure black so the page edge stays black.
    internal const string DefaultReaderSideHex = "#000000";

    public static IEnumerable<string> AvailablePresets
    {
        get
        {
            yield return "default";
            yield return "catppuccin";
            yield return "dracula";
            yield return "monokai";
            yield return "onedarkpro";
            yield return "tokyonight";
            yield return "solarizeddark";
            yield return "vesper";
            foreach (var t in UserPreferencesService.Instance.SavedThemes)
            {
                var name = t.Name.ToLowerInvariant();

                if (!_builtInPresets.Contains(name) && name != "custom")
                {
                    yield return name;
                }
            }
        }
    }


    public static event Action? ThemeChanged;

    private static void RaiseThemeChanged()
    {
        var handlers = ThemeChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
            }
        }
    }


    private static readonly object _paletteLock = new();

    private static readonly Dictionary<string, Dictionary<string, object>> _cachedThemeResources = new(StringComparer.OrdinalIgnoreCase);


    private static readonly Dictionary<string, Dictionary<string, string>> _presets = new(StringComparer.OrdinalIgnoreCase)

    {
        ["default"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#0A0A0A",
            ["ThemePrimaryBlackAltColor"] = "#0D0D0D",
            ["ThemeSurface0A0A0AColor"] = "#0A0A0A",
            ["ThemeSurface0D0D0DColor"] = "#0D0D0D",
            ["ThemeSurface101010Color"] = "#101010",
            ["ThemeSurface111111Color"] = "#111111",
            ["ThemeSurface121212Color"] = "#121212",
            ["ThemeSurface141414Color"] = "#141414",
            ["ThemeSurface151515Color"] = "#151515",
            ["ThemeSurface161616Color"] = "#161616",
            ["ThemeSurface181818Color"] = "#181818",
            ["ThemeSurface202020Color"] = "#202020",
            ["ThemeSurface222222Color"] = "#222222",
            ["ThemeBorder232323Color"] = "#232323",
            ["ThemeBorder282828Color"] = "#282828",
            ["ThemeBorder292929Color"] = "#292929",
            ["ThemeBorder2A2A2AColor"] = "#2A2A2A",
            ["ThemeBorder2B2B2BColor"] = "#2B2B2B",
            ["ThemeBorder333333Color"] = "#333333",
            ["ThemeBorder3A3A3AColor"] = "#3A3A3A",
            ["ThemeBorder4A4A4AColor"] = "#4A4A4A",
            ["ThemeBorder5F5F5FColor"] = ThemeService.DefaultAccentHex,
            ["ThemeInputFocusBorderColor"] = "#595959",
            ["ThemeInputActiveBorderColor"] = "#727272",
            ["ThemeTextF2F2F2Color"] = "#F2F2F2",
            ["ThemeTextE8E8E8Color"] = "#E8E8E8",
            ["ThemeTextCFCFCFColor"] = "#CFCFCF",
            ["ThemeTextC7C7C7Color"] = "#C7C7C7",
            ["ThemeTextA9A9A9Color"] = "#A9A9A9",
            ["ThemeText7A7A7AColor"] = "#7A7A7A",
            ["ThemeStatusErrorColor"] = "#EF5350",
            ["ThemeUnreadBadgeColor"] = "#F2F2F2",
            ["ThemeUnreadBadgeSurfaceColor"] = "#222222",
            ["ThemeScrollThumbColor"] = "#282828",
            ["ThemeScrollThumbHoverColor"] = "#3A3A3A",
            ["ThemeScrollBarThumbColor"] = "#333333",
            ["ThemeScrollBarThumbDraggingColor"] = "#4A4A4A",
            ["ThemePillHoverBg"] = "#181818",
            ["ThemePillHoverBorder"] = "#2B2B2B",
            ["ThemePillPressedBg"] = "#222222",
            ["ThemePillPressedBorder"] = "#3A3A3A",
        },
        ["catppuccin"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#11111B",
            ["ThemePrimaryBlackAltColor"] = "#141420",
            ["ThemeSurface0A0A0AColor"] = "#11111B",
            ["ThemeSurface0D0D0DColor"] = "#141420",
            ["ThemeSurface101010Color"] = "#181825",
            ["ThemeSurface111111Color"] = "#1A1A28",
            ["ThemeSurface121212Color"] = "#1C1C2C",
            ["ThemeSurface141414Color"] = "#1E1E2E",
            ["ThemeSurface151515Color"] = "#222234",
            ["ThemeSurface161616Color"] = "#25253A",
            ["ThemeSurface181818Color"] = "#28283F",
            ["ThemeSurface202020Color"] = "#2E2E48",
            ["ThemeSurface222222Color"] = "#313244",
            ["ThemeBorder232323Color"] = "#28283D",
            ["ThemeBorder282828Color"] = "#313244",
            ["ThemeBorder292929Color"] = "#36384C",
            ["ThemeBorder2A2A2AColor"] = "#3B3D54",
            ["ThemeBorder2B2B2BColor"] = "#40425C",
            ["ThemeBorder333333Color"] = "#45475A",
            ["ThemeBorder3A3A3AColor"] = "#585B70",
            ["ThemeBorder4A4A4AColor"] = "#6C7086",
            ["ThemeBorder5F5F5FColor"] = "#7F849C",
            ["ThemeInputFocusBorderColor"] = "#6C7086",
            ["ThemeInputActiveBorderColor"] = "#CBA6F7",
            ["ThemeTextF2F2F2Color"] = "#CDD6F4",
            ["ThemeTextE8E8E8Color"] = "#BAC2DE",
            ["ThemeTextCFCFCFColor"] = "#A6ADC8",
            ["ThemeTextC7C7C7Color"] = "#9399B2",
            ["ThemeTextA9A9A9Color"] = "#7F849C",
            ["ThemeText7A7A7AColor"] = "#585B70",
            ["ThemeStatusErrorColor"] = "#F38BA8",
            ["ThemeUnreadBadgeColor"] = "#CBA6F7",
            ["ThemeUnreadBadgeSurfaceColor"] = "#313244",
            ["ThemeScrollThumbColor"] = "#313244",
            ["ThemeScrollThumbHoverColor"] = "#45475A",
            ["ThemeScrollBarThumbColor"] = "#36384C",
            ["ThemeScrollBarThumbDraggingColor"] = "#585B70",
            ["ThemePillHoverBg"] = "#25253A",
            ["ThemePillHoverBorder"] = "#40425C",
            ["ThemePillPressedBg"] = "#313244",
            ["ThemePillPressedBorder"] = "#585B70",
        },
        ["dracula"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#181920",
            ["ThemePrimaryBlackAltColor"] = "#1C1D26",
            ["ThemeSurface0A0A0AColor"] = "#181920",
            ["ThemeSurface0D0D0DColor"] = "#1C1D26",
            ["ThemeSurface101010Color"] = "#1E1F29",
            ["ThemeSurface111111Color"] = "#21222C",
            ["ThemeSurface121212Color"] = "#242531",
            ["ThemeSurface141414Color"] = "#282A36",
            ["ThemeSurface151515Color"] = "#2C2E3B",
            ["ThemeSurface161616Color"] = "#303241",
            ["ThemeSurface181818Color"] = "#343746",
            ["ThemeSurface202020Color"] = "#3A3D4E",
            ["ThemeSurface222222Color"] = "#44475A",
            ["ThemeBorder232323Color"] = "#2F3140",
            ["ThemeBorder282828Color"] = "#383A4C",
            ["ThemeBorder292929Color"] = "#3C3E52",
            ["ThemeBorder2A2A2AColor"] = "#404358",
            ["ThemeBorder2B2B2BColor"] = "#44475A",
            ["ThemeBorder333333Color"] = "#4D5166",
            ["ThemeBorder3A3A3AColor"] = "#565A72",
            ["ThemeBorder4A4A4AColor"] = "#6272A4",
            ["ThemeBorder5F5F5FColor"] = "#7787B9",
            ["ThemeInputFocusBorderColor"] = "#6272A4",
            ["ThemeInputActiveBorderColor"] = "#BD93F9",
            ["ThemeTextF2F2F2Color"] = "#F8F8F2",
            ["ThemeTextE8E8E8Color"] = "#EAEAEA",
            ["ThemeTextCFCFCFColor"] = "#D0D0D0",
            ["ThemeTextC7C7C7Color"] = "#B6B8C0",
            ["ThemeTextA9A9A9Color"] = "#9598A8",
            ["ThemeText7A7A7AColor"] = "#6272A4",
            ["ThemeStatusErrorColor"] = "#FF5555",
            ["ThemeUnreadBadgeColor"] = "#FF79C6",
            ["ThemeUnreadBadgeSurfaceColor"] = "#44475A",
            ["ThemeScrollThumbColor"] = "#383A4C",
            ["ThemeScrollThumbHoverColor"] = "#44475A",
            ["ThemeScrollBarThumbColor"] = "#404358",
            ["ThemeScrollBarThumbDraggingColor"] = "#6272A4",
            ["ThemePillHoverBg"] = "#343746",
            ["ThemePillHoverBorder"] = "#44475A",
            ["ThemePillPressedBg"] = "#44475A",
            ["ThemePillPressedBorder"] = "#565A72",
        },
        ["monokai"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#171815",
            ["ThemePrimaryBlackAltColor"] = "#1B1C18",
            ["ThemeSurface0A0A0AColor"] = "#171815",
            ["ThemeSurface0D0D0DColor"] = "#1B1C18",
            ["ThemeSurface101010Color"] = "#1F201C",
            ["ThemeSurface111111Color"] = "#232420",
            ["ThemeSurface121212Color"] = "#252621",
            ["ThemeSurface141414Color"] = "#272822",
            ["ThemeSurface151515Color"] = "#2B2C26",
            ["ThemeSurface161616Color"] = "#2E3029",
            ["ThemeSurface181818Color"] = "#32332C",
            ["ThemeSurface202020Color"] = "#373831",
            ["ThemeSurface222222Color"] = "#3E3D32",
            ["ThemeBorder232323Color"] = "#2E2F28",
            ["ThemeBorder282828Color"] = "#36372E",
            ["ThemeBorder292929Color"] = "#3A3B32",
            ["ThemeBorder2A2A2AColor"] = "#3E3D32",
            ["ThemeBorder2B2B2BColor"] = "#424237",
            ["ThemeBorder333333Color"] = "#49483E",
            ["ThemeBorder3A3A3AColor"] = "#555447",
            ["ThemeBorder4A4A4AColor"] = "#656353",
            ["ThemeBorder5F5F5FColor"] = "#75715E",
            ["ThemeInputFocusBorderColor"] = "#75715E",
            ["ThemeInputActiveBorderColor"] = "#A6E22E",
            ["ThemeTextF2F2F2Color"] = "#F8F8F2",
            ["ThemeTextE8E8E8Color"] = "#EAEAE2",
            ["ThemeTextCFCFCFColor"] = "#D4D4CA",
            ["ThemeTextC7C7C7Color"] = "#BFBFB2",
            ["ThemeTextA9A9A9Color"] = "#9B9886",
            ["ThemeText7A7A7AColor"] = "#75715E",
            ["ThemeStatusErrorColor"] = "#F92672",
            ["ThemeUnreadBadgeColor"] = "#FD971F",
            ["ThemeUnreadBadgeSurfaceColor"] = "#3E3D32",
            ["ThemeScrollThumbColor"] = "#36372E",
            ["ThemeScrollThumbHoverColor"] = "#49483E",
            ["ThemeScrollBarThumbColor"] = "#3E3D32",
            ["ThemeScrollBarThumbDraggingColor"] = "#656353",
            ["ThemePillHoverBg"] = "#32332C",
            ["ThemePillHoverBorder"] = "#424237",
            ["ThemePillPressedBg"] = "#3E3D32",
            ["ThemePillPressedBorder"] = "#555447",
        },
        ["onedarkpro"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#181B20",
            ["ThemePrimaryBlackAltColor"] = "#1B1E24",
            ["ThemeSurface0A0A0AColor"] = "#181B20",
            ["ThemeSurface0D0D0DColor"] = "#1B1E24",
            ["ThemeSurface101010Color"] = "#1E2227",
            ["ThemeSurface111111Color"] = "#21252B",
            ["ThemeSurface121212Color"] = "#242830",
            ["ThemeSurface141414Color"] = "#282C34",
            ["ThemeSurface151515Color"] = "#2C313A",
            ["ThemeSurface161616Color"] = "#2F343E",
            ["ThemeSurface181818Color"] = "#333842",
            ["ThemeSurface202020Color"] = "#383E49",
            ["ThemeSurface222222Color"] = "#3E4451",
            ["ThemeBorder232323Color"] = "#282C34",
            ["ThemeBorder282828Color"] = "#30353E",
            ["ThemeBorder292929Color"] = "#333843",
            ["ThemeBorder2A2A2AColor"] = "#363C47",
            ["ThemeBorder2B2B2BColor"] = "#3A404C",
            ["ThemeBorder333333Color"] = "#3E4451",
            ["ThemeBorder3A3A3AColor"] = "#474E5D",
            ["ThemeBorder4A4A4AColor"] = "#545D6E",
            ["ThemeBorder5F5F5FColor"] = "#677186",
            ["ThemeInputFocusBorderColor"] = "#4E5666",
            ["ThemeInputActiveBorderColor"] = "#61AFEF",
            ["ThemeTextF2F2F2Color"] = "#E6EDF3",
            ["ThemeTextE8E8E8Color"] = "#D1D5DB",
            ["ThemeTextCFCFCFColor"] = "#ABB2BF",
            ["ThemeTextC7C7C7Color"] = "#9DA5B4",
            ["ThemeTextA9A9A9Color"] = "#7D8799",
            ["ThemeText7A7A7AColor"] = "#5C6370",
            ["ThemeStatusErrorColor"] = "#E06C75",
            ["ThemeUnreadBadgeColor"] = "#61AFEF",
            ["ThemeUnreadBadgeSurfaceColor"] = "#2C313A",
            ["ThemeScrollThumbColor"] = "#30353E",
            ["ThemeScrollThumbHoverColor"] = "#3E4451",
            ["ThemeScrollBarThumbColor"] = "#383E49",
            ["ThemeScrollBarThumbDraggingColor"] = "#545D6E",
            ["ThemePillHoverBg"] = "#333842",
            ["ThemePillHoverBorder"] = "#3A404C",
            ["ThemePillPressedBg"] = "#3E4451",
            ["ThemePillPressedBorder"] = "#474E5D",
        },
        ["tokyonight"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#13141C",
            ["ThemePrimaryBlackAltColor"] = "#16161E",
            ["ThemeSurface0A0A0AColor"] = "#13141C",
            ["ThemeSurface0D0D0DColor"] = "#16161E",
            ["ThemeSurface101010Color"] = "#181922",
            ["ThemeSurface111111Color"] = "#1A1B26",
            ["ThemeSurface121212Color"] = "#1D1E2A",
            ["ThemeSurface141414Color"] = "#20212E",
            ["ThemeSurface151515Color"] = "#222432",
            ["ThemeSurface161616Color"] = "#24283B",
            ["ThemeSurface181818Color"] = "#282C42",
            ["ThemeSurface202020Color"] = "#2D324B",
            ["ThemeSurface222222Color"] = "#343A56",
            ["ThemeBorder232323Color"] = "#202330",
            ["ThemeBorder282828Color"] = "#272A3B",
            ["ThemeBorder292929Color"] = "#292E42",
            ["ThemeBorder2A2A2AColor"] = "#2D3249",
            ["ThemeBorder2B2B2BColor"] = "#323751",
            ["ThemeBorder333333Color"] = "#383E5A",
            ["ThemeBorder3A3A3AColor"] = "#414868",
            ["ThemeBorder4A4A4AColor"] = "#50587E",
            ["ThemeBorder5F5F5FColor"] = "#616B99",
            ["ThemeInputFocusBorderColor"] = "#414868",
            ["ThemeInputActiveBorderColor"] = "#7AA2F7",
            ["ThemeTextF2F2F2Color"] = "#C0CAF5",
            ["ThemeTextE8E8E8Color"] = "#B4BEE8",
            ["ThemeTextCFCFCFColor"] = "#A9B1D6",
            ["ThemeTextC7C7C7Color"] = "#9AA5CE",
            ["ThemeTextA9A9A9Color"] = "#787C99",
            ["ThemeText7A7A7AColor"] = "#565F89",
            ["ThemeStatusErrorColor"] = "#F7768E",
            ["ThemeUnreadBadgeColor"] = "#7AA2F7",
            ["ThemeUnreadBadgeSurfaceColor"] = "#24283B",
            ["ThemeScrollThumbColor"] = "#272A3B",
            ["ThemeScrollThumbHoverColor"] = "#343A56",
            ["ThemeScrollBarThumbColor"] = "#2D324B",
            ["ThemeScrollBarThumbDraggingColor"] = "#414868",
            ["ThemePillHoverBg"] = "#282C42",
            ["ThemePillHoverBorder"] = "#323751",
            ["ThemePillPressedBg"] = "#343A56",
            ["ThemePillPressedBorder"] = "#414868",
        },
        ["solarizeddark"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#001A22",
            ["ThemePrimaryBlackAltColor"] = "#00212B",
            ["ThemeSurface0A0A0AColor"] = "#001A22",
            ["ThemeSurface0D0D0DColor"] = "#00212B",
            ["ThemeSurface101010Color"] = "#002630",
            ["ThemeSurface111111Color"] = "#002B36",
            ["ThemeSurface121212Color"] = "#02303C",
            ["ThemeSurface141414Color"] = "#043540",
            ["ThemeSurface151515Color"] = "#073642",
            ["ThemeSurface161616Color"] = "#0A3C49",
            ["ThemeSurface181818Color"] = "#0D4250",
            ["ThemeSurface202020Color"] = "#124B5A",
            ["ThemeSurface222222Color"] = "#185667",
            ["ThemeBorder232323Color"] = "#063743",
            ["ThemeBorder282828Color"] = "#09404E",
            ["ThemeBorder292929Color"] = "#0C4554",
            ["ThemeBorder2A2A2AColor"] = "#0F4B5A",
            ["ThemeBorder2B2B2BColor"] = "#135161",
            ["ThemeBorder333333Color"] = "#1A5C6D",
            ["ThemeBorder3A3A3AColor"] = "#22687A",
            ["ThemeBorder4A4A4AColor"] = "#347A8D",
            ["ThemeBorder5F5F5FColor"] = "#4A8E9E",
            ["ThemeInputFocusBorderColor"] = "#22687A",
            ["ThemeInputActiveBorderColor"] = "#268BD2",
            ["ThemeTextF2F2F2Color"] = "#EEE8D5",
            ["ThemeTextE8E8E8Color"] = "#93A1A1",
            ["ThemeTextCFCFCFColor"] = "#839496",
            ["ThemeTextC7C7C7Color"] = "#788A8C",
            ["ThemeTextA9A9A9Color"] = "#657B83",
            ["ThemeText7A7A7AColor"] = "#586E75",
            ["ThemeStatusErrorColor"] = "#DC322F",
            ["ThemeUnreadBadgeColor"] = "#268BD2",
            ["ThemeUnreadBadgeSurfaceColor"] = "#073642",
            ["ThemeScrollThumbColor"] = "#09404E",
            ["ThemeScrollThumbHoverColor"] = "#185667",
            ["ThemeScrollBarThumbColor"] = "#124B5A",
            ["ThemeScrollBarThumbDraggingColor"] = "#22687A",
            ["ThemePillHoverBg"] = "#0D4250",
            ["ThemePillHoverBorder"] = "#135161",
            ["ThemePillPressedBg"] = "#185667",
            ["ThemePillPressedBorder"] = "#22687A",
        },
        ["vesper"] = new Dictionary<string, string>
        {
            ["ThemePrimaryBlackColor"] = "#0D0D0D",
            ["ThemePrimaryBlackAltColor"] = "#101010",
            ["ThemeSurface0A0A0AColor"] = "#0D0D0D",
            ["ThemeSurface0D0D0DColor"] = "#101010",
            ["ThemeSurface101010Color"] = "#121212",
            ["ThemeSurface111111Color"] = "#141414",
            ["ThemeSurface121212Color"] = "#151515",
            ["ThemeSurface141414Color"] = "#161616",
            ["ThemeSurface151515Color"] = "#181818",
            ["ThemeSurface161616Color"] = "#1A1A1A",
            ["ThemeSurface181818Color"] = "#1E1E1E",
            ["ThemeSurface202020Color"] = "#232323",
            ["ThemeSurface222222Color"] = "#282828",
            ["ThemeBorder232323Color"] = "#1F1F1F",
            ["ThemeBorder282828Color"] = "#242424",
            ["ThemeBorder292929Color"] = "#262626",
            ["ThemeBorder2A2A2AColor"] = "#282828",
            ["ThemeBorder2B2B2BColor"] = "#2A2A2A",
            ["ThemeBorder333333Color"] = "#303030",
            ["ThemeBorder3A3A3AColor"] = "#3A3A3A",
            ["ThemeBorder4A4A4AColor"] = "#4C4C4C",
            ["ThemeBorder5F5F5FColor"] = "#606060",
            ["ThemeInputFocusBorderColor"] = "#4C4C4C",
            ["ThemeInputActiveBorderColor"] = "#FFC799",
            ["ThemeTextF2F2F2Color"] = "#FFFFFF",
            ["ThemeTextE8E8E8Color"] = "#E0E0E0",
            ["ThemeTextCFCFCFColor"] = "#C0C0C0",
            ["ThemeTextC7C7C7Color"] = "#A0A0A0",
            ["ThemeTextA9A9A9Color"] = "#7A7A7A",
            ["ThemeText7A7A7AColor"] = "#505050",
            ["ThemeStatusErrorColor"] = "#FF8080",
            ["ThemeUnreadBadgeColor"] = "#FFC799",
            ["ThemeUnreadBadgeSurfaceColor"] = "#232323",
            ["ThemeScrollThumbColor"] = "#242424",
            ["ThemeScrollThumbHoverColor"] = "#3A3A3A",
            ["ThemeScrollBarThumbColor"] = "#282828",
            ["ThemeScrollBarThumbDraggingColor"] = "#4C4C4C",
            ["ThemePillHoverBg"] = "#1E1E1E",
            ["ThemePillHoverBorder"] = "#2A2A2A",
            ["ThemePillPressedBg"] = "#282828",
            ["ThemePillPressedBorder"] = "#3A3A3A",
        },
    };


    private static string _activePreset = "default";
    public static string ActivePreset => _activePreset;

    public static void ApplyTheme(string preset, string? accentOverride = null, bool animate = true)
    {
        if (animate)
        {
            ThemeCrossfade.RunIfEnabled(() => ApplyThemeCore(preset, accentOverride));
        }
        else
        {
            ApplyThemeCore(preset, accentOverride);
        }
    }

    private static void ApplyThemeCore(string preset, string? accentOverride = null, bool raiseChanged = true)
    {
        var app = Application.Current;
        if (app == null) return;

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => ApplyThemeCore(preset, accentOverride, raiseChanged));
            return;
        }

        if (string.IsNullOrWhiteSpace(preset))
        {
            preset = "default";
        }


        var savedTheme = UserPreferencesService.Instance.SavedThemes
            .FirstOrDefault(t => string.Equals(t.Name, preset, StringComparison.OrdinalIgnoreCase));
        if (savedTheme != null)
        {
            var lower = preset.ToLowerInvariant();
            if (!_builtInPresets.Contains(lower) && lower != "custom")
            {
                var generated = GenerateCustomPalette(savedTheme.Hue, savedTheme.Saturation);
                lock (_paletteLock)
                {
                    _presets[lower] = generated;
                    _cachedThemeResources.Remove(lower);
                }

                UserPreferencesService.Instance.ApplySavedThemeState(savedTheme);
            }
        }

        Dictionary<string, string> palette;
        lock (_paletteLock)
        {
            var pkey = preset.ToLowerInvariant();
            if (!_presets.TryGetValue(pkey, out var foundPalette))
            {
                preset = "default";
                pkey = preset.ToLowerInvariant();
                foundPalette = _presets["default"];
            }

            palette = new Dictionary<string, string>(foundPalette, StringComparer.OrdinalIgnoreCase);
        }


        var themeResources = GetOrCreateThemeResources(preset);


        using (app.Dispatcher.DisableProcessing())
        {
            foreach (var (key, resource) in themeResources)
            {
                app.Resources[key] = resource;
            }
        }

        var isCustom = string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase);
        if (isCustom)
        {
            lock (_paletteLock)
            {
                _cachedThemeResources.Remove(preset.ToLowerInvariant());
            }
        }

        UpdateDerivedOverlayBrushes(app, palette, freezeBrushes: !isCustom);


        var accent = !string.IsNullOrWhiteSpace(accentOverride)
            ? accentOverride
            : UserPreferencesService.Instance.AccentColor;


        App.ApplyAccentColor(accent ?? ThemeService.DefaultAccentHex, livePreview: isCustom);

        _activePreset = preset;

        if (isCustom)
        {
            EnsureUnfrozenCustomBrushes(app);
        }


        if (raiseChanged)
        {
            RaiseThemeChanged();
        }


        try { WindowTitleBarTheme.ApplyToOpenWindows(); } catch { }
    }


    public static void RemoveSavedThemePreset(string preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        var key = preset.ToLowerInvariant();
        if (!_builtInPresets.Contains(key) && key != "custom")
        {
            lock (_paletteLock)
            {
                _presets.Remove(key);
                _cachedThemeResources.Remove(key);
            }
        }
    }


    public static void ApplyCustomTheme(int hue, int saturation, bool livePreview = false)
    {
        var app = Application.Current;
        if (app == null)
        {
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => ApplyCustomTheme(hue, saturation, livePreview));
            return;
        }


        bool canUpdateInPlace = string.Equals(_activePreset, "custom", StringComparison.OrdinalIgnoreCase)
            && app.Resources.Contains("ThemePrimaryBlackBrush");

        if (!canUpdateInPlace)
        {
            var stringPalette = GenerateCustomPalette(hue, saturation);
            lock (_paletteLock)
            {
                _presets["custom"] = stringPalette;
                _cachedThemeResources.Remove("custom");
            }

            ApplyThemeCore("custom", UserPreferencesService.Instance.AccentColor, raiseChanged: !livePreview);
            if (livePreview)
            {
                EnsureUnfrozenCustomBrushes(app);
            }

            return;
        }

        var palette = GenerateCustomPaletteColors(hue, saturation);

        ApplyCustomPaletteInPlace(app, palette);


        try
        {
            App.ApplyAccentColor(UserPreferencesService.Instance.AccentColor ?? ThemeService.DefaultAccentHex, livePreview: true);
        }
        catch
        {

        }

        if (!livePreview)
        {
            RaiseThemeChanged();
            try { WindowTitleBarTheme.ApplyToOpenWindows(); } catch { }
        }
    }


    private static void ApplyCustomPaletteInPlace(Application app, Dictionary<string, Color> palette)
    {
        using (app.Dispatcher.DisableProcessing())
        {
            foreach (var (key, color) in palette)
            {
                try
                {
                    if (!key.EndsWith("Color", StringComparison.Ordinal))
                    {
                        MutateOrReplaceSolidBrush(app, key, color);
                        continue;
                    }

                    var brushKey = key[..^5] + "Brush";
                    if (app.Resources[key] is Color existingColor && existingColor == color)
                    {

                    }
                    else
                    {
                        app.Resources[key] = color;
                    }

                    if (brushKey == "ThemePrimaryBlackBrush"
                        && UserPreferencesService.Instance.CustomThemeGradientEnabled)
                    {
                        var endColor = color;
                        if (palette.TryGetValue("ThemeSurface121212Color", out var endColorObj))
                        {
                            endColor = endColorObj;
                        }

                        var prefs = UserPreferencesService.Instance;
                        var leftColor = ResolveCustomGradientColor(prefs.CustomThemeGradientLeftColor, endColor);
                        var centerColor = ResolveCustomGradientColor(prefs.CustomThemeGradientCenterColor, color);
                        var rightColor = ResolveCustomGradientColor(prefs.CustomThemeGradientRightColor, color);

                        var angle = UserPreferencesService.Instance.CustomThemeGradientDirection;
                        var rad = angle * Math.PI / 180.0;
                        var startPoint = new Point(0.5 - Math.Sin(rad) * 0.5, 0.5 + Math.Cos(rad) * 0.5);
                        var endPoint = new Point(0.5 + Math.Sin(rad) * 0.5, 0.5 - Math.Cos(rad) * 0.5);

                        if (app.Resources[brushKey] is LinearGradientBrush lgb && !lgb.IsFrozen)
                        {
                            if (lgb.GradientStops.Count > 0)
                            {
                                if (lgb.GradientStops[0].Color != leftColor)
                                {
                                    lgb.GradientStops[0].Color = leftColor;
                                }
                            }

                            if (lgb.GradientStops.Count > 1)
                            {
                                if (lgb.GradientStops.Count == 2)
                                {
                                    lgb.GradientStops.Insert(1, new GradientStop(centerColor, 0.5));
                                }
                                else if (lgb.GradientStops[1].Color != centerColor)
                                {
                                    lgb.GradientStops[1].Color = centerColor;
                                }
                            }

                            if (lgb.GradientStops.Count > 2 && lgb.GradientStops[2].Color != rightColor)
                            {
                                lgb.GradientStops[2].Color = rightColor;
                            }

                            if (lgb.StartPoint != startPoint)
                            {
                                lgb.StartPoint = startPoint;
                            }
                            if (lgb.EndPoint != endPoint)
                            {
                                lgb.EndPoint = endPoint;
                            }
                        }
                        else
                        {
                            app.Resources[brushKey] = new LinearGradientBrush
                            {
                                StartPoint = startPoint,
                                EndPoint = endPoint,
                                GradientStops = new GradientStopCollection
                                {
                                    new GradientStop(leftColor, 0),
                                    new GradientStop(centerColor, 0.5),
                                    new GradientStop(rightColor, 1),
                                },
                            };
                        }
                    }
                    else
                    {
                        MutateOrReplaceSolidBrush(app, brushKey, color);
                    }
                }
                catch
                {

                }
            }
        }

        UpdateDerivedOverlayBrushes(app, palette, freezeBrushes: false);
    }

    private static void MutateOrReplaceSolidBrush(Application app, string brushKey, Color color)
    {
        if (app.Resources[brushKey] is SolidColorBrush scb && !scb.IsFrozen)
        {
            if (scb.Color != color)
            {
                scb.Color = color;
            }
            return;
        }

        app.Resources[brushKey] = new SolidColorBrush(color);
    }


    private static void EnsureUnfrozenCustomBrushes(Application app)
    {
        try
        {
            var keys = new List<object>();
            foreach (var key in app.Resources.Keys)
            {
                keys.Add(key);
            }

            foreach (var keyObj in keys)
            {
                if (keyObj is not string key)
                {
                    continue;
                }

                if (!key.StartsWith("Theme", StringComparison.Ordinal)
                    && !key.StartsWith("Accent", StringComparison.Ordinal))
                {
                    continue;
                }

                switch (app.Resources[key])
                {
                    case SolidColorBrush scb when scb.IsFrozen:
                        app.Resources[key] = new SolidColorBrush(scb.Color);
                        break;
                    case LinearGradientBrush lgb when lgb.IsFrozen:
                    {
                        var clone = lgb.Clone();
                        app.Resources[key] = clone;
                        break;
                    }
                }
            }
        }
        catch
        {

        }
    }

    public static Dictionary<string, Color> GenerateCustomPaletteColors(int hue, int saturation)
    {
        var p = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);

        p["ThemePrimaryBlackColor"] = HslToColor(hue, saturation, 3);
        p["ThemePrimaryBlackAltColor"] = HslToColor(hue, saturation, 4.5);
        p["ThemeSurface0A0A0AColor"] = p["ThemePrimaryBlackColor"];
        p["ThemeSurface0D0D0DColor"] = p["ThemePrimaryBlackAltColor"];
        
        var surfaces = new[] { ("101010", 6.0), ("111111", 7.0), ("121212", 8.0), ("141414", 9.5), ("151515", 10.5), ("161616", 11.5), ("181818", 12.5), ("202020", 14.0), ("222222", 15.0) };
        foreach (var (k, l) in surfaces) p[$"ThemeSurface{k}Color"] = HslToColor(hue, saturation, l);
        
        var borders = new[] { ("232323", 17.0), ("282828", 19.0), ("292929", 20.0), ("2A2A2A", 21.0), ("2B2B2B", 22.0), ("333333", 26.0), ("3A3A3A", 30.0), ("4A4A4A", 38.0), ("5F5F5F", 46.0) };
        foreach (var (k, l) in borders) p[$"ThemeBorder{k}Color"] = HslToColor(hue, saturation, l);
        
        p["ThemeInputFocusBorderColor"] = HslToColor(hue, saturation, 35);
        p["ThemeInputActiveBorderColor"] = HslToColor(hue, saturation, 45);
        
        double text_s = saturation * 0.4;
        p["ThemeTextF2F2F2Color"] = HslToColor(hue, text_s, 96);
        p["ThemeTextE8E8E8Color"] = HslToColor(hue, text_s, 92);
        p["ThemeTextCFCFCFColor"] = HslToColor(hue, text_s, 82);
        p["ThemeTextC7C7C7Color"] = HslToColor(hue, text_s, 78);
        p["ThemeTextA9A9A9Color"] = HslToColor(hue, text_s, 66);
        p["ThemeText7A7A7AColor"] = HslToColor(hue, text_s, 48);
        
        p["ThemeStatusErrorColor"] = hue != 0 ? Color.FromRgb(229, 115, 115) : Color.FromRgb(239, 83, 80);

        p["ThemeUnreadBadgeColor"] = HslToColor(hue, 85, 70);
        p["ThemeUnreadBadgeSurfaceColor"] = HslToColor(hue, 45, 16);
        
        p["ThemeScrollThumbColor"] = p["ThemeBorder282828Color"];
        p["ThemeScrollThumbHoverColor"] = p["ThemeBorder3A3A3AColor"];
        p["ThemeScrollBarThumbColor"] = p["ThemeBorder333333Color"];
        p["ThemeScrollBarThumbDraggingColor"] = p["ThemeBorder4A4A4AColor"];
        
        p["ThemePillHoverBg"] = p["ThemeSurface181818Color"];
        p["ThemePillHoverBorder"] = p["ThemeBorder2B2B2BColor"];
        p["ThemePillPressedBg"] = p["ThemeSurface222222Color"];
        p["ThemePillPressedBorder"] = p["ThemeBorder3A3A3AColor"];

        return p;
    }

    private static Color ResolveCustomGradientColor(string? value, Color fallback)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            try { return (Color)ColorConverter.ConvertFromString(value); }
            catch { }
        }
        return fallback;
    }

    private static Color HslToColor(double h, double s, double l)
    {
        h /= 360.0; s /= 100.0; l /= 100.0;
        double r, g, b;
        if (s == 0)
        {
            r = g = b = l;
        }
        else
        {
            double HueToRgb(double p_v, double q_v, double t_v)
            {
                if (t_v < 0) t_v += 1;
                if (t_v > 1) t_v -= 1;
                if (t_v < 1.0 / 6.0) return p_v + (q_v - p_v) * 6.0 * t_v;
                if (t_v < 1.0 / 2.0) return q_v;
                if (t_v < 2.0 / 3.0) return p_v + (q_v - p_v) * (2.0 / 3.0 - t_v) * 6.0;
                return p_v;
            }
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double pp = 2 * l - q;
            r = HueToRgb(pp, q, h + 1.0 / 3.0);
            g = HueToRgb(pp, q, h);
            b = HueToRgb(pp, q, h - 1.0 / 3.0);
        }
        return Color.FromRgb((byte)Math.Clamp(r * 255, 0, 255), (byte)Math.Clamp(g * 255, 0, 255), (byte)Math.Clamp(b * 255, 0, 255));
    }

    public static Dictionary<string, string> GenerateCustomPalette(int hue, int saturation)
    {
        var colors = GenerateCustomPaletteColors(hue, saturation);
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, color) in colors)
        {
            p[key] = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }
        return p;
    }


    public static void InvalidateCache()
    {
        lock (_paletteLock)
        {
            _cachedThemeResources.Clear();
        }
    }


    private static void UpdateDerivedOverlayBrushes(Application app, Dictionary<string, string> palette, bool freezeBrushes)
    {
        try
        {
            if (palette.TryGetValue("ThemeSurface222222Color", out var surfaceHex) ||
                palette.TryGetValue("ThemeSurface202020Color", out surfaceHex))
            {
                var overlayColor = (Color)ColorConverter.ConvertFromString(surfaceHex);
                app.Resources["ThemePrimaryOverlayBrush"] = CreateSolidBrush(overlayColor, freezeBrushes);
            }
            else if (palette.TryGetValue("ThemePrimaryBlackColor", out var primaryHex))
            {
                var primary = (Color)ColorConverter.ConvertFromString(primaryHex);
                var overlay = Color.FromArgb(0xFF, (byte)Math.Min(255, primary.R + 32), (byte)Math.Min(255, primary.G + 32), (byte)Math.Min(255, primary.B + 32));
                app.Resources["ThemePrimaryOverlayBrush"] = CreateSolidBrush(overlay, freezeBrushes);
            }

            if (palette.TryGetValue("ThemePrimaryBlackColor", out var footHex))
            {
                var footPrimary = (Color)ColorConverter.ConvertFromString(footHex);
                var footOverlay = Color.FromArgb(0xCC, footPrimary.R, footPrimary.G, footPrimary.B);
                app.Resources["ThemeReaderStatusFooterBrush"] = CreateSolidBrush(footOverlay, freezeBrushes);
                var modalBackdrop = Color.FromArgb(0xE6, footPrimary.R, footPrimary.G, footPrimary.B);
                app.Resources["ThemeModalBackdropBrush"] = CreateSolidBrush(modalBackdrop, freezeBrushes);
                var bookmarkOverlay = Color.FromArgb(0xC4, footPrimary.R, footPrimary.G, footPrimary.B);
                app.Resources["ThemeBookmarkSelectOverlayBrush"] = CreateSolidBrush(bookmarkOverlay, freezeBrushes);
            }

            if (palette.TryGetValue("ThemeStatusErrorColor", out var errorHex))
            {
                var errorColor = (Color)ColorConverter.ConvertFromString(errorHex);
                app.Resources["ThemeAccentRedBrush"] = CreateSolidBrush(errorColor, freezeBrushes);
                var mutedError = Color.FromArgb(0x99, errorColor.R, errorColor.G, errorColor.B);
                app.Resources["ThemeStatusErrorMutedBrush"] = CreateSolidBrush(mutedError, freezeBrushes);
            }

            if (palette.TryGetValue("ThemeBorder3A3A3AColor", out var borderHex))
            {
                var borderColor = (Color)ColorConverter.ConvertFromString(borderHex);
                app.Resources["ThemeAccentMutedBrush"] = CreateSolidBrush(borderColor, freezeBrushes);
            }

            var backdropOverlay = Color.FromArgb(0x40, 0, 0, 0);
            app.Resources["ThemePrimaryOverlayStrongBrush"] = CreateSolidBrush(backdropOverlay, freezeBrushes);
        }
        catch { }
    }

    private static void UpdateDerivedOverlayBrushes(Application app, Dictionary<string, Color> palette, bool freezeBrushes)
    {
        try
        {
            if (palette.TryGetValue("ThemeSurface222222Color", out var overlayColor) ||
                palette.TryGetValue("ThemeSurface202020Color", out overlayColor))
            {
                SetResourceSolidBrush(app, "ThemePrimaryOverlayBrush", overlayColor, freezeBrushes);
            }
            else if (palette.TryGetValue("ThemePrimaryBlackColor", out var primary))
            {
                var overlay = Color.FromArgb(0xFF, (byte)Math.Min(255, primary.R + 32), (byte)Math.Min(255, primary.G + 32), (byte)Math.Min(255, primary.B + 32));
                SetResourceSolidBrush(app, "ThemePrimaryOverlayBrush", overlay, freezeBrushes);
            }

            if (palette.TryGetValue("ThemePrimaryBlackColor", out var footPrimary))
            {
                var footOverlay = Color.FromArgb(0xCC, footPrimary.R, footPrimary.G, footPrimary.B);
                SetResourceSolidBrush(app, "ThemeReaderStatusFooterBrush", footOverlay, freezeBrushes);
                var modalBackdrop = Color.FromArgb(0xE6, footPrimary.R, footPrimary.G, footPrimary.B);
                SetResourceSolidBrush(app, "ThemeModalBackdropBrush", modalBackdrop, freezeBrushes);
                var bookmarkOverlay = Color.FromArgb(0xC4, footPrimary.R, footPrimary.G, footPrimary.B);
                SetResourceSolidBrush(app, "ThemeBookmarkSelectOverlayBrush", bookmarkOverlay, freezeBrushes);
            }

            if (palette.TryGetValue("ThemeStatusErrorColor", out var errorColor))
            {
                SetResourceSolidBrush(app, "ThemeAccentRedBrush", errorColor, freezeBrushes);
                var mutedError = Color.FromArgb(0x99, errorColor.R, errorColor.G, errorColor.B);
                SetResourceSolidBrush(app, "ThemeStatusErrorMutedBrush", mutedError, freezeBrushes);
            }

            if (palette.TryGetValue("ThemeBorder3A3A3AColor", out var borderColor))
            {
                SetResourceSolidBrush(app, "ThemeAccentMutedBrush", borderColor, freezeBrushes);
            }

            var strongBackdrop = Color.FromArgb(0x40, 0, 0, 0);
            SetResourceSolidBrush(app, "ThemePrimaryOverlayStrongBrush", strongBackdrop, freezeBrushes);
        }
        catch { }
    }

    internal static Color ResourceColor(string key)
    {
        if (Application.Current?.TryFindResource(key) is Color color)
        {
            return color;
        }

        if (Application.Current?.TryFindResource(key) is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return default;
    }

    internal static Brush ResourceBrush(string key)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(ResourceColor(key));
    }

    internal static bool TryParseHexColor(string? hex, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex.Trim());
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static Color MixThemeColors(Color a, Color b, double amountOfB)
    {
        var t = Math.Clamp(amountOfB, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    internal static void GradientAngleToPoints(double angleDeg, out Point start, out Point end)
    {
        var rad = angleDeg * Math.PI / 180.0;
        start = new Point(0.5 - Math.Sin(rad) * 0.5, 0.5 + Math.Cos(rad) * 0.5);
        end = new Point(0.5 + Math.Sin(rad) * 0.5, 0.5 - Math.Cos(rad) * 0.5);
    }

    internal static Color AnalogousAccent(Color accent, double hueShift = 38.0)
    {
        RgbToHsl(accent, out var h, out var s, out var l);
        h = (h + hueShift) % 360.0;
        if (h < 0) h += 360.0;
        return HslToColor(h, Math.Clamp(s * 100.0, 25.0, 90.0), Math.Clamp(l * 100.0, 35.0, 70.0));
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 0.0001) { h = 0; s = 0; return; }
        double d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r) h = ((g - b) / d + (g < b ? 6.0 : 0.0)) * 60.0;
        else if (max == g) h = ((b - r) / d + 2.0) * 60.0;
        else h = ((r - g) / d + 4.0) * 60.0;
    }

    private static SolidColorBrush CreateSolidBrush(Color color, bool freeze)
    {
        var brush = new SolidColorBrush(color);
        if (freeze) brush.Freeze();
        return brush;
    }


    private static void SetResourceSolidBrush(Application app, string key, Color color, bool freeze)
    {
        if (app.Resources[key] is SolidColorBrush existing && !existing.IsFrozen)
        {
            existing.Color = color;
            if (freeze && existing.CanFreeze)
            {
                existing.Freeze();
            }

            return;
        }

        app.Resources[key] = CreateSolidBrush(color, freeze);
    }

    private static Dictionary<string, object> GetOrCreateThemeResources(string preset)
    {
        Dictionary<string, string> palette;
        lock (_paletteLock)
        {
            if (_cachedThemeResources.TryGetValue(preset, out var cached))
                return cached;

            if (!_presets.TryGetValue(preset, out var foundPalette))
                foundPalette = _presets["default"];

            palette = new Dictionary<string, string>(foundPalette, StringComparer.OrdinalIgnoreCase);
        }

        var resources = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);


        foreach (var (key, hex) in palette)

        {

            try

            {

                var color = (Color)ColorConverter.ConvertFromString(hex);

                if (key.EndsWith("Color", StringComparison.Ordinal))

                {
                    resources[key] = color;

                    var brushKey = key[..^5] + "Brush";
                    Brush brush;
                    if (key == "ThemePrimaryBlackColor"
                        && UserPreferencesService.Instance.CustomThemeGradientEnabled
                        && !IsBuiltInPreset(preset))
                    {
                        var angle = UserPreferencesService.Instance.CustomThemeGradientDirection;
                        double rad = angle * Math.PI / 180.0;
                        var startPoint = new Point(0.5 - Math.Sin(rad) * 0.5, 0.5 + Math.Cos(rad) * 0.5);
                        var endPoint = new Point(0.5 + Math.Sin(rad) * 0.5, 0.5 - Math.Cos(rad) * 0.5);
                        
                        var endColor = Color.FromArgb(color.A, (byte)(color.R * 0.6), (byte)(color.G * 0.6), (byte)(color.B * 0.8));
                        if (palette.TryGetValue("ThemeSurface121212Color", out var endHex)) {
                            try { endColor = (Color)ColorConverter.ConvertFromString(endHex); } catch {}
                        }
                        
                        var prefs = UserPreferencesService.Instance;
                        var leftColor = ResolveCustomGradientColor(prefs.CustomThemeGradientLeftColor, endColor);
                        var centerColor = ResolveCustomGradientColor(prefs.CustomThemeGradientCenterColor, color);
                        var rightColor = ResolveCustomGradientColor(prefs.CustomThemeGradientRightColor, color);
                        var gradient = new LinearGradientBrush
                        {
                            StartPoint = startPoint,
                            EndPoint = endPoint,
                            GradientStops = new GradientStopCollection
                            {
                                new GradientStop(leftColor, 0),
                                new GradientStop(centerColor, 0.5),
                                new GradientStop(rightColor, 1)
                            }
                        };
                        if (preset != "custom") gradient.Freeze();
                        brush = gradient;
                    }
                    else
                    {
                        var solid = new SolidColorBrush(color);
                        if (preset != "custom") solid.Freeze();
                        brush = solid;
                    }
                    resources[brushKey] = brush;

                }
                else
                {
                    var solid = new SolidColorBrush(color);
                    if (preset != "custom") solid.Freeze();
                    resources[key] = solid;
                }

            }

            catch

            {


            }

        }


        lock (_paletteLock)
        {
            _cachedThemeResources[preset] = resources;
        }

        return resources;

    }

    private static readonly HashSet<string> _builtInPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        "default", "catppuccin", "dracula", "monokai", "onedarkpro", "tokyonight", "solarizeddark", "vesper"
    };

    public static bool IsBuiltInPreset(string preset) => _builtInPresets.Contains(preset);

    public static string GetDisplayName(string preset) => preset.ToLowerInvariant() switch
    {
        "default" or "default-dark" or "default dark" => "Default Dark",
        "catppuccin" => "Catppuccin",
        "dracula" => "Dracula",
        "monokai" => "Monokai",
        "onedarkpro" or "one-dark-pro" or "one dark pro" => "One Dark Pro",
        "tokyonight" or "tokyo-night" or "tokyo night" => "Tokyo Night",
        "solarizeddark" or "solarized-dark" or "solarized dark" => "Solarized Dark",
        "vesper" => "Vesper",
        _ => UserPreferencesService.Instance.SavedThemes?.FirstOrDefault(t => string.Equals(t.Name, preset, StringComparison.OrdinalIgnoreCase))?.Name ?? preset
    };

    public static string GetRecommendedAccent(string preset) => preset.ToLowerInvariant() switch
    {
        "catppuccin" => "#CBA6F7",
        "dracula" => "#BD93F9",
        "monokai" => "#A6E22E",
        "onedarkpro" or "one-dark-pro" or "one dark pro" => "#61AFEF",
        "tokyonight" or "tokyo-night" or "tokyo night" => "#7AA2F7",
        "solarizeddark" or "solarized-dark" or "solarized dark" => "#268BD2",
        "vesper" => "#FFC799",
        _ => ThemeService.DefaultAccentHex
    };

    public static readonly string[] AccentSwatches =
    [
        ThemeService.DefaultAccentHex,
        "#CBA6F7",
        "#BD93F9",
        "#A6E22E",
        "#61AFEF",
        "#7AA2F7",
        "#268BD2",
        "#FFC799",
        "#EF5350",
        "#55AA55",
    ];

    public readonly record struct ThemePreviewColors(string Background, string Surface, string Accent, string Text);

    public static ThemePreviewColors GetPreviewColors(string? preset)
    {
        var key = string.IsNullOrWhiteSpace(preset) ? "default" : preset.Trim();
        if (IsBuiltInPreset(key))
        {
            return FromPalette(PaletteOrDefault(key), GetRecommendedAccent(key));
        }

        if (string.Equals(key, "custom", StringComparison.OrdinalIgnoreCase))
        {
            var preferences = UserPreferencesService.Instance;
            var palette = GenerateCustomPalette(preferences.CustomThemeHue, preferences.CustomThemeSaturation);
            var accent = string.IsNullOrWhiteSpace(preferences.AccentColor)
                ? ThemeService.DefaultAccentHex
                : preferences.AccentColor;
            return FromPalette(palette, accent);
        }

        var saved = UserPreferencesService.Instance.SavedThemes?
            .FirstOrDefault(theme => string.Equals(theme.Name, key, StringComparison.OrdinalIgnoreCase));
        if (saved is not null)
        {
            var palette = GenerateCustomPalette(saved.Hue, saved.Saturation);
            var accent = string.IsNullOrWhiteSpace(saved.AccentColor) ? ThemeService.DefaultAccentHex : saved.AccentColor;
            return FromPalette(palette, accent);
        }

        return FromPalette(PaletteOrDefault(key), GetRecommendedAccent(key));
    }

    public static IReadOnlyList<string> AccentChoices(string? current)
    {
        var choices = new List<string>();
        AddAccentChoice(choices, current);
        foreach (var swatch in AccentSwatches)
        {
            AddAccentChoice(choices, swatch);
        }

        foreach (var theme in UserPreferencesService.Instance.SavedThemes)
        {
            AddAccentChoice(choices, theme.AccentColor);
        }

        return choices;
    }

    private static void AddAccentChoice(List<string> choices, string? value)
    {
        if (!TryAcceptAccent(value, null, out var normalized))
        {
            return;
        }

        if (!choices.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            choices.Add(normalized);
        }
    }

    public static bool TryNormalizeHex(string? text, out string hex)
    {
        hex = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value[0] == '#')
        {
            value = value[1..];
        }

        if (value.Length is not 6 and not 8)
        {
            return false;
        }

        foreach (var character in value)
        {
            var isDigit = character is >= '0' and <= '9';
            var isLower = character is >= 'a' and <= 'f';
            var isUpper = character is >= 'A' and <= 'F';
            if (!isDigit && !isLower && !isUpper)
            {
                return false;
            }
        }

        hex = "#" + value.ToUpperInvariant();
        return true;
    }

    public static bool TryAcceptAccent(string? text, string? previousAccent, out string accent)
    {
        if (TryNormalizeHex(text, out var normalized) && normalized.Length == 7)
        {
            accent = normalized;
            return true;
        }

        accent = TryNormalizeHex(previousAccent, out var previous) && previous.Length == 7
            ? previous
            : ThemeService.DefaultAccentHex;
        return false;
    }

    private static Dictionary<string, string> PaletteOrDefault(string preset)
    {
        lock (_paletteLock)
        {
            if (_presets.TryGetValue(preset, out var palette))
            {
                return palette;
            }

            return _presets["default"];
        }
    }

    private static ThemePreviewColors FromPalette(Dictionary<string, string> palette, string accent)
    {
        string Pick(string key, string fallback) =>
            palette.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

        var safeAccent = TryNormalizeHex(accent, out var normalized) ? normalized : ThemeService.DefaultAccentHex;
        return new ThemePreviewColors(
            Pick("ThemePrimaryBlackColor", "#0A0A0A"),
            Pick("ThemeSurface202020Color", "#202020"),
            safeAccent,
            Pick("ThemeTextF2F2F2Color", "#F2F2F2"));
    }

}
