using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

public sealed partial class AdministratorWindow : Window
{
    private readonly User _actor;
    private readonly IdleSignOutMonitor _idleMonitor;
    private readonly OverdueWatch _overdue;
    private bool _busy;
    private bool _navigating;
    private bool _isClosed;
    private bool _sessionExpired;
    private int _editedUserId;
    private bool _vendorAccount;
    private List<Role> _allRoles = [];
    private string _section = string.Empty;
    private ActivityUserFilter? _activityFilter;
    private string _activityFilterLabel = string.Empty;
    private bool _syncingActivityUsers;

    public AdministratorWindow(User user)
    {
        InitializeComponent();
        WindowBranding.Apply(this, "Dashboard");
        _actor = user;
        // The dashboard names this clinic in its identity line, so a workstation that renamed the application reads
        // its own name the moment an administrator opens it. The standing controls of the page print the text the
        // application ships with.
        var wording = AppWordingSettingsService.ReadForWindow();
        var styles = AppWordingSettingsService.ReadStylesForWindow();
        // The account number is an internal key, so the header names the clinic, the signed-in account and its role.
        AdminIdentityText.Text = $"{AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, wording)} • {user.Username} • {user.RoleName}";
        WordingStyleApply.To(AdminIdentityText, AppWordingCatalog.ApplicationNameKey, styles);
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = true;
            presenter.IsMaximizable = true;
            presenter.PreferredMinimumWidth = Math.Min(1060, area.WorkArea.Width);
            presenter.PreferredMinimumHeight = Math.Min(700, area.WorkArea.Height);
            // The signed-in dashboard opens filling the screen, and the caption keeps its minimize and restore buttons.
            presenter.Maximize();
        }
        LaboratorySection.ActorId = user.Id;
        LaboratorySection.Run = RunAsync;
        DashboardSection.ActorId = user.Id;
        DashboardSection.Run = RunAsync;
        SettingsSection.Actor = user;
        SettingsSection.WindowId = AppWindow.Id;
        SettingsSection.Run = RunAsync;
        SettingsSection.AccessDenied += (_, _) =>
        {
            SettingsTab.Visibility = Visibility.Collapsed;
            SelectSection(_section == "Settings" ? "Dashboard" : _section);
        };
        SuperAdminSection.Actor = user;
        SuperAdminSection.WindowId = AppWindow.Id;
        SuperAdminSection.Run = RunAsync;
        SuperAdminSection.AccessDenied += (_, _) => HideVendorTabs("SuperAdmin");
        WorkstationLicenseSection.Actor = user;
        WorkstationLicenseSection.Run = RunAsync;
        WorkstationLicenseSection.AccessDenied += (_, _) => HideVendorTabs("WorkstationLicense");
        LaboratorySection.ReportStateChanged += (_, _) => AdminRoot.IsEnabled = !_busy && !LaboratorySection.HasOpenReport;
        // The header carries the same two logos the reports embed, so the vendor page changes them here as well.
        _ = ApplyAdminLogosAsync();
        LetterheadImages.Changed += OnLetterheadChanged;
        // Every dashboard figure opens the entries list on the records it counted, so one drill-down path serves the page.
        DashboardSection.EntriesRequested += async (_, request) => await RunAsync(async () =>
        {
            SelectSection("Laboratory");
            await LaboratorySection.ApplyFilterAsync(request.Filter, request.Label);
        });
        _idleMonitor = new IdleSignOutMonitor(this, IdleSignOutMonitor.DefaultTimeout, () =>
        {
            _sessionExpired = true;
            SessionDialogs.Expire(this);
            LaboratorySection.ExpireSession();
        }, () => !_isClosed && !_busy && !_navigating && !LaboratorySection.HasOpenReport, () => SignOutAsync(idle: true));
        _overdue = OverdueWatch.Start();
        _overdue.Monitor(user.Id);
        _overdue.Present(this, LaboratorySection,
            () => { SelectSection("Laboratory"); return Task.CompletedTask; },
            () => { if (!_isClosed && !_navigating) _idleMonitor.Start(); });
        AppWindow.Closing += (_, args) =>
        {
            args.Cancel = (_busy || LaboratorySection.HasOpenReport) && !_navigating;
            if (args.Cancel || _navigating) { if (!args.Cancel) _idleMonitor.Stop(); return; }
            // Closing the window keeps overdue monitoring alive; the tray menu is the way out.
            args.Cancel = _overdue.HideToTray(this);
            _idleMonitor.Stop();
        };
        _idleMonitor.Start();
        PasswordRequestsList.SelectionChanged += (_, _) => IdentityVerifiedCheck.IsChecked = false;
        Closed += (_, _) =>
        {
            _isClosed = true;
            LetterheadImages.Changed -= OnLetterheadChanged;
            _overdue.Retire(this);
            _idleMonitor.Stop();
            if (!_navigating) MainWindow.ShowLogin();
        };
        SelectSection("Dashboard");
        ((FrameworkElement)Content).Loaded += async (_, _) => await RunAsync(async () =>
        {
            // The two tab gates and the rank list are independent reads, so they are taken at once; the window is
            // painted after all three, in the order the visibility decisions below already follow.
            var settingsGate = Task.Run(() => AdministratorSettingsService.CanAccessAsync(_actor.Id));
            var vendorGate = Task.Run(() => AdministratorSettingsService.IsSuperAdminAsync(_actor.Id));
            var rolesRead = Task.Run(DatabaseService.GetRolesAsync);
            var canAccessSettings = await settingsGate;
            SettingsTab.Visibility = canAccessSettings ? Visibility.Visible : Visibility.Collapsed;
            if (!canAccessSettings && _section == "Settings") SelectSection("Dashboard");
            var canOpenSuperAdmin = await vendorGate;
            _vendorAccount = canOpenSuperAdmin;
            SuperAdminTab.Visibility = canOpenSuperAdmin ? Visibility.Visible : Visibility.Collapsed;
            WorkstationLicenseTab.Visibility = canOpenSuperAdmin ? Visibility.Visible : Visibility.Collapsed;
            if (!canOpenSuperAdmin && _section is "SuperAdmin" or "WorkstationLicense") SelectSection("Dashboard");
            // The card offers the ranks this actor may hand out: every one of them for the vendor account, and for an
            // ordinary Superuser everything short of the rank only it can receive.
            _allRoles = await rolesRead;
            AdminRoleInput.ItemsSource = _allRoles.Where(CanGiveRole).ToList();
            NewUser();
            await DashboardSection.LoadAsync();
        });
    }

    /// <summary>The header logos of this workstation, read from the same slots every report embeds.</summary>
    private Task ApplyAdminLogosAsync() => Task.WhenAll(
        LetterheadImages.ApplyAsync(AdminSealImage, ReportLetterhead.MunicipalitySlot),
        LetterheadImages.ApplyAsync(AdminLogoImage, ReportLetterhead.OfficeSlot));

    private void OnLetterheadChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        WindowBranding.ApplySealIcon(this);
        _ = ApplyAdminLogosAsync();
    }

    /// <summary>
    /// Both vendor tabs stand or fall on the same account, so a refusal hides them together and leaves the dashboard on
    /// a section this actor may actually read.
    /// </summary>
    private void HideVendorTabs(string section)
    {
        SuperAdminTab.Visibility = Visibility.Collapsed;
        WorkstationLicenseTab.Visibility = Visibility.Collapsed;
        if (_section == section) SelectSection("Dashboard");
    }

    private Task RunAsync(Func<Task> action) => RunAsync(action, signingOut: false);

    private async Task RunAsync(Func<Task> action, bool signingOut)
    {
        if (_busy || _isClosed || (_sessionExpired && !signingOut)) return;
        _busy = true;
        AdminRoot.IsEnabled = false;
        AdminProgress.IsActive = true;
        AdminStatusText.Text = "Working…";
        var status = "Ready";
        AccountRefusalException? refusal = null;
        try { await action(); }
        catch (AccountRefusalException ex) { status = ex.Message; refusal = ex; }
        catch (Exception ex) { status = ex.Message; }
        _busy = false;
        if (_isClosed) return;
        // Operators and smoke scripts wait on this line, so it may only appear once the page accepts input again.
        AdminRoot.IsEnabled = !LaboratorySection.HasOpenReport;
        AdminProgress.IsActive = false;
        AdminStatusText.Text = status;
        // The card was just filled in, so the eye is on it rather than on the status bar; a refusal also arrives as a
        // dialog, which names the vendor accounts that can lift it.
        if (refusal is not null) await ShowMessageAsync(refusal.Title, refusal.Message);
    }

    private async void Section_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var section = (string)((ToggleButton)sender).Tag;
        if (section is "Settings" or "SuperAdmin" or "WorkstationLicense")
        {
            try
            {
                if (section == "Settings")
                {
                    await SettingsSection.LoadAsync();
                    SettingsTab.Visibility = Visibility.Visible;
                }
                else if (section == "SuperAdmin")
                {
                    await SuperAdminSection.LoadAsync();
                    SuperAdminTab.Visibility = Visibility.Visible;
                }
                else
                {
                    await WorkstationLicenseSection.LoadAsync();
                    WorkstationLicenseTab.Visibility = Visibility.Visible;
                }
                SelectSection(section);
            }
            catch
            {
                SelectSection(_section);
                throw;
            }
            return;
        }
        SelectSection(section);
        switch (_section)
        {
            case "Dashboard": await DashboardSection.LoadAsync(); break;
            case "Users": await LoadUsersAsync(); break;
            case "Passwords": await LoadRequestsAsync(); break;
            case "Laboratory": await LaboratorySection.LoadAsync(); break;
            case "Activity": await LoadActivityAsync(); break;
        }
    });

    private void SelectSection(string section)
    {
        _section = section;
        DashboardTab.IsChecked = _section == "Dashboard";
        UsersTab.IsChecked = _section == "Users";
        PasswordRequestsTab.IsChecked = _section == "Passwords";
        LaboratoryEntriesTab.IsChecked = _section == "Laboratory";
        ActivityLogTab.IsChecked = _section == "Activity";
        SettingsTab.IsChecked = _section == "Settings";
        SuperAdminTab.IsChecked = _section == "SuperAdmin";
        WorkstationLicenseTab.IsChecked = _section == "WorkstationLicense";
        SettingsSection.Visibility = _section == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        SuperAdminSection.Visibility = _section == "SuperAdmin" ? Visibility.Visible : Visibility.Collapsed;
        WorkstationLicenseSection.Visibility = _section == "WorkstationLicense" ? Visibility.Visible : Visibility.Collapsed;
        DashboardSection.Visibility = _section == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
        UsersSection.Visibility = _section == "Users" ? Visibility.Visible : Visibility.Collapsed;
        PasswordsSection.Visibility = _section == "Passwords" ? Visibility.Visible : Visibility.Collapsed;
        LaboratorySection.Visibility = _section == "Laboratory" ? Visibility.Visible : Visibility.Collapsed;
        ActivitySection.Visibility = _section == "Activity" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadUsersAsync()
    {
        var actorId = _actor.Id;
        var search = UserSearchInput.Text.Trim();
        UsersList.ItemsSource = await Task.Run(() => AccountAdminService.GetUsersAsync(actorId, search));
        NewUser();
    }

    /// <summary>
    /// The ranks this actor may give an account. The vendor account gives any of them, an ordinary Superuser stops
    /// short of the rank it holds alone, and a Laboratory Administrator works the registration role.
    /// </summary>
    private bool CanGiveRole(Role role) => _actor.RoleName != AccountRoles.Superuser
        ? role.Name == AccountRoles.Mls
        : _vendorAccount || role.Name != AccountRoles.Superuser;

    private void NewUser()
    {
        _editedUserId = 0;
        UsersList.SelectedItem = null;
        UserEditorTitle.Text = "New account";
        AdminUsernameInput.Text = AdminFirstNameInput.Text = AdminMiddleNameInput.Text = AdminLastNameInput.Text = AdminEmailInput.Text = string.Empty;
        AdminPrcLicenseNumberInput.Text = string.Empty;
        AdminInitialPasswordInput.Password = string.Empty;
        AdminInitialPasswordInput.Visibility = Visibility.Visible;
        AdminInitialPasswordInput.Header = "Initial Password * (new accounts only)";
        AdminRoleInput.ItemsSource = _allRoles.Where(CanGiveRole).ToList();
        AdminRoleInput.SelectedIndex = 0;
        AdminRoleInput.IsEnabled = true;
        SetProfileInputsEnabled(true);
        SaveUserButton.IsEnabled = true;
        ApproveUserButton.IsEnabled = DeactivateUserButton.IsEnabled = ReactivateUserButton.IsEnabled = false;
        UserStateText.Text = "Accounts created here are approved by the acting administrator.";
    }

    private void NewUserButton_Click(object sender, RoutedEventArgs e) => NewUser();

    /// <summary>The profile fields open and close together, so a locked account reads as one card rather than six boxes.</summary>
    private void SetProfileInputsEnabled(bool enabled)
    {
        AdminUsernameInput.IsEnabled = AdminFirstNameInput.IsEnabled = AdminMiddleNameInput.IsEnabled =
            AdminLastNameInput.IsEnabled = AdminEmailInput.IsEnabled = AdminPrcLicenseNumberInput.IsEnabled = enabled;
    }

    private void UsersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UsersList.SelectedItem is not User user) return;
        _editedUserId = user.Id;
        // The account number is an internal key, so the card names the account it has open instead.
        UserEditorTitle.Text = $"Edit the user {user.Username}";
        AdminUsernameInput.Text = user.Username;
        AdminFirstNameInput.Text = user.FirstName;
        AdminMiddleNameInput.Text = user.MiddleName ?? string.Empty;
        AdminLastNameInput.Text = user.LastName;
        AdminEmailInput.Text = user.EmailAddress;
        AdminPrcLicenseNumberInput.Text = user.PrcLicenseNumber;
        AdminInitialPasswordInput.Password = string.Empty;
        // A superuser rank the vendor issued is open to the superusers beside it for its text, so the box also carries
        // the rank the account already holds even though this actor cannot hand it out. That rank stays closed below.
        var roleOptions = _allRoles.Where(role => CanGiveRole(role) || role.Id == user.RoleId).ToList();
        AdminRoleInput.ItemsSource = roleOptions;
        AdminRoleInput.SelectedItem = roleOptions.FirstOrDefault(role => role.Id == user.RoleId);
        var privileged = user.RoleName == AccountRoles.Superuser;
        var ownAccount = user.Id == _actor.Id;
        // A vendor identity name is the thing the vendor predicates match, so the rows that carry one are not ordinary
        // peers: they stay the vendor's own, and super.admin's row is closed to every hand, itself included.
        var identityRow = DatabaseService.IsPermanentUsername(user.Username);
        var superuserActor = _actor.RoleName == AccountRoles.Superuser;
        // Standing over an account — approve, deactivate, create — is what an administrator holds, and only for MLS
        // accounts. A Superuser runs any ordinary account and any superuser rank the vendor issued, and the vendor
        // account reaches the other identities beside it.
        var manageable = !ownAccount && (privileged
            ? superuserActor && (_vendorAccount || !identityRow)
            : superuserActor || user.RoleName == AccountRoles.Mls);
        var editable = !ownAccount && superuserActor && (!privileged || _vendorAccount || !identityRow);
        SetProfileInputsEnabled(editable);
        // The rank is the vendor's to give and to take back, so a peer edits the person it is shown without ever
        // opening the role box, and a laboratory account stays short of the rank the same way.
        AdminRoleInput.IsEnabled = editable && (!privileged || _vendorAccount);
        SaveUserButton.IsEnabled = editable;
        // A superuser rank is writable by any superuser that may edit it, which is how a colleague is brought back
        // without the reset-code workflow. A laboratory account stays with the vendor alone, and an identity row keeps
        // its stored password out of the card for every hand.
        var setPassword = editable && (privileged ? !identityRow : _vendorAccount);
        AdminInitialPasswordInput.Visibility = setPassword ? Visibility.Visible : Visibility.Collapsed;
        // The field is the new-account one, so its label says what an empty box means once an account already exists.
        AdminInitialPasswordInput.Header = setPassword
            ? "New Password (leave empty to keep the current one)" : "Initial Password * (new accounts only)";
        ApproveUserButton.IsEnabled = manageable && user.AccountStatus == "Pending";
        // The standing is two named buttons rather than one that changes its own name, so the label the operator reads
        // is always the action that press takes.
        var switchable = manageable && user.AccountStatus != "Pending";
        DeactivateUserButton.IsEnabled = switchable && user.AccountStatus == "Active";
        ReactivateUserButton.IsEnabled = switchable && user.AccountStatus != "Active";
        var lockNote = editable ? string.Empty
            : " The saved details are read-only here, please contact the user mshc.superuser or super.admin for editing this account.";
        var passwordNote = setPassword ? string.Empty : " Password changes require the approved reset-code workflow.";
        UserStateText.Text = $"Status: {user.AccountStatus}." + lockNote + passwordNote;
    }

    private async void SaveUserButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (AdminRoleInput.SelectedItem is not Role role) throw new ArgumentException("Select a role.");
        var user = new User
        {
            Id = _editedUserId, Username = AdminUsernameInput.Text.Trim(), FirstName = AdminFirstNameInput.Text.Trim(),
            MiddleName = AdminMiddleNameInput.Text.Trim(), LastName = AdminLastNameInput.Text.Trim(),
            EmailAddress = AdminEmailInput.Text.Trim(), RoleId = role.Id,
            PrcLicenseNumber = AdminPrcLicenseNumberInput.Text.Trim()
        };
        var actorId = _actor.Id;
        var password = AdminInitialPasswordInput.Password;
        if (user.Id == 0) await Task.Run(() => AccountAdminService.CreateUserAsync(actorId, user, password));
        else await Task.Run(() => AccountAdminService.UpdateUserAsync(actorId, user, password.Length > 0 ? password : null));
        AdminInitialPasswordInput.Password = string.Empty;
        await LoadUsersAsync();
    });

    private async void ApproveUserButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (UsersList.SelectedItem is not User user) throw new ArgumentException("Select an account.");
        if (await ConfirmAsync("Approve account?", $"Allow {user.Username} to sign in as {user.RoleName}?"))
        {
            var actorId = _actor.Id;
            var userId = user.Id;
            await Task.Run(() => AccountAdminService.ApproveUserAsync(actorId, userId));
            await LoadUsersAsync();
        }
    });

    private async void DeactivateUserButton_Click(object sender, RoutedEventArgs e) => await SwitchStandingAsync(activate: false);

    private async void ReactivateUserButton_Click(object sender, RoutedEventArgs e) => await SwitchStandingAsync(activate: true);

    private async Task SwitchStandingAsync(bool activate) => await RunAsync(async () =>
    {
        if (UsersList.SelectedItem is not User user) throw new ArgumentException("Select an account.");
        if (await ConfirmAsync(activate ? "Reactivate account?" : "Deactivate account?", $"{user.Username}: laboratory records and activity history will be preserved."))
        {
            var actorId = _actor.Id;
            var userId = user.Id;
            await Task.Run(() => AccountAdminService.SetActiveAsync(actorId, userId, activate));
            await LoadUsersAsync();
        }
    });

    private async Task LoadRequestsAsync()
    {
        var actorId = _actor.Id;
        PasswordRequestsList.ItemsSource = await Task.Run(() => AccountRecoveryService.GetRequestsAsync(actorId));
        IdentityVerifiedCheck.IsChecked = false;
    }

    private async void ApproveResetButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (PasswordRequestsList.SelectedItem is not PasswordResetRequest request) throw new ArgumentException("Select a password request.");
        if (IdentityVerifiedCheck.IsChecked != true) throw new ArgumentException("Verify this person's identity before issuing a code.");
        var actorId = _actor.Id;
        var requestId = request.Id;
        var code = await Task.Run(() => AccountRecoveryService.ApproveAsync(actorId, requestId));
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = $"Give this code only to the verified owner of {request.Username}. It expires in 15 minutes and can be used once.", TextWrapping = TextWrapping.Wrap });
        var codeInput = new TextBox { Text = code, IsReadOnly = true, FontSize = 18, TextWrapping = TextWrapping.Wrap };
        // The issued code is shown for reading, not typing, so it wears the inert chrome rather than the input ring.
        codeInput.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["InertRingBrush"];
        codeInput.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["InertFillBrush"];
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(codeInput, "IssuedResetCode");
        content.Children.Add(codeInput);
        content.Children.Add(new TextBlock { Text = "The code is not saved in plaintext and will not be shown again.", TextWrapping = TextWrapping.Wrap });
        await SessionDialogs.ShowAsync(new ContentDialog { Title = "Reset code issued", Content = content, CloseButtonText = "Done", XamlRoot = Content.XamlRoot });
        codeInput.Text = string.Empty;
        await LoadRequestsAsync();
    });

    private async void RejectResetButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (PasswordRequestsList.SelectedItem is not PasswordResetRequest request) throw new ArgumentException("Select a password request.");
        if (await ConfirmAsync("Reject password request?", $"Reject the request for {request.Username}? The password will not change."))
        {
            var actorId = _actor.Id;
            var requestId = request.Id;
            await Task.Run(() => AccountRecoveryService.RejectAsync(actorId, requestId));
            await LoadRequestsAsync();
        }
    });

    /// <summary>
    /// One row of the Activity Log account filter. The leading row carries no filter at all, which keeps it apart from an
    /// account row whose actor is blank, because a blank actor is a real group of system events.
    /// </summary>
    private sealed record ActivityUserChoice(string Label, string Display, ActivityUserFilter? Filter)
    {
        public override string ToString() => Display;
    }

    private async Task LoadActivityAsync()
    {
        var actorId = _actor.Id;
        var search = ActivitySearchInput.Text.Trim();
        var filter = _activityFilter;
        var data = await Task.Run(async () =>
        {
            var entries = await AuditService.GetEntriesAsync(actorId, search, filter);
            var accounts = await AuditService.GetActivitySummaryAsync(actorId);
            return (entries, accounts);
        });
        ActivityList.ItemsSource = data.entries;
        ActivityFilterText.Text = $"Users Activity: {_activityFilterLabel} • " + (data.entries.Count >= AuditService.ActivityWindow
            ? $"newest {data.entries.Count:N0} matching events — search to reach older ones"
            : $"{data.entries.Count:N0} matching events");
        ActivityFilterText.Visibility = ClearActivityFilterButton.Visibility = filter is null ? Visibility.Collapsed : Visibility.Visible;
        ShowActivityAccounts(data.accounts);
    }

    private void ShowActivityAccounts(List<LaboratoryStatusSlice> accounts)
    {
        var choices = new List<ActivityUserChoice> { new(string.Empty, "Every account", null) };
        choices.AddRange(accounts.Select(account => new ActivityUserChoice(account.Label, account.Label,
            new ActivityUserFilter(account.Key.Length == 0 ? null : int.Parse(account.Key, System.Globalization.CultureInfo.InvariantCulture)))));
        // Rebuilding the list fires a selection change of its own, so the reload is muted while the rows are swapped.
        _syncingActivityUsers = true;
        ActivityUserInput.ItemsSource = choices;
        ActivityUserInput.SelectedIndex = Math.Max(0, choices.FindIndex(choice => choice.Filter == _activityFilter));
        _syncingActivityUsers = false;
    }

    private async void ActivityUserInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingActivityUsers) return;
        var choice = ActivityUserInput.SelectedItem as ActivityUserChoice;
        _activityFilter = choice?.Filter;
        _activityFilterLabel = choice?.Label ?? string.Empty;
        ActivitySearchInput.Text = string.Empty;
        await RunAsync(LoadActivityAsync);
    }

    private async void ClearActivityFilterButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        _activityFilter = null;
        _activityFilterLabel = string.Empty;
        ActivitySearchInput.Text = string.Empty;
        await LoadActivityAsync();
    });

    private async void RefreshUsersButton_Click(object sender, RoutedEventArgs e) => await RunAsync(LoadUsersAsync);
    private async void RefreshRequestsButton_Click(object sender, RoutedEventArgs e) => await RunAsync(LoadRequestsAsync);
    private async void RefreshActivityButton_Click(object sender, RoutedEventArgs e) => await RunAsync(LoadActivityAsync);

    private async Task<bool> ConfirmAsync(string title, string message) => await SessionDialogs.ShowAsync(new ContentDialog
    {
        Title = title, Content = message, PrimaryButtonText = "Confirm", CloseButtonText = "Cancel",
        DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
    }) == ContentDialogResult.Primary;

    private async Task ShowMessageAsync(string title, string message) => await SessionDialogs.ShowAsync(new ContentDialog
    {
        Title = title, Content = message, CloseButtonText = "OK", XamlRoot = Content.XamlRoot
    });

    private async void AdminSignOutButton_Click(object sender, RoutedEventArgs e) => await SignOutAsync(idle: false);

    private async Task SignOutAsync(bool idle) => await RunAsync(async () =>
    {
        if (LaboratorySection.HasOpenReport || _navigating) return;
        var actorId = _actor.Id;
        await Task.Run(async () =>
        {
            using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
            await AuditService.RecordAsync(connection, null, actorId, "Logout",
                details: idle ? IdleSignOutMonitor.IdleLogoutDetail : "");
        });
        MainWindow.ShowLogin();
        _navigating = true;
        _overdue.Retire(this);
        _idleMonitor.Stop();
        Close();
    }, signingOut: true);
}
