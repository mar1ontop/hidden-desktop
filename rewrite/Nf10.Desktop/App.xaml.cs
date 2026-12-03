using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Nf10.Core.Models;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;
using System.Runtime.Versioning;
using Velopack;

namespace Nf10.Desktop;

[SupportedOSPlatform("windows")]
public partial class App : Application
{
	public static bool IsTestMode { get; set; } = false;
	internal static bool IsSourceBuildLocalOnly => IsDevelopmentInstance && !IsTestMode;

	private const string ReleaseSingleInstanceMutexName = "Local\\Nf10.Hidden.SingleInstance";
	private const string ReleaseActivationPipeName = "nf10.hidden.activation";
	internal static readonly bool IsDevelopmentInstance = IsRunningFromSourceCheckout();
	private static string SingleInstanceMutexName => IsDevelopmentInstance
		? "Local\\Nf10.Hidden.Dev.SingleInstance"
		: ReleaseSingleInstanceMutexName;
	private static string ActivationPipeName => IsDevelopmentInstance
		? "nf10.hidden.dev.activation"
		: ReleaseActivationPipeName;


	internal static readonly TimeSpan ActivationCommandReadTimeout = TimeSpan.FromSeconds(2);


	internal const int MaxActivationCommandBytes = 64;
	private const int MaxDatabaseConfigBytes = 256 * 1024;
	private static string SingleInstanceProcessName => "Hidden";
	private static readonly string[] StartupBrowsableSites = SiteNameHelper.GetBrowsableSites();
	private static readonly int SplashWarmupSourceLimitDefault = Math.Min(5, StartupBrowsableSites.Length);
	private static readonly int SplashWarmupSourceLimitExtended = StartupBrowsableSites.Length;
	private Mutex? _singleInstanceMutex;
	private bool _ownsSingleInstanceMutex;
	private CancellationTokenSource? _activationListenerCts;
	private Task? _activationListenerTask;
	private CancellationTokenSource? _startupCts;
	private Task? _startupTask;
	private Task<ReleaseUpdateService.UpdateCheckResult>? _updateCheckTask;
	private Task? _cloudRestoreTask;
	private volatile bool _startupAborted;
	private volatile bool _startupHandoffComplete;
	private static DateTime _lastDispatcherCrashUtc = DateTime.MinValue;
	private static bool _mainWindowResourcesInitialized;
	private MainWindow? _trackedMainWindow;
	private string? _earlyAppliedThemeSignature;
	internal static bool ApplicationExitRequested { get; private set; }

	public App()
	{
		AppDomain.CurrentDomain.UnhandledException += (_, e) =>
		{
			if (e.ExceptionObject is not Exception ex)
			{
				return;
			}

			var isTerminating = e.IsTerminating;
			AppLogger.Error("app.unhandled", "AppDomain unhandled exception captured.", ex);
			var dumpPath = CrashReporter.WriteCrashDump("app.unhandled", ex, isTerminating);
			CrashReporter.TryShowCrashDialogSafe(GetMessageBoxOwner(), "Fatal Crash", ex, dumpPath, isTerminating);
		};

		TaskScheduler.UnobservedTaskException += (_, e) =>
		{
			e.SetObserved();
			try
			{
				CrashReporter.HandleException("app.unobserved", e.Exception, GetMessageBoxOwner());
			}
			catch
			{
				AppLogger.Error("app.unobserved", "Unobserved task exception.", e.Exception);
			}
		};

		SessionEnding += (_, _) => ApplicationExitRequested = true;

		DispatcherUnhandledException += (s, e) =>
		{
			e.Handled = true;

			if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
			{
				return;
			}

			var owner = GetMessageBoxOwner();
			var isFatalStartup = !_startupHandoffComplete;


			var now = DateTime.UtcNow;
			var isRapidRepeat = !isFatalStartup
				&& _lastDispatcherCrashUtc != DateTime.MinValue
				&& (now - _lastDispatcherCrashUtc) < TimeSpan.FromSeconds(10);
			_lastDispatcherCrashUtc = now;
			var isFatal = isFatalStartup || isRapidRepeat;
			CrashReporter.HandleException("app.dispatcher", e.Exception, owner, isTerminating: isFatal);

			if (isFatal && !Dispatcher.HasShutdownStarted)
			{
				RequestShutdown(1);
			}
		};
	}


	// theme-audit-begin: Applies the chosen accent and the darker and blended brushes derived from it.
	public static void ApplyAccentColor(string hexColor, bool livePreview = false)
	{
		try
		{
			var color = (Color)ColorConverter.ConvertFromString(hexColor);
			Current.Resources["AccentPrimaryColor"] = color;
			Current.Resources["ThemeAccentColor"] = color;

			SetOrMutateSolidBrush("AccentPrimaryBrush", color, freeze: !livePreview);
			SetOrMutateSolidBrush("ThemeAccentBrush", color, freeze: !livePreview);

			var darker = Color.FromRgb(
				(byte)Math.Max(0, color.R - 30),
				(byte)Math.Max(0, color.G - 30),
				(byte)Math.Max(0, color.B - 30));
			SetOrMutateSolidBrush("AccentDarkBrush", darker, freeze: !livePreview);
			UpdateAccentBlendBrushes(color, livePreview);
		}
		catch { }
	}

	private static void UpdateAccentBlendBrushes(Color accent, bool livePreview)
	{
		try
		{
			var prefs = UserPreferencesService.Instance;
			var surface = TryFindResourceColor("ThemeSurface0A0A0AColor", Color.FromRgb(0x0A, 0x0A, 0x0A));

			if (!ThemeService.TryParseHexColor(prefs.CustomThemeAccent2Color, out var accent2))
			{
				accent2 = ThemeService.AnalogousAccent(accent);
			}

			Current.Resources["AccentSecondaryColor"] = accent2;
			SetOrMutateSolidBrush("AccentSecondaryBrush", accent2, freeze: !livePreview);

			ThemeService.GradientAngleToPoints(prefs.CustomThemeGradientDirection, out var gradStart, out var gradEnd);
			SetOrMutateLinearBrush("AccentGradientBrush", accent, accent2, gradStart, gradEnd, freeze: !livePreview);

			if (!ThemeService.TryParseHexColor(prefs.CustomThemeSidebarColor, out var sidebarTint))
			{
				sidebarTint = ThemeService.MixThemeColors(surface, accent, 0.22);
			}

			var blend = Math.Clamp(prefs.CustomThemeSidebarBlend, 0.0, 100.0) / 100.0;
			var top = ThemeService.MixThemeColors(surface, sidebarTint, blend);
			SetOrMutateLinearBrush(
				"ThemeSidebarBackgroundBrush",
				top,
				surface,
				new Point(0.5, 0),
				new Point(0.5, 1),
				freeze: !livePreview);
			SetOrMutateSolidBrush("ThemeSidebarEdgeBrush", ThemeService.MixThemeColors(surface, accent, 0.45), freeze: !livePreview);
		}
		catch { }
	}

	private static Color TryFindResourceColor(string key, Color fallback)
	{
		try
		{
			if (Current.Resources[key] is Color color)
			{
				return color;
			}
		}
		catch { }

		return fallback;
	}

	private static void SetOrMutateLinearBrush(string key, Color from, Color to, Point start, Point end, bool freeze)
	{
		if (Current.Resources[key] is LinearGradientBrush existing
			&& !existing.IsFrozen
			&& existing.GradientStops.Count == 2)
		{
			if (existing.GradientStops[0].Color != from)
			{
				existing.GradientStops[0].Color = from;
			}

			if (existing.GradientStops[1].Color != to)
			{
				existing.GradientStops[1].Color = to;
			}

			if (existing.StartPoint != start)
			{
				existing.StartPoint = start;
			}

			if (existing.EndPoint != end)
			{
				existing.EndPoint = end;
			}

			if (freeze && existing.CanFreeze)
			{
				existing.Freeze();
			}

			return;
		}

		var brush = new LinearGradientBrush(from, to, start, end);
		if (freeze)
		{
			brush.Freeze();
			}

		Current.Resources[key] = brush;
	}

	private static void SetOrMutateSolidBrush(string key, Color color, bool freeze)
	{
		if (Current.Resources[key] is SolidColorBrush existing && !existing.IsFrozen)
		{
			existing.Color = color;
			if (freeze && existing.CanFreeze)
			{
				existing.Freeze();
			}

			return;
		}

		var brush = new SolidColorBrush(color);
		if (freeze)
		{
			brush.Freeze();
		}

		Current.Resources[key] = brush;
	}
	// theme-audit-end

	private static string BuildAppliedThemeSignature()
	{
		var prefs = UserPreferencesService.Instance;
		return string.Join("|",
			prefs.ThemePreset ?? "default",
			prefs.AccentColor ?? string.Empty,
			prefs.CustomThemeHue,
			prefs.CustomThemeSaturation,
			prefs.CustomThemeGradientEnabled,
			prefs.CustomThemeGradientDirection,
			prefs.CustomThemeGradientLeftColor ?? string.Empty,
			prefs.CustomThemeGradientCenterColor ?? string.Empty,
			prefs.CustomThemeGradientRightColor ?? string.Empty,
			prefs.CustomThemeAccent2Color ?? string.Empty,
			prefs.CustomThemeSidebarColor ?? string.Empty,
			prefs.CustomThemeSidebarBlend);
	}

	protected override async void OnStartup(StartupEventArgs e)
	{
		TooltipReadability.Apply();
		_startupTask = OnStartupAsync(e);
		try
		{
			await _startupTask;
		}
		catch (OperationCanceledException) when (_startupAborted || _startupCts?.IsCancellationRequested == true)
		{
			AppLogger.Info("app.startup", "Startup cancelled (splash closed or shutdown requested).");
		}
		catch (Exception ex)
		{
			CrashReporter.HandleException("app.startup", ex, GetMessageBoxOwner(), isTerminating: true);
			RequestShutdown(1);
		}
	}

	private void RequestShutdown(int exitCode = 0)
	{
		ApplicationExitRequested = true;
		Shutdown(exitCode);
	}

	internal void RequestApplicationShutdown(int exitCode = 0) => RequestShutdown(exitCode);

