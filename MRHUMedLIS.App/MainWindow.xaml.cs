using BCryptHasher = BCrypt.Net.BCrypt;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.UI;

namespace MRHUMedLIS.App;

public sealed partial class MainWindow : Window
{
    private static MainWindow? _login;
    private string _captchaCode = string.Empty;
    private bool _licenseNoticeShown;
    private bool _navigating;

    private static readonly Color[] CaptchaColors =
    [
        Color.FromArgb(255, 59, 59, 107),
        Color.FromArgb(255, 102, 92, 166),
        Color.FromArgb(255, 46, 94, 78),
        Color.FromArgb(255, 138, 74, 98),
        Color.FromArgb(255, 74, 90, 138),
    ];

    public MainWindow()
    {
        InitializeComponent();
        AccountSession.End();
        WindowBranding.Apply(this, "Login");
        ApplyLoginWording(AppWordingSettingsService.ReadForWindow(), AppWordingSettingsService.ReadStylesForWindow());
        RefreshWorkstationSetupOffer();
        // The clinic's own seal and logo stand on the login page too, although nobody has signed in to read them.
        _ = ApplyLoginLogosAsync();
        LetterheadImages.Changed += OnLetterheadChanged;
        SetWindowSize(460, 750);
        CenterOnScreen();
        RegenerateCaptcha();
        VersionText.Text = "v" + GetType().Assembly.GetName().Version?.ToString(4);
        _login = this;
        Closed += (_, _) => { if (ReferenceEquals(_login, this)) _login = null; LetterheadImages.Changed -= OnLetterheadChanged; };
        AppWindow.Closing += (_, args) =>
        {
            if (_navigating) return;
            // Closing the login page hides it so overdue monitoring keeps running; the tray menu is the way out.
            args.Cancel = OverdueWatch.Start().HideToTray(this);
            // A hidden login page stays in memory on a shared workstation, so typed secrets must not stay with it.
            if (args.Cancel)
            {
                RegenerateCaptcha();
                PasswordInput.Password = PasswordRevealInput.Text = string.Empty;
            }
        };
    }

    /// <summary>Brings the login page forward, opening one when every window has been closed.</summary>
    public static void ShowLogin()
    {
        if (_login is { } login)
        {
            // A page that stayed in memory while the vendor renamed its wording must not reopen with the old names.
            login.RefreshLoginWording();
            _ = login.ApplyLoginLogosAsync();
            login.AppWindow.Show();
            login.Activate();
            return;
        }
        new MainWindow().Activate();
    }

    /// <summary>
    /// Paints the clinic name this workstation chose over the login page, and the typography chosen with it. The
    /// standing controls of the page — its labels, buttons and links — print the text the application ships with. A
    /// wording that was never renamed prints the designed name, and an unreadable settings row leaves that name
    /// standing, because this page is the only way into the clinic's records and it always has to open.
    /// </summary>
    private void ApplyLoginWording(IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, ReportFieldStyle> styles)
    {
        LoginBrandFirstText.Text = AppWordingCatalog.Effective("login.brandFirst", stored);
        LoginBrandSecondText.Text = AppWordingCatalog.Effective("login.brandSecond", stored);
        WordingStyleApply.To(LoginBrandFirstText, "login.brandFirst", styles);
        WordingStyleApply.To(LoginBrandSecondText, "login.brandSecond", styles);
    }

    /// <summary>Reads the workstation wording again for a login page that was hidden rather than closed.</summary>
    private void RefreshLoginWording()
    {
        var stored = AppWordingSettingsService.ReadForWindow();
        AppWindow.Title = WindowBranding.Title("Login", stored);
        ApplyLoginWording(stored, AppWordingSettingsService.ReadStylesForWindow());
    }

    /// <summary>
    /// Offers the setup button only to a workstation that cannot read a database key of its own, so an ordinary login
    /// page keeps the shape it was designed with. The hint names the case, because a computer that holds a key copied
    /// from elsewhere needs the original password while a new one only needs a password of its own.
    /// </summary>
    private void RefreshWorkstationSetupOffer()
    {
        // The takeover is asked about first, because a workstation that can read its own key is the usual one holding
        // the old records waiting. Collapsing the plain panel is what keeps the two from stacking on the scroll.
        if (RefreshLegacyImportOffer() || !AppConfig.NeedsDatabaseKey)
        {
            SetUpComputerPanel.Visibility = Visibility.Collapsed;
            return;
        }
        SetUpComputerHintText.Text = AppConfig.HasDatabaseKeyFile
            ? "The database key on this computer was sealed by another Windows account, so its records cannot be opened. "
                + "Set up this computer with the password those records were encrypted with."
            : "This computer has no database key of its own yet. Set it up to create one, then sign in with the account "
                + "issued for this workstation.";
        SetUpComputerPanel.Visibility = Visibility.Visible;
    }

