using System.ComponentModel;
using System.IO;
using System.Net.Http;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectDoorango;

public partial class MainWindow : Window
{
    readonly LauncherService service;
    LauncherAuthSessionStore authSessions;
    LauncherAccountSession? activeSession;
    string? activeAccountId;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(8) };
    Preferences prefs;
    RepositorySnapshot? release;
    CancellationTokenSource? operation;
    Task? activeTask;
    bool busy, refreshing, closing, allowClose;
    readonly bool preview;

    public MainWindow(string root, bool preview = false, string? clientDirectory = null)
    {
        InitializeComponent();
        this.preview = preview;
        service = new LauncherService(root, Log, clientDirectory);
        authSessions = new LauncherAuthSessionStore(service.AuthSessionPath);
        prefs = service.LoadPreferences();
        ServerAddressInput.Text = prefs.Gateway;
        ClientDirectoryInput.Text = service.Game;

        try
        {
            activeSession = authSessions.Load();
        }
        catch (InvalidOperationException error)
        {
            activeSession = null;
            MessageBox.Show(this, error.Message, "Saved account session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (!preview && activeSession != null &&
            string.Equals(LauncherService.NormalizeGateway(activeSession.Gateway),
                LauncherService.NormalizeGateway(prefs.Gateway), StringComparison.OrdinalIgnoreCase) &&
            !service.GameRunning &&
            !string.Equals(service.ReadAccountKey(), activeSession.GameAccountKey, StringComparison.Ordinal))
        {
            service.SaveAccountKey(activeSession.GameAccountKey);
        }

        UpdateControls();
        SetServerStatus(false, "Checking server…");
        Log("Durango launcher ready.");

        if (preview)
        {
            SetServerStatus(true, "Ready to play");
            return;
        }

        timer.Tick += async (_, _) => await RefreshStatus();
        Loaded += async (_, _) =>
        {
            await VerifySavedSession();
            if (closing) return;
            await RefreshStatus();
            if (closing) return;
            timer.Start();
        };
        Closing += OnClosing;
    }

    void Log(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        try
        {
            lock (service)
                File.AppendAllText(Path.Combine(service.State, "launcher.log"), line + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        Dispatcher.BeginInvoke(() =>
        {
            if (closing || Dispatcher.HasShutdownStarted) return;
            OperationText.Text = message;
            ReadyDescription.Text = activeSession == null
                ? "Register or log in to continue."
                : "Signed in. Connect to your server and press Play.";
        });
    }

    void UpdateControls()
    {
        if (closing) return;

        bool signedIn = activeSession != null;
        AccountStatusText.Text = signedIn ? (activeAccountId ?? "Signed in") : "Signed out";
        RegisterButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        LoginButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        ClientVersion.Text = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.5";

        PlayButton.Content = service.GameInstalled ? "▶   Play" : "↓   Install game";
        PlayButton.IsEnabled = !busy && (!service.GameInstalled || signedIn);
        RegisterButton.IsEnabled = !busy && !service.GameRunning;
        LoginButton.IsEnabled = !busy && !service.GameRunning;
        LogoutButton.IsEnabled = !busy && !service.GameRunning && signedIn;
        ConnectButton.IsEnabled = !busy && !service.GameRunning;
        ServerAddressInput.IsEnabled = !busy && !service.GameRunning;
        BrowseClientButton.IsEnabled = !busy && !service.GameRunning;
    }

    void SetServerStatus(bool online, string message)
    {
        if (closing) return;
        ServerStatusText.Text = message;
        ServerStatusDot.Fill = online
            ? new SolidColorBrush(Color.FromRgb(48, 151, 107))
            : new SolidColorBrush(Color.FromRgb(190, 133, 87));
    }

    async void ChooseClientDirectory(object sender, RoutedEventArgs e)
    {
        if (busy || service.GameRunning) return;

        var dialog = new OpenFolderDialog
        {
            Title = "Select a Durango client folder",
            InitialDirectory = Directory.Exists(service.Game) ? service.Game : service.Root,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            service.SetClientDirectory(dialog.FolderName);
            activeSession = null;
            activeAccountId = null;
            authSessions = new LauncherAuthSessionStore(service.AuthSessionPath);
            activeSession = authSessions.Load();
            prefs = service.LoadPreferences();
            ServerAddressInput.Text = prefs.Gateway;
            ClientDirectoryInput.Text = service.Game;

            if (!preview && activeSession != null &&
                string.Equals(LauncherService.NormalizeGateway(activeSession.Gateway),
                    LauncherService.NormalizeGateway(prefs.Gateway), StringComparison.OrdinalIgnoreCase) &&
                !service.GameRunning &&
                !string.Equals(service.ReadAccountKey(), activeSession.GameAccountKey, StringComparison.Ordinal))
                service.SaveAccountKey(activeSession.GameAccountKey);

            UpdateControls();
            OperationText.Text = service.GameInstalled ? "Client folder selected." : "Selected folder is ready for client installation.";
            Log("Selected client folder: " + service.Game);

            await VerifySavedSession();
            await RefreshStatus();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, error.Message, "Client folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    async Task RefreshStatus()
    {
        if (refreshing || closing || preview) return;
        refreshing = true;
        try
        {
            bool online = await service.IsOnlineAsync(prefs.Gateway);
            if (closing) return;
            string message = online
                ? "Connected · " + prefs.Gateway
                : LauncherService.CanStartLocal(prefs.Gateway)
                    ? "Local server stopped · Play will start it"
                    : "Server offline · check the address";
            SetServerStatus(online, message);
            UpdateControls();
        }
        catch (Exception e) when (e is InvalidOperationException or UriFormatException)
        {
            if (!closing) SetServerStatus(false, "Invalid server address");
        }
        finally { refreshing = false; }
    }

    async Task Run(string message, Func<CancellationToken, Task> action, bool cancellable = true)
    {
        if (busy) return;
        busy = true;
        var currentOperation = new CancellationTokenSource();
        operation = currentOperation;
        OperationText.Text = message;
        ReadyDescription.Text = "Please wait while the launcher completes this action.";
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        CancelButton.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
        activeTask = Execute();
        await activeTask;

        async Task Execute()
        {
            try
            {
                await action(currentOperation.Token);
                if (!closing) OperationText.Text = "Ready.";
            }
            catch (OperationCanceledException)
            {
                if (!closing)
                {
                    OperationText.Text = currentOperation.IsCancellationRequested
                        ? "Operation cancelled."
                        : "The connection timed out. Please try again.";
                }
            }
            catch (Exception e)
            {
                Log("ERROR: " + e.Message);
                if (!closing)
                {
                    OperationText.Text = e.Message;
                    MessageBox.Show(this, e.Message, "Durango", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                busy = false;
                currentOperation.Dispose();
                if (ReferenceEquals(operation, currentOperation)) operation = null;

                // A close request cancels this operation and waits for it. Do not
                // change control Visibility or open dialogs while the window closes.
                if (!closing)
                {
                    Progress.Visibility = Visibility.Collapsed;
                    CancelButton.Visibility = Visibility.Collapsed;
                    UpdateControls();
                    await RefreshStatus();
                }
            }
        }
    }

    IProgress<TransferProgress> Transfer() => new Progress<TransferProgress>(p =>
    {
        if (closing || !IsLoaded) return;
        OperationText.Text = p.Message;
        Progress.IsIndeterminate = p.Percent < 0;
        Progress.Value = Math.Max(0, p.Percent);
    });

    async void ConnectToServer(object sender, RoutedEventArgs e)
    {
        await Run("Connecting to server…", async token =>
        {
            string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
            if (activeSession != null &&
                !string.Equals(activeSession.Gateway, gateway, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sign out of the current account before changing servers.");
            if (!await service.IsOnlineAsync(gateway, token))
                throw new InvalidOperationException("The server did not respond. Check the address and make sure the server is running.");

            prefs = new Preferences(gateway, false);
            service.SavePreferences(prefs);
            ServerAddressInput.Text = gateway;
            SetServerStatus(true, "Connected · " + gateway);
            OperationText.Text = "Server connection saved.";
            Log("Connected to gateway " + gateway);
        });
    }

    async void RegisterAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning || activeSession != null) return;
        RegistrationInput? input = ShowRegistrationDialog();
        if (input == null) return;
        RegistrationInput credentials = input;

        try
        {
            await Run("Creating your account…", async token =>
            {
                string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
                if (!await service.IsOnlineAsync(gateway, token))
                    throw new InvalidOperationException("Connect to an available server before registering.");

                // An existing offserver.txt identity is adopted on first registration,
                // preserving characters created before central accounts were introduced.
                string legacyKey = service.ReadAccountKey();
                LauncherAuthResult auth = await service.RegisterAccountAsync(
                    gateway, credentials.AccountId, credentials.Email, credentials.Password, legacyKey, token);
                service.SaveAccountKey(auth.Session.GameAccountKey);
                service.SavePreferences(new Preferences(gateway, false));
                authSessions.Save(auth.Session);
                activeSession = auth.Session;
                activeAccountId = auth.Identity.AccountId;
                prefs = new Preferences(gateway, false);
                ServerAddressInput.Text = gateway;
                OperationText.Text = "Account registered.";
                Log("Server account registration succeeded.");
            });
        }
        finally
        {
            input = null;
        }
    }

    async void LoginAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning || activeSession != null) return;
        LoginInput? input = ShowLoginDialog();
        if (input == null) return;
        LoginInput credentials = input;

        try
        {
            await Run("Signing in…", async token =>
            {
                string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
                if (!await service.IsOnlineAsync(gateway, token))
                    throw new InvalidOperationException("Connect to an available server before logging in.");

                LauncherAuthResult auth = await service.LoginAccountAsync(
                    gateway, credentials.AccountId, credentials.Password, token);
                service.SaveAccountKey(auth.Session.GameAccountKey);
                service.SavePreferences(new Preferences(gateway, false));
                authSessions.Save(auth.Session);
                activeSession = auth.Session;
                activeAccountId = auth.Identity.AccountId;
                prefs = new Preferences(gateway, false);
                ServerAddressInput.Text = gateway;
                OperationText.Text = "Signed in.";
                Log("Server account login succeeded.");
            });
        }
        finally
        {
            input = null;
        }
    }

    async void LogoutAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning || activeSession == null) return;
        LauncherAccountSession session = activeSession;
        await Run("Signing out…", async token =>
        {
            await service.LogoutAccountAsync(session, token);
            service.SaveAccountKey(string.Empty);
            authSessions.Clear();
            activeSession = null;
            activeAccountId = null;
            UpdateControls();
            OperationText.Text = "Signed out.";
            ReadyDescription.Text = "Log in with another account to continue.";
            Log("Server session revoked and local game identity cleared.");
        });
    }

    async Task VerifySavedSession()
    {
        if (activeSession == null || preview) return;
        try
        {
            LauncherAccountIdentity? identity = await service.GetAccountIdentityAsync(activeSession);
            if (closing) return;
            if (identity == null)
            {
                authSessions.Clear();
                if (!service.GameRunning) service.SaveAccountKey(string.Empty);
                activeSession = null;
                activeAccountId = null;
                OperationText.Text = "Your session expired. Please log in again.";
                UpdateControls();
                return;
            }

            activeAccountId = identity.AccountId;
            bool sameServer = string.Equals(
                LauncherService.NormalizeGateway(activeSession.Gateway),
                LauncherService.NormalizeGateway(prefs.Gateway),
                StringComparison.OrdinalIgnoreCase);
            if (sameServer && !service.GameRunning &&
                !string.Equals(service.ReadAccountKey(), activeSession.GameAccountKey, StringComparison.Ordinal))
                service.SaveAccountKey(activeSession.GameAccountKey);
            authSessions.Save(activeSession);
            UpdateControls();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (closing) return;
            // Keep the encrypted session during temporary outages. It is revalidated
            // on the next launch/connection rather than silently signing the player out.
            OperationText.Text = "Saved session · server verification unavailable.";
            ReadyDescription.Text = "Reconnect to verify your account before playing.";
        }
    }

    sealed record RegistrationInput(string AccountId, string Email, string Password);
    sealed record LoginInput(string AccountId, string Password);

    RegistrationInput? ShowRegistrationDialog()
    {
        var dialog = CreateAccountDialog("Register", "Create your Durango account", 440);
        var accountId = new TextBox { Height = 40, Margin = new Thickness(0, 6, 0, 10) };
        var password = new PasswordBox { Height = 40, Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(10, 8, 10, 8) };
        var email = new TextBox { Height = 40, Margin = new Thickness(0, 6, 0, 10) };
        var confirmPassword = new PasswordBox { Height = 40, Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(10, 8, 10, 8) };
        var panel = (StackPanel)dialog.Content;
        AddDialogField(panel, "Account ID", accountId);
        AddDialogField(panel, "Password (8–128 characters)", password);
        AddDialogField(panel, "Email", email);
        AddDialogField(panel, "Confirm password", confirmPassword);
        var buttons = AddDialogButtons(panel, "Register", dialog, () =>
        {
            if (string.IsNullOrWhiteSpace(accountId.Text) || string.IsNullOrWhiteSpace(email.Text))
                throw new InvalidOperationException("Enter an account ID and email address.");
            if (password.Password.Length < 8 || password.Password.Length > 128)
                throw new InvalidOperationException("Password must be between 8 and 128 characters.");
            if (!string.Equals(password.Password, confirmPassword.Password, StringComparison.Ordinal))
                throw new InvalidOperationException("The password confirmation does not match.");
            return new RegistrationInput(accountId.Text.Trim(), email.Text.Trim(), password.Password);
        });
        bool accepted = dialog.ShowDialog() == true;
        password.Clear();
        confirmPassword.Clear();
        return accepted ? (RegistrationInput?)buttons.Result : null;
    }

    LoginInput? ShowLoginDialog()
    {
        var dialog = CreateAccountDialog("Login", "Sign in to your account", 330);
        var accountId = new TextBox { Height = 40, Margin = new Thickness(0, 6, 0, 10) };
        var password = new PasswordBox { Height = 40, Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(10, 8, 10, 8) };
        var panel = (StackPanel)dialog.Content;
        AddDialogField(panel, "Account ID", accountId);
        AddDialogField(panel, "Password", password);
        var buttons = AddDialogButtons(panel, "Login", dialog, () =>
        {
            if (string.IsNullOrWhiteSpace(accountId.Text) || string.IsNullOrEmpty(password.Password))
                throw new InvalidOperationException("Enter your account ID and password.");
            return new LoginInput(accountId.Text.Trim(), password.Password);
        });
        bool accepted = dialog.ShowDialog() == true;
        password.Clear();
        return accepted ? (LoginInput?)buttons.Result : null;
    }

    Window CreateAccountDialog(string title, string heading, double height) => new()
    {
        Title = title,
        Owner = this,
        Width = 420,
        Height = height,
        ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Background = new SolidColorBrush(Color.FromRgb(249, 250, 255)),
        Foreground = new SolidColorBrush(Color.FromRgb(25, 26, 58)),
        Content = new StackPanel
        {
            Margin = new Thickness(26),
            Children =
            {
                new TextBlock
                {
                    Text = heading,
                    FontSize = 20,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 10)
                }
            }
        }
    };

    static void AddDialogField(StackPanel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(80, 91, 120))
        });
        panel.Children.Add(control);
    }

    sealed class AccountDialogButtons
    {
        public object? Result { get; set; }
    }

    static AccountDialogButtons AddDialogButtons(
        StackPanel panel, string caption, Window dialog, Func<object> createResult)
    {
        var state = new AccountDialogButtons();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };
        var confirm = new Button { Content = caption, MinWidth = 105, IsDefault = true };
        var cancel = new Button
        {
            Content = "Cancel",
            MinWidth = 88,
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0)
        };
        confirm.Click += (_, _) =>
        {
            try
            {
                state.Result = createResult();
                dialog.DialogResult = true;
            }
            catch (InvalidOperationException error)
            {
                MessageBox.Show(dialog, error.Message, caption, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
        actions.Children.Add(confirm);
        actions.Children.Add(cancel);
        panel.Children.Add(actions);
        return state;
    }

    async void Play(object sender, RoutedEventArgs e)
    {
        await Run("Preparing Durango…", async token =>
        {
            if (!service.GameInstalled)
            {
                release = await service.LatestSnapshotAsync(token);
                await service.InstallClientAsync(release, prefs, Transfer(), token);
                OperationText.Text = "Game installed. Press Play again when ready.";
                return;
            }

            LauncherAccountSession? active = activeSession;
            if (active == null)
                throw new InvalidOperationException("Register or log in before playing.");

            string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
            if (!string.Equals(active.Gateway, gateway, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sign out and log in to the selected server before playing.");
            LauncherService.EnsureSecureAccountGateway(gateway);
            if (!await service.IsOnlineAsync(gateway, token))
            {
                if (!LauncherService.CanStartLocal(gateway))
                    throw new InvalidOperationException("The selected server is offline. Connect to an available server first.");

                if (!service.ServerInstalled)
                    await service.InstallServerAsync(Transfer(), token, release);

                await service.StartServerAsync(gateway, token);
            }

            prefs = new Preferences(gateway, false);
            service.SavePreferences(prefs);
            ServerAddressInput.Text = gateway;
            token.ThrowIfCancellationRequested();
            service.LaunchGame();
            OperationText.Text = "Durango launched.";
            Log("Game launched using the selected server and account.");
        });
    }

    void Cancel(object sender, RoutedEventArgs e)
    {
        operation?.Cancel();
        OperationText.Text = "Cancelling…";
    }

    // Preserved for the existing screenshot preview harness; this launcher has one page.
    internal void ShowPage(string name) { }

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;

        // Cancel this close attempt and finish shutdown outside the WPF Closing
        // event. Calling Close(), showing a dialog, or changing control Visibility
        // while WPF is processing Closing can cause an invalid window-state warning.
        e.Cancel = true;
        if (closing) return;

        closing = true;
        timer.Stop();
        operation?.Cancel();

        try
        {
            Task? pendingOperation = activeTask;
            if (pendingOperation != null)
                await pendingOperation;

            await service.StopServerAsync();
            service.Dispose();
            allowClose = true;

            // Queue the final Close after the current Closing event has returned.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (allowClose && IsLoaded)
                    Close();
            }));
        }
        catch (Exception error)
        {
            // Keep the window open so the user can inspect the server and retry.
            // Defer UI updates until the cancelled Closing event has fully returned.
            closing = false;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (!IsLoaded || allowClose) return;
                Progress.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                UpdateControls();
                OperationText.Text = "Could not stop cleanly: " + error.Message;
                ReadyDescription.Text = "The server may still be running. Check Activity, then close again.";
                if (!preview) timer.Start();
            }));
        }
    }
}