	private async Task OnStartupAsync(StartupEventArgs e)
	{
		AppLogger.Info("app.startup", "Application startup initiated.");
		if (IsSourceBuildLocalOnly)
		{
			LocalOnlyModePolicy.SetEnabled(true);
			AppLogger.Info("app.startup", "Source-checkout build is forced into local-only mode.");
		}


		AppLogger.Info("app.startup", "Startup environment initialized.");

		if (!IsTestMode)
		{
			if (!TryAcquireSingleInstance())
			{
				AppLogger.Warn("app.startup", "Single-instance mutex not acquired; signaling existing instance.");
				TrySignalExistingInstance();

				if (WaitForExistingInstanceWindow(TimeSpan.FromMilliseconds(3500)))
				{
					RequestShutdown();
					return;
				}

				if (TryFindRunningPeerInstance())
				{
					AppLogger.Warn("app.startup", "Peer Hidden instance still running; exiting duplicate launch.");
					RequestShutdown();
					return;
				}


				AppLogger.Warn("app.startup", "Single-instance lock is held but no restorable window is available; leaving the existing process untouched.");
				RequestShutdown();
				return;
			}

			StartActivationListener();
		}


		try
		{
			using (PerfTelemetry.Track("startup.themes.ms"))
			{
				InitializeThemes();
				InitializeSplashResources();
				InitializeServices();


				try
				{

					// theme-audit: Retired accent values from older builds, migrated back to the default token.
					if (UserPreferencesService.Instance.AccentColor == "#3B82F6" || UserPreferencesService.Instance.AccentColor == "#346B96")
					{
						AppLogger.Info("app.startup", "Migrating legacy default accent/theme to neutral gray on first post-update launch.");
						UserPreferencesService.Instance.AccentColor = ThemeService.DefaultAccentHex;
						UserPreferencesService.Instance.ThemePreset = "default";
						UserPreferencesService.Instance.SaveImmediately(syncToCloud: false);
					}

					if (UserPreferencesService.Instance.ThemePreset == "custom")
					{
						ThemeService.ApplyCustomTheme(UserPreferencesService.Instance.CustomThemeHue, UserPreferencesService.Instance.CustomThemeSaturation);
					}
					else
					{
						ThemeService.ApplyTheme(UserPreferencesService.Instance.ThemePreset, UserPreferencesService.Instance.AccentColor);
					}
					_earlyAppliedThemeSignature = BuildAppliedThemeSignature();
				}
				catch (Exception themeEx)
				{
					AppLogger.Error("app.startup", "Early theme apply from prefs failed; will retry later.", themeEx);
				}


				ApplyRenderModeFromPreferences();
			}
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "CRITICAL: theme/resource/service initialization failed.", ex);
			throw;
		}

		if (IsTestMode)
		{
			ShutdownMode = ShutdownMode.OnExplicitShutdown;
			base.OnStartup(e);
			return;
		}

		base.OnStartup(e);


		if (UserPreferencesService.Instance.EnableDiscordRichPresence)
		{
			DiscordRichPresenceService.Instance.Initialize();
			DiscordRichPresenceService.Instance.PublishIdlePresence();
		}

		ShutdownMode = ShutdownMode.OnExplicitShutdown;

		_startupCts?.Dispose();
		_startupCts = new CancellationTokenSource();
		var startupToken = _startupCts.Token;

		SplashWindow? splash = null;
		Task<MainWindow?>? eagerMainTask = null;
		var splashHandoff = false;
		try
		{
			using (PerfTelemetry.Track("startup.splash.create.ms"))
			{
				splash = new SplashWindow();
			}

			splash.Closing += (_, args) =>
			{
				if (!splashHandoff)
				{
					AppLogger.Info("app.startup", "Splash closed by user during startup; shutting down.");
					_startupAborted = true;
					_startupCts?.Cancel();
					RequestShutdown();
				}
			};
			MainWindow = splash;
			splash.Show();
			splash?.SetProgress(4);
			await Dispatcher.Yield(DispatcherPriority.Render);
			startupToken.ThrowIfCancellationRequested();


		}
		catch (Exception splashEx)
		{
			AppLogger.Error("app.startup", "CRITICAL: Failed to create/show splash window (possible resource or transparency init). Falling back to invisible startup until handoff.", splashEx);

			splash = null;
		}


		try
		{
			splash?.SetStatus("Preparing local storage...");
			splash?.SetDetail("Checking your local library and download folder");
			ProjectPaths.EnsureDataLayout(ProjectPaths.ResolveRepoRoot());
			if (!string.IsNullOrWhiteSpace(ProjectPaths.LastDataLayoutWarning))
			{
				AppLogger.Warn("app.startup", ProjectPaths.LastDataLayoutWarning);
				splash?.SetDetail(ProjectPaths.LastDataLayoutWarning);
			}
		}
		catch (Exception storageEx)
		{
			AppLogger.Error("app.startup", "Unable to prepare writable local application storage.", storageEx);
			DarkMessageBox.Show(
				splash,
				"Storage setup failed",
				"Hidden could not create a writable local data folder. Check free space and permissions for your Windows profile, then restart Hidden.\n\n"
				+ storageEx.Message,
				"Exit");
			RequestShutdown(1);
			return;
		}


		eagerMainTask = BeginEagerMainWindowCreationAsync();


		var dbConfigured = TryLoadDatabaseConfig();
		var dbReachable = false;
		if (!OfflineSessionPolicy.IsLocalOnlyMode && dbConfigured && SupabaseApiService.Instance.IsConfigured)
		{
			splash?.SetStatus("Connecting to account services...");
			splash?.SetDetail("Checking cloud availability");
			dbReachable = await SupabaseApiService.Instance.CheckReachableAsync(startupToken);
			startupToken.ThrowIfCancellationRequested();
		}


		var isVelopackInstalled = false;
		var automaticUpdatesEnabled = UserPreferencesService.Instance.EnableAutomaticUpdates;
		try
		{
			if (IsDevelopmentInstance)
			{


				AppLogger.Info("app.startup", "Velopack update check skipped for development instance.");
			}
			else
			{
				var veloSource = new Velopack.Sources.GithubSource("https://github.com/mar1ontop/hidden-desktop", null, false);
				var veloMgr = new Velopack.UpdateManager(veloSource);
				isVelopackInstalled = veloMgr.IsInstalled;
				if (!isVelopackInstalled)
				{
					AppLogger.Info("app.startup", "Velopack update check skipped: not a packaged install.");
				}
				else if (!automaticUpdatesEnabled)
				{
					AppLogger.Info("app.startup", "Velopack update check skipped: automatic updates disabled in settings.");
				}
				else
				{
					splash?.SetStatus("Checking for updates...");
					splash?.SetDetail("Connecting to update server");
					var veloUpdate = await veloMgr.CheckForUpdatesAsync();
					if (veloUpdate != null)
					{
						AppLogger.Info("app.startup", $"Velopack update found: {veloUpdate.TargetFullRelease?.Version}");
						splash?.SetStatus($"Downloading update v{veloUpdate.TargetFullRelease?.Version}...");
						splash?.SetDetail("Hidden will restart automatically when ready");
						splash?.SetProgress(30);
						await veloMgr.DownloadUpdatesAsync(veloUpdate, p => InvokeOnSplash(splash, s => s.SetProgress(30 + p * 0.65)));
						startupToken.ThrowIfCancellationRequested();
						splash?.SetProgress(100);
						splash?.SetStatus("Update ready — restarting...");
						splash?.SetDetail("See you in a second!");
						await Task.Delay(800);
						veloMgr.ApplyUpdatesAndRestart(veloUpdate, e.Args);
						return;
					}
				}
			}
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Velopack update check skipped due to error.", ex);
		}


		var pythonRuntimeAvailable = false;
		try
		{
			if (!await NodeBootstrapService.IsNodeAvailableAsync(startupToken))
			{
				splash?.SetStatus("First-time setup: preparing Node.js runtime...");
				splash?.SetDetail("Ensuring Node.js is available for anime sources...");
				splash?.SetProgress(2);
				var nodeSetup = await NodeBootstrapService.EnsureNodeAvailableAsync(
					(pct, msg) => InvokeOnSplash(splash, s => { s.SetDetail(msg); }),
					startupToken,
					availabilityAlreadyChecked: true);
				if (!nodeSetup.Success)
				{
					var choice = DarkMessageBox.Show(
						splash,
						"Node.js setup unavailable",
						$"{nodeSetup.Error ?? "The Node.js runtime could not be prepared."}\n\n"
						+ "Hidden can still open, but some anime-source and playback features may be unavailable.",
						"Continue limited", "Exit");
					if (!string.Equals(choice, "Continue limited", StringComparison.Ordinal))
					{
						RequestShutdown();
						return;
					}
				}
			}

			var venvRoot = ProjectPaths.ResolveRepoRoot();
			pythonRuntimeAvailable = VenvBootstrapService.VenvExists(venvRoot);
			while (!pythonRuntimeAvailable)
			{
				AppLogger.Info("app.startup", "No usable bundled Python runtime found — starting bootstrap repair.");
				splash?.SetStatus("First-time setup: preparing Python runtime...");
				splash?.SetDetail("This only happens once. Future updates are fast.");
				splash?.SetProgress(5);

				var (ok, err) = await VenvBootstrapService.DownloadAndExtractAsync(
					venvRoot,
					(pct, msg) => InvokeOnSplash(splash, s => { s.SetProgress(pct); s.SetDetail(msg); }),
					startupToken);
				startupToken.ThrowIfCancellationRequested();
				pythonRuntimeAvailable = ok && VenvBootstrapService.VenvExists(venvRoot);
				if (pythonRuntimeAvailable)
				{
					splash?.SetProgress(8);
					splash?.SetStatus("Python runtime ready");
					splash?.SetDetail("Checking and installing packages if needed");
					PythonScraperService.SharedInstance.ReinitializePython();
					break;
				}

				var setupError = string.IsNullOrWhiteSpace(err)
					? "The downloaded Python runtime could not be verified."
					: err;
				AppLogger.Error("app.startup", $"Python runtime bootstrap failed: {setupError}");
				var choice = DarkMessageBox.Show(
					splash,
					"Python setup unavailable",
					$"{setupError}\n\nRetry setup after checking your internet connection, firewall, and free disk space. "
					+ "You can also continue with local/offline features; online manga sources will remain unavailable until setup succeeds.",
					"Retry setup", "Continue limited");
				if (!string.Equals(choice, "Retry setup", StringComparison.Ordinal))
				{
					break;
				}
			}
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Runtime bootstrap skipped due to error.", ex);
			pythonRuntimeAvailable = VenvBootstrapService.VenvExists(ProjectPaths.ResolveRepoRoot());
		}

