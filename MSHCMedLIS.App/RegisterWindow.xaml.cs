using System.Net.Mail;
using BCryptHasher = BCrypt.Net.BCrypt;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MSHCMedLIS.App.Models;
using MSHCMedLIS.App.Services;

namespace MSHCMedLIS.App;

public sealed partial class RegisterWindow : Window
{
    public RegisterWindow()
    {
        InitializeComponent();
        WindowBranding.Apply(this, "Create Account");
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 460, Height = 760 });
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 460;
            presenter.PreferredMinimumHeight = 760;
        }
        CenterOnScreen();
        AppWindow.Closing += (_, args) => args.Cancel = _isRegistering && !_reopeningLogin;
        Closed += RegisterWindow_Closed;
        ((FrameworkElement)Content).Loaded += RegisterWindow_Loaded;
    }

    private bool _reopeningLogin;
    private bool _isRegistering;
    private bool _isClosed;

    private void CenterOnScreen()
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        var x = area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2;
        var y = area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2;
        AppWindow.Move(new Windows.Graphics.PointInt32 { X = x, Y = y });
    }

    private void ReturnToLogin()
    {
        if (_isClosed) return;
        new MainWindow().Activate();
        _reopeningLogin = true;
        Close();
    }

    private void RegisterWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        if (_reopeningLogin)
        {
            return;
        }
        _reopeningLogin = true;
        new MainWindow().Activate();
    }

    private async void RegisterWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        try
        {
            var roles = await Task.Run(DatabaseService.GetRegistrationRolesAsync);
            if (!_isClosed) RoleInput.ItemsSource = roles;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Create Account", $"Could not load job roles from the database.\n\n{ex.Message}");
        }
    }

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isRegistering) return;
        _isRegistering = true;
        RegisterButton.IsEnabled = CancelButton.IsEnabled = false;
        try
        {
            var username = UsernameInput.Text.Trim();
            var firstName = FirstNameInput.Text.Trim();
            var middleName = MiddleNameInput.Text.Trim();
            var lastName = LastNameInput.Text.Trim();
            var email = EmailInput.Text.Trim();
            var password = PasswordInput.Password;
            var confirmPassword = ConfirmPasswordInput.Password;

            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(firstName) ||
                string.IsNullOrWhiteSpace(lastName) || string.IsNullOrWhiteSpace(email) ||
                string.IsNullOrWhiteSpace(password))
            {
                await ShowMessageAsync("Create Account", "Please fill in all required fields.");
                return;
            }

            if (RoleInput.SelectedItem is not Role selectedRole)
            {
                await ShowMessageAsync("Create Account", "Please select a role / job description.");
                return;
            }

            if (!IsValidEmail(email))
            {
                await ShowMessageAsync("Create Account", "The email address you entered is not valid.");
                return;
            }

            if (password.Length < 8 || System.Text.Encoding.UTF8.GetByteCount(password) > 72)
            {
                await ShowMessageAsync("Create Account", "Your password must contain at least 8 characters and no more than 72 UTF-8 bytes.");
                return;
            }

            if (password != confirmPassword)
            {
                await ShowMessageAsync("Create Account", "The passwords you entered do not match.");
                return;
            }

            var usernameTaken = await Task.Run(() => DatabaseService.UsernameExistsAsync(username));
            if (_isClosed) return;
            if (usernameTaken)
            {
                await ShowMessageAsync("Create Account", "That username is already taken. Please choose another one.");
                return;
            }

            var passwordHash = await Task.Run(() => BCryptHasher.HashPassword(password, 12));
            if (_isClosed) return;
            var user = new User
            {
                Username = username,
                FirstName = firstName,
                MiddleName = string.IsNullOrWhiteSpace(middleName) ? null : middleName,
                LastName = lastName,
                EmailAddress = email,
                PasswordHash = passwordHash,
                RoleId = selectedRole.Id,
                PrcLicenseNumber = PrcLicenseNumberInput.Text.Trim(),
            };

            await Task.Run(() => DatabaseService.CreateUserAsync(user));
            if (_isClosed) return;

            await ShowMessageAsync("Approval required",
                "Registration submitted. You can sign in after administrator approval.");

            ReturnToLogin();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Registration Error", $"Could not create the account.\n\n{ex.Message}");
        }
        finally
        {
            _isRegistering = false;
            if (!_isClosed) RegisterButton.IsEnabled = CancelButton.IsEnabled = true;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRegistering) ReturnToLogin();
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            _ = new MailAddress(email);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (_isClosed) return;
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
