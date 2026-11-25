using System;
using System.Windows;
using Nf10.Desktop.Services;
using Velopack;

namespace Nf10.Desktop;

public class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {

			if (!App.IsDevelopmentInstance)
			{
				VelopackApp.Build()
					.SetArgs(args)
					.SetAutoApplyOnStartup(false)
					.Run();
			}

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        catch (Exception ex)
        {

            var dump = CrashReporter.WriteCrashDump("program.main", ex, isTerminating: true);
            try { AppLogger.Error("program.main", $"Fatal startup error before Application.Run. Dump: {dump}", ex); } catch { }
            TryShowPreWpfStartupError(ex, dump);

            throw;
        }
    }

    private static void TryShowPreWpfStartupError(Exception ex, string dumpPath)
    {
        try
        {
            var exceptionText = CrashReporter.FormatException(ex);
            var message = string.IsNullOrWhiteSpace(dumpPath)
                ? exceptionText
                : $"{exceptionText}\n\nCrash dump:\n{AppLogger.Redact(dumpPath)}";
            System.Windows.Forms.MessageBox.Show(
                message,
                "Hidden Startup Error",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
        catch
        {

        }
    }
}