		if (!pythonRuntimeAvailable)
		{
			AppLogger.Warn("app.startup", "Python runtime remains unavailable; skipping dependency checks and continuing in limited mode.");
			InvokeOnSplash(splash, s =>
			{
				s.SetStatus("Python runtime unavailable");
				s.SetDetail("Online manga sources are unavailable until first-time setup is repaired.");
			});
		}
		else
		{
		try
		{
			InvokeOnSplash(splash, s =>
			{
				s.SetStatus("Preparing Python environment...");
				s.SetDetail("Verifying scraper dependencies");
			});
			var repoRoot = ProjectPaths.ResolveRepoRoot();
			
			bool environmentReady = false;
			while (!environmentReady)
			{
				ThrowIfStartupCancelled(startupToken);
				var reqCheck = await PythonRequirementsService.CheckAsync(repoRoot, startupToken);
				AppLogger.Info("app.startup", $"Requirements check: runtimeAvailable={reqCheck.PythonFound}, requirementsMet={reqCheck.RequirementsMet}, missing='{reqCheck.MissingPackages}'");
				if (!reqCheck.PythonFound)
				{


					AppLogger.Warn("app.startup", "The portable Python runtime disappeared before dependency verification; continuing in limited mode.");
					if (splash is not null)
					{
						DarkMessageBox.Show(
							splash,
							"Python runtime unavailable",
							"Hidden's checked Python runtime is no longer available. Restart Hidden and choose 'Retry setup' to repair it. "
							+ "The app can continue with local/offline features for now.",
							"Continue limited");
					}
					environmentReady = true;
				}
				else if (!reqCheck.RequirementsMet)
				{
					if (splash is null)
					{
						AppLogger.Warn("app.startup", $"Missing Python packages ({reqCheck.MissingPackages}) and splash unavailable; continuing with limited functionality.");
						environmentReady = true;
						continue;
					}


					InvokeOnSplash(splash, s =>
					{
						s.SetStatus("Installing Python packages...");
						s.SetDetail($"Auto-installing: {reqCheck.MissingPackages} (python: {Path.GetFileName(reqCheck.PythonPath)})");
					});

					var (installed, installError) = await PythonRequirementsService.InstallRequirementsDetailedAsync(
						reqCheck.PythonPath,
						repoRoot,
						msg2 => InvokeOnSplash(splash, s => s.SetDetail(msg2)),
						startupToken);

					if (installed)
					{
						environmentReady = true;
						InvokeOnSplash(splash, s => s.SetDetail("Python packages installed successfully."));
					}
					else
					{
						var failureDetail = string.IsNullOrWhiteSpace(installError)
							? "Some packages failed to install."
							: $"Some packages failed to install:\n\n{installError}";
						var retryChoice = await splash.PromptSetupAsync(
							"Install Failed",
							$"{failureDetail}\n\nClick 'Retry Install' to try again automatically, or 'Check Again' to continue with limited functionality.",
							"Retry Install",
							showRetry: true);
						EnsureStartupContinuesAfterSplashPrompt(splash, retryChoice, startupToken);

						if (!retryChoice)
						{

							environmentReady = true;
						}

					}
				}
				else
				{
					environmentReady = true;
				}
			}
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Python requirements check skipped due to error.", ex);
		}
		}


		bool suppressUpdates = !UserPreferencesService.Instance.EnableAutomaticUpdates;
		Task<ReleaseUpdateService.UpdateCheckResult>? updateCheckTask = (isVelopackInstalled || suppressUpdates)
			? null
			: ReleaseUpdateService.CheckForUpdateAsync(startupToken);
		_updateCheckTask = updateCheckTask;

		var fastStartup = UserPreferencesService.Instance.EnableFastStartup;
		var extendedWarmup = UserPreferencesService.Instance.EnableExtendedSplashWarmup && !fastStartup;
		startupToken.ThrowIfCancellationRequested();
		var preloaded = await WarmupAsync(splash, extendedWarmup, fastStartup, startupToken);
		startupToken.ThrowIfCancellationRequested();
		MainWindow? eagerMain = null;
		if (eagerMainTask is not null)
		{
			try
			{
				eagerMain = await eagerMainTask;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception mainEx)
			{
				AppLogger.Error("app.startup", "Eager MainWindow creation failed; will retry at handoff.", mainEx);
			}
		}

		if (eagerMain is not null && preloaded is { Count: > 0 })
		{
			eagerMain.PreloadedHomeData = preloaded;
			BeginHiddenMainWindowWarmup(eagerMain);
		}
		var updateCheck = updateCheckTask is null
			? new ReleaseUpdateService.UpdateCheckResult()
			: await updateCheckTask;
		startupToken.ThrowIfCancellationRequested();
		if (updateCheck.IsUpdateAvailable)
		{
			AppLogger.Info("app.startup", $"Update available detected: {updateCheck.LatestVersion}.");
			splash?.SetStatus($"Update available: v{updateCheck.LatestVersion}");
			splash?.SetDetail("Finishing startup. An update prompt will appear next.");
			splash?.SetProgress(100);
		}