    private bool? _legacyImportOffered;

    /// <summary>
    /// Offers the takeover only where it can be done safely: the predecessor database is on this computer and this
    /// workstation has no records of its own to displace. Returns whether the offer is standing, because a page that
    /// carries it does not also carry the plain setup panel — the login page is already a scroll, and the takeover is
    /// what a workstation holding the old records wants. A computer that wants an empty register instead is sent there
    /// from inside the takeover dialog, where there is room for the choice.
    /// A page that shows no button is the complaint that reaches the clinic, so the reason is written to the launch
    /// record whenever the answer changes.
    /// </summary>
    private bool RefreshLegacyImportOffer()
    {
        var blocker = AppConfig.LegacyImportBlocker();
        if (blocker is not null)
        {
            LegacyImportPanel.Visibility = Visibility.Collapsed;
            RecordOfferDecision(false, blocker);
            return false;
        }
        LegacyImportHintText.Text = "The laboratory records of the previous program are on this computer, but not in "
            + "this workstation yet. Bring them in to keep working on them here.";
        LegacyImportPanel.Visibility = Visibility.Visible;
        RecordOfferDecision(true, null);
        return true;
    }

    private void RecordOfferDecision(bool offered, string? blocker)
    {
        if (_legacyImportOffered == offered) return;
        var firstLook = !_legacyImportOffered.HasValue;
        _legacyImportOffered = offered;
        // Silence is the ordinary desktop: a computer with no records waiting has nothing to report about them. Only a
        // page that carries the offer, and a page that changed its mind between two looks, belong in the launch record.
        if (firstLook && !offered) return;
        App.Diary(offered
            ? "login page offers the records of the previous program"
            : $"login page stopped offering the records of the previous program: {blocker}");
    }

    private bool _legacyImportPending;

