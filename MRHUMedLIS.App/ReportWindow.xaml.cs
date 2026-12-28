using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.Storage.Pickers;

namespace MRHUMedLIS.App;

public sealed partial class ReportWindow : Window
{
    private static Task<CoreWebView2Environment>? _sharedEnvironment;
    private readonly int _actorId;
    private readonly int _entryId;
    private readonly List<SignatoryEditor> _editors = new();
    private List<LabSignatory> _choices = new();
    private List<LabSignatory> _saved = new();
    private List<LabSignatoryUser> _staff = new();
    private LabSignatoryUser? _creator;
    private int _creatorId;
    private bool _includeVerifier = true;
    private bool _busy;
    private bool _closed;
    private bool _sessionExpired;
    private bool _ready;
    private bool _signatoriesLoaded;
    private string? _reportUri;
    private LabEntryRecord? _loadedEntry;
    private string _resultsRevision = string.Empty;
    private readonly PdfPreviewCloseCoordinator _closeCoordinator = new();
    private bool _closeApproved;
    private bool _closePending;
    private bool _closeRequested;
    private string _previewIdentity = string.Empty;
    private string _pdfBaseName = string.Empty;
    private bool _pdfSavedHere;
    private ReportDocument _document = new();
    private bool _editing;
    /// <summary>Whether the signed in account may edit report fields at all, which only super.admin may.</summary>
    private bool _canEditFields;
    private string _editState = string.Empty;
    private bool _renderPending;
    private DispatcherQueueTimer? _renderTimer;
    /// <summary>The values the last render wrote into the preview, so a stale page cannot undo a newer edit.</summary>
    private Dictionary<string, string> _renderedValues = new(StringComparer.Ordinal);

    private sealed class SignatoryEditor
    {
        public required string Role { get; init; }
        public required ComboBox NameInput { get; init; }
        public required FrameworkElement Panel { get; init; }
        public required Image Preview { get; init; }
        public required TextBlock Status { get; init; }
        public required Button AttachButton { get; init; }
        public required Button RemoveButton { get; init; }
        public byte[]? Signature { get; set; }
        public bool NameLocked { get; set; }
        public bool SignatureLocked { get; set; }
        public string CurrentName { get; set; } = string.Empty;
        public int? UserId { get; set; }
        public string PrcLicenseNumber { get; set; } = string.Empty;
        public string UserRoleName { get; set; } = string.Empty;
    }