		await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);


		var savedSession = await Task.Run(() => SessionPersistenceService.TryLoad());
		var savedSessionUsername = savedSession?.Username;

		var savedRememberToken = savedSession?.RememberToken;

		bool isLoggedIn = false;
		bool pendingPasswordReset = false;
		string? pendingResetUserId = null;
		string? pendingResetAuthToken = null;


		if (dbReachable && !string.IsNullOrWhiteSpace(savedRememberToken))
		{
			splash?.SetStatus($"Signing in as {savedSessionUsername ?? "your account"}...");
			splash?.SetDetail("Restoring saved sign-in");
			var (success, userId, resetUsername, _, requiresReset, resetToken, errorCode, rememberToken) =
				await SupabaseApiService.Instance.LoginWithRememberTokenAsync(savedRememberToken);
			startupToken.ThrowIfCancellationRequested();
			if (success)
			{
				AppLogger.Info("app.startup", "Remember-token auto-login successful.");
				isLoggedIn = true;

				UserPreferencesService.Instance.PreferOfflineBrowse = false;


				_cloudRestoreTask = SupabaseApiService.Instance.RestoreCloudUserDataAsync(startupToken)
					.ContinueWith(static task =>
					{
						if (task.IsFaulted)
						{
							AppLogger.Warn("app.startup", $"Cloud restore task faulted: {task.Exception?.GetBaseException().Message}");
						}
					}, TaskContinuationOptions.ExecuteSynchronously);
				_ = SupabaseApiService.Instance.WarmCurrentUserProfileAsync(startupToken)
					.ContinueWith(static task =>
					{
						if (task.IsFaulted)
						{
							AppLogger.Warn("app.startup", $"Profile warmup task faulted: {task.Exception?.GetBaseException().Message}");
						}
					}, TaskContinuationOptions.ExecuteSynchronously);
				PersistStartupSession(savedSessionUsername, rememberToken ?? savedRememberToken);
				savedSessionUsername = SupabaseApiService.Instance.CurrentUsername ?? savedSessionUsername;
			}
			else if (string.Equals(errorCode, "remember_expired", StringComparison.OrdinalIgnoreCase))
			{
				SessionPersistenceService.Clear();
				savedSessionUsername = null;
				savedRememberToken = null;
			}
			else if (requiresReset && !string.IsNullOrEmpty(userId))
			{
				pendingPasswordReset = true;
				pendingResetUserId = userId;
				pendingResetAuthToken = resetToken;
				savedSessionUsername = resetUsername ?? savedSessionUsername;
			}
			else if (string.Equals(errorCode, "network_error", StringComparison.OrdinalIgnoreCase))
			{
				AppLogger.Warn("app.startup", "Remember-token auto-login hit a network error; user will sign in manually.");
			}
		}

		ThrowIfStartupCancelled(startupToken);


		splashHandoff = true;
		startupToken.ThrowIfCancellationRequested();
		using (PerfTelemetry.Track("startup.handoff.ms"))
		{


		if (eagerMain is not null)
		{
			try
			{
				eagerMain.Visibility = Visibility.Hidden;
				eagerMain.ShowInTaskbar = false;
				eagerMain.IsHitTestVisible = false;

			}
			catch { }
		}

		if (!isLoggedIn && (OfflineSessionPolicy.IsLocalOnlyMode ||
		                     (UserPreferencesService.Instance.PreferOfflineBrowse && !pendingPasswordReset)))
		{
			AppLogger.Info(
				"app.startup",
				OfflineSessionPolicy.IsLocalOnlyMode
					? "Local-only data mode set — skipping cloud account login while sources remain available."
					: "PreferOfflineBrowse set — skipping login and continuing offline.");
		}
		else if (!isLoggedIn)
		{
			var loginWindow = new LoginWindow();
			loginWindow.ApiReachable = dbReachable;
			if (!string.IsNullOrEmpty(savedSessionUsername))
			{
				loginWindow.UsernameTextBox.Text = savedSessionUsername;
			}
			var resetUsername = savedSessionUsername
			                    ?? SupabaseApiService.Instance.CurrentUsername;
			if (pendingPasswordReset && pendingResetUserId is not null && !string.IsNullOrEmpty(resetUsername))
			{
				loginWindow.BeginPasswordReset(pendingResetUserId, resetUsername, pendingResetAuthToken);
			}


			await CloseSplashForNextWindowAsync(splash);
			MainWindow = loginWindow;
			_ = loginWindow.ShowDialog();
			if (loginWindow.Authenticated)
			{
				isLoggedIn = true;

				UserPreferencesService.Instance.PreferOfflineBrowse = false;
			}
			else if (loginWindow.SkippedLogin)
			{
				AppLogger.Info("app.startup", "User continued offline from login.");
			}
			else
			{
				AppLogger.Info("app.startup", "Login window closed without auth or skip. Continuing offline.");
			}
		}

		if (isLoggedIn && !OfflineSessionPolicy.IsLocalOnlyMode)
		{

			splash?.SetStatus("Syncing your preferences...");
			splash?.SetDetail("Almost ready");
			OfflineSyncQueue.Instance.RequestSyncIfReady();

			try
			{
				await UserPreferencesService.Instance.SyncWithCloudAsync();


				UserPreferencesService.Instance.PreferOfflineBrowse = false;


				var syncedPreset = UserPreferencesService.Instance.ThemePreset ?? "default";


				if (string.Equals(BuildAppliedThemeSignature(), _earlyAppliedThemeSignature, StringComparison.Ordinal))
				{
					AppLogger.Info("app.startup", "Theme unchanged after cloud sync; skipping redundant re-apply.");
				}
				else if (syncedPreset == "custom")
				{
					ThemeService.ApplyCustomTheme(UserPreferencesService.Instance.CustomThemeHue, UserPreferencesService.Instance.CustomThemeSaturation);
					_earlyAppliedThemeSignature = BuildAppliedThemeSignature();
				}
				else
				{
					ThemeService.ApplyTheme(syncedPreset, UserPreferencesService.Instance.AccentColor);
					_earlyAppliedThemeSignature = BuildAppliedThemeSignature();
				}
			}
			catch (Exception syncEx)
			{
				AppLogger.Error("app.startup", "Cloud preference sync or theme reapply failed; continuing with local settings.", syncEx);
			}
		}

		MainWindow main;
		if (eagerMain is not null)
		{
			main = eagerMain;
		}
		else
		{
			InitializeMainWindowResources();
			main = new MainWindow();
		}
		_trackedMainWindow = main;
		if (preloaded is not null)
		{
			main.PreloadedHomeData = preloaded;
		}

		ThrowIfStartupCancelled(startupToken);

		if (!IsTestMode)
		{

			await CloseSplashForNextWindowAsync(splash);

			MainWindow = main;
			ShutdownMode = ShutdownMode.OnMainWindowClose;


			main.WindowStartupLocation = WindowStartupLocation.Manual;
			main.ShowInTaskbar = true;
			main.IsHitTestVisible = true;
			main.Opacity = 1;
			main.Visibility = Visibility.Visible;
			main.WindowState = WindowState.Maximized;

			if (!main.IsVisible)
			{
				main.Show();
			}


			if (main.WindowState == WindowState.Normal)
			{
				var screenWidth = SystemParameters.PrimaryScreenWidth;
				var screenHeight = SystemParameters.PrimaryScreenHeight;
				double w = double.IsNaN(main.Width) || main.Width <= 0 ? 1280 : main.Width;
				double h = double.IsNaN(main.Height) || main.Height <= 0 ? 800 : main.Height;
				main.Left = Math.Max(0, (screenWidth - w) / 2);
				main.Top = Math.Max(0, (screenHeight - h) / 2);
			}

			main.Activate();
			main.Focus();
		}
		else
		{
			await CloseSplashForNextWindowAsync(splash);
			ShutdownMode = ShutdownMode.OnExplicitShutdown;
		}

		_startupHandoffComplete = true;

		if (updateCheck.IsUpdateAvailable && UserPreferencesService.Instance.EnableAutomaticUpdates)
		{
			_ = Dispatcher.BeginInvoke(new Action(() => PromptForStartupUpdate(updateCheck)), DispatcherPriority.Background);
		}

		AppLogger.Info("app.startup", $"Startup complete. {PerfTelemetry.SnapshotInline("startup.themes.ms", "startup.splash.create.ms", "startup.mainwindow.eager.ms", "startup.warmup.ms", "startup.handoff.ms", "startup.mainwindow.loaded.ms")}");
		}
	}

	protected override void OnExit(ExitEventArgs e)
	{
		AppLogger.Info("app.exit", "Application exit requested.");
		ApplicationExitRequested = true;
		_startupAborted = true;

		_startupCts?.Cancel();
		_activationListenerCts?.Cancel();


		WaitForExitTask(_activationListenerTask, "activation listener");
		WaitForExitTask(_updateCheckTask, "update check");
		WaitForExitTask(_cloudRestoreTask, "cloud restore");
		DrainOutboxOnExit("read-history delete", () => ReadHistoryDeleteOutbox.WaitForPendingAsync(TimeSpan.FromSeconds(2)));
		DrainOutboxOnExit("bookmark sync", () => BookmarkSyncOutbox.WaitForPendingAsync(TimeSpan.FromSeconds(2)));

		_trackedMainWindow = null;

		try
		{
			ReadingProgressService.ShutdownIfInitialized();
			WatchingProgressService.ShutdownIfInitialized();
			UserPreferencesService.Instance.SaveImmediately();
			UserPreferencesService.Instance.Shutdown();
		}
		catch (Exception ex)
		{

			AppLogger.Error("app.exit", "Prefs save/shutdown during exit failed.", ex);
		}

		_startupCts?.Dispose();
		_startupCts = null;
		_startupTask = null;
		_updateCheckTask = null;
		_cloudRestoreTask = null;
		_activationListenerTask = null;

		_activationListenerCts?.Dispose();
		_activationListenerCts = null;

		if (_ownsSingleInstanceMutex)
		{
			try
			{
				_singleInstanceMutex?.ReleaseMutex();
			}
			catch (Exception ex)
			{
				AppLogger.Error("app.exit", "Mutex release failed during exit (may already be abandoned).", ex);
			}
		}

		try { _singleInstanceMutex?.Dispose(); } catch { }
		_singleInstanceMutex = null;
		_ownsSingleInstanceMutex = false;


		try { OfflineDownloadQueue.Instance.Shutdown(); } catch (Exception ex) { AppLogger.Error("app.exit", "Offline download queue shutdown error.", ex); }
		try { ReadingProgressService.ShutdownIfInitialized(); } catch (Exception ex) { AppLogger.Error("app.exit", "Reading progress shutdown error.", ex); }
		try { WatchingProgressService.ShutdownIfInitialized(); } catch (Exception ex) { AppLogger.Error("app.exit", "Watching progress shutdown error.", ex); }
		try { PythonScraperService.ShutdownSharedBridge(); } catch (Exception ex) { AppLogger.Error("app.exit", "Scraper bridge shutdown error.", ex); }
		try { ImageCacheService.Instance.Dispose(); } catch (Exception ex) { AppLogger.Error("app.exit", "Image cache dispose error.", ex); }
		try { DiscordRichPresenceService.Instance.Dispose(); } catch (Exception ex) { AppLogger.Error("app.exit", "Discord presence dispose error.", ex); }
		try { ConnectivityService.Shutdown(); } catch (Exception ex) { AppLogger.Error("app.exit", "Connectivity shutdown error.", ex); }
		try { VenvBootstrapService.Shutdown(); } catch (Exception ex) { AppLogger.Error("app.exit", "Venv bootstrap shutdown error.", ex); }
		try { ReleaseUpdateService.Shutdown(); } catch (Exception ex) { AppLogger.Error("app.exit", "Release update shutdown error.", ex); }
		try { NewChapterNotificationService.Instance.Shutdown(); } catch (Exception ex) { AppLogger.Error("app.exit", "New chapter notification shutdown error.", ex); }

		base.OnExit(e);
	}

	private void PromptForStartupUpdate(ReleaseUpdateService.UpdateCheckResult updateCheck)
	{
		if (!updateCheck.IsUpdateAvailable)
		{
			return;
		}

		var header = updateCheck.IsMandatory ? "Required Update Available" : "Update Available";
		var details = string.IsNullOrWhiteSpace(updateCheck.ReleaseNotesUrl)
			? string.Empty
			: $"\n\nRelease notes: {updateCheck.ReleaseNotesUrl}";
		var message = updateCheck.IsMandatory
			? $"A required Hidden update is available.\nCurrent: {updateCheck.CurrentVersion}\nLatest: {updateCheck.LatestVersion}\n\nOpen the download page now?{details}"
			: $"A new Hidden update is available.\nCurrent: {updateCheck.CurrentVersion}\nLatest: {updateCheck.LatestVersion}\n\nOpen the download page now?{details}";

		var result = DarkMessageBox.Show(GetMessageBoxOwner(), header, message, "Yes", "No");
		if (result == "Yes")
		{
			_ = Task.Run(() => ReleaseUpdateService.TryOpenDownloadUrl(updateCheck.DownloadUrl))
				.ContinueWith(static t =>
				{
					if (t.IsFaulted)
					{
						AppLogger.Error("app.update", "Failed to open update download URL.", t.Exception?.GetBaseException());
					}
				}, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
			if (updateCheck.IsMandatory)
			{
				RequestShutdown();
			}

			return;
		}

		if (updateCheck.IsMandatory)
		{
			DarkMessageBox.Show(GetMessageBoxOwner(), "Update Required",
				"This build is no longer supported. Please install the latest release.", "OK");
			RequestShutdown();
		}
	}

	private static Window? GetMessageBoxOwner()
	{
		var owner = Current?.MainWindow;
		if (owner != null && owner.IsLoaded)
			return owner;

		var loaded = Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded);
		if (loaded != null)
			return loaded;

		return null;
	}

	private static string GetUserFacingErrorMessage(Exception ex)
	{
		if (ex is System.Windows.Markup.XamlParseException xamlEx && xamlEx.LineNumber > 0)
		{
			return $"A startup component could not be loaded. Line {xamlEx.LineNumber}, position {xamlEx.LinePosition}.";
		}

		var userMessage = UiCopy.SanitizeDetail(ex.Message);
		return string.IsNullOrWhiteSpace(userMessage)
			? "An unexpected error occurred."
			: userMessage;
	}

	private bool TryAcquireSingleInstance()
	{
		try
		{
			_singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, createdNew: out var createdNew);
			_ownsSingleInstanceMutex = createdNew;

			if (!createdNew)
			{
				_singleInstanceMutex.Dispose();
				_singleInstanceMutex = null;
			}

			return createdNew;
		}
		catch (AbandonedMutexException ex)
		{

			AppLogger.Warn("app.startup", "Acquired abandoned single-instance mutex (previous instance crashed without cleanup).");

			_singleInstanceMutex = ex.Mutex;
			_ownsSingleInstanceMutex = true;
			return true;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Single-instance mutex acquisition failed; refusing duplicate startup.", ex);

			try { _singleInstanceMutex?.Dispose(); } catch { }
			_singleInstanceMutex = null;
			_ownsSingleInstanceMutex = false;
			return false;
		}
	}

	private static void TrySignalExistingInstance()
	{
		try
		{
			using var client = new NamedPipeClientStream(".", ActivationPipeName, PipeDirection.Out);
			client.Connect(350);
			using var writer = new StreamWriter(client) { AutoFlush = true };
			writer.WriteLine("restore");
		}
		catch
		{

		}
	}

	private static bool WaitForExistingInstanceWindow(TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		var nextSignalAt = DateTime.MinValue;
		while (DateTime.UtcNow < deadline)
		{
			if (TryFindRestorableInstanceWindow(out _))
			{
				return true;
			}

			if (DateTime.UtcNow >= nextSignalAt)
			{
				TrySignalExistingInstance();
				nextSignalAt = DateTime.UtcNow.AddMilliseconds(400);
			}

			Thread.Sleep(80);
		}

		TrySignalExistingInstance();
		return TryFindRestorableInstanceWindow(out _) || TryFindRunningPeerInstance();
	}

	private static bool TryFindRunningPeerInstance()
	{
		var currentPid = Environment.ProcessId;
		var processes = Process.GetProcessesByName(SingleInstanceProcessName);
		try
		{
			foreach (var process in processes)
			{
				try
				{
					if (!process.HasExited && process.Id != currentPid && IsSameInstanceScope(process))
					{
						return true;
					}
				}
				catch
				{
				}
			}
			return false;
		}
		finally
		{
			foreach (var p in processes)
			{
				try { p.Dispose(); } catch { }
			}
		}
	}

	private static bool TryFindRestorableInstanceWindow(out IntPtr windowHandle)
	{
		windowHandle = IntPtr.Zero;
		var currentPid = Environment.ProcessId;
		var processes = Process.GetProcessesByName(SingleInstanceProcessName);
		try
		{
			foreach (var process in processes)
			{
				try
				{
					if (process.HasExited || process.Id == currentPid || !IsSameInstanceScope(process))
					{
						continue;
					}

					process.Refresh();
					if (process.MainWindowHandle != IntPtr.Zero)
					{
						windowHandle = process.MainWindowHandle;
						return true;
					}
				}
				catch
				{
				}
			}
			return false;
		}
		finally
		{
			foreach (var p in processes)
			{
				try { p.Dispose(); } catch { }
			}
		}
	}

	private static bool IsRunningFromSourceCheckout()
	{
		try
		{
			for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
			{
				var gitMetadataPath = Path.Combine(directory.FullName, ".git");
				if (Directory.Exists(gitMetadataPath) || File.Exists(gitMetadataPath))
				{
					return true;
				}
			}
		}
		catch
		{
		}

		return false;
	}

	private static bool IsSameInstanceScope(Process process)
	{
		if (!IsDevelopmentInstance)
		{
			return true;
		}

		try
		{
			var processDirectory = Path.GetDirectoryName(process.MainModule?.FileName);
			return !string.IsNullOrWhiteSpace(processDirectory)
				&& string.Equals(
					Path.GetFullPath(processDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
					Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
					StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private MainWindow? ResolveActivationMainWindow()
	{
		if (MainWindow is MainWindow activeMainWindow)
		{
			return activeMainWindow;
		}

		if (_trackedMainWindow is not null)
		{
			return _trackedMainWindow;
		}

		foreach (Window window in Windows)
		{
			if (window is MainWindow candidate)
			{
				return candidate;
			}
		}

		return null;
	}

	private void StartActivationListener()
	{
		_activationListenerCts = new CancellationTokenSource();
		AppLogger.Info("app.startup", "Starting single-instance activation pipe listener.");
		var listenerTask = Task.Run(() => ListenForActivationAsync(_activationListenerCts.Token));
		_activationListenerTask = listenerTask;
		_ = listenerTask.ContinueWith(static t =>
			{
				if (t.IsFaulted)
				{
					AppLogger.Error("app.activation", "Activation listener task faulted.", t.Exception?.GetBaseException());
				}
			}, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
	}

	private static void DrainOutboxOnExit(string name, Func<Task> drain)
	{
		try
		{
			drain().Wait(TimeSpan.FromSeconds(2.5));
		}
		catch (AggregateException ex)
		{
			AppLogger.Warn("app.exit", $"{name} outbox did not finish cleanly: {ex.GetBaseException().Message}");
		}
		catch (Exception ex)
		{
			AppLogger.Warn("app.exit", $"{name} outbox drain failed: {ex.Message}");
		}
	}

	private static void WaitForExitTask(Task? task, string name)
	{
		if (task is null || task.IsCompleted)
		{
			return;
		}

		try
		{
			task.Wait(TimeSpan.FromMilliseconds(750));
		}
		catch (AggregateException ex)
		{
			AppLogger.Warn("app.exit", $"{name} did not finish cleanly: {ex.GetBaseException().Message}");
		}
		catch (Exception ex)
		{
			AppLogger.Warn("app.exit", $"{name} drain failed: {ex.Message}");
		}
	}

	private async Task ListenForActivationAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			NamedPipeServerStream? server = null;
			try
			{
				server = new NamedPipeServerStream(
					ActivationPipeName,
					PipeDirection.In,
					1,
					PipeTransmissionMode.Byte,
					PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

				var command = await ReadActivationCommandAsync(server, cancellationToken).ConfigureAwait(false);
				if (!string.Equals(command, "restore", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				if (cancellationToken.IsCancellationRequested
				    || Dispatcher.HasShutdownStarted
				    || !_startupHandoffComplete)
				{
					continue;
				}

				try
				{
					await Dispatcher.InvokeAsync(() =>
					{
						if (cancellationToken.IsCancellationRequested
						    || Dispatcher.HasShutdownStarted
						    || !_startupHandoffComplete)
						{
							return;
						}

						if (ResolveActivationMainWindow() is MainWindow mainWindow)
						{
							mainWindow.RestoreFromActivationRequest();
							return;
						}

						if (Current.MainWindow is Window window)
						{
							window.Show();
							window.WindowState = WindowState.Normal;
							window.Activate();
						}
					}, DispatcherPriority.Send);
				}
				catch (TaskCanceledException)
				{
					break;
				}
				catch (InvalidOperationException)
				{
					break;
				}
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch
			{

			}
			finally
			{
				server?.Dispose();
			}
		}
	}

	internal static async Task<string?> ReadActivationCommandAsync(
		Stream stream,
		CancellationToken cancellationToken,
		TimeSpan? commandTimeout = null)
	{
		ArgumentNullException.ThrowIfNull(stream);

		using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeoutCts.CancelAfter(commandTimeout ?? ActivationCommandReadTimeout);

		try
		{
			var buffer = new byte[MaxActivationCommandBytes + 1];
			var commandLength = 0;
			while (commandLength < buffer.Length)
			{
				var read = await stream
					.ReadAsync(buffer.AsMemory(commandLength), timeoutCts.Token)
					.ConfigureAwait(false);
				if (read == 0)
				{
					break;
				}

				var readEnd = commandLength + read;
				for (var index = commandLength; index < readEnd; index++)
				{
					if (buffer[index] == (byte)'\n')
					{
						commandLength = index;
						goto DecodeCommand;
					}
				}

				commandLength = readEnd;
			}

			if (commandLength > MaxActivationCommandBytes)
			{
				return null;
			}

		DecodeCommand:
			if (commandLength > 0 && buffer[commandLength - 1] == (byte)'\r')
			{
				commandLength--;
			}

			return Encoding.UTF8.GetString(buffer, 0, commandLength);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{


			return null;
		}
	}

	private static void ApplyRenderModeFromPreferences()
	{
		var hw = UserPreferencesService.Instance.EnableHardwareAcceleration;
		AppLogger.Info("app.startup", $"Applying render mode preference: hardwareAcceleration={hw}");
		var result = GraphicsAccelerationService.ApplyProcessRenderMode(hw);
		AppLogger.Info("app.startup", $"Render mode applied: {result.Detail}");
	}


	private static void PersistStartupSession(string? fallbackUsername, string? rememberToken)
	{
		var username = SupabaseApiService.Instance.CurrentUsername ?? fallbackUsername;
		if (string.IsNullOrWhiteSpace(username))
		{
			return;
		}


		SessionPersistenceService.Save(username, password: null, rememberToken, rememberMe: true);
	}

	private static bool TryLoadDatabaseConfig()
	{
		var defaultSupabaseUrl = ProjectPaths.ResolveDefaultSupabaseUrl();
		try
		{
			var root = ProjectPaths.ResolveRepoRoot();
			var configPath = ProjectPaths.ConfigPath(root);
			if (!File.Exists(configPath))
			{
				AppLogger.Info("app.startup", "No config.json found for DB config. Creating default.");
				AtomicFileWriter.WriteTextAtomic(
					configPath,
					$"{{\"supabase_url\":\"{defaultSupabaseUrl}\",\"bookmark_collections\":[\"hidden\"]}}",
					createBackup: false);
				SupabaseApiService.Instance.Configure(defaultSupabaseUrl);
				return true;
			}

			if (!BoundedFileReader.TryReadUtf8Text(configPath, MaxDatabaseConfigBytes, out var json))
			{
				AppLogger.Warn("app.startup", "config.json could not be read within the startup size limit; database configuration was skipped.");
				return false;
			}
			using var doc = JsonDocument.Parse(json);
			var configRoot = doc.RootElement;

			if (configRoot.TryGetProperty("supabase_url", out var supabaseProp))
			{
				var url = supabaseProp.GetString();
				if (!string.IsNullOrWhiteSpace(url))
				{
					SupabaseApiService.Instance.Configure(url);
					return true;
				}
			}

			AppLogger.Info("app.startup", "No supabase_url found in config.json. Updating with default.");
			var dict = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json) ?? new();
			dict["supabase_url"] = defaultSupabaseUrl;
			AtomicFileWriter.WriteTextAtomic(
				configPath,
				System.Text.Json.JsonSerializer.Serialize(dict),
				createBackup: true);

			SupabaseApiService.Instance.Configure(defaultSupabaseUrl);
			return true;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Failed to load database config. Using default.", ex);
			SupabaseApiService.Instance.Configure(defaultSupabaseUrl);
			return true;
		}
	}

	private static async Task CloseSplashForNextWindowAsync(SplashWindow? splash)
	{
		if (splash is null)
		{
			return;
		}

		try
		{
			var closed = splash.WaitForClosedAsync();
			splash.CloseForHandoff();
			await closed.ConfigureAwait(true);
			await Dispatcher.Yield(DispatcherPriority.Render);
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Splash close-for-handoff failed.", ex);
		}
	}

	private static void BeginHiddenMainWindowWarmup(MainWindow main)
	{
		if (main.IsLoaded)
		{
			return;
		}

		try
		{
			main.WindowStartupLocation = WindowStartupLocation.Manual;
			main.WindowState = WindowState.Normal;
			main.Left = -12000;
			main.Top = -12000;
			// M8: warm layout at the real target bounds (primary-screen maximized
			// size) instead of the 1220x780 estimate, so handoff needs no re-layout.
			var warmupWidth = SystemParameters.WorkArea.Width;
			var warmupHeight = SystemParameters.WorkArea.Height;
			if (!double.IsFinite(warmupWidth) || warmupWidth < 1220)
			{
				warmupWidth = 1220;
			}
			if (!double.IsFinite(warmupHeight) || warmupHeight < 780)
			{
				warmupHeight = 780;
			}
			main.Width = Math.Max(warmupWidth, main.MinWidth);
			main.Height = Math.Max(warmupHeight, main.MinHeight);
			main.ShowInTaskbar = false;
			main.IsHitTestVisible = false;
			main.Visibility = Visibility.Hidden;
			main.Show();
			main.Visibility = Visibility.Hidden;
			main.ShowInTaskbar = false;
		}
		catch (Exception ex)
		{
			AppLogger.Error("app.startup", "Hidden MainWindow warmup show failed.", ex);
		}
	}

	private static async Task PreloadWarmupCoverArtAsync(
		SplashWindow? splash,
		Dictionary<string, HomePayload> preloaded,
		IReadOnlyList<string> warmupSourcePriority,
		WarmupProfile profile,
		CancellationToken token,
		int progressStart = 72,
		int progressSpan = 26)
	{
		var pressure = ImageCacheService.GetMemoryPressureLevel();
		var decodeBudget = profile.ImageDecodeCount;
		var decodeConcurrency = profile.ImageConcurrency;
		if (pressure >= MemoryPressureLevel.Critical)
		{
			decodeBudget = Math.Min(decodeBudget, 12);
			decodeConcurrency = 1;
		}
		else if (pressure >= MemoryPressureLevel.High)
		{
			decodeBudget = Math.Max(16, decodeBudget / 3);
			decodeConcurrency = Math.Max(2, decodeConcurrency / 3);
		}
		else if (pressure >= MemoryPressureLevel.Moderate)
		{
			decodeBudget = Math.Max(24, decodeBudget / 2);
			decodeConcurrency = Math.Max(3, decodeConcurrency / 2);
		}

		var imageUrls = BuildWarmupImageList(preloaded, warmupSourcePriority, fastStartup: false)
			.Take(decodeBudget)
			.ToList();

		if (imageUrls.Count == 0)
		{
			return;
		}

		using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(token);
		budgetCts.CancelAfter(profile.ImageBudget);
		var preloadToken = budgetCts.Token;

		using var gate = new SemaphoreSlim(decodeConcurrency, decodeConcurrency);
		var completed = 0;
		var total = imageUrls.Count;

		var preloadTasks = imageUrls.Select(async url =>
		{
			try
			{
				await gate.WaitAsync(preloadToken);
			}
			catch
			{
				return;
			}

			try
			{
				if (ImageCacheService.GetMemoryPressureLevel() >= MemoryPressureLevel.Critical)
				{
					return;
				}

				var coverBitmap = await ImageCacheService.Instance.GetBitmapAsync(
					url,
					DashboardCardFactory.HeroCoverDecodePixelWidth,
					preloadToken);
				if (coverBitmap is not null)
				{
					Nf10.Desktop.MainWindow.PrimeCoverBitmapCache(
						url,
						coverBitmap,
						DashboardCardFactory.HeroCoverDecodePixelWidth);
				}

				// H4: decode once at the larger width. TryGetCachedCoverBitmapCompatible
				// reuses larger decodes for smaller requests, so the second 128px pass
				// was pure duplicate work. Keep the small decode only as a fallback
				// when the large one fails.
				if (coverBitmap is null
					&& ImageCacheService.GetMemoryPressureLevel() < MemoryPressureLevel.Moderate
					&& DashboardCardFactory.LatestThumbCoverDecodePixelWidth !=
						DashboardCardFactory.HeroCoverDecodePixelWidth)
				{
					var thumbBitmap = await ImageCacheService.Instance.GetBitmapAsync(
						url,
						DashboardCardFactory.LatestThumbCoverDecodePixelWidth,
						preloadToken);
					if (thumbBitmap is not null)
					{
						Nf10.Desktop.MainWindow.PrimeCoverBitmapCache(
							url,
							thumbBitmap,
							DashboardCardFactory.LatestThumbCoverDecodePixelWidth);
					}
				}
			}
			catch (Exception)
			{
				AppLogger.Debug("app.startup", "Preload cover failed (best effort).");
			}
			finally
			{
				gate.Release();
				var done = Interlocked.Increment(ref completed);
				if (done % 7 == 0 || done == total)
				{
					var progress = progressStart + (int)(progressSpan * done / (double)total);
					var detail = $"Cover warmup {done}/{total}";
					InvokeOnSplash(splash, s =>
					{
						s.SetProgress(Math.Min(98, progress));
						s.SetDetail(detail);
					});
				}
			}
		}).ToArray();

		try
		{
			await Task.WhenAll(preloadTasks);
		}
		catch
		{
		}
	}

	private static Task<MainWindow?> BeginEagerMainWindowCreationAsync()
	{
		var tcs = new TaskCompletionSource<MainWindow?>(TaskCreationOptions.RunContinuationsAsynchronously);
		Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
		{
			try
			{
				using (PerfTelemetry.Track("startup.mainwindow.eager.ms"))
				{
					var app = (App)Current;
					app.InitializeMainWindowResources();
					var mainWindow = new MainWindow();
					app._trackedMainWindow = mainWindow;
					tcs.SetResult(mainWindow);
				}
			}
			catch (Exception ex)
			{
				AppLogger.Error("app.startup", "Eager MainWindow creation failed; will retry at handoff.", ex);
				tcs.SetResult(null);
			}
		});
		return tcs.Task;
	}

	private static void InvokeOnSplash(SplashWindow? splash, Action<SplashWindow> update)
	{
		if (splash is null || !splash.IsUserInteractive)
		{
			return;
		}

		var dispatcher = splash.Dispatcher;
		if (dispatcher.HasShutdownStarted)
		{
			return;
		}

		if (dispatcher.CheckAccess())
		{
			if (splash.IsUserInteractive)
			{
				update(splash);
			}

			return;
		}

		try
		{
			dispatcher.BeginInvoke(() =>
			{
				if (splash.IsUserInteractive)
				{
					update(splash);
				}
			});
		}
		catch (TaskCanceledException)
		{
		}
		catch (InvalidOperationException)
		{
		}
	}

	private static async Task<Dictionary<string, HomePayload>?> WarmupAsync(SplashWindow? splash, bool extendedWarmup, bool fastStartup, CancellationToken startupToken)
	{
		startupToken.ThrowIfCancellationRequested();
		using var warmupPerf = PerfTelemetry.Track("startup.warmup.ms");
		var startedAt = Stopwatch.StartNew();
		var profile = BuildBaseWarmupProfile();
		profile = AdjustWarmupProfileForMode(profile, extendedWarmup);

		if (fastStartup)
		{
			profile = AdjustWarmupProfileForFastStartup(profile);
			using var timeoutCtsFast = CancellationTokenSource.CreateLinkedTokenSource(startupToken);
			timeoutCtsFast.CancelAfter(profile.MaxDuration);
			var tokenFast = timeoutCtsFast.Token;
			try
			{
				splash?.SetStatus("Fast startup enabled");
				splash?.SetDetail("Skipping feed and cover preloads");
				splash?.SetProgress(16);

				_ = ImageCacheService.Instance;

				await Task.Run(() =>
				{
					var root = ProjectPaths.ResolveRepoRoot();
					ProjectPaths.EnsureDataLayout(root);
					_ = File.Exists(ProjectPaths.BookmarksPath(root));
					_ = File.Exists(ProjectPaths.ConfigPath(root));
				}, tokenFast);

				splash?.SetStatus("Finalizing interface");
				splash?.SetDetail("Warmup skipped for fast startup");
				splash?.SetProgress(100);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch
			{
			}

			await EnsureSplashMinimumDurationAsync(startedAt, profile, startupToken);
			return null;
		}

		var warmupSources = BuildWarmupSources(extendedWarmup);
		var warmupSourcePriority = BuildWarmupSourcePriority();
		using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(startupToken);
		timeoutCts.CancelAfter(profile.MaxDuration);
		var token = timeoutCts.Token;

		try
		{
			splash?.SetStatus("Initializing local cache and startup state");
			splash?.SetDetail($"Profile: {profile.Name} | CPU {profile.CpuCores} | RAM {profile.MemoryGb:0.#} GB");
			splash?.SetProgress(9);

			_ = ImageCacheService.Instance;

			await Task.Run(() =>
			{
				var root = ProjectPaths.ResolveRepoRoot();
				ProjectPaths.EnsureDataLayout(root);
				_ = File.Exists(ProjectPaths.BookmarksPath(root));
				_ = File.Exists(ProjectPaths.ConfigPath(root));
			}, token);

			splash?.SetProgress(17);
			splash?.SetStatus("Warming scraper bridge and source feeds");
			splash?.SetDetail($"Fetching startup feeds from {warmupSources.Length} sources...");
			splash?.SetProgress(25);

			var scraper = PythonScraperService.SharedInstance;
			using var feedBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(token);
			var feedToken = feedBudgetCts.Token;
			// Extended warmup may include every enabled adapter.  Starting them all at
			// once overwhelms the bridge, connection pool, and remote sources before the
			// splash budget can cancel them.  Keep the requested breadth, but admit only
			// a small number of actual network operations at a time.
			var feedGate = new SemaphoreSlim(GetWarmupFeedConcurrency(profile, extendedWarmup));
			var warmupTasks = warmupSources.ToDictionary(
				static source => source,
				source => WarmupHomeFeedAsync(scraper, source, feedGate, feedToken),
				StringComparer.OrdinalIgnoreCase);

			await WaitForSplashFeedWarmupBudgetAsync(warmupTasks, warmupSources, profile, feedToken);
			feedBudgetCts.Cancel();

			var feedResults = new List<WarmupFeedResult>();
			foreach (var pair in warmupTasks)
			{
				if (!pair.Value.IsCompleted)
				{
					continue;
				}

				try
				{
					feedResults.Add(await pair.Value);
				}
				catch
				{
				}
			}

			profile = AdaptWarmupProfile(profile, feedResults);
			var medianLatency = ComputeMedianFeedLatencyMs(feedResults);
			if (medianLatency > 0)
			{
				splash?.SetDetail($"Profile tuned: {profile.Name} | feed median {medianLatency:0} ms");
			}

			var preloaded = new Dictionary<string, HomePayload>(StringComparer.OrdinalIgnoreCase);
			foreach (var result in feedResults)
			{
				if (result.Payload is null)
				{
					continue;
				}

				var count = result.Payload.Updated.Count + result.Payload.Popular.Count;
				if (count > 0)
				{
					preloaded[result.Site] = result.Payload;
				}
			}

			if (preloaded.Count == 0)
			{
				splash?.SetStatus("Warmup finished without cached feeds. Continuing...");
				splash?.SetDetail("App will fetch data lazily after launch.");
				splash?.SetProgress(46);
				await EnsureSplashMinimumDurationAsync(startedAt, profile, startupToken);
				return null;
			}

			if (!extendedWarmup)
			{
				splash?.SetStatus("Preloading dashboard covers");
				splash?.SetDetail("Caching hero and latest thumbnails for a smoother home screen");
				splash?.SetProgress(72);

				var quickCoverBudget = profile with
				{
					ImageDecodeCount = Math.Max(28, profile.ImageDecodeCount / 2),
					ImageBudget = TimeSpan.FromSeconds(Math.Max(3, profile.ImageBudget.TotalSeconds * 0.55)),
				};
				await PreloadWarmupCoverArtAsync(
					splash,
					preloaded,
					warmupSourcePriority,
					quickCoverBudget,
					token);

				splash?.SetStatus("Finalizing interface");
				splash?.SetDetail($"Warmup ready: {preloaded.Count} source feeds cached.");
				splash?.SetProgress(100);
				await EnsureSplashMinimumDurationAsync(startedAt, profile, startupToken);
				return preloaded;
			}

			splash?.SetStatus("Preloading chapter lists for faster series open");
			splash?.SetDetail($"Target: {profile.SeriesPrefetchCount} series | Budget: {profile.SeriesBudget.TotalSeconds:0}s");
			splash?.SetProgress(46);

			HashSet<string> bookmarkedSeries = new(StringComparer.OrdinalIgnoreCase);
			try
			{
				var root = ProjectPaths.ResolveRepoRoot();
				var bookmarksPath = ProjectPaths.BookmarksPath(root);
				var bookmarks = await Task.Run(() =>
				{
					return BookmarkFileStorage.TryReadRows(bookmarksPath, out var parsed)
						? parsed
						: new List<MainWindow.BookmarkRow>();
				}, token);

				foreach (var bookmark in bookmarks)
				{
					if (!string.IsNullOrWhiteSpace(bookmark.Site) && !string.IsNullOrWhiteSpace(bookmark.Id))
					{
						bookmarkedSeries.Add($"{bookmark.Site}|{bookmark.Id}");
					}
				}
			}
			catch { }

			var seedSeries = BuildWarmupSeriesList(preloaded, warmupSourcePriority, bookmarkedSeries, fastStartup)
				.Take(profile.SeriesPrefetchCount)
				.ToList();

			if (seedSeries.Count > 0)
			{
				using var seriesBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(token);
				seriesBudgetCts.CancelAfter(profile.SeriesBudget);
				var seriesToken = seriesBudgetCts.Token;

				using var seriesGate = new SemaphoreSlim(profile.SeriesConcurrency, profile.SeriesConcurrency);
				var completedSeries = 0;

				var seriesTasks = seedSeries.Select(async seed =>
				{
					try
					{
						await seriesGate.WaitAsync(seriesToken);
					}
					catch
					{
						return;
					}

					try
					{
						var detailsWarm = scraper.GetMangaDetailsAsync(seed.Site, seed.MangaId, seriesToken);
						var chaptersWarm = scraper.GetChaptersAsync(seed.Site, seed.MangaId, seriesToken);
						await Task.WhenAll(detailsWarm, chaptersWarm);
					}
					catch (Exception)
					{
						AppLogger.Debug("app.startup", "Series prefetch failed (best effort).");
					}
					finally
					{
						seriesGate.Release();
						var done = Interlocked.Increment(ref completedSeries);
						if (done == seedSeries.Count || done % 3 == 0)
						{
							var progress = 46 + (int)(18d * done / seedSeries.Count);
							var detail = $"Series warmup {done}/{seedSeries.Count} | workers {profile.SeriesConcurrency}";
							InvokeOnSplash(splash, s =>
							{
								s.SetProgress(Math.Min(64, progress));
								s.SetDetail(detail);
							});
						}
					}
				}).ToArray();

				try
				{
					await Task.WhenAll(seriesTasks);
				}
				catch
				{
				}
			}

			splash?.SetStatus("Preloading cover art for a smoother dashboard");
			splash?.SetDetail($"Target: {profile.ImageDecodeCount} covers | workers {profile.ImageConcurrency}");
			splash?.SetProgress(64);

			await PreloadWarmupCoverArtAsync(
				splash,
				preloaded,
				warmupSourcePriority,
				profile,
				token,
				progressStart: 64,
				progressSpan: 34);

			splash?.SetStatus("Finalizing interface");
			splash?.SetDetail($"Warmup ready: {preloaded.Count} source feeds cached.");
			splash?.SetProgress(100);
			await EnsureSplashMinimumDurationAsync(startedAt, profile, startupToken);
			return preloaded;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch
		{
		}

		await EnsureSplashMinimumDurationAsync(startedAt, profile, startupToken);
		return null;
	}

	private static async Task<WarmupFeedResult> WarmupHomeFeedAsync(
		PythonScraperService scraper,
		string source,
		SemaphoreSlim gate,
		CancellationToken token)
	{
		var sw = Stopwatch.StartNew();
		var entered = false;
		try
		{
			await gate.WaitAsync(token);
			entered = true;
			var payload = await scraper.GetHomeAsync(source, token);
			return new WarmupFeedResult(source, payload, sw.Elapsed, Succeeded: true);
		}
		catch
		{
			return new WarmupFeedResult(source, null, sw.Elapsed, Succeeded: false);
		}
		finally
		{
			if (entered)
			{
				gate.Release();
			}
		}
	}

	private static int GetWarmupFeedConcurrency(WarmupProfile profile, bool extendedWarmup)
	{
		var baseline = Math.Clamp(profile.SeriesConcurrency + 1, 2, 6);
		return extendedWarmup ? Math.Min(8, baseline + 1) : baseline;
	}

	private static async Task WaitForSplashFeedWarmupBudgetAsync(
		IReadOnlyDictionary<string, Task<WarmupFeedResult>> warmupTasks,
		IReadOnlyList<string> warmupSources,
		WarmupProfile profile,
		CancellationToken token)
	{
		if (warmupTasks.Count == 0)
		{
			return;
		}

		var primarySource = warmupSources.FirstOrDefault();
		if (!string.IsNullOrWhiteSpace(primarySource) &&
			warmupTasks.TryGetValue(primarySource, out var primaryTask))
		{
			try
			{
				var primaryGate = await Task.WhenAny(primaryTask, Task.Delay(profile.PrimaryFeedBudget, token));
				if (ReferenceEquals(primaryGate, primaryTask))
				{
					var primaryResult = await primaryTask;
					if (HasCards(primaryResult.Payload))
					{
						return;
					}
				}
			}
			catch
			{
			}
		}

		try
		{
			var allWarmup = Task.WhenAll(warmupTasks.Values);
			await Task.WhenAny(allWarmup, Task.Delay(profile.HomeFeedBudget, token));
		}
		catch
		{
		}
	}

	private static string[] BuildWarmupSources(bool extendedWarmup)
	{
		var eligible = BuildEligibleWarmupSources();
		var limit = extendedWarmup
			? SplashWarmupSourceLimitExtended
			: SplashWarmupSourceLimitDefault;

		return eligible.Take(Math.Min(limit, eligible.Length)).ToArray();
	}

	private static string[] BuildWarmupSourcePriority()
	{
		return BuildEligibleWarmupSources();
	}

	private static string[] BuildEligibleWarmupSources()
	{
		var prefs = UserPreferencesService.Instance;
		var includeAdult = prefs.EnableAdultSources;
        var eligible = SiteNameHelper.GetBrowsableSitesForMode(prefs.AppMediaMode, includeAdult)
            .Where(prefs.IsSourceEnabled)
            .Where(site => !string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
            .ToArray();

		if (eligible.Length == 0)
		{
            eligible = SiteNameHelper.GetBrowsableSitesForMode(prefs.AppMediaMode, prefs.EnableAdultSources);
            eligible = eligible
                .Where(site => !string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
                .ToArray();
		}

		if (eligible.Length == 0)
		{
			return Array.Empty<string>();
		}

        var lastUsed = SiteNameHelper.NormalizeLooseTag(prefs.LastUsedSource);
        if (string.Equals(lastUsed, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            lastUsed = SiteNameHelper.GetDefaultSiteForMode(prefs.AppMediaMode);
        }
		var preferred = !string.IsNullOrWhiteSpace(lastUsed)
			&& prefs.IsSourceEnabled(lastUsed)
			&& eligible.Contains(lastUsed, StringComparer.OrdinalIgnoreCase)
			? lastUsed
			: SiteNameHelper.GetDefaultSite();

		if (!eligible.Contains(preferred, StringComparer.OrdinalIgnoreCase))
		{
			return eligible;
		}

		return eligible
			.OrderByDescending(site => string.Equals(site, preferred, StringComparison.OrdinalIgnoreCase))
			.ThenBy(site => site, StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	private static bool HasCards(HomePayload? payload)
	{
		if (payload is null)
		{
			return false;
		}

		return (payload.Updated.Count + payload.Popular.Count) > 0;
	}

	private static WarmupProfile AdjustWarmupProfileForMode(WarmupProfile baseline, bool extendedWarmup)
	{
		if (!extendedWarmup)
		{
			return baseline;
		}

		return baseline with
		{
			Name = baseline.Name + "-extended",
			MaxDuration = baseline.MaxDuration + TimeSpan.FromSeconds(16),
			HomeFeedBudget = baseline.HomeFeedBudget + TimeSpan.FromSeconds(4),
			PrimaryFeedBudget = baseline.PrimaryFeedBudget + TimeSpan.FromSeconds(2),
			SeriesPrefetchCount = Math.Min(Math.Max(baseline.SeriesPrefetchCount + 12, baseline.SeriesPrefetchCount * 2), 64),
			SeriesBudget = baseline.SeriesBudget + TimeSpan.FromSeconds(6),
			SeriesConcurrency = Math.Min(12, baseline.SeriesConcurrency + 2),
			ImageDecodeCount = Math.Min(Math.Max(baseline.ImageDecodeCount + 120, baseline.ImageDecodeCount * 2), 560),
			ImageBudget = baseline.ImageBudget + TimeSpan.FromSeconds(8),
			ImageConcurrency = Math.Min(18, baseline.ImageConcurrency + 3),
		};
	}

	private static WarmupProfile AdjustWarmupProfileForFastStartup(WarmupProfile baseline)
	{
		return baseline with
		{
			Name = baseline.Name + "-fast",
			MinSplashDuration = TimeSpan.FromMilliseconds(600),
			MaxDuration = TimeSpan.FromSeconds(6),
			HomeFeedBudget = TimeSpan.FromSeconds(2),
			PrimaryFeedBudget = TimeSpan.FromMilliseconds(900),
			SeriesPrefetchCount = 0,
			SeriesBudget = TimeSpan.FromSeconds(1),
			SeriesConcurrency = 1,
			ImageDecodeCount = 0,
			ImageBudget = TimeSpan.FromSeconds(1),
			ImageConcurrency = 1,
		};
	}

	private static WarmupProfile BuildBaseWarmupProfile()
	{
		var cpuCores = Math.Max(1, Environment.ProcessorCount);
		var memoryGb = Math.Max(2, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024d * 1024d * 1024d));

		if (cpuCores <= 4 || memoryGb < 6)
		{
			return new WarmupProfile(
				Name: "conservative",
				CpuCores: cpuCores,
				MemoryGb: memoryGb,
				MinSplashDuration: TimeSpan.FromMilliseconds(1000),
				MaxDuration: TimeSpan.FromSeconds(14),
				HomeFeedBudget: TimeSpan.FromSeconds(6),
				PrimaryFeedBudget: TimeSpan.FromMilliseconds(3200),
				SeriesPrefetchCount: 6,
				SeriesBudget: TimeSpan.FromSeconds(5),
				SeriesConcurrency: 2,
				ImageDecodeCount: 52,
				ImageBudget: TimeSpan.FromSeconds(5),
				ImageConcurrency: 3);
		}

		if (cpuCores >= 12 && memoryGb >= 16)
		{
			return new WarmupProfile(
				Name: "aggressive",
				CpuCores: cpuCores,
				MemoryGb: memoryGb,
				MinSplashDuration: TimeSpan.FromMilliseconds(1400),
				MaxDuration: TimeSpan.FromSeconds(19),
				HomeFeedBudget: TimeSpan.FromSeconds(8),
				PrimaryFeedBudget: TimeSpan.FromSeconds(4),
				SeriesPrefetchCount: 18,
				SeriesBudget: TimeSpan.FromSeconds(10),
				SeriesConcurrency: 5,
				ImageDecodeCount: 160,
				ImageBudget: TimeSpan.FromSeconds(11),
				ImageConcurrency: 10);
		}

		return new WarmupProfile(
			Name: "balanced",
			CpuCores: cpuCores,
			MemoryGb: memoryGb,
			MinSplashDuration: TimeSpan.FromMilliseconds(1200),
			MaxDuration: TimeSpan.FromSeconds(16),
			HomeFeedBudget: TimeSpan.FromSeconds(7),
			PrimaryFeedBudget: TimeSpan.FromMilliseconds(3600),
			SeriesPrefetchCount: 10,
			SeriesBudget: TimeSpan.FromSeconds(7),
			SeriesConcurrency: 3,
			ImageDecodeCount: 96,
			ImageBudget: TimeSpan.FromSeconds(8),
			ImageConcurrency: 6);
	}

	private static WarmupProfile AdaptWarmupProfile(WarmupProfile baseline, IReadOnlyList<WarmupFeedResult> feedResults)
	{
		if (feedResults.Count == 0)
		{
			return baseline with
			{
				Name = baseline.Name + "-coldnet",
				SeriesPrefetchCount = Math.Max(4, baseline.SeriesPrefetchCount / 2),
				ImageDecodeCount = Math.Max(28, baseline.ImageDecodeCount / 2),
			};
		}

		var successRate = feedResults.Count(r => r.Succeeded) / (double)feedResults.Count;
		var medianMs = ComputeMedianFeedLatencyMs(feedResults);

		if (successRate < 0.5 || medianMs > 3000)
		{
			return baseline with
			{
				Name = baseline.Name + "-network-light",
				SeriesPrefetchCount = Math.Max(4, (int)(baseline.SeriesPrefetchCount * 0.6)),
				ImageDecodeCount = Math.Max(32, (int)(baseline.ImageDecodeCount * 0.55)),
				SeriesConcurrency = Math.Max(2, baseline.SeriesConcurrency - 1),
				ImageConcurrency = Math.Max(3, baseline.ImageConcurrency - 1),
			};
		}

		if (successRate > 0.84 && medianMs > 0 && medianMs < 1100)
		{
			return baseline with
			{
				Name = baseline.Name + "-network-strong",
				SeriesPrefetchCount = Math.Min(baseline.SeriesPrefetchCount + 4, baseline.SeriesPrefetchCount * 2),
				ImageDecodeCount = Math.Min(baseline.ImageDecodeCount + 36, baseline.ImageDecodeCount * 2),
				SeriesConcurrency = Math.Min(8, baseline.SeriesConcurrency + 1),
				ImageConcurrency = Math.Min(12, baseline.ImageConcurrency + 2),
			};
		}

		return baseline;
	}

	private static double ComputeMedianFeedLatencyMs(IReadOnlyList<WarmupFeedResult> feedResults)
	{
		var sorted = feedResults
			.Where(static r => r.Latency > TimeSpan.Zero)
			.Select(static r => r.Latency.TotalMilliseconds)
			.OrderBy(static ms => ms)
			.ToList();

		if (sorted.Count == 0)
		{
			return 0;
		}

		var middle = sorted.Count / 2;
		return (sorted.Count % 2) == 0
			? (sorted[middle - 1] + sorted[middle]) / 2d
			: sorted[middle];
	}

	private static async Task EnsureSplashMinimumDurationAsync(Stopwatch startedAt, WarmupProfile profile, CancellationToken startupToken)
	{
		var remaining = profile.MinSplashDuration - startedAt.Elapsed;
		if (remaining > TimeSpan.Zero)
		{
			await Task.Delay(remaining, startupToken);
		}
	}

	private static IEnumerable<string> BuildWarmupImageList(
		Dictionary<string, HomePayload> feeds,
		IReadOnlyList<string> sourcePriority,
		bool fastStartup)
	{
		static IEnumerable<string> Extract(HomePayload payload)
		{
			return payload.Updated
				.Concat(payload.Popular)
				.Select(card => card.ImageUrl)
				.Where(url => !string.IsNullOrWhiteSpace(url))
				.Select(url => url!);
		}

		IEnumerable<string> ordered = Enumerable.Empty<string>();
		foreach (var source in sourcePriority)
		{
			if (feeds.TryGetValue(source, out var payload))
			{
				ordered = ordered.Concat(Extract(payload));
			}
		}

		ordered = ordered.Concat(feeds.Values.SelectMany(Extract));

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var allUrls = new List<string>();
		foreach (var url in ordered)
		{
			if (seen.Add(url))
			{
				allUrls.Add(url);
			}
		}

		if (fastStartup)
		{
			return allUrls.OrderByDescending(url => ImageCacheService.Instance.IsCached(url));
		}

		return allUrls;
	}

	private static IEnumerable<(string Site, string MangaId)> BuildWarmupSeriesList(
		Dictionary<string, HomePayload> feeds,
		IReadOnlyList<string> sourcePriority,
		HashSet<string> bookmarkedSeries,
		bool fastStartup)
	{
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var allItems = new List<(string Site, string MangaId)>();

		foreach (var source in sourcePriority)
		{
			if (!feeds.TryGetValue(source, out var payload))
			{
				continue;
			}

			foreach (var card in payload.Updated.Concat(payload.Popular))
			{
				if (string.IsNullOrWhiteSpace(card.Id))
				{
					continue;
				}

				var key = $"{source}|{card.Id}";
				if (seen.Add(key))
				{
					allItems.Add((source, card.Id));
				}
			}
		}

		return allItems.OrderByDescending(x => bookmarkedSeries.Contains($"{x.Site}|{x.MangaId}"));
	}

	private sealed record WarmupFeedResult(
		string Site,
		HomePayload? Payload,
		TimeSpan Latency,
		bool Succeeded);

	private sealed record WarmupProfile(
		string Name,
		int CpuCores,
		double MemoryGb,
		TimeSpan MinSplashDuration,
		TimeSpan MaxDuration,
		TimeSpan HomeFeedBudget,
		TimeSpan PrimaryFeedBudget,
		int SeriesPrefetchCount,
		TimeSpan SeriesBudget,
		int SeriesConcurrency,
		int ImageDecodeCount,
		TimeSpan ImageBudget,
		int ImageConcurrency);


	private void InitializeThemes()
	{
		_ = FindResource("ThemeSurface0D0D0DBrush");
		_ = FindResource("ThemeSurface141414Brush");
		_ = FindResource("ThemeBorder232323Brush");
		_ = FindResource("ThemeTextF2F2F2Brush");
		_ = FindResource("ThemeTextE8E8E8Brush");
		_ = FindResource("ThemeTextA9A9A9Brush");
		_ = FindResource("ThemeText7A7A7ABrush");
		_ = FindResource("ThemeStatusErrorBrush");
		_ = FindResource("ThemeUnreadBadgeBrush");
		_ = FindResource("ThemeUnreadBadgeSurfaceBrush");
		_ = FindResource("ThemeSurface181818Brush");
		_ = FindResource("ThemeSurface202020Brush");
		_ = FindResource("ThemePillHoverBg");
		_ = FindResource("ThemePillPressedBg");
		_ = FindResource("ThemePrimaryOverlayBrush");
		_ = FindResource("ThemeAccentRedBrush");
	}

	private void InitializeSplashResources()
	{
		_ = FindResource("SharedDarkButtonStyle");
		_ = FindResource("DarkScrollBarStyle");
	}

	private void InitializeMainWindowResources()
	{
		if (_mainWindowResourcesInitialized)
		{
			return;
		}

		_ = FindResource("BookmarkCmdButtonStyle");
		_ = FindResource("BookmarkCmdPrimaryStyle");
		_ = FindResource("BookmarkCmdDangerStyle");
		_ = FindResource("BookmarkCmdToggleStyle");
		_ = FindResource("BookmarkToolbarSearchBoxStyle");
		_ = FindResource("BookmarkToolbarComboStyle");
		_ = FindResource("BookmarkSelectionBadgeStyle");
		_ = FindResource("BookmarkCmdDividerStyle");
		_mainWindowResourcesInitialized = true;
	}

	private static void EnsureStartupContinuesAfterSplashPrompt(SplashWindow splash, bool promptAccepted, CancellationToken startupToken)
	{
		ThrowIfStartupCancelled(startupToken);
		if (!promptAccepted && !splash.IsUserInteractive)
		{
			throw new OperationCanceledException();
		}
	}

	private static void ThrowIfStartupCancelled(CancellationToken startupToken)
	{
		startupToken.ThrowIfCancellationRequested();
		if (Current?.Dispatcher.HasShutdownStarted == true)
		{
			throw new OperationCanceledException();
		}
	}

	private void InitializeServices()
	{
		_ = UserPreferencesService.Instance;
		_ = ImageCacheService.Instance;

		try
		{
			StartupRegistrationService.ReconcileRegistryOnLoad();
			var registryEnabled = StartupRegistrationService.IsEnabled();
			UserPreferencesService.Instance.SyncStartWithWindowsFromRegistry(registryEnabled);
		}
		catch (Exception regEx)
		{
			AppLogger.Error("app.startup", "Startup registry reconcile skipped due to error.", regEx);
		}

		try
		{
			var captchaDir = Path.Combine(Path.GetTempPath(), "nf10_captcha");
			if (Directory.Exists(captchaDir))
			{
				Directory.Delete(captchaDir, recursive: true);
			}
		}
		catch { }
	}
}
