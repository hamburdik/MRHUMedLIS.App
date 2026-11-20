using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using MSHCMedLIS.App.Services;

namespace MSHCMedLIS.App;

public sealed class PasswordRecoveryDialog : ContentDialog
{
    private static readonly SolidColorBrush CompletedForeground = new(Color.FromArgb(255, 0x06, 0x76, 0x47));
    private readonly StackPanel _form = new() { Spacing = 12 };
    private readonly ScrollViewer _formContent;
    private readonly TextBox _username = new() { Header = "Username to recover (required)", MaxLength = 50 };
    private readonly TextBox _email = new() { Header = "Registered Email Address (optional)", MaxLength = 256 };
    private readonly TextBox _code = new() { Header = "Administrator-issued Reset Code", MaxLength = 128 };
    private readonly PasswordBox _password = new() { Header = "New Password (at least 8 characters)", MaxLength = 72 };
    private readonly PasswordBox _confirm = new() { Header = "Confirm New Password", MaxLength = 72 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private bool _busy;
    private bool _confirmingRequest;
    private bool _resetCompleted;

    public PasswordRecoveryDialog()
    {
        Title = "Forgot Password";
        CloseButtonText = "Back to login";
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetAutomationId(_username, "RecoveryUsernameInput");
        AutomationProperties.SetAutomationId(_email, "RecoveryEmailInput");
        AutomationProperties.SetAutomationId(_code, "RecoveryCodeInput");
        AutomationProperties.SetAutomationId(_password, "RecoveryPasswordInput");
        AutomationProperties.SetAutomationId(_confirm, "RecoveryConfirmInput");
        AutomationProperties.SetAutomationId(_status, "RecoveryStatusText");
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var request = new Button { Content = "Request administrator approval" };
        var complete = new Button { Content = "Set new password" };
        AutomationProperties.SetAutomationId(request, "RequestResetButton");
        AutomationProperties.SetAutomationId(complete, "CompleteResetButton");
        _form.Children.Add(new TextBlock { Text = "Your current password remains unchanged until a reset is completed. Contact the Laboratory Administrator to verify your identity and receive a one-time code.", TextWrapping = TextWrapping.Wrap });
        _form.Children.Add(_status);
        _form.Children.Add(_username);
        _form.Children.Add(_email);
        _form.Children.Add(request);
        _form.Children.Add(new TextBlock { Text = "Already have an approved code? Use the same recovery username above, not the approving administrator's username.", TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) });
        _form.Children.Add(_code);
        _form.Children.Add(_password);
        _form.Children.Add(_confirm);
        _form.Children.Add(complete);
        _formContent = new ScrollViewer { Content = _form, MaxHeight = 540, VerticalScrollBarVisibility = ScrollBarVisibility.Visible };
        Content = _formContent;
        request.Click += (_, _) =>
        {
            if (_busy || _confirmingRequest) return;
            if (string.IsNullOrWhiteSpace(_username.Text))
            {
                _status.Text = "Enter your username.";
                return;
            }
            _status.Text = string.Empty;
            _confirmingRequest = true;
            Title = "Reset Password?";
            Content = new TextBlock
            {
                Text = "Send a password reset request for administrator approval? Your password will not change until you complete an approved reset.",
                TextWrapping = TextWrapping.Wrap
            };
            PrimaryButtonText = "OK";
            CloseButtonText = "Cancel";
            DefaultButton = ContentDialogButton.Primary;
        };
        PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (!_confirmingRequest || _busy) return;
            RestoreForm();
            await RunAsync(async () =>
            {
                var username = _username.Text.Trim();
                if (DatabaseService.IsPermanentUsername(username))
                {
                    _status.Text = $"{username} is a built-in account, so it has no reset request and no code can be issued for it. Change its password in the \"Set a new password\" step after signing in, or ask the Database Administrator to rotate it in the database.";
                    return;
                }
                await AccountRecoveryService.RequestAsync(username, _email.Text.Trim());
                _status.Text = "If these details match an active account, the request is available for administrator review. Contact the Laboratory Administrator.";
            });
        };
        complete.Click += async (_, _) => await RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(_username.Text))
                throw new ArgumentException("Enter the username of the account being recovered. Use the same username as your reset request.");
            if (string.IsNullOrWhiteSpace(_code.Text))
                throw new ArgumentException("Enter the administrator-issued reset code for this username.");
            if (_password.Password != _confirm.Password) throw new ArgumentException("The New Passwords Do Not Match.");
            var username = _username.Text.Trim();
            try
            {
                await AccountRecoveryService.CompleteAsync(username, _code.Text.Trim(), _password.Password);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} The code was checked against the recovery username \"{username}\". A code belongs to one account only, works once, and expires 15 minutes after the administrator issues it.", ex);
            }
            // CompleteAsync commits only after the submitted code matches the stored hash, so
            // reaching this line proves the code was correct and the new password is stored.
            _resetCompleted = true;
            _code.Text = string.Empty;
            _password.Password = _confirm.Password = string.Empty;
            _status.Foreground = CompletedForeground;
            _status.Text = "Password Updated. The reset code was verified and the new password is now active. Return to Login and use your New Password.";
        });
        Closing += (_, args) =>
        {
            args.Cancel = _busy || _confirmingRequest;
            if (_confirmingRequest && !_busy) RestoreForm();
        };
    }

    private void RestoreForm()
    {
        _confirmingRequest = false;
        Title = "Forgot Password";
        Content = _formContent;
        PrimaryButtonText = string.Empty;
        CloseButtonText = "Back to login";
        DefaultButton = ContentDialogButton.Close;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        foreach (var control in _form.Children.OfType<Control>()) control.IsEnabled = false;
        _status.Text = "Working…";
        try { await action(); }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally
        {
            _busy = false;
            // A completed reset is terminal: the code is already consumed, so the inputs and both
            // buttons stay disabled and only "Back to login" remains.
            if (!_resetCompleted)
                foreach (var control in _form.Children.OfType<Control>()) control.IsEnabled = true;
            _status.StartBringIntoView();
        }
    }
}
