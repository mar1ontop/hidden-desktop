using System.Diagnostics;
using Microsoft.Web.WebView2.Core;

namespace Nf10.Desktop.Services;


internal static class WebView2RuntimeSupport
{
    internal const string RuntimeDownloadPage = "https://developer.microsoft.com/microsoft-edge/webview2/";

    internal static bool IsRuntimeMissing(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is WebView2RuntimeNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    internal static string DescribeFailure(Exception exception, string capability)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var safeCapability = string.IsNullOrWhiteSpace(capability) ? "this feature" : capability.Trim();
        if (IsRuntimeMissing(exception))
        {
            return $"Microsoft Edge WebView2 Runtime is required for {safeCapability}, but it is not installed. "
                + "Open the Microsoft download page, install the Evergreen Runtime, then restart Hidden.";
        }

        var detail = Nf10.Desktop.UiCopy.SanitizeDetail(exception.Message);
        if (string.IsNullOrWhiteSpace(detail))
        {
            detail = exception.GetType().Name;
        }
        else if (detail.Length > 280)
        {
            detail = detail[..280] + "…";
        }

        return $"{safeCapability} could not start. Check the WebView2 Runtime installation, available disk space, and Windows profile permissions, then try again. Details: {detail}";
    }

    internal static bool TryOpenRuntimeDownloadPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(RuntimeDownloadPage)
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("webview2.runtime", $"Could not open the official WebView2 Runtime download page: {ex.Message}");
            return false;
        }
    }
}
