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
    private string _section = string.Empty;
    private ActivityUserFilter? _activityFilter;
    private string _activityFilterLabel = string.Empty;
    private LaboratoryEntryGrouping _displayedGrouping = LaboratoryEntryGrouping.MedicalTechnologist;

    public AdministratorWindow(User user)
    {
        InitializeComponent();
        WindowBranding.Apply(this, "dashboard");
        _actor = user;
        // The dashboard names this clinic in its identity line, so a workstation that renamed the application reads
        // its own name the moment an administrator opens it. The standing controls of the page print the text the
        // application ships with.
        var wording = AppWordingSettingsService.ReadForWindow();
        var styles = AppWordingSettingsService.ReadStylesForWindow();
        AdminIdentityText.Text = $"{AppWordingCatalog.Effective(AppWordingCatalog.ApplicationNameKey, wording)} • {user.Username} • USER ID {user.Id} • {user.RoleName}";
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
        SettingsSection.Actor = user;
        SettingsSection.WindowId = AppWindow.Id;
        SettingsSection.Run = RunAsync;
        SettingsSection.AccessDenied += (_, _) =>
        {
            SettingsTab.Visibility = Visibility.Collapsed;
            SelectSection(_section == "Settings" ? "Status" : _section);
        };
        SuperAdminSection.Actor = user;
        SuperAdminSection.WindowId = AppWindow.Id;
        SuperAdminSection.Run = RunAsync;
        SuperAdminSection.AccessDenied += (_, _) => HideVendorTabs("SuperAdmin");
        WorkstationLicenseSection.Actor = user;
        WorkstationLicenseSection.Run = RunAsync;
        WorkstationLicenseSection.AccessDenied += (_, _) => HideVendorTabs("WorkstationLicense");
        LaboratorySection.ReportStateChanged += (_, _) => AdminRoot.IsEnabled = !_busy && !LaboratorySection.HasOpenReport;
        UsersActivityChart.SliceInvoked += UsersActivityChart_SliceInvoked;
        LaboratoryEntriesChart.SliceInvoked += async (_, slice) => await OpenLaboratoryFilterAsync(_displayedGrouping, slice);
        LaboratoryRequestsChart.SliceInvoked += async (_, slice) => await OpenLaboratoryFilterAsync(LaboratoryEntryGrouping.ReleasedLaboratoryType, slice);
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
            _overdue.Retire(this);
            _idleMonitor.Stop();
            if (!_navigating) MainWindow.ShowLogin();
        };
        SelectSection("Status");
        ((FrameworkElement)Content).Loaded += async (_, _) => await RunAsync(async () =>
        {
            var canAccessSettings = await Task.Run(() => AdministratorSettingsService.CanAccessAsync(_actor.Id));
            SettingsTab.Visibility = canAccessSettings ? Visibility.Visible : Visibility.Collapsed;
            if (!canAccessSettings && _section == "Settings") SelectSection("Status");
            var canOpenSuperAdmin = await Task.Run(() => AdministratorSettingsService.IsSuperAdminAsync(_actor.Id));
            SuperAdminTab.Visibility = canOpenSuperAdmin ? Visibility.Visible : Visibility.Collapsed;
            WorkstationLicenseTab.Visibility = canOpenSuperAdmin ? Visibility.Visible : Visibility.Collapsed;
            if (!canOpenSuperAdmin && _section is "SuperAdmin" or "WorkstationLicense") SelectSection("Status");
            var roles = await Task.Run(() => DatabaseService.GetRegistrationRolesAsync());
            AdminRoleInput.ItemsSource = roles.Where(role => _actor.RoleName == AccountRoles.Superuser || role.Name == AccountRoles.Mls).ToList();
            NewUser();
            await LoadStatusAsync();
        });
    }

    /// <summary>
    /// Both vendor tabs stand or fall on the same account, so a refusal hides them together and leaves the dashboard on
    /// a section this actor may actually read.
    /// </summary>
    private void HideVendorTabs(string section)
    {
        SuperAdminTab.Visibility = Visibility.Collapsed;
        WorkstationLicenseTab.Visibility = Visibility.Collapsed;
        if (_section == section) SelectSection("Status");
    }

    private Task RunAsync(Func<Task> action) => RunAsync(action, signingOut: false);

    private async Task RunAsync(Func<Task> action, bool signingOut)
    {
        if (_busy || _isClosed || (_sessionExpired && !signingOut)) return;
        _busy = true;
        AdminRoot.IsEnabled = false;
        AdminProgress.IsActive = true;
        AdminStatusText.Text = "Working…";
        try { await action(); if (!_isClosed) AdminStatusText.Text = "Ready"; }
        catch (Exception ex) { if (!_isClosed) AdminStatusText.Text = ex.Message; }
        finally
        {
            _busy = false;
            if (!_isClosed)
            {
                AdminRoot.IsEnabled = !LaboratorySection.HasOpenReport;
                AdminProgress.IsActive = false;
            }
        }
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
            case "Status": await LoadStatusAsync(); break;
            case "Users": await LoadUsersAsync(); break;
            case "Passwords": await LoadRequestsAsync(); break;
            case "Laboratory": await LaboratorySection.LoadAsync(); break;
            case "Activity": await LoadActivityAsync(); break;
        }
    });

    private void SelectSection(string section)
    {
        _section = section;
        LaboratoryStatusTab.IsChecked = _section == "Status";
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
        LaboratoryStatusSection.Visibility = _section == "Status" ? Visibility.Visible : Visibility.Collapsed;
        UsersSection.Visibility = _section == "Users" ? Visibility.Visible : Visibility.Collapsed;
        PasswordsSection.Visibility = _section == "Passwords" ? Visibility.Visible : Visibility.Collapsed;
        LaboratorySection.Visibility = _section == "Laboratory" ? Visibility.Visible : Visibility.Collapsed;
        ActivitySection.Visibility = _section == "Activity" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadStatusAsync()
    {
        var actorId = _actor.Id;
        var grouping = SelectedGrouping();
        var data = await Task.Run(async () =>
        {
            var activity = await AuditService.GetActivitySummaryAsync(actorId);
            var entries = await LabAdminService.GetStatusAsync(actorId, grouping);
            var completed = await LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.ReleasedLaboratoryType);
            return (activity, entries, completed);
        });
        UsersActivityChart.ShowSlices(data.activity);
        LaboratoryEntriesChart.ShowSlices(data.entries);
        LaboratoryRequestsChart.ShowSlices(data.completed);
        _displayedGrouping = grouping;
    }

    private LaboratoryEntryGrouping SelectedGrouping() => Enum.Parse<LaboratoryEntryGrouping>((string)((ComboBoxItem)EntriesGroupingInput.SelectedItem).Tag);

    private static string GroupingLabel(LaboratoryEntryGrouping grouping) => grouping switch
    {
        LaboratoryEntryGrouping.MedicalTechnologist => "Medical Technologist Name",
        LaboratoryEntryGrouping.LaboratoryRequest => "Laboratory Request",
        LaboratoryEntryGrouping.Received => "Received Date and Time",
        LaboratoryEntryGrouping.Released => "Released Date and Time",
        LaboratoryEntryGrouping.DonePrint => "Done Print — PDF generated",
        LaboratoryEntryGrouping.PatientName => "Patient Name",
        LaboratoryEntryGrouping.ReleasedLaboratoryType => "Laboratory Type (released)",
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };

    private async void EntriesGroupingInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_section != "Status") return;
        if (_busy)
        {
            // A load owns the chart; keep the visible grouping aligned with it instead of discarding silently.
            EntriesGroupingInput.SelectedItem = EntriesGroupingInput.Items
                .OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == _displayedGrouping.ToString());
            return;
        }
        await RunAsync(async () =>
        {
            var actorId = _actor.Id;
            var grouping = SelectedGrouping();
            var slices = await Task.Run(() => LabAdminService.GetStatusAsync(actorId, grouping));
            LaboratoryEntriesChart.ShowSlices(slices);
            _displayedGrouping = grouping;
        });
    }

    private async void RefreshStatusButton_Click(object sender, RoutedEventArgs e) => await RunAsync(LoadStatusAsync);

    private async void UsersActivityChart_SliceInvoked(object? sender, LaboratoryStatusSlice slice) => await RunAsync(async () =>
    {
        _activityFilter = new ActivityUserFilter(slice.Key.Length == 0 ? null : int.Parse(slice.Key, System.Globalization.CultureInfo.InvariantCulture));
        _activityFilterLabel = slice.Label;
        ActivitySearchInput.Text = string.Empty;
        SelectSection("Activity");
        await LoadActivityAsync();
    });

    private Task OpenLaboratoryFilterAsync(LaboratoryEntryGrouping grouping, LaboratoryStatusSlice slice) => RunAsync(async () =>
    {
        SelectSection("Laboratory");
        await LaboratorySection.ApplyFilterAsync(new LaboratoryEntryFilter(grouping, slice.Key), $"{GroupingLabel(grouping)}: {slice.Label}");
    });

    private void StatusChartsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width >= 1140 ? 3 : e.NewSize.Width >= 740 ? 2 : 1;
        for (var index = 0; index < StatusChartsGrid.ColumnDefinitions.Count; index++)
            StatusChartsGrid.ColumnDefinitions[index].Width = index < columns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        FrameworkElement[] charts = [UsersActivityChart, LaboratoryEntriesChart, LaboratoryRequestsChart];
        for (var index = 0; index < charts.Length; index++)
        {
            Grid.SetColumn(charts[index], index % columns);
            Grid.SetRow(charts[index], index / columns);
        }
    }

    private async Task LoadUsersAsync()
    {
        var actorId = _actor.Id;
        var search = UserSearchInput.Text.Trim();
        UsersList.ItemsSource = await Task.Run(() => AccountAdminService.GetUsersAsync(actorId, search));
        NewUser();
    }

    private void NewUser()
    {
        _editedUserId = 0;
        UsersList.SelectedItem = null;
        UserEditorTitle.Text = "New account";
        AdminUsernameInput.Text = AdminFirstNameInput.Text = AdminMiddleNameInput.Text = AdminLastNameInput.Text = AdminEmailInput.Text = string.Empty;
        AdminPrcLicenseNumberInput.Text = string.Empty;
        AdminInitialPasswordInput.Password = string.Empty;
        AdminInitialPasswordInput.Visibility = Visibility.Visible;
        AdminRoleInput.SelectedIndex = 0;
        AdminRoleInput.IsEnabled = true;
        SaveUserButton.IsEnabled = true;
        ApproveUserButton.IsEnabled = DeactivateUserButton.IsEnabled = false;
        UserStateText.Text = "Accounts created here are approved by the acting administrator.";
    }

    private void NewUserButton_Click(object sender, RoutedEventArgs e) => NewUser();

    private void UsersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UsersList.SelectedItem is not User user) return;
        _editedUserId = user.Id;
        UserEditorTitle.Text = $"Edit USER ID {user.Id}";
        AdminUsernameInput.Text = user.Username;
        AdminFirstNameInput.Text = user.FirstName;
        AdminMiddleNameInput.Text = user.MiddleName ?? string.Empty;
        AdminLastNameInput.Text = user.LastName;
        AdminEmailInput.Text = user.EmailAddress;
        AdminPrcLicenseNumberInput.Text = user.PrcLicenseNumber;
        AdminInitialPasswordInput.Password = string.Empty;
        AdminInitialPasswordInput.Visibility = Visibility.Collapsed;
        AdminRoleInput.SelectedItem = (AdminRoleInput.ItemsSource as IEnumerable<Role>)?.FirstOrDefault(role => role.Id == user.RoleId);
        var manageable = user.RoleName != AccountRoles.Superuser && (_actor.RoleName == AccountRoles.Superuser || user.RoleName == AccountRoles.Mls);
        AdminRoleInput.IsEnabled = manageable && user.Id != _actor.Id;
        SaveUserButton.IsEnabled = manageable;
        ApproveUserButton.IsEnabled = manageable && user.AccountStatus == "Pending";
        DeactivateUserButton.IsEnabled = manageable && user.Id != _actor.Id && user.AccountStatus != "Pending";
        DeactivateUserButton.Content = user.AccountStatus == "Active" ? "Deactivate account" : "Reactivate account";
        UserStateText.Text = $"Status: {user.AccountStatus}. Password changes require the approved reset-code workflow.";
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
        else await Task.Run(() => AccountAdminService.UpdateUserAsync(actorId, user));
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

    private async void DeactivateUserButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (UsersList.SelectedItem is not User user) throw new ArgumentException("Select an account.");
        var activate = user.AccountStatus != "Active";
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

    private async Task LoadActivityAsync()
    {
        var actorId = _actor.Id;
        var search = ActivitySearchInput.Text.Trim();
        var filter = _activityFilter;
        var entries = await Task.Run(() => AuditService.GetEntriesAsync(actorId, search, filter));
        ActivityList.ItemsSource = entries;
        ActivityFilterText.Text = $"Users Activity: {_activityFilterLabel} • " + (entries.Count >= AuditService.ActivityWindow
            ? $"newest {entries.Count:N0} matching events — search to reach older ones"
            : $"{entries.Count:N0} matching events");
        ActivityFilterText.Visibility = ClearActivityFilterButton.Visibility = filter is null ? Visibility.Collapsed : Visibility.Visible;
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

    private async void AdminSignOutButton_Click(object sender, RoutedEventArgs e) => await SignOutAsync(idle: false);

    private async Task SignOutAsync(bool idle) => await RunAsync(async () =>
    {
        if (LaboratorySection.HasOpenReport || _navigating) return;
        var actorId = _actor.Id;
        await Task.Run(async () =>
        {
            using var connection = new SqliteConnection(AppConfig.ConnectionString);
            await connection.OpenAsync();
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
