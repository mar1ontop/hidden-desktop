using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class LoginWindow : Window
{
	private const int MaxDiscordProfileResponseBytes = 64 * 1024;
	private bool _isSignUpMode;
	private const double SignInWindowHeight = 700;
	private const double SignUpWindowHeight = 860;
	private bool _actionInProgress;
	private bool _dbReachable;
	private bool _loaded;
	private bool _isClosing;
	private bool _isResetMode;
	private CancellationTokenSource? _actionCts;
	private Storyboard? _retryPingStoryboard;
	private string? _pendingResetUserId;
	private string? _pendingResetUsername;
	private string? _pendingResetAuthToken;

	private bool _rememberMeSnapshot;


	public bool Authenticated { get; private set; }


	public bool SkippedLogin { get; private set; }

    public bool ApiReachable
    {
        get => _dbReachable;
        set
        {
            _dbReachable = value;


            if (_loaded)
            {
                SetFormEnabled(value);
            }
        }
    }

	public LoginWindow()
	{
		InitializeComponent();
		SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
		Closed += OnWindowClosed;
	}

	private void OnWindowClosed(object? sender, EventArgs e)
	{
		_isClosing = true;
		_retryPingStoryboard?.Stop(this);
		Closed -= OnWindowClosed;
		UiCts.CancelAndClear(ref _actionCts);
		PasswordBox.Password = "";
		ConfirmPasswordBox.Password = "";
		_pendingResetUserId = null;
		_pendingResetUsername = null;
		_pendingResetAuthToken = null;
	}

	private async void OnLoaded(object sender, RoutedEventArgs e)
	{
		try
		{
			_loaded = true;
			Opacity = 1;

			_retryPingStoryboard = TryFindResource("RetryPingDotsStoryboard") as Storyboard;
			SetRetryPingCheckingState(false);

			if (!UserPreferencesService.Instance.ReduceMotion
			    && TryFindResource("LoginEntrance") is Storyboard entrance)
			{
				entrance.Begin(this);
			}
			else
			{
				SetWindowEntranceFinalState();
			}

			BuildNumberTextBlock.Text = $"Build {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"}";

			if (!_isResetMode)
			{
				var savedSession = SessionPersistenceService.TryLoad();
				if (!string.IsNullOrWhiteSpace(savedSession?.Username))
				{
					UsernameTextBox.Text = savedSession.Username;
				}
				RememberMeCheckBox.IsChecked = UserPreferencesService.Instance.RememberMe;
			}

			UsernameTextBox.TextChanged += OnCredentialChanged;
			PasswordBox.PasswordChanged += OnCredentialChanged;
			ConfirmPasswordBox.PasswordChanged += OnCredentialChanged;
			DisplayNameTextBox.TextChanged += OnCredentialChanged;

			if (_isResetMode
			    && !string.IsNullOrWhiteSpace(_pendingResetUserId)
			    && !string.IsNullOrWhiteSpace(_pendingResetUsername))
			{
				EnterPasswordResetMode(_pendingResetUserId, _pendingResetUsername, _pendingResetAuthToken);
				SetFormEnabled(true);
			}
			else
			{
				UsernameTextBox.Focus();
			}

			AnimateFormEntrance();

			if (_dbReachable)
			{
				SetFormEnabled(true);
				return;
			}

			if (SkipLoginButton != null) SkipLoginButton.IsEnabled = true;

			if (SupabaseApiService.Instance.IsConfigured)
			{
				SetFormEnabled(false, showUnavailableError: false);
				await ProbeApiReachabilityAsync();
			}
			else
			{
				SetFormEnabled(false);
			}
		}
		catch (Exception ex)
		{
			AppLogger.Error("auth.login", "LoginWindow.OnLoaded failed", ex);
		}
	}


	public void BeginPasswordReset(string userId, string username, string? authToken)
	{
		_dbReachable = true;
		if (_loaded)
		{
			SetFormEnabled(true);
			EnterPasswordResetMode(userId, username, authToken);
		}
		else
		{
			_isResetMode = true;
			_pendingResetUserId = userId;
			_pendingResetUsername = username.Trim().ToLowerInvariant();
			_pendingResetAuthToken = authToken;
		}
	}

	private async Task ProbeApiReachabilityAsync()
	{
		SetRetryPingCheckingState(true);
		try
		{
			_dbReachable = await SupabaseApiService.Instance.CheckReachableAsync();
			SetFormEnabled(_dbReachable);
		}
		catch (Exception ex)
		{
			_dbReachable = false;
			SetFormEnabled(false);
			AppLogger.Error("auth.login", "ProbeApiReachabilityAsync failed", ex);
		}
		finally
		{
			SetRetryPingCheckingState(false);
		}
	}

	private bool GetRememberMeChecked()
	{
		if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
		{
			return false;
		}

		if (Dispatcher.CheckAccess())
		{
			_rememberMeSnapshot = RememberMeCheckBox.IsChecked == true;
			return _rememberMeSnapshot;
		}

		return _rememberMeSnapshot;
	}

	private void OnRememberMeChanged(object sender, RoutedEventArgs e)
	{
		if (_isClosing || Dispatcher.HasShutdownStarted || !_loaded || _isSignUpMode || _isResetMode) return;
		var isChecked = RememberMeCheckBox.IsChecked == true;
		_rememberMeSnapshot = isChecked;
		UserPreferencesService.Instance.RememberMe = isChecked;
	}

	private void SetPrimaryActionContent(string content)
	{
		RunOnUiThread(() => PrimaryActionButton.Content = content);
	}

	private void RunOnUiThread(Action action)
	{
		if (_isClosing || !UiDispatcher.CanDispatch(Dispatcher))
		{
			return;
		}

		if (!Dispatcher.CheckAccess())
		{
			try
			{
				Dispatcher.BeginInvoke(action);
			}
			catch (InvalidOperationException) { }
			catch (TaskCanceledException) { }

			return;
		}

		action();
	}

	private void SetFormEnabled(bool enabled, bool showUnavailableError = true)
	{
		RunOnUiThread(() =>
		{
			TermsAgreementCheckBox.IsEnabled = enabled;
			ApplyPrimaryActionEnabled(enabled);
			UsernameTextBox.IsEnabled = enabled && !_isResetMode;
			PasswordBox.IsEnabled = enabled;
			DisplayNameTextBox.IsEnabled = enabled;
			ConfirmPasswordBox.IsEnabled = enabled;
			ToggleFormButton.IsEnabled = enabled && !_isResetMode && !_actionInProgress;
			RememberMeCheckBox.IsEnabled = enabled;

			SetRetryPingCheckingState(false);
			if (!enabled)
			{
				if (showUnavailableError)
				{

					ShowError("No connection to account services. You can skip to browse offline or retry when online.", "Offline or service unavailable");
				}

				ApplySkipLoginButtonTheme(
					"ThemeSurface141414Brush",
					"ThemeBorder3A3A3ABrush",
					"ThemeTextF2F2F2Brush");

				SkipLoginButton.IsEnabled = true;
			}
			else
			{
				HideError();
				ApplySkipLoginButtonTheme(
					"ThemeSurface151515Brush",
					"ThemeBorder292929Brush",
					"ThemeTextCFCFCFBrush");
				SkipLoginButton.IsEnabled = true;
			}
		});
	}

	private void ApplySkipLoginButtonTheme(string backgroundKey, string borderKey, string foregroundKey)
	{
		SkipLoginButton.SetResourceReference(Control.BackgroundProperty, backgroundKey);
		SkipLoginButton.SetResourceReference(Control.BorderBrushProperty, borderKey);
		SkipLoginButton.SetResourceReference(Control.ForegroundProperty, foregroundKey);
	}

	private void RestoreLoginChrome()
	{
		Opacity = 1;
		IsHitTestVisible = true;
	}


	private void HideLoginWindowForOAuth()
	{
		if (this.IsVisible)
		{
			this.Hide();
		}
	}


	private void ShowLoginWindowAfterOAuth()
	{
		if (!this.IsVisible)
		{
			this.Show();
			this.Activate();
		}
	}


	private void ShowDiscordPostOAuthProgress()
	{
		RunOnUiThread(() =>
		{
			ShowLoginWindowAfterOAuth();
			RestoreLoginChrome();
			HideError();
			LockAuthButtons();
			SetPrimaryActionContent("Signing in with Discord...");
		});
	}

	private void ShowError(string message, string? title = null)
	{
		RunOnUiThread(() =>
		{
			ErrorTitleText.Text = title ?? (_dbReachable ? "Unable to sign in" : "Connection issue");
			var safeMessage = UiCopy.SanitizeDetail(message);
			ErrorText.Text = string.IsNullOrWhiteSpace(safeMessage)
				? "Something went wrong. Please try again."
				: safeMessage;
			ErrorContainer.Visibility = Visibility.Visible;
			RetryPingButton.Visibility = _dbReachable ? Visibility.Collapsed : Visibility.Visible;
		});
	}

	private void ShowUnexpectedError(Exception ex, string logMessage, string userMessage)
	{
		AppLogger.Error("ui.login", logMessage, ex);

		ShowError(userMessage + " You can skip login to continue offline and try again later.");
	}

	private void OnCredentialChanged(object sender, RoutedEventArgs e)
	{
		if (_dbReachable && !_actionInProgress && ErrorContainer.Visibility == Visibility.Visible)
		{
			HideError();
		}
	}

	private void HideError()
	{
		RunOnUiThread(() =>
		{
			ErrorTitleText.Text = "";
			ErrorText.Text = "";
			ErrorContainer.Visibility = Visibility.Collapsed;
		});
	}


	private void RestoreInteractiveState()
	{
		RunOnUiThread(() =>
		{
			TermsAgreementCheckBox.IsEnabled = _dbReachable;
			ApplyPrimaryActionEnabled(_dbReachable);
			UsernameTextBox.IsEnabled = _dbReachable && !_isResetMode;
			PasswordBox.IsEnabled = _dbReachable;
			DisplayNameTextBox.IsEnabled = _dbReachable;
			ConfirmPasswordBox.IsEnabled = _dbReachable;
			ToggleFormButton.IsEnabled = _dbReachable && !_isResetMode && !_actionInProgress;
			RememberMeCheckBox.IsEnabled = _dbReachable;
		});
	}

	private void SetRetryPingCheckingState(bool isChecking)
	{
		RunOnUiThread(() =>
		{
			if (RetryPingNormal is null || RetryPingChecking is null)
			{
				return;
			}

			RetryPingNormal.Visibility = isChecking ? Visibility.Collapsed : Visibility.Visible;
			RetryPingChecking.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;

			try
			{
				if (UserPreferencesService.Instance.ReduceMotion)
				{
					_retryPingStoryboard?.Stop(this);
					foreach (var dot in new[] { RetryDot1, RetryDot2, RetryDot3 })
					{
						if (dot is not null)
						{
							dot.BeginAnimation(OpacityProperty, null);
							dot.Opacity = isChecking ? 1 : 0.3;
						}
					}
				}
				else if (_retryPingStoryboard is not null && isChecking)
				{
					_retryPingStoryboard.Begin(this, true);
				}
				else if (_retryPingStoryboard is not null)
				{
					_retryPingStoryboard.Stop(this);
				}
			}
			catch (Exception ex)
			{
				AppLogger.Warn("ui.login", $"Retry ping animation skipped: {ex.Message}");
			}
		});
	}

	private void ApplyLoginWindowHeight()
	{
		var work = SystemParameters.WorkArea;
		var desired = _isSignUpMode ? SignUpWindowHeight : SignInWindowHeight;
		var next = Math.Min(desired, Math.Max(MinHeight, work.Height - 24));
		if (Math.Abs(Height - next) < 0.5)
		{
			return;
		}

		var delta = next - Height;
		Height = next;
		var top = Top - (delta / 2);
		if (top < work.Top)
		{
			top = work.Top;
		}

		if (top + Height > work.Bottom)
		{
			top = Math.Max(work.Top, work.Bottom - Height);
		}

		Top = top;
	}

	private void ApplyPrimaryActionEnabled(bool servicesEnabled)
	{
		var agreed = !_isSignUpMode || TermsAgreementCheckBox.IsChecked == true;
		var canSubmit = servicesEnabled && !_actionInProgress && agreed;
		PrimaryActionButton.IsEnabled = canSubmit;
		if (DiscordLoginButton != null)
		{
			DiscordLoginButton.IsEnabled = canSubmit;
		}
	}

	private void OnTermsAgreementChanged(object sender, RoutedEventArgs e)
	{
		ApplyPrimaryActionEnabled(_dbReachable);
	}

	private void OnOpenTermsClick(object sender, RoutedEventArgs e)
	{
		try
		{
			var settings = new SettingsWindow { Owner = this };
			settings.ShowPrivacyTerms();
			settings.ShowDialog();
		}
		catch (Exception ex)
		{
			AppLogger.Warn("ui.login", $"Could not open terms: {ex.Message}");
			ShowError("Could not open Settings. The terms are under Privacy and data.");
		}
	}

	private void OnToggleFormClick(object sender, RoutedEventArgs e)
	{
		if (_isResetMode || _actionInProgress)
		{
			return;
		}

		if (_dbReachable) HideError();
		_isSignUpMode = !_isSignUpMode;

		if (_isSignUpMode)
		{
			FormTitle.Text = "Create account";
			FormSubtitle.Text = "Sign up to sync your library across devices";
			PrimaryActionButton.Content = "Create Account";
			TogglePromptText.Text = "Already have an account?";
			ToggleFormButton.Content = "Sign in";
			DisplayNameGroup.Visibility = Visibility.Visible;
			ConfirmPasswordGroup.Visibility = Visibility.Visible;
			TermsAgreementGroup.Visibility = Visibility.Visible;
			RememberMeCheckBox.Visibility = Visibility.Collapsed;
			if (OauthDivider != null) OauthDivider.Visibility = Visibility.Visible;
			if (DiscordLoginButton != null) DiscordLoginButton.Visibility = Visibility.Visible;
			if (DiscordLoginButtonText != null) DiscordLoginButtonText.Text = "Sign up with Discord";
			FormTitle.Margin = new Thickness(0, 8, 0, 6);
			FormSubtitle.Margin = new Thickness(0, 0, 0, 12);
		}
		else
		{
			FormTitle.Text = "Welcome back";
			FormSubtitle.Text = "Sign in to sync your library";
			PrimaryActionButton.Content = "Sign In";
			TogglePromptText.Text = "Don't have an account?";
			ToggleFormButton.Content = "Create one";
			DisplayNameGroup.Visibility = Visibility.Collapsed;
			ConfirmPasswordGroup.Visibility = Visibility.Collapsed;
			TermsAgreementGroup.Visibility = Visibility.Collapsed;
			RememberMeCheckBox.IsChecked = UserPreferencesService.Instance.RememberMe;
			RememberMeCheckBox.Visibility = Visibility.Visible;
			if (OauthDivider != null) OauthDivider.Visibility = Visibility.Visible;
			if (DiscordLoginButton != null) DiscordLoginButton.Visibility = Visibility.Visible;
			if (DiscordLoginButtonText != null) DiscordLoginButtonText.Text = "Sign in with Discord";
			FormTitle.Margin = new Thickness(0, 4, 0, 6);
			FormSubtitle.Margin = new Thickness(0, 0, 0, 14);
		}

		ApplyPrimaryActionEnabled(_dbReachable);
		ApplyLoginWindowHeight();

		try
		{
			FormScrollViewer?.ScrollToHome();
		}
		catch
		{

		}

		AnimateFormTransition();
	}

	private void AnimateFormTransition()
	{
		if (UserPreferencesService.Instance.ReduceMotion)
		{
			LoginForm.BeginAnimation(OpacityProperty, null);
			LoginForm.Opacity = 1;
			if (LoginForm.RenderTransform is TranslateTransform t)
			{
				t.BeginAnimation(TranslateTransform.YProperty, null);
				t.Y = 0;
			}
			return;
		}

		var fade = new DoubleAnimation(0.5, 1.0, TimeSpan.FromMilliseconds(200))
		{
			EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
		};
		LoginForm.BeginAnimation(OpacityProperty, fade);

		var translate = LoginForm.RenderTransform as TranslateTransform;
		if (translate == null)
		{
			translate = new TranslateTransform();
			LoginForm.RenderTransform = translate;
		}

		var ease = (EasingFunctionBase?)FindResource("EaseOutCubic") ?? new CubicEase { EasingMode = EasingMode.EaseOut };
		var slide = new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
		translate.BeginAnimation(TranslateTransform.YProperty, slide);
	}

	private void AnimateFormEntrance()
	{
		if (UserPreferencesService.Instance.ReduceMotion)
		{
			LoginForm.BeginAnimation(OpacityProperty, null);
			LoginForm.Opacity = 1;
			LoginForm.RenderTransform = new TranslateTransform(0, 0);
			return;
		}

		LoginForm.Opacity = 0;
		var translate = new TranslateTransform(0, 12);
		LoginForm.RenderTransform = translate;

		var ease = (EasingFunctionBase?)FindResource("EaseOutCubic") ?? new CubicEase { EasingMode = EasingMode.EaseOut };
		var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350))
		{
			BeginTime = TimeSpan.FromMilliseconds(150),
			EasingFunction = (EasingFunctionBase?)FindResource("EaseOutQuad") ?? new QuadraticEase { EasingMode = EasingMode.EaseOut },
		};
		var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(380))
		{
			BeginTime = TimeSpan.FromMilliseconds(150),
			EasingFunction = ease,
		};

		LoginForm.BeginAnimation(OpacityProperty, fade);
		translate.BeginAnimation(TranslateTransform.YProperty, slide);
	}

	private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
	{
		try
		{
			await ExecutePrimaryActionAsync();
		}
		catch (Exception ex)
		{
			ShowUnexpectedError(ex, "Primary action failed.", "Something went wrong. Please try again.");
		}
	}

	private void OnPasswordKeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter && !_actionInProgress && _dbReachable)
		{
			e.Handled = true;
			_ = ExecutePrimaryActionAsync();
		}
	}

	private async Task ExecutePrimaryActionAsync()
	{
		if (_actionInProgress || !_dbReachable) return;

		if (_isResetMode)
		{
			await ExecutePasswordResetAsync();
			return;
		}

		_actionInProgress = true;
		LockAuthButtons();
		try
		{
			HideError();


			var username = UsernameTextBox.Text?.Trim() ?? "";
			var password = PasswordBox.Password ?? "";

			if (string.IsNullOrWhiteSpace(username))
			{
				ShowError("Please enter a username.");
				RunOnUiThread(() => UsernameTextBox.Focus());
				return;
			}

			if (!_isSignUpMode && string.IsNullOrWhiteSpace(password))
			{
				ShowError("Please enter your password.");
				RunOnUiThread(() => PasswordBox.Focus());
				return;
			}

			if (_isSignUpMode && TermsAgreementCheckBox.IsChecked != true)
			{
				ShowError("Agree to the Terms and conditions to create an account.");
				return;
			}

			if (_isSignUpMode)
			{
				var confirmPassword = ConfirmPasswordBox.Password ?? "";
				if (password.Length < 8)
				{
					ShowError("Password must be at least 8 characters.");
					RunOnUiThread(() => PasswordBox.Focus());
					return;
				}
				if (password != confirmPassword)
				{
					ShowError("Passwords do not match.");
					RunOnUiThread(() => ConfirmPasswordBox.Focus());
					return;
				}
			}

			if (_isSignUpMode)
			{
				var userCheck = UsernamePolicy.ValidateUsername(username);
				if (!userCheck.Ok)
				{
					ShowError(userCheck.Message ?? "Invalid username.");
					RunOnUiThread(() => UsernameTextBox.Focus());
					return;
				}

				username = userCheck.Normalized ?? username.Trim().ToLowerInvariant();
				var displayNameRaw = DisplayNameTextBox.Text?.Trim() ?? username;
				var displayCheck = UsernamePolicy.ValidateDisplayName(displayNameRaw, username);
				if (!displayCheck.Ok)
				{
					ShowError(displayCheck.Message ?? "Invalid display name.");
					RunOnUiThread(() => DisplayNameTextBox.Focus());
					return;
				}

				var displayName = displayCheck.Normalized ?? displayNameRaw;


				const bool rememberMe = true;

				BeginPrimaryAction();
				SetPrimaryActionContent("Creating account...");
				var (regSuccess, regUserId, _, regError, regCode) = await SupabaseApiService.Instance.RegisterAsync(
					username,
					displayName,
					password,
					captchaToken: null,
					discordAccessToken: null,
					ct: _actionCts!.Token);

				if (!regSuccess)
				{
					ShowError(regError ?? "Registration failed. Check your details or connection and try again (or skip to use offline).");
					return;
				}


				var (loginOk, _, _, loginErr, requiresReset, resetToken, _, rememberToken) =
					await SupabaseApiService.Instance.LoginAsync(username, password, rememberMe: rememberMe, ct: _actionCts!.Token);
				if (requiresReset && regUserId is not null)
				{
					EnterPasswordResetMode(regUserId, username, resetToken);
					return;
				}
				if (!loginOk) { ShowError($"Account created but auto-login failed: {loginErr}"); return; }
				Authenticated = true;
				PersistRememberedSession(username, password, rememberToken, rememberMe);
				AnimateCloseAndReturn();
			}
			else
			{
				BeginPrimaryAction();
				SetPrimaryActionContent("Signing in...");
				var rememberMe = GetRememberMeChecked();
				var (success, userId, displayName, error, requiresReset, resetToken, _, rememberToken) =
					await SupabaseApiService.Instance.LoginAsync(username, password, rememberMe: rememberMe, ct: _actionCts!.Token);
				if (requiresReset && userId is not null)
				{
					EnterPasswordResetMode(userId, username, resetToken);
					return;
				}
				if (!success)
				{

					var friendly = error ?? "Invalid username or password.";
					if (friendly.Contains("network", StringComparison.OrdinalIgnoreCase) || friendly.Contains("connection", StringComparison.OrdinalIgnoreCase))
						friendly += " Skip to browse offline.";
					ShowError(friendly);
					return;
				}
				Authenticated = true;
				PersistRememberedSession(username, password, rememberToken, rememberMe);
				AnimateCloseAndReturn();
			}
		}
		catch (OperationCanceledException) { ShowError("Operation timed out. Please try again."); }
		catch (Exception ex) { ShowUnexpectedError(ex, "Primary action failed.", "Something went wrong. Please try again."); }
		finally
		{
			EndPrimaryAction();
		}
	}

	private void LockAuthButtons()
	{
		RunOnUiThread(() =>
		{
			PrimaryActionButton.IsEnabled = false;
			DiscordLoginButton.IsEnabled = false;
			ToggleFormButton.IsEnabled = false;
		});
	}

	private void BeginPrimaryAction()
	{
		BeginAuthAction(TimeSpan.FromSeconds(12));
	}

	private void BeginDiscordAction()
	{
		BeginAuthAction(TimeSpan.FromSeconds(30));
	}

	private void BeginAuthAction(TimeSpan timeout)
	{
		RunOnUiThread(() =>
		{

			try { _rememberMeSnapshot = RememberMeCheckBox.IsChecked == true; }
			catch { }

			PrimaryActionButton.IsEnabled = false;
			DiscordLoginButton.IsEnabled = false;
			ToggleFormButton.IsEnabled = false;
		});
		UiCts.CancelAndReplace(ref _actionCts, new CancellationTokenSource(timeout));
	}

	private void EndPrimaryAction()
	{
		_actionInProgress = false;
		UpdatePrimaryActionContent();
		RestoreInteractiveState();
	}

	private async Task ExecutePasswordResetAsync()
	{
		if (_actionInProgress || !_dbReachable) return;

		_actionInProgress = true;
		LockAuthButtons();
		try
		{
			HideError();

			var newPassword = PasswordBox.Password ?? "";
			var confirmPassword = ConfirmPasswordBox.Password ?? "";

			if (string.IsNullOrWhiteSpace(newPassword))
			{
				ShowError("Please enter a new password.");
				RunOnUiThread(() => PasswordBox.Focus());
				return;
			}
			if (newPassword.Length < 8)
			{
				ShowError("Password must be at least 8 characters.");
				RunOnUiThread(() => PasswordBox.Focus());
				return;
			}
			if (newPassword != confirmPassword)
			{
				ShowError("Passwords do not match.");
				RunOnUiThread(() => ConfirmPasswordBox.Focus());
				return;
			}

			if (string.IsNullOrWhiteSpace(_pendingResetUserId) || string.IsNullOrWhiteSpace(_pendingResetUsername))
			{
				ShowError("Reset session expired. Please sign in again.");
				return;
			}

			BeginPrimaryAction();
			SetPrimaryActionContent("Updating password...");

			const bool rememberMe = true;
			var (updated, updateError) = await SupabaseApiService.Instance.UpdatePasswordAsync(
				_pendingResetUserId,
				newPassword,
				_pendingResetAuthToken,
				_actionCts!.Token);
			if (!updated)
			{
				ShowError(updateError ?? "Password update failed.");
				return;
			}

			var (loginOk, _, _, loginErr, requiresReset, _, _, rememberToken) = await SupabaseApiService.Instance.LoginAsync(
				_pendingResetUsername,
				newPassword,
				rememberMe: rememberMe,
				ct: _actionCts!.Token);
			if (!loginOk || requiresReset)
			{
				ShowError(loginErr ?? "Password updated, but login failed.");
				return;
			}

			Authenticated = true;
			PersistRememberedSession(_pendingResetUsername, newPassword, rememberToken, rememberMe);
			AnimateCloseAndReturn();
		}
		catch (OperationCanceledException)
		{
			ShowError("Operation timed out. Please try again.");
		}
		catch (Exception ex)
		{
			ShowUnexpectedError(ex, "Password reset failed.", "Password update failed. Please try again.");
		}
		finally
		{
			EndPrimaryAction();
		}
	}

	private void EnterPasswordResetMode(string userId, string username, string? authToken)
	{
		RunOnUiThread(() =>
		{
			_isResetMode = true;
			_isSignUpMode = false;
			_pendingResetUserId = userId;
			_pendingResetUsername = username.Trim().ToLowerInvariant();
			_pendingResetAuthToken = authToken;

			HideError();

			FormTitle.Text = "Password reset required";
			FormSubtitle.Text = "An admin reset your password. Choose a new one to continue.";
			PasswordLabel.Text = "New Password";
			ConfirmPasswordLabel.Text = "Confirm New Password";
			PrimaryActionButton.Content = "Update Password";
			ConfirmPasswordGroup.Visibility = Visibility.Visible;
			TermsAgreementGroup.Visibility = Visibility.Collapsed;
			DisplayNameGroup.Visibility = Visibility.Collapsed;
			RememberMeCheckBox.Visibility = Visibility.Collapsed;
			ToggleFormRow.Visibility = Visibility.Collapsed;
			if (OauthDivider != null) OauthDivider.Visibility = Visibility.Collapsed;
			if (DiscordLoginButton != null) DiscordLoginButton.Visibility = Visibility.Collapsed;

			UsernameTextBox.Text = username;
			UsernameTextBox.IsEnabled = false;
			PasswordBox.Password = "";
			ConfirmPasswordBox.Password = "";
			ConfirmPasswordBox.IsEnabled = _dbReachable;
			PasswordBox.Focus();
		});
	}

	private void UpdatePrimaryActionContent()
	{
		RunOnUiThread(() =>
		{
			if (_isResetMode)
			{
				PrimaryActionButton.Content = "Update Password";
				return;
			}

			PrimaryActionButton.Content = _isSignUpMode ? "Create Account" : "Sign In";
		});
	}


	private void PersistRememberedSession(string username, string? password, string? rememberToken, bool rememberMe)
	{

		SessionPersistenceService.Save(username, password: null, rememberToken, rememberMe);

		if (Authenticated)
		{
			UserPreferencesService.Instance.PreferOfflineBrowse = false;
		}
	}

	private void OnSkipLoginClick(object sender, RoutedEventArgs e)
	{
		if (_actionInProgress)
		{
			return;
		}

		ContinueOfflineWithRememberPrompt();
	}


	private void ContinueOfflineWithRememberPrompt()
	{
		const string title = "Continue offline?";
		const string message =
			"You'll browse without an account.\n\n"
			+ "Remember this choice and skip the login screen next time?\n\n"
			+ "Note: Bookmarks and everything else stay local and are not synced while offline. "
			+ "Sign in with your account anytime so you can save and access them across devices.";

		var choice = DarkMessageBox.Show(
			this,
			title,
			message,
			"Remember choice",
			"Just this time");

		if (string.Equals(choice, "Remember choice", StringComparison.Ordinal))
		{
			UserPreferencesService.Instance.PreferOfflineBrowse = true;


		}
		else
		{

			UserPreferencesService.Instance.PreferOfflineBrowse = false;
		}

		SkippedLogin = true;
		AnimateCloseAndReturn();
	}

    private async void OnRetryPingClick(object sender, RoutedEventArgs e)
    {
		if (_actionInProgress)
		{
			return;
		}

		if (!SupabaseApiService.Instance.IsConfigured)
		{
			ShowError("Account services unavailable. Use Skip to browse offline.");
			return;
		}

		RunOnUiThread(() => RetryPingButton.IsEnabled = false);
		SetRetryPingCheckingState(true);
		try
		{
			var reachable = await SupabaseApiService.Instance.CheckReachableAsync();
			ApiReachable = reachable;
			if (reachable)
			{
				HideError();
			}
			else
			{
				ShowError("Still no connection to account services. Skip to continue offline, or retry.", "Connection issue");
			}
		}
		catch (Exception ex)
		{
			ApiReachable = false;
			ShowError("Connection issue while reaching account services.", "Connection issue");
			AppLogger.Error("auth.login", "OnRetryPingClick failed", ex);
		}
		finally
		{
			SetRetryPingCheckingState(false);
			RunOnUiThread(() => RetryPingButton.IsEnabled = !_actionInProgress);
		}
    }

	private void AnimateCloseAndReturn()
	{
		RunOnUiThread(() =>
		{
			Opacity = 0;
			ForceCloseDialog();
		});
	}

	private void ForceCloseDialog()
	{


		Hide();
		Close();
	}

	private async void OnDiscordLoginClick(object sender, RoutedEventArgs e)
	{
		if (_actionInProgress || !_dbReachable) return;
		if (_isSignUpMode && TermsAgreementCheckBox.IsChecked != true)
		{
			ShowError("Agree to the Terms and conditions to create an account.");
			return;
		}

		_actionInProgress = true;

		var completed = false;
		string? discordToken = null;
		try
		{
			HideLoginWindowForOAuth();


			var oauthWindow = new DiscordOAuthWindow
			{
				Owner = this,
			};
			var result = oauthWindow.ShowDialog();

			if (result != true || string.IsNullOrEmpty(oauthWindow.AccessToken))
			{
				ResetDiscordLoginState();
				ShowError("Discord authorization did not complete. Check your connection or try the regular sign-in. You can skip to use offline.");
				return;
			}

			BeginDiscordAction();
			discordToken = oauthWindow.AccessToken;
			oauthWindow.ClearSensitiveData();
			ShowDiscordPostOAuthProgress();


			var (signedIn, signInCode, signInError) = await TryDiscordSignInAsync(discordToken, _actionCts!.Token);
			if (signedIn)
			{
				completed = true;
				return;
			}

			if (string.Equals(signInCode, "password_reset_required", StringComparison.OrdinalIgnoreCase))
			{
				completed = true;
				return;
			}

			if (!string.Equals(signInCode, "discord_not_linked", StringComparison.OrdinalIgnoreCase))
			{
				ResetDiscordLoginState();
				var resetHint = signInError?.Contains("Password reset required", StringComparison.OrdinalIgnoreCase) == true
					? " An administrator requires a password update — sign in with your username and current password to verify your account, then choose a new one. You can also use Discord if it is linked."
					: string.Empty;
				ShowError((signInError ?? "Discord sign-in failed. Please try again.") + resetHint);
				return;
			}


			var discordUser = await GetDiscordUserAsync(discordToken, _actionCts!.Token);
			var suggested = discordUser?.username ?? "";
			var displayName = discordUser?.globalName ?? discordUser?.username ?? "";

			var usernamePrompt = new UsernamePromptWindow(suggested)
			{
				Owner = this,
			};
			var promptResult = usernamePrompt.ShowDialog();
			if (promptResult != true || string.IsNullOrWhiteSpace(usernamePrompt.ChosenUsername))
			{
				ResetDiscordLoginState();
				return;
			}

			var username = usernamePrompt.ChosenUsername.Trim().ToLowerInvariant();
			if (string.IsNullOrWhiteSpace(displayName))
				displayName = username;

			var (regSuccess, _, _, regError, regCode) = await SupabaseApiService.Instance.RegisterAsync(
				username, displayName, password: "", discordAccessToken: discordToken, ct: _actionCts!.Token);

			if (!regSuccess)
			{
				var (retrySignedIn, _, _) = await TryDiscordSignInAsync(discordToken, _actionCts!.Token);
				if (retrySignedIn)
				{
					completed = true;
					return;
				}

				ResetDiscordLoginState();


				if (string.Equals(regCode, "username_taken", StringComparison.OrdinalIgnoreCase) ||
				    (regError?.Contains("already taken", StringComparison.OrdinalIgnoreCase) ?? false))
				{
					ShowError("Username is already taken. Try a different one.");
				}
				else if (string.Equals(regCode, "discord_already_linked", StringComparison.OrdinalIgnoreCase) ||
				         (regError?.Contains("Discord account already", StringComparison.OrdinalIgnoreCase) ?? false))
				{
					ShowError("This Discord account is already linked. Sign in again with Discord.");
				}
				else
				{
					ShowError(regError ?? "Registration failed.");
				}

				return;
			}

			var (postRegSignedIn, _, postRegError) = await TryDiscordSignInAsync(discordToken, _actionCts!.Token);
			if (postRegSignedIn)
			{
				completed = true;
			}
			else
			{
				ResetDiscordLoginState();
				ShowError(postRegError ?? "Account created, but Discord sign-in failed. Try Discord login again.");
			}
		}
		catch (OperationCanceledException)
		{
			ResetDiscordLoginState();
			ShowError("Discord sign-in timed out. Please try again.");
		}
		catch (Exception ex)
		{
			ResetDiscordLoginState();
			ShowUnexpectedError(ex, "Discord login failed.", "Discord login failed. Please try again.");
		}
		finally
		{
			discordToken = null;
			if (!completed && !Authenticated && !_isClosing && _actionInProgress)
			{
				ResetDiscordLoginState();
			}
		}
	}

	private async Task<(bool Success, string? Code, string? Error)> TryDiscordSignInAsync(
		string discordToken,
		CancellationToken ct = default)
	{
		var rememberMe = GetRememberMeChecked();
		var (success, userId, resetUsername, error, requiresReset, resetToken, code, rememberToken) =
			await SupabaseApiService.Instance.LoginAsync(
				string.Empty,
				password: string.Empty,
				discordAccessToken: discordToken,
				rememberMe: rememberMe,
				ct: ct);

		if (!success)
		{
			if (requiresReset && !string.IsNullOrEmpty(userId))
			{
				var resetUser = resetUsername
				                ?? SupabaseApiService.Instance.CurrentUsername
				                ?? UsernameTextBox.Text?.Trim().ToLowerInvariant()
				                ?? string.Empty;
				if (!string.IsNullOrWhiteSpace(resetUser))
				{
					_actionInProgress = false;
					UiCts.CancelAndClear(ref _actionCts);
					RunOnUiThread(() =>
					{
						ShowLoginWindowAfterOAuth();
						RestoreLoginChrome();
						EnterPasswordResetMode(userId, resetUser, resetToken);
						UpdatePrimaryActionContent();
						RestoreInteractiveState();
					});
					return (false, "password_reset_required", null);
				}
			}

			return (false, code, error);
		}

		var username = SupabaseApiService.Instance.CurrentUsername;
		if (string.IsNullOrWhiteSpace(username))
		{

			return (false, code ?? "missing_username", error ?? "Signed in, but username was missing from the server response.");
		}

		Authenticated = true;
		PersistRememberedSession(username, password: null, rememberToken, rememberMe);
		await Task.Delay(100);
		ForceCloseDialog();
		return (true, null, null);
	}

	private void ResetDiscordLoginState()
	{
		_actionInProgress = false;
		UiCts.CancelAndClear(ref _actionCts);
		RunOnUiThread(() =>
		{
			ShowLoginWindowAfterOAuth();
			RestoreLoginChrome();
		});
		UpdatePrimaryActionContent();
		RestoreInteractiveState();
	}

	private static async Task<(string id, string username, string? globalName)?> GetDiscordUserAsync(
		string accessToken,
		CancellationToken ct = default)
	{
		try
		{
			if (OfflineSessionPolicy.IsLocalOnlyMode)
			{
				return null;
			}


			using var remoteRequestCts = LocalOnlyModePolicy.CreateDatabaseRequestCancellationSource(ct);
			ct = remoteRequestCts.Token;
			using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
			http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
			using var response = await http.GetAsync("https://discord.com/api/users/@me", ct);
			response.EnsureSuccessStatusCode();
			var body = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxDiscordProfileResponseBytes, ct);
			using var doc = System.Text.Json.JsonDocument.Parse(body);
			var root = doc.RootElement;
			var id = root.GetProperty("id").GetString() ?? "";
			var username = root.GetProperty("username").GetString() ?? "";
			var globalName = root.TryGetProperty("global_name", out var gn) ? gn.GetString() : null;
			return (id, username, globalName);
		}
		catch (LocalOnlyModeException)
		{
			return null;
		}
		catch (OperationCanceledException) when (OfflineSessionPolicy.IsLocalOnlyMode)
		{
			return null;
		}
		catch (Exception ex)
		{
			AppLogger.Error("ui.login", "Failed to fetch Discord profile for username suggestion (non-fatal).", ex);
			return null;
		}
	}

	private void OnMinimizeClick(object sender, RoutedEventArgs e)
	{
		WindowState = WindowState.Minimized;
	}

	private void OnCloseClick(object sender, RoutedEventArgs e)
	{
		if (_actionInProgress)
		{
			UiCts.CancelAndClear(ref _actionCts);
			_actionInProgress = false;
			ShowLoginWindowAfterOAuth();
			RestoreLoginChrome();
			UpdatePrimaryActionContent();
			RestoreInteractiveState();
		}


		ContinueOfflineWithRememberPrompt();
	}

	private void OnDragWindow(object sender, MouseButtonEventArgs e)
	{
		if (!WindowDragHelper.ShouldBeginDrag(e))
		{
			return;
		}

		try
		{
			DragMove();
		}
		catch
		{

		}
	}

	private void SetWindowEntranceFinalState()
	{
		WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
		WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
		WindowScale.ScaleX = 1;
		WindowScale.ScaleY = 1;
	}
}