    /// <summary>
    /// Queues the takeover one dispatcher turn after the press, for the same reason as the setup button: a ContentDialog
    /// raised inside the click takes the XAML island down inside CoreMessagingXP.
    /// </summary>
    private void LegacyImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_legacyImportPending) return;
        _legacyImportPending = true;
        LegacyImportButton.IsEnabled = false;
        DispatcherQueue.TryEnqueue(async () =>
        {
            try { await ImportLegacyRecordsAsync(); }
            catch (Exception error) { _ = ReportImportFailureAsync(AppConfig.Explain(error)); }
            finally { _legacyImportPending = false; LegacyImportButton.IsEnabled = true; }
        });
    }

    /// <summary>
    /// Copies the previous program's records into this workstation's folder and seals their password to this Windows
    /// account, which is the step a laboratory moving to a new desktop cannot do for itself. Nothing is asked for when
    /// this account can already read the old key; a computer that cannot is asked for the password instead.
    /// </summary>
    private async Task ImportLegacyRecordsAsync()
    {
        var blocker = AppConfig.LegacyImportBlocker();
        if (blocker is not null)
        {
            await ReportImportFailureAsync(blocker);
            RefreshLegacyImportOffer();
            return;
        }
        var asksForPassword = AppConfig.LegacyPasswordRequired;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var password = new PasswordBox
        {
            Header = "Database password the previous records were encrypted with",
            MaxLength = 72,
        };
        AutomationProperties.SetAutomationId(status, "LegacyImportStatusText");
        AutomationProperties.SetAutomationId(password, "LegacyImportPasswordInput");
        var form = new StackPanel { Spacing = 12 };
        var notice = new TextBlock
        {
            Text = "MRHUMedLIS found the records of the previous program at " + AppConfig.LegacyDatabasePath + ". They are "
                + "copied into this workstation's folder, which keeps its own empty database aside instead of deleting it, "
                + "and the previous program is left untouched. Close the previous program first, so the records are copied "
                + "while nothing is writing to them.",
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetAutomationId(notice, "LegacyImportNoticeText");
        form.Children.Add(notice);
        form.Children.Add(status);
        if (asksForPassword)
        {
            form.Children.Add(new TextBlock
            {
                Text = "This Windows account cannot read the key the old records carry, so type the database password "
                    + "MSHCMedLIS used here. It is written to this workstation's folder, never to the old one.",
                TextWrapping = TextWrapping.Wrap,
            });
            form.Children.Add(password);
        }
        var ready = false;
        var setUpInstead = false;
        Task<string?>? import = null;
        var dialog = new ContentDialog
        {
            Title = "Use the previous laboratory records",
            Content = new ScrollViewer { Content = form, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Visible },
            PrimaryButtonText = "Bring them in",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (AppConfig.NeedsDatabaseKey)
        {
            // A workstation with no key of its own has nothing worth displacing, and the laboratory may want a fresh
            // register beside the old one instead. That choice belongs here rather than under the fold of the login page.
            var fallback = new Button
            {
                Content = "Set up this computer with no previous records",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(fallback, "LegacyImportSetUpInsteadButton");
            fallback.Click += (_, _) =>
            {
                setUpInstead = true;
                dialog.Hide();
            };
            form.Children.Add(fallback);
        }
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (asksForPassword && string.IsNullOrWhiteSpace(password.Password))
            {
                status.Text = "Enter the database password the previous records were encrypted with.";
                return;
            }
            var secret = asksForPassword ? password.Password : null;
            import = Task.Run(() => AppConfig.ImportLegacyRecords(secret));
            try
            {
                var failure = await import;
                if (failure is not null)
                {
                    status.Text = failure;
                    return;
                }
                ready = true;
                password.Password = string.Empty;
                dialog.Hide();
            }
            catch (Exception error)
            {
                status.Text = AppConfig.Explain(error);
            }
        };
        try { await dialog.ShowAsync(); }
        catch (Exception error) { await ReportImportFailureAsync(AppConfig.Explain(error)); return; }
        if (setUpInstead)
        {
            // Handed off after this dialog is gone, so the setup dialog opens on a turn of its own and the takeover
            // offer stays exactly as it was until the operator decides.
            SetUpComputerButton_Click(this, new RoutedEventArgs());
            return;
        }
        // Cancel can arrive while the records are being copied; the attempt still decides the outcome.
        if (import is not null)
        {
            try { ready = (await import) is null; } catch { ready = false; }
        }
        if (!ready) return;
        int requests;
        try { requests = await Task.Run(AppConfig.CountLaboratoryRequests); }
        catch (Exception) { requests = -1; }
        RefreshWorkstationSetupOffer();
        RefreshLoginWording();
        _ = ApplyLoginLogosAsync();
        var carried = requests < 0
            ? "The records of the previous program are open here."
            : $"{requests} laboratory request{(requests == 1 ? "" : "s")} of the previous program are open here, with the accounts "
              + "that were registered there.";
        await ShowMessageAsync("The previous records are ready",
            carried + " Sign in with one of those accounts. The records of the previous program stay where they were, and "
            + "this workstation's own file is kept beside the new one.");
    }

    /// <summary>Tells the operator why the takeover did not happen, without letting a second failure escape.</summary>
    private async Task ReportImportFailureAsync(string reason)
    {
        try { await ShowMessageAsync("Use the previous laboratory records", reason); }
        catch (Exception) { LegacyImportHintText.Text = reason; }
    }

    private bool _workstationSetupPending;

    /// <summary>
    /// Queues the prompt one dispatcher turn after the press: a ContentDialog raised inside the click itself, which is how
    /// an automation script and a keyboard activation reach it, takes the XAML island down inside CoreMessagingXP.
    /// </summary>
    private void SetUpComputerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_workstationSetupPending) return;
        _workstationSetupPending = true;
        SetUpComputerButton.IsEnabled = false;
        DispatcherQueue.TryEnqueue(async () =>
        {
            try { await SetUpWorkstationAsync(); }
            catch (Exception error) { _ = ReportSetupFailureAsync(AppConfig.Explain(error)); }
            finally { _workstationSetupPending = false; SetUpComputerButton.IsEnabled = true; }
        });
    }

    /// <summary>
    /// Asks for the database password of this computer and seals it to the current Windows account, which is what
    /// Database\SetupDatabase.ps1 does for a desktop that arrives without one. The login page stays open throughout:
    /// a new clinic should not need the release folder, a terminal, or the source tree to reach its own records.
    /// </summary>
    private async Task SetUpWorkstationAsync()
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var password = new PasswordBox { Header = "Database encryption password for this computer", MaxLength = 72 };
        var confirmPassword = new PasswordBox { Header = "Confirm the password", MaxLength = 72 };
        AutomationProperties.SetAutomationId(status, "WorkstationSetupStatusText");
        AutomationProperties.SetAutomationId(password, "WorkstationKeyPasswordInput");
        AutomationProperties.SetAutomationId(confirmPassword, "WorkstationKeyConfirmInput");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = "This password seals the laboratory records of this computer to your Windows account. Write it down: "
                + "the records cannot be recovered without it, and another password opens another database.",
            TextWrapping = TextWrapping.Wrap,
        });
        form.Children.Add(status);
        form.Children.Add(password);
        form.Children.Add(confirmPassword);
        var ready = false;
        Task<string?>? setup = null;
        var dialog = new ContentDialog
        {
            Title = "Set up this computer",
            Content = new ScrollViewer { Content = form, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Visible },
            PrimaryButtonText = "Create the key",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (string.IsNullOrWhiteSpace(password.Password))
            {
                status.Text = "Enter a database encryption password.";
                return;
            }
            if (password.Password != confirmPassword.Password)
            {
                status.Text = "The two passwords do not match.";
                return;
            }
            var secret = password.Password;
            setup = Task.Run(() => AppConfig.SetUpWorkstation(secret));
            try
            {
                var failure = await setup;
                if (failure is not null)
                {
                    status.Text = failure;
                    return;
                }
                ready = true;
                password.Password = confirmPassword.Password = string.Empty;
                dialog.Hide();
            }
            catch (Exception error)
            {
                status.Text = AppConfig.Explain(error);
            }
        };
        try { await dialog.ShowAsync(); }
        catch (Exception error) { await ReportSetupFailureAsync(AppConfig.Explain(error)); return; }
        // Cancel can arrive while the key is being written; the attempt still decides the outcome.
        if (setup is not null)
        {
            try { ready = (await setup) is null; } catch { ready = false; }
        }
        if (!ready) return;
        RefreshWorkstationSetupOffer();
        RefreshLoginWording();
        _ = ApplyLoginLogosAsync();
        await ShowMessageAsync("This computer is ready",
            "The database key of this computer is set and its records are created. Sign in with the account issued for this "
            + "workstation; the first sign-in asks you to choose the password of that account.");
    }

    /// <summary>Tells the operator why the workstation could not be set up, without letting a second failure escape.</summary>
    private async Task ReportSetupFailureAsync(string reason)
    {
        try { await ShowMessageAsync("Set up this computer", reason); }
        catch (Exception) { SetUpComputerHintText.Text = reason; }
    }

    /// <summary>
    /// The two letterhead logos of this workstation, read from the slots the reports embed. The login page opens
    /// before an account is known, so it shows the workstation's own artwork rather than the shipped file.
    /// </summary>
    private Task ApplyLoginLogosAsync() => Task.WhenAll(
        LetterheadImages.ApplyAsync(LoginSealImage, ReportLetterhead.MunicipalitySlot),
        LetterheadImages.ApplyAsync(LoginLogoImage, ReportLetterhead.OfficeSlot));

    private void OnLetterheadChanged(object? sender, EventArgs e)
    {
        WindowBranding.ApplySealIcon(this);
        _ = ApplyLoginLogosAsync();
    }

    // The license notice needs a realized XamlRoot, which the window does not have while it is still activating.
    private async void LicenseNotice_Loaded(object sender, RoutedEventArgs e)
    {
        if (_licenseNoticeShown) return;
        _licenseNoticeShown = true;
        var license = await ReadLicenseAsync("License");
        // The offer was decided before this window had been drawn, and reading the workstation's own records is the one
        // step of that decision that can lose a race against a program still writing them. Asking again once the startup
        // database work has run keeps a busy desktop from sitting without the button it needs.
        RefreshWorkstationSetupOffer();
        if (license is null) return;
        if (license.Status is LicenseStatus.Expired or LicenseStatus.Invalid) await ShowLicenseRequiredAsync(license);
        else if (license.Status == LicenseStatus.Trial && DemoLicense.IsExpiringSoon())
            await ShowMessageAsync("Demo License", DemoLicense.ExpiringMessage);
    }

    /// <summary>
    /// Reads the license for a UI handler. Verification opens the encrypted database, and an exception that
    /// escapes an async void method reaches App.OnUnhandledException, which logs it and lets the process die.
    /// A license that cannot be read must not sign the machine in, so callers stop when this returns null.
    /// </summary>
    private async Task<WorkstationLicense?> ReadLicenseAsync(string title)
    {
        try { return await Task.Run(LicenseService.ReadAsync); }
        catch (Exception error)
        {
            // A workstation that cannot open its records yet is one button away from fixing it, and a modal naming that
            // button would sit on top of it: the login page carries the reason instead.
            if (AppConfig.NeedsDatabaseKey)
            {
                RefreshWorkstationSetupOffer();
                return null;
            }
            await ShowMessageAsync(title, "The license for this workstation could not be read.\n\n" + AppConfig.Explain(error));
            return null;
        }
    }

    private async Task ShowLicenseRequiredAsync(WorkstationLicense license)
    {
        var dialog = new ContentDialog
        {
            Title = license.Status == LicenseStatus.Invalid ? "Invalid License" : "License Required",
            Content = $"{license.Detail}\n\nDevice ID: {license.DeviceId}\nProduct ID: {license.ProductId}\n\n"
                + $"Contact {DemoLicense.ContactEmail} to obtain a license key for this workstation.",
            PrimaryButtonText = "Open License Activation",
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) LicenseActivationWindow.Show();
    }

    private void LoginEmailLink_Click(object sender, RoutedEventArgs e) => LicenseActivationWindow.Show();

    private void SetWindowSize(int width, int height)
    {
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = width, Height = height });
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = width;
            presenter.PreferredMinimumHeight = height;
        }
    }

    private void CenterOnScreen()
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        var x = area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2;
        var y = area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2;
        AppWindow.Move(new Windows.Graphics.PointInt32 { X = x, Y = y });
    }

    private void RegenerateCaptcha()
    {
        _captchaCode = CaptchaService.GenerateCode();

        CaptchaNoise.Children.Clear();
        CaptchaChars.Children.Clear();

        var rng = Random.Shared;

        for (var i = 0; i < 7; i++)
        {
            var line = new Line
            {
                X1 = rng.Next(0, 140),
                Y1 = rng.Next(0, 56),
                X2 = rng.Next(0, 140),
                Y2 = rng.Next(0, 56),
                Stroke = new SolidColorBrush(CaptchaColors[rng.Next(CaptchaColors.Length)]),
                StrokeThickness = rng.Next(1, 3),
                Opacity = 0.35,
            };
            CaptchaNoise.Children.Add(line);
        }

        foreach (var ch in _captchaCode)
        {
            var block = new TextBlock
            {
                Text = ch.ToString(),
                FontSize = 26,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(CaptchaColors[rng.Next(CaptchaColors.Length)]),
                Margin = new Thickness(6, rng.Next(-4, 5), 6, 0),
                RenderTransform = new RotateTransform { Angle = rng.Next(-25, 26) },
            };
            CaptchaChars.Children.Add(block);
        }

        CaptchaInput.Text = string.Empty;
    }

    private void RefreshCaptchaButton_Click(object sender, RoutedEventArgs e) => RegenerateCaptcha();

    private void ShowPasswordCheck_Checked(object sender, RoutedEventArgs e)
    {
        PasswordRevealInput.Text = PasswordInput.Password;
        PasswordInput.Visibility = Visibility.Collapsed;
        PasswordRevealInput.Visibility = Visibility.Visible;
    }

    private void ShowPasswordCheck_Unchecked(object sender, RoutedEventArgs e)
    {
        PasswordInput.Password = PasswordRevealInput.Text;
        PasswordRevealInput.Visibility = Visibility.Collapsed;
        PasswordInput.Visibility = Visibility.Visible;
    }

    private void PasswordRevealInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PasswordInput.Visibility == Visibility.Collapsed)
        {
            PasswordInput.Password = PasswordRevealInput.Text;
        }
    }

    private string CurrentPassword =>
        ShowPasswordCheck.IsChecked == true ? PasswordRevealInput.Text : PasswordInput.Password;

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        UsernameInput.Text = string.Empty;
        PasswordInput.Password = string.Empty;
        PasswordRevealInput.Text = string.Empty;
        ShowPasswordCheck.IsChecked = false;
        RegenerateCaptcha();
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var license = await ReadLicenseAsync("Login");
        if (license is null)
        {
            RegenerateCaptcha();
            return;
        }
        if (license.Status is LicenseStatus.Expired or LicenseStatus.Invalid)
        {
            await ShowLicenseRequiredAsync(license);
            RegenerateCaptcha();
            return;
        }

        if (string.IsNullOrWhiteSpace(UsernameInput.Text) || string.IsNullOrWhiteSpace(CurrentPassword))
        {
            await ShowMessageAsync("Login", "Please enter your username and password.");
            return;
        }

        if (!string.Equals(CaptchaInput.Text.Trim(), _captchaCode, StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync("Login", "The captcha code you entered is incorrect. Please try again.");
            RegenerateCaptcha();
            return;
        }

        LoginButton.IsEnabled = ClearButton.IsEnabled = CreateAccountLink.IsEnabled = ForgotPasswordLink.IsEnabled = false;

        try
        {
            var username = UsernameInput.Text.Trim();
            var password = CurrentPassword;

            var user = await Task.Run(() => DatabaseService.GetUserByUsernameAsync(username));

            if (user is null || !await Task.Run(() => BCryptHasher.Verify(password, user.PasswordHash)))
            {
                await ShowMessageAsync("Login", "Invalid username or password.");
                RegenerateCaptcha();
                return;
            }

            if (user.AccountStatus != "Active")
            {
                await ShowMessageAsync("Account approval", "This account is pending approval or deactivated. Contact the Laboratory Administrator.");
                RegenerateCaptcha();
                return;
            }
            if (user.RoleName is not (AccountRoles.Mls or AccountRoles.Administrator or AccountRoles.Superuser))
                throw new InvalidOperationException("This account has no authorized landing page.");

            // Seeded privileged accounts ship with repository-known passwords and cannot open the app
            // until the password is replaced.
            if (DatabaseService.UsesDefaultSeedPassword(user) &&
                !await ChangeInitialPasswordAsync(user.Id, password))
            {
                await ShowMessageAsync("Initial password required",
                    "This account still uses its initial password. Sign in again after setting a new one.");
                RegenerateCaptcha();
                return;
            }

            await Task.Run(async () => await AccountSession.StartAsync(user.Id));
            var actorId = user.Id;
            user.PasswordHash = string.Empty;
            await Task.Run(async () =>
            {
                using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
                await AuditService.RecordAsync(connection, null, actorId, "Login");
            });
            Window landing = user.RoleName == AccountRoles.Mls ? new LabEntryWindow(user) : new AdministratorWindow(user);
            landing.Activate();
            _navigating = true;
            Close();
        }
        catch (Exception ex)
        {
            AccountSession.End();
            await ShowMessageAsync("Login Error", $"Could not sign in.\n\n{ex.Message}");
        }
        finally
        {
            LoginButton.IsEnabled = ClearButton.IsEnabled = CreateAccountLink.IsEnabled = ForgotPasswordLink.IsEnabled = true;
        }
    }

    private async void ForgotPasswordLink_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PasswordRecoveryDialog { XamlRoot = Content.XamlRoot, RequestedTheme = ((FrameworkElement)Content).ActualTheme };
        await dialog.ShowAsync();
        RegenerateCaptcha();
    }

    private void CreateAccountLink_Click(object sender, RoutedEventArgs e)
    {
        var registerWindow = new RegisterWindow();
        registerWindow.Activate();
        _navigating = true;
        Close();
    }

    private async Task<bool> ChangeInitialPasswordAsync(int userId, string currentPassword)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var newPassword = new PasswordBox { Header = "New password (at least 8 characters)", MaxLength = 72 };
        var confirmPassword = new PasswordBox { Header = "Confirm new password", MaxLength = 72 };
        AutomationProperties.SetAutomationId(newPassword, "InitialPasswordInput");
        AutomationProperties.SetAutomationId(confirmPassword, "InitialPasswordConfirmInput");
        AutomationProperties.SetAutomationId(status, "InitialPasswordStatusText");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = "This account is still using the password it was created with. Set a new password before the laboratory data is opened.",
            TextWrapping = TextWrapping.Wrap,
        });
        form.Children.Add(status);
        form.Children.Add(newPassword);
        form.Children.Add(confirmPassword);
        var changed = false;
        Task? changeTask = null;
        var dialog = new ContentDialog
        {
            Title = "Set a new password",
            Content = new ScrollViewer { Content = form, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Visible },
            PrimaryButtonText = "Change password",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (newPassword.Password != confirmPassword.Password)
            {
                status.Text = "The new passwords do not match.";
                return;
            }
            changeTask = Task.Run(() => DatabaseService.ChangeOwnDefaultPasswordAsync(userId, currentPassword, newPassword.Password));
            try
            {
                await changeTask;
                changed = true;
                dialog.Hide();
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
            }
        };
        await dialog.ShowAsync();
        // Cancel can arrive while the change is in flight; the commit still decides the outcome.
        if (changeTask is not null)
        {
            try { await changeTask; changed = true; } catch { }
        }
        return changed;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }
}