    public ReportWindow(int actorId, int entryId)
    {
        InitializeComponent();
        DrawerWidthSlider.ValueChanged += (_, args) => SetDrawerWidth(args.NewValue);
        DrawerWidthSlider.Value = FieldDrawer.Width;
        WindowBranding.Apply(this, "PDF Preview");
        _actorId = actorId;
        _entryId = entryId;
        BuildSignatoryEditors();
        _renderTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _renderTimer.Interval = TimeSpan.FromMilliseconds(250);
        _renderTimer.IsRepeating = false;
        _renderTimer.Tick += async (_, _) =>
        {
            _renderTimer.Stop();
            if (_closed || _busy) return;
            await RunAsync(async () => await RefreshPreviewAsync());
        };
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = Math.Min(1040, area.WorkArea.Width), Height = Math.Min(980, area.WorkArea.Height) });
        AppWindow.Move(new Windows.Graphics.PointInt32 { X = area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2, Y = area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2 });
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => { _closed = true; ReportBrowser.Close(); };
        ((FrameworkElement)Content).Loaded += async (_, _) =>
        {
            // Closing during WebView2 startup must not resume initialization on a closed window.
            if (_closed) return;
            await RunAsync(async () =>
            {
                try { await ReportBrowser.EnsureCoreWebView2Async(await SharedEnvironmentAsync()); }
                catch
                {
                    // A browser that failed to start once may still start on the control's own defaults.
                    _sharedEnvironment = null;
                    await ReportBrowser.EnsureCoreWebView2Async();
                }
                // The window can close while the browser starts; its CoreWebView2 is already gone by then.
                if (_closed) return;
                ReportBrowser.CoreWebView2.Settings.IsScriptEnabled = false;
                ReportBrowser.CoreWebView2.Settings.AreDevToolsEnabled = false;
                ReportBrowser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                ReportBrowser.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                ReportBrowser.CoreWebView2.Settings.IsStatusBarEnabled = false;
                ReportBrowser.CoreWebView2.NavigationStarting += (_, args) => args.Cancel = args.Uri != "about:blank" && args.Uri != _reportUri;
                ReportBrowser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
                // Editing the printed fields is kept with the vendor account, so no other operator is offered the toggle.
                _canEditFields = await Task.Run(() => AdministratorSettingsService.IsSuperAdminAsync(_actorId));
                if (_closed) return;
                EditFieldsToggle.Visibility = _canEditFields ? Visibility.Visible : Visibility.Collapsed;
                await LoadSignatoriesAsync();
                await DecideVerifierAsync();
                await LoadDocumentAsync();
                await LoadReportAsync();
                _ready = true;
                ReportBrowser.Opacity = 1;
                PreparingPdfText.Visibility = Visibility.Collapsed;
                ReportStatusText.Text = "Review the report, then select Save PDF to choose where to save it.";
            });
            if (_ready && _includeVerifier && !_closed) AskForVerifier();
        };
    }

    /// <summary>
    /// Starts the browser used by report previews while the operator is still choosing an entry, so the first
    /// preview of a session does not pay for it. AppConfig pins WebView2's user data folder under the clinic
    /// data directory, so every window shares this one environment and its browser process.
    /// </summary>
    public static void WarmUpBrowser()
    {
        _ = SharedEnvironmentAsync().ContinueWith(
            static task => _ = task.Exception, TaskScheduler.Default);
    }

    private static Task<CoreWebView2Environment> SharedEnvironmentAsync()
    {
        // Only the UI thread calls this, so the cached task needs no locking; a failed start is retried next time.
        if (_sharedEnvironment is { IsFaulted: false } cached) return cached;
        var creating = CreateEnvironmentAsync();
        _sharedEnvironment = creating;
        _ = creating.ContinueWith(task =>
        {
            if (task.IsFaulted && ReferenceEquals(_sharedEnvironment, creating)) _sharedEnvironment = null;
        }, TaskScheduler.Default);
        return creating;
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync() => await CoreWebView2Environment.CreateAsync();

    public void ExpireSession()
    {
        _sessionExpired = true;
        SessionDialogs.Expire(this);
        AppWindow.Hide();
        if (!_busy && !_closed) Close();
    }

    private async void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_sessionExpired || _closeApproved)
        {
            args.Cancel = _busy;
            if (_busy) _closeRequested = true;
            return;
        }
        // Cancel synchronously: AppWindow does not wait for asynchronous event handlers.
        args.Cancel = _busy || _ready;
        if (_closePending) return;
        if (_busy || !_ready)
        {
            // Retry once the in-flight load or save finishes so the X click is not silently dropped.
            _closeRequested = true;
            return;
        }
        _closePending = true;
        try
        {
            // Unsaved report edits are settled first, so closing never drops them silently.
            var documentResolved = true;
            await RunAsync(async () =>
            {
                try { documentResolved = await SaveOrDiscardDocumentAsync(); }
                catch (Exception ex) { documentResolved = false; ReportStatusText.Text = ex.Message; }
            });
            if (!documentResolved) return;
            var alreadySaved = _pdfSavedHere;
            if (!alreadySaved && _pdfBaseName.Length > 0)
                await RunAsync(async () => alreadySaved = await HasExistingPdfAsync());
            if (alreadySaved)
            {
                // The prompt is the only path that persisted signatories, so save them before closing silently.
                var signatoriesSaved = false;
                await RunAsync(async () =>
                {
                    await SaveSignatoriesIfChangedAsync();
                    signatoriesSaved = true;
                });
                if (signatoriesSaved && !_sessionExpired)
                {
                    _closeApproved = true;
                    Close();
                }
                return;
            }
            var shouldClose = false;
            await RunAsync(async () => shouldClose = await _closeCoordinator.RequestCloseAsync(
                () => _sessionExpired, AskToSaveOnCloseAsync,
                async () => { await SaveSignatoriesIfChangedAsync(); },
                () => SaveReportAsync(automatic: true), WarnNoNewPdfAsync,
                message => ReportStatusText.Text = message));
            if (shouldClose && !_sessionExpired)
            {
                _closeApproved = true;
                Close();
            }
        }
        finally { _closePending = false; }
    }

    private async Task<bool> HasExistingPdfAsync()
    {
        var actorId = _actorId;
        var baseName = _pdfBaseName;
        return await Task.Run(async () =>
            LabReportFiles.HasPdfFor(await AdministratorSettingsService.GetPdfDirectoryAsync(actorId), baseName));
    }

    private async Task<PdfPreviewCloseChoice> AskToSaveOnCloseAsync()
    {
        var result = await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "Save PDF?",
            Content = _previewIdentity + "\n\nSave a new PDF to the configured PDF folder before closing?",
            PrimaryButtonText = "Yes", SecondaryButtonText = "No", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
        });
        return result switch
        {
            ContentDialogResult.Primary => PdfPreviewCloseChoice.Save,
            ContentDialogResult.Secondary => PdfPreviewCloseChoice.Discard,
            _ => PdfPreviewCloseChoice.Cancel
        };
    }

    private async Task WarnNoNewPdfAsync()
    {
        var root = await Task.Run(() => AdministratorSettingsService.GetPdfDirectoryAsync(_actorId));
        if (_sessionExpired) return;
        await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "No new PDF will be saved",
            Content = _previewIdentity + $"\n\nConfigured PDF folder: {root}\n\n" +
                "No NEW PDF will be saved when this preview closes. Results stored in the database and any existing PDFs remain unchanged.",
            CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
        });
    }

    private SignatoryEditor Editor(string role) => _editors.First(editor => editor.Role == role);

    private static string NameOf(SignatoryEditor editor)
    {
        var name = editor.NameInput.SelectedItem switch { LabSignatoryUser user => user.Name, string text => text, _ => string.Empty };
        return editor.SignatureLocked ? name : name.Trim();
    }

    private void ShowName(SignatoryEditor editor)
    {
        editor.NameInput.SelectedItem = editor.Role == LabSignatory.Pathologist
            ? LabSignatory.PathologistName
            : ((List<LabSignatoryUser>)editor.NameInput.ItemsSource).FirstOrDefault(user => user.Id == editor.UserId);
    }

    private List<LabSignatoryUser> VerifierCandidates()
    {
        var candidates = _staff.Where(user => user.Id != _actorId && user.Id != _creatorId).ToList();
        if (_saved.FirstOrDefault(signatory => signatory.Role == LabSignatory.Verifier) is { UserId: { } id } saved
            && candidates.All(user => user.Id != id))
            candidates.Add(new LabSignatoryUser(id, saved.Name, saved.PrcLicenseNumber) { UserRoleName = saved.UserRoleName });
        return candidates;
    }

    private async Task DecideVerifierAsync()
    {
        // A request saved earlier without a VALIDATOR keeps that choice; the checkbox can still add one.
        if (_saved.Any(signatory => signatory.Role == LabSignatory.Verifier)) _includeVerifier = true;
        else if (_saved.Count > 0) _includeVerifier = false;
        else
        {
            var dialog = new ContentDialog
            {
                Title = "Available VALIDATOR?",
                Content = "The VALIDATOR is Available for this Patient Laboratory Request?\n\n" +
                    "Yes: select another Medical Laboratory Scientist(MLS)/Medical Technologist(MT) user as VALIDATOR.\n" +
                    "No: remove the VALIDATOR from this report. The PATHOLOGIST stays on the left and the EXAMINER moves to the right.",
                PrimaryButtonText = "Yes", CloseButtonText = "No", DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            _includeVerifier = await SessionDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
        }
        UpdateVerifierLayout();
    }

    private void AskForVerifier()
    {
        if (_sessionExpired) return;
        var verifier = Editor(LabSignatory.Verifier);
        if (NameOf(verifier).Length > 0) return;
        if (VerifierCandidates().Count == 0)
        {
            ReportStatusText.Text = "No other active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) user is available. Clear Include VALIDATOR to remove the VALIDATOR.";
            return;
        }
        ReportStatusText.Text = "Select the VALIDATOR from the MLS/MT Users, then select Apply Signatories.";
        verifier.NameInput.Focus(FocusState.Programmatic);
        verifier.NameInput.IsDropDownOpen = true;
    }

    private void UpdateVerifierLayout()
    {
        var verifier = Editor(LabSignatory.Verifier);
        var examiner = Editor(LabSignatory.Examiner);
        verifier.Panel.Visibility = _includeVerifier ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(examiner.Panel, _includeVerifier ? 1 : 2);
        examiner.NameInput.Header = $"{LabSignatory.Examiner} ({(_includeVerifier ? "center" : "right")})";
        IncludeVerifierInput.IsChecked = _includeVerifier;
    }

    private async void IncludeVerifierInput_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            _includeVerifier = IncludeVerifierInput.IsChecked == true;
            UpdateVerifierLayout();
            await LoadReportAsync();
            ReportStatusText.Text = _includeVerifier
                ? "VALIDATOR added to this report."
                : "VALIDATOR removed from this report. Select Apply signatories, Save PDF or Print to keep this change.";
        });
        if (_includeVerifier) AskForVerifier();
    }

    private void BuildSignatoryEditors()
    {
        string[] positions = ["left", "center", "right"];
        for (var column = 0; column < LabSignatory.Roles.Count; column++)
        {
            var role = LabSignatory.Roles[column];
            var displayRole = LabSignatory.DisplayRoleName(role);
            var nameInput = new ComboBox
            {
                Header = $"{displayRole} ({positions[column]})",
                PlaceholderText = role == LabSignatory.Pathologist ? "Select the Pathologist" : "Select an MLS/MT User",
                IsEditable = false, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch,
                DisplayMemberPath = role == LabSignatory.Pathologist ? string.Empty : nameof(LabSignatoryUser.Name)
            };
            var attach = new Button { Content = "Attach Signatory", IsEnabled = false };
            var remove = new Button { Content = "Remove", IsEnabled = false };
            var preview = new Image { Height = 36, MaxWidth = 140, Stretch = Stretch.Uniform };
            var status = new TextBlock
            {
                Text = "No Signature Attached", Style = (Style)((FrameworkElement)Content).Resources["SignatoryStatusStyle"],
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(nameInput, role + "NameInput");
            AutomationProperties.SetAutomationId(attach, role + "AttachSignatureButton");
            AutomationProperties.SetAutomationId(remove, role + "RemoveSignatureButton");
            AutomationProperties.SetName(attach, $"Attach {displayRole.ToLowerInvariant()} signature");
            AutomationProperties.SetName(remove, $"Remove {displayRole.ToLowerInvariant()} signature");
            AutomationProperties.SetName(preview, $"{displayRole} signature preview");

            var panel = new StackPanel { Spacing = 6 };
            var editor = new SignatoryEditor
            {
                Role = role, NameInput = nameInput, Panel = panel, Preview = preview, Status = status, AttachButton = attach, RemoveButton = remove
            };
            nameInput.SelectionChanged += async (_, args) =>
            {
                if (args.AddedItems.Count > 0) await UseNameSafelyAsync(editor);
            };
            attach.Click += async (_, _) => await RunAsync(() => AttachSignatureAsync(editor));
            remove.Click += async (_, _) => await RunAsync(async () =>
            {
                await SetSignatureAsync(editor, null, fromChoice: false);
                editor.Status.Text = "Signature Removed. Select Apply Signatories to Update the Report.";
            });

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(attach);
            buttons.Children.Add(remove);
            var previewRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MinHeight = 36 };
            previewRow.Children.Add(preview);
            previewRow.Children.Add(status);
            panel.Children.Add(nameInput);
            panel.Children.Add(buttons);
            panel.Children.Add(previewRow);
            Grid.SetColumn(panel, column);
            SignatoriesPanel.Children.Add(panel);
            _editors.Add(editor);
        }
    }

    private async Task LoadSignatoriesAsync()
    {
        var actorId = _actorId;
        var entryId = _entryId;
        // The signatory picker, the staff list and the entry itself are three reads of one preview, and the preview
        // cannot be drawn until all three are in hand, so they run together.
        var choicesRead = Task.Run(() => LabAdminService.GetSignatoryChoicesAsync(actorId));
        var staffRead = Task.Run(() => LabAdminService.GetMlsStaffAsync(actorId));
        var entryRead = Task.Run(() => LabAdminService.GetEntryAsync(actorId, entryId));
        _choices = await choicesRead;
        _staff = await staffRead;
        var entry = await entryRead;
        if (entry.DateTimeReleased is null)
            throw new InvalidOperationException("This Entry is not released. Close the report, review the corrected results and release it again.");
        _loadedEntry = entry;
        _resultsRevision = entry.ResultsRevision;
        _saved = entry.Signatories;
        _creatorId = entry.CreatedByUserId;
        var archivedExaminer = _saved.FirstOrDefault(signatory => signatory.Role == LabSignatory.Examiner
            && signatory.UserId == _creatorId && signatory.IsUserDeleted);
        _creator = new LabSignatoryUser(_creatorId, archivedExaminer?.Name ?? entry.EnteredByName.Trim(), entry.EnteredByPrcLicenseNumber)
        {
            UserRoleName = archivedExaminer?.UserRoleName ?? entry.EnteredByRoleName
        };
        foreach (var editor in _editors)
        {
            var saved = _saved.FirstOrDefault(signatory => signatory.Role == editor.Role);
            editor.SignatureLocked = editor.Role == LabSignatory.Examiner ? entry.IsCreatorDeleted : saved?.IsUserDeleted == true;
            if (editor.Role == LabSignatory.Pathologist)
            {
                editor.CurrentName = LabSignatory.PathologistName;
                if (saved?.Name != LabSignatory.PathologistName)
                    saved = _choices.FirstOrDefault(choice => choice.Role == editor.Role && choice.Name == LabSignatory.PathologistName);
            }
            else if (editor.Role == LabSignatory.Examiner)
            {
                editor.CurrentName = _creator.Name;
                editor.UserId = _creator.Id;
                editor.PrcLicenseNumber = _creator.PrcLicenseNumber;
                editor.UserRoleName = _creator.UserRoleName;
                editor.NameLocked = true;
                if (saved?.UserId is { } userId ? userId != _creator.Id : saved?.Name != _creator.Name)
                    saved = editor.SignatureLocked ? null
                        : _choices.FirstOrDefault(choice => choice.Role == editor.Role && choice.UserId == _creator.Id && !choice.IsUserDeleted);
            }
            else
            {
                editor.CurrentName = saved?.Name ?? string.Empty;
                editor.UserId = saved?.UserId;
                editor.PrcLicenseNumber = saved?.PrcLicenseNumber ?? string.Empty;
                editor.UserRoleName = saved?.UserRoleName ?? string.Empty;
            }
            RefreshChoices(editor);
            ShowName(editor);
            await SetSignatureAsync(editor, await SignatureOfAsync(saved), fromChoice: false);
        }
        _signatoriesLoaded = true;
    }

    /// <summary>
    /// The signature image for a signatory, falling back to the most recent one ever saved for that name and role.
    /// Name suggestions arrive without images, so only the name actually used pays for the read.
    /// </summary>
    private async Task<byte[]?> SignatureOfAsync(LabSignatory? signatory)
    {
        if (signatory is null) return null;
        if (signatory.Signature is not null) return signatory.Signature;
        var actorId = _actorId;
        var (role, name, userId) = (signatory.Role, signatory.Name, signatory.UserId);
        var bytes = await Task.Run(() => LabAdminService.GetSignatorySignatureAsync(actorId, role, name, userId));
        return bytes;
    }

    private void RefreshChoices(SignatoryEditor editor)
    {
        if (editor.Role == LabSignatory.Pathologist)
        {
            editor.NameInput.ItemsSource = new List<string> { LabSignatory.PathologistName };
            return;
        }
        editor.NameInput.ItemsSource = editor.Role == LabSignatory.Examiner
            ? new List<LabSignatoryUser> { _creator! }
            : VerifierCandidates();
    }

    private async Task UseNameSafelyAsync(SignatoryEditor editor)
    {
        try { await UseNameAsync(editor); }
        catch (Exception ex) { ReportStatusText.Text = ex.Message; }
    }

    private async Task UseNameAsync(SignatoryEditor editor)
    {
        var account = editor.NameInput.SelectedItem as LabSignatoryUser;
        var archived = account is null ? null : _saved.FirstOrDefault(s => s.Role == editor.Role
            && s.UserId == account.Id && s.IsUserDeleted);
        if (editor.Role != LabSignatory.Examiner) editor.SignatureLocked = archived is not null;
        var name = NameOf(editor);
        editor.UserRoleName = account?.UserRoleName ?? string.Empty;
        if (name == editor.CurrentName && account?.Id == editor.UserId) return;
        editor.CurrentName = name;
        editor.UserId = account?.Id;
        editor.PrcLicenseNumber = account?.PrcLicenseNumber ?? string.Empty;
        var choice = archived ?? _choices.FirstOrDefault(c => !c.IsUserDeleted && c.Role == editor.Role &&
            (account is not null ? c.UserId == account.Id : c.Name == name && c.UserId is null));
        // Name suggestions carry no image, so only the name actually chosen pays for the signature read.
        var signature = archived?.Signature ?? await SignatureOfAsync(choice);
        await SetSignatureAsync(editor, signature, fromChoice: true);
        SetControlsEnabled(!_busy);
    }

    private async Task SetSignatureAsync(SignatoryEditor editor, byte[]? signature, bool fromChoice)
    {
        editor.Signature = signature;
        editor.RemoveButton.IsEnabled = signature is not null && !_busy && _signatoriesLoaded && !editor.SignatureLocked;
        if (signature is null)
        {
            editor.Preview.Source = null;
            editor.Status.Text = editor.SignatureLocked ? "Deleted Account — No Signature Attached" : "No Signature Attached";
            return;
        }
        editor.Status.Text = editor.SignatureLocked ? "Historical Signature — read only"
            : fromChoice ? "Previously Used Signature Attached" : "Signature Attached";
        var image = new BitmapImage();
        try
        {
            using var stream = new MemoryStream(signature, writable: false);
            await image.SetSourceAsync(stream.AsRandomAccessStream());
        }
        catch (Exception ex)
        {
            if (editor.Signature == signature) await SetSignatureAsync(editor, null, fromChoice: false);
            throw new InvalidOperationException($"The {LabSignatory.DisplayRoleName(editor.Role).ToLowerInvariant()} signature image could not be read.", ex);
        }
        if (editor.Signature == signature) editor.Preview.Source = image;
    }

    private async Task AttachSignatureAsync(SignatoryEditor editor)
    {
        await UseNameAsync(editor);
        if (editor.CurrentName.Length == 0)
            throw new InvalidOperationException($"Enter or select the {LabSignatory.DisplayRoleName(editor.Role).ToLowerInvariant()} name before attaching a signature.");
        if (_sessionExpired) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null || _sessionExpired) return;
        var limit = $"The signature image must be {LabSignatory.MaxSignatureBytes / 1024} KB or smaller and must have a Transparent Background.";
        if (new FileInfo(file.Path).Length > LabSignatory.MaxSignatureBytes) throw new InvalidOperationException(limit);
        var bytes = await File.ReadAllBytesAsync(file.Path);
        if (bytes.Length > LabSignatory.MaxSignatureBytes) throw new InvalidOperationException(limit);
        if (LabSignatory.ImageType(bytes) is null) throw new InvalidOperationException("Select a PNG or JPEG Signature Image with a Transparent Background.");
        await SetSignatureAsync(editor, bytes, fromChoice: false);
        editor.Status.Text = "Signature Attached. Select Apply Signatories to Update the Report.";
        ReportStatusText.Text = $"{LabSignatory.DisplayRoleName(editor.Role)} Signature Attached for {editor.CurrentName}.";
    }

    private async Task<List<LabSignatory>> CollectSignatoriesAsync()
    {
        var signatories = new List<LabSignatory>();
        foreach (var editor in _editors)
        {
            if (editor.Role == LabSignatory.Verifier && !_includeVerifier) continue;
            // An unsigned deleted creator is display-only attribution, not a newly assigned signatory.
            if (editor.Role == LabSignatory.Examiner && editor.SignatureLocked
                && !_saved.Any(s => s.Role == editor.Role && s.UserId == editor.UserId)) continue;
            await UseNameAsync(editor);
            var name = NameOf(editor);
            if (name.Length == 0)
            {
                if (editor.Role == LabSignatory.Verifier)
                    throw new InvalidOperationException("Select the VALIDATOR, or clear Include VALIDATOR to remove the VALIDATOR from this report.");
                if (editor.Signature is not null)
                    throw new InvalidOperationException($"Enter the {LabSignatory.DisplayRoleName(editor.Role).ToLowerInvariant()} Name or Remove the Attached Signature.");
                continue;
            }
            signatories.Add(new LabSignatory
            {
                Role = editor.Role, Name = name, Signature = editor.Signature,
                UserId = editor.UserId, PrcLicenseNumber = editor.PrcLicenseNumber, UserRoleName = editor.UserRoleName, IsUserDeleted = editor.SignatureLocked
            });
        }
        if (signatories.FirstOrDefault(s => s.Role == LabSignatory.Verifier) is { } verifier
            && signatories.Any(s => s.Role == LabSignatory.Examiner && s.UserId == verifier.UserId))
            throw new InvalidOperationException("The VALIDATOR must be a different user from the EXAMINER.");
        return signatories;
    }

    private List<LabSignatory> PreviewSignatories() => _editors
        .Where(editor => editor.Role != LabSignatory.Verifier || _includeVerifier)
        .Select(editor => new LabSignatory
        {
            Role = editor.Role, Name = NameOf(editor), Signature = editor.Signature,
            UserId = editor.UserId, PrcLicenseNumber = editor.PrcLicenseNumber, UserRoleName = editor.UserRoleName, IsUserDeleted = editor.SignatureLocked
        })
        .Where(signatory => signatory.Name.Length > 0)
        .ToList();

    private async Task<bool> SaveSignatoriesIfChangedAsync()
    {
        var signatories = await CollectSignatoriesAsync();
        var unchanged = signatories.Count == _saved.Count && signatories.All(current => _saved.Any(saved =>
            saved.Role == current.Role && saved.Name == current.Name && saved.UserId == current.UserId
            && (saved.Signature ?? Array.Empty<byte>()).AsSpan().SequenceEqual(current.Signature ?? Array.Empty<byte>())));
        if (unchanged) return false;
        var actorId = _actorId;
        var entryId = _entryId;
        var expectedRevision = _resultsRevision;
        _resultsRevision = await Task.Run(() => LabAdminService.UpdateSignatoriesAsync(actorId, entryId, signatories, expectedRevision));
        _loadedEntry = null;
        _saved = signatories;
        _choices = await Task.Run(() => LabAdminService.GetSignatoryChoicesAsync(actorId));
        foreach (var editor in _editors)
        {
            editor.CurrentName = signatories.FirstOrDefault(signatory => signatory.Role == editor.Role)?.Name
                ?? (editor.Role == LabSignatory.Examiner && editor.SignatureLocked ? _creator!.Name : string.Empty);
            RefreshChoices(editor);
            ShowName(editor);
        }
        return true;
    }

    private async void ApplySignatoriesButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var changed = await SaveSignatoriesIfChangedAsync();
        await LoadReportAsync();
        ReportStatusText.Text = changed
            ? "Signatories saved to this laboratory request. Select Save PDF or Print to output the updated report."
            : "Signatories are unchanged.";
    });

    private async Task<LabEntryRecord> LoadReportAsync(bool? editable = null)
    {
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, editable ?? _editing);
        return entry;
    }

    /// <summary>
    /// Reads the saved request again and refreshes the base values of the document. The operator's own edits
    /// survive: only the values the database owns are replaced, so a changed signatory still prints.
    /// </summary>
    private async Task<LabEntryRecord> ResolveEntryAsync()
    {
        var actorId = _actorId;
        var entryId = _entryId;
        // Loading the signatories already read this exact revision, so the first render reuses that copy.
        var entry = _loadedEntry;
        if (entry is null) entry = await Task.Run(() => LabAdminService.GetEntryAsync(actorId, entryId));
        else _loadedEntry = null;
        if (entry.ResultsRevision != _resultsRevision)
            throw new InvalidOperationException("This Laboratory Entry Changed. Close the Report and Reopen it to Review the Latest Results and Signatories.");
        // The saved rows are the untouched baseline the edited rows are compared against.
        _savedRows.Clear();
        foreach (var row in entry.Results ?? []) _savedRows.Add(ReportTableRow.FromRow(row));
        // The preview shows the signatories as currently edited; Save PDF and Print save them first.
        if (_signatoriesLoaded) entry.Signatories = PreviewSignatories();
        // The header lines print the letterhead this workstation renamed, the same lines the request page shows, so a
        // rename on the Customize Fields card reaches the preview and the saved sheet without touching the record.
        var letterhead = await Task.Run(RequestFieldSettingsService.ReadLetterheadAsync);
        ReportFieldCatalog.RefreshBase(_document, entry, replaceRows: false, letterhead);
        _previewIdentity = $"Patient: {entry.PatientName} ({entry.PatientId})\n" +
            $"Laboratory: {entry.LaboratoryName} ({entry.LaboratoryCode})\nEntry: {entry.EntryId}";
        _pdfBaseName = LabReportFiles.PdfBaseName(entry);
        return entry;
    }

    /// <summary>Renders the document into the preview. The exported sheet uses the same document without the edit chrome.</summary>
    private async Task RenderPreviewAsync(LabEntryRecord entry, bool editable, bool remeasure = true)
    {
        _document.Signatories.IncludeValidator = _includeVerifier;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Loaded(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess) completion.TrySetResult(true);
            else completion.TrySetException(new InvalidOperationException("Could Not Render the Report Preview."));
        }
        ReportBrowser.CoreWebView2.NavigationCompleted += Loaded;
        try
        {
            // Building the page reads the letterhead images, so keep it off the window's thread.
            Dictionary<string, string> rendered = new(StringComparer.Ordinal);
            var html = await Task.Run(() => LabReportHtml.Build(_document, entry, editable, out rendered));
            _reportUri = "data:text/html;charset=utf-8;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(html));
            ReportBrowser.CoreWebView2.Navigate(_reportUri);
            try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("The report preview did not appear within 30 seconds. Close this window and open the preview again.");
            }
            // The page now shows these values, so a value read back from it is only a change when it differs.
            _renderedValues = rendered;
            if (editable && remeasure) await MeasureHalfSheetAsync(entry);
            if (editable) await PositionHalfSheetRuleAsync();
        }
        finally { ReportBrowser.CoreWebView2.NavigationCompleted -= Loaded; }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _sessionExpired) return;
        _busy = true;
        SetControlsEnabled(false);
        try { await action(); }
        catch (Exception ex) { if (!_closed) ReportStatusText.Text = ex.Message; }
        finally
        {
            _busy = false;
            SetControlsEnabled(!_sessionExpired);
            if (_sessionExpired && !_closed) Close();
            else if (_closeRequested && !_closed)
            {
                _closeRequested = false;
                Close();
            }
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        SavePdfButton.IsEnabled = PrintReportButton.IsEnabled = enabled && _ready;
        EditFieldsToggle.IsEnabled = enabled && _ready && _canEditFields;
        var editing = enabled && _signatoriesLoaded;
        ApplySignatoriesButton.IsEnabled = IncludeVerifierInput.IsEnabled = editing;
        foreach (var editor in _editors)
        {
            editor.NameInput.IsEnabled = editing && !editor.NameLocked;
            editor.AttachButton.IsEnabled = editing && !editor.SignatureLocked;
            editor.RemoveButton.IsEnabled = editing && !editor.SignatureLocked && editor.Signature is not null;
        }
    }

    private async void SavePdfButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await SaveSignatoriesIfChangedAsync();
        await SaveReportAsync();
    });

    private async Task<bool> SaveReportAsync(bool automatic = false)
    {
        if (_sessionExpired) return false;
        // The exported sheet comes from the same document, rendered without the edit frames.
        await CollectInlineEditsAsync();
        await EnsureDocumentSavedAsync();
        var entry = await LoadReportAsync(editable: false);
        if (_sessionExpired) return false;
        var actorIdForFolder = _actorId;
        var root = await Task.Run(() => AdministratorSettingsService.GetPdfDirectoryAsync(actorIdForFolder));
        if (_sessionExpired) return false;
        string? path;
        if (automatic)
        {
            path = await LabReportFiles.SaveNewPdfAsync(root, DateTime.Now, LabReportFiles.PdfBaseName(entry),
                temporary => PrintPdfAsync(entry, temporary), () => _sessionExpired);
            if (path is null) return false;
        }
        else
        {
            var suggested = LabReportFiles.SuggestPdfPath(root, DateTime.Now, LabReportFiles.PdfBaseName(entry));
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
            {
                SuggestedFolder = Path.GetDirectoryName(suggested)!,
                SuggestedFileName = Path.GetFileNameWithoutExtension(suggested),
                DefaultFileExtension = ".pdf"
            };
            picker.FileTypeChoices.Add("PDF Document", new List<string> { ".pdf" });
            var picked = await picker.PickSaveFileAsync();
            if (_sessionExpired) return false;
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path))
            {
                ReportStatusText.Text = "Save Cancelled; No PDF Was Saved.";
                return false;
            }
            path = picked.Path;
            if (!await PrintPdfAsync(entry, path)) return false;
        }
        if (_sessionExpired) return false;
        var actorId = _actorId;
        var entryId = _entryId;
        try { await Task.Run(() => LabAdminService.RecordPdfAsync(actorId, entryId)); }
        catch (Exception ex)
        {
            // Keep the exported PDF, but do not report success or approve closing after a failed audit.
            throw new InvalidOperationException($"PDF saved: {path}. The activity log could not be updated: {ex.Message}", ex);
        }
        if (_sessionExpired) return false;
        _pdfSavedHere = true;
        ReportStatusText.Text = $"PDF saved: {path}";
        await RestoreEditPreviewAsync();
        return true;
    }

    private static void ConfigureReportPage(CoreWebView2PrintSettings settings)
    {
        settings.ShouldPrintBackgrounds = true;
        settings.ShouldPrintHeaderAndFooter = false;
        // Portrait long bond with the same margins for every laboratory, matching the report's @page rule.
        settings.Orientation = CoreWebView2PrintOrientation.Portrait;
        settings.PageWidth = 8.5;
        settings.PageHeight = 13;
        settings.MarginTop = 0.02 / 2.54;
        settings.MarginLeft = settings.MarginRight = 8 / 25.4;
        settings.MarginBottom = 6 / 25.4;
    }

    private async Task<bool> PrintPdfAsync(LabEntryRecord entry, string path)
    {
        if (_sessionExpired) return false;
        var latest = await Task.Run(() => LabAdminService.GetEntryAsync(_actorId, _entryId));
        if (_sessionExpired) return false;
        if (latest.ResultsRevision != entry.ResultsRevision)
            throw new InvalidOperationException("This laboratory entry changed. Close the report and reopen it before saving a PDF.");
        var settings = ReportBrowser.CoreWebView2.Environment.CreatePrintSettings();
        ConfigureReportPage(settings);
        var generated = await ReportBrowser.CoreWebView2.PrintToPdfAsync(path, settings);
        if (_sessionExpired) return false;
        if (!generated) throw new IOException("The PDF was not generated. Check the selected folder and try again.");
        return true;
    }

    private async void PrintReportButton_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await SaveSignatoriesIfChangedAsync();
        // The printed sheet comes from the same document, rendered without the edit frames.
        await CollectInlineEditsAsync();
        await EnsureDocumentSavedAsync();
        await LoadReportAsync(editable: false);
        var actorId = _actorId;
        var entryId = _entryId;
        await Task.Run(async () =>
        {
            using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
            await AuditService.AuthorizeLaboratoryStaffAsync(connection, null, actorId);
        });
        if (_sessionExpired) return;
        Activate();
        var settings = ReportBrowser.CoreWebView2.Environment.CreatePrintSettings();
        ConfigureReportPage(settings);
        var printStatus = await ReportBrowser.CoreWebView2.PrintAsync(settings);
        if (_sessionExpired) return;
        await Task.Run(async () =>
        {
            using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
            await AuditService.RecordAsync(connection, null, actorId,
                printStatus == CoreWebView2PrintStatus.Succeeded ? "Printed" : $"Print failed ({printStatus})", entryId: entryId);
        });
        ReportStatusText.Text = printStatus == CoreWebView2PrintStatus.Succeeded
            ? "Sent to the default printer as an 8.5 x 13 inch sheet."
            : printStatus == CoreWebView2PrintStatus.PrinterUnavailable
                ? "No printer is ready. Set a working default printer and print again."
                : "The print job could not be sent to the default printer. Print again or export the PDF.";
        await RestoreEditPreviewAsync();
    });
}
