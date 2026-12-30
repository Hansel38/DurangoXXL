using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectDoorango;

public partial class MainWindow : Window
{
    readonly LauncherService service;
    readonly AccountProfileStore accounts;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(8) };
    Preferences prefs;
    RepositorySnapshot? release;
    CancellationTokenSource? operation;
    Task? activeTask;
    bool busy, refreshing, closing, allowClose;
    readonly bool preview;

    public MainWindow(string root, bool preview = false)
    {
        InitializeComponent();
        this.preview = preview;
        service = new LauncherService(root, Log);
        accounts = new AccountProfileStore();

        string configuredAccountKey = service.ReadAccountKey();
        accounts.InitializeFromConfig(configuredAccountKey);
        AccountProfile? activeAccount = accounts.ActiveProfile;
        if (!preview && activeAccount != null &&
            !string.Equals(configuredAccountKey, activeAccount.AccountKey, StringComparison.Ordinal) &&
            !service.GameRunning)
        {
            service.SaveAccountKey(activeAccount.AccountKey);
            Log("Applied the selected account identity to the client configuration.");
        }

        prefs = service.LoadPreferences();
        ServerAddressInput.Text = prefs.Gateway;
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
            await RefreshStatus();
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
            OperationText.Text = message;
            ReadyDescription.Text = accounts.ActiveProfile == null
                ? "Register or log in to continue."
                : "Your account is ready. Connect to a server and press Play.";
        });
    }

    void UpdateControls()
    {
        AccountProfile? active = accounts.ActiveProfile;
        AccountStatusText.Text = active == null ? "Signed out" : active.Name;
        ClientVersion.Text = service.GameInstalled
            ? FormatVersion(service.InstalledVersion())
            : "Not installed";

        PlayButton.Content = service.GameInstalled ? "▶   Play" : "↓   Install game";
        PlayButton.IsEnabled = !busy && (!service.GameInstalled || active != null);
        RegisterButton.IsEnabled = !busy && !service.GameRunning;
        LoginButton.IsEnabled = !busy && !service.GameRunning && accounts.Profiles.Count > 0;
        LogoutButton.IsEnabled = !busy && !service.GameRunning && active != null;
        ConnectButton.IsEnabled = !busy && !service.GameRunning;
        ServerAddressInput.IsEnabled = !busy && !service.GameRunning;
    }

    static string FormatVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "Installed";
        return version.Length == 40 ? "Build " + version[..7] : version;
    }

    void SetServerStatus(bool online, string message)
    {
        ServerStatusText.Text = message;
        ServerStatusDot.Fill = online
            ? new SolidColorBrush(Color.FromRgb(48, 151, 107))
            : new SolidColorBrush(Color.FromRgb(190, 133, 87));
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
            SetServerStatus(false, "Invalid server address");
        }
        finally { refreshing = false; }
    }

    async Task Run(string message, Func<CancellationToken, Task> action, bool cancellable = true)
    {
        if (busy) return;
        busy = true;
        operation = new CancellationTokenSource();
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
                await action(operation.Token);
                if (!closing) OperationText.Text = "Ready.";
            }
            catch (OperationCanceledException)
            {
                OperationText.Text = operation.IsCancellationRequested
                    ? "Operation cancelled."
                    : "The connection timed out. Please try again.";
            }
            catch (Exception e)
            {
                OperationText.Text = e.Message;
                Log("ERROR: " + e.Message);
                if (!closing) MessageBox.Show(this, e.Message, "Durango", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                busy = false;
                operation.Dispose();
                operation = null;
                Progress.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                UpdateControls();
                await RefreshStatus();
            }
        }
    }

    IProgress<TransferProgress> Transfer() => new Progress<TransferProgress>(p =>
    {
        OperationText.Text = p.Message;
        Progress.IsIndeterminate = p.Percent < 0;
        Progress.Value = Math.Max(0, p.Percent);
    });

    async void ConnectToServer(object sender, RoutedEventArgs e)
    {
        await Run("Connecting to server…", async token =>
        {
            string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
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

    void RegisterAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning) return;
        string? name = ShowTextDialog(
            "Register",
            "Create a local Durango account",
            "Account name");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            AccountProfile profile = accounts.Create(name);
            ActivateProfile(profile);
            OperationText.Text = "Account registered and ready.";
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Register", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void LoginAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning) return;
        IReadOnlyList<AccountProfile> profiles = accounts.Profiles;
        if (profiles.Count == 0)
        {
            MessageBox.Show(this, "Register an account first.", "Login", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        AccountProfile? selected = ShowProfileDialog(profiles, accounts.ActiveProfile);
        if (selected == null) return;
        try
        {
            ActivateProfile(selected);
            OperationText.Text = "Logged in.";
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Login", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void ActivateProfile(AccountProfile profile)
    {
        if (service.GameRunning)
            throw new InvalidOperationException("Close Durango before changing accounts.");

        service.SaveAccountKey(profile.AccountKey);
        accounts.Activate(profile.Id);
        UpdateControls();
        Log("Account selected: " + profile.Name);
    }

    void LogoutAccount(object sender, RoutedEventArgs e)
    {
        if (service.GameRunning) return;
        try
        {
            service.SaveAccountKey(string.Empty);
            accounts.Logout();
            UpdateControls();
            OperationText.Text = "Logged out.";
            ReadyDescription.Text = "Register or log in to continue.";
            Log("Logged out. Server characters and saves are unchanged.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Logout", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    string? ShowTextDialog(string title, string heading, string placeholder)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = this,
            Width = 390,
            Height = 218,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(249, 250, 255)),
            Foreground = new SolidColorBrush(Color.FromRgb(25, 26, 58))
        };
        var input = new TextBox { Margin = new Thickness(0, 14, 0, 16), Height = 42 };
        input.ToolTip = placeholder;
        var confirm = new Button { Content = "Register", MinWidth = 100, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 88, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        string? value = null;
        confirm.Click += (_, _) =>
        {
            value = input.Text.Trim();
            if (value.Length == 0)
            {
                MessageBox.Show(dialog, "Enter an account name.", title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            dialog.DialogResult = true;
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(confirm);
        actions.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = heading, FontSize = 19, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(input);
        panel.Children.Add(actions);
        dialog.Content = panel;
        return dialog.ShowDialog() == true ? value : null;
    }

    AccountProfile? ShowProfileDialog(IReadOnlyList<AccountProfile> profiles, AccountProfile? active)
    {
        var dialog = new Window
        {
            Title = "Login",
            Owner = this,
            Width = 390,
            Height = 218,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(249, 250, 255)),
            Foreground = new SolidColorBrush(Color.FromRgb(25, 26, 58))
        };
        var picker = new ComboBox
        {
            ItemsSource = profiles.OrderBy(p => p.Name).ToList(),
            DisplayMemberPath = "Name",
            SelectedItem = active ?? profiles[0],
            Height = 42,
            Margin = new Thickness(0, 14, 0, 16),
            Padding = new Thickness(8)
        };
        var confirm = new Button { Content = "Login", MinWidth = 100, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 88, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        confirm.Click += (_, _) => dialog.DialogResult = picker.SelectedItem != null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(confirm);
        actions.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Choose an account", FontSize = 19, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(picker);
        panel.Children.Add(actions);
        dialog.Content = panel;
        return dialog.ShowDialog() == true ? picker.SelectedItem as AccountProfile : null;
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

            AccountProfile? active = accounts.ActiveProfile;
            if (active == null)
                throw new InvalidOperationException("Register or log in before playing.");

            string gateway = LauncherService.NormalizeGateway(ServerAddressInput.Text);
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
        e.Cancel = true;
        if (closing) return;
        closing = true;
        timer.Stop();
        operation?.Cancel();
        if (activeTask != null) await activeTask;
        try
        {
            await service.StopServerAsync();
            service.Dispose();
            allowClose = true;
            Close();
        }
        catch (Exception error)
        {
            closing = false;
            MessageBox.Show(this, error.Message, "Durango server", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
