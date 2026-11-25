using System.Diagnostics;
using System.IO;
using System.Windows;
using Drawing = System.Drawing;
using System.Runtime.Versioning;

namespace Nf10.Desktop.Services;

[SupportedOSPlatform("windows")]
internal static class AppIconService
{
    private static readonly Uri AppIconUri = new("pack://application:,,,/Assets/hidden_mark.ico", UriKind.Absolute);

    public static Drawing.Icon LoadAppIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(AppIconUri);
            if (resource?.Stream is Stream packStream)
            {
                using (packStream)
                using (var ms = new MemoryStream())
                {
                    packStream.CopyTo(ms);
                    ms.Position = 0;
                    using var icon = new Drawing.Icon(ms);
                    return (Drawing.Icon)icon.Clone();
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Info("app.icon", $"Failed to load pack icon: {ex.Message}");
        }

        try
        {
            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var extracted = Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (extracted is not null)
                {
                    return extracted;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Info("app.icon", $"Failed to load executable icon: {ex.Message}");
        }

        return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
    }
}
