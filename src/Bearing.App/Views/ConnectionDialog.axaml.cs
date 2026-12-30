using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Bearing.App.Connections;
using Bearing.App.Services;
using Bearing.Core.Data;
using Bearing.Data;
using Bearing.Data.DynamoDb;
using Bearing.Sessions;

namespace Bearing.App.Views;

/// <summary>Result of the connection editor: the edited connection + password, or a delete request.</summary>
/// <param name="SshSecret">The SSH password or key passphrase to save under <c>SshSecretId</c>; empty deletes it,
/// null leaves the stored one alone.</param>
/// <param name="ForgetHostKey">Forget host key was pressed: the saved pin goes, even if a connect pinned one
/// while the dialog was open.</param>
public sealed record ConnectionDialogResult(
    ConnectionInfo Connection, string Password, bool Delete, string? SshSecret = null, bool ForgetHostKey = false);

/// <summary>
/// Add/edit a named connection. Returns a <see cref="ConnectionDialogResult"/> via
/// <c>ShowDialog&lt;ConnectionDialogResult?&gt;</c> (null = cancelled). "Test" builds a throwaway
/// connection through the supplied delegate without persisting anything.
/// <para>
/// <b>Engine-driven, and deliberately thin.</b> The engine picker is the registry's providers; the
/// Host/Port/Database/User/options rows are built from the selected provider's
/// <see cref="IDbProvider.ConnectionFields"/>; the Credential dropdown's entries come from
/// <see cref="CredentialKindOptions"/>. All of the deciding — which fields exist, what they default to,
/// what a provider switch keeps, what is invalid, and how any of it maps to
/// <see cref="ConnectionInfo"/> and its <see cref="ConnectionInfo.Options"/> — lives in
/// <see cref="ConnectionFieldModel"/> and <see cref="CredentialKindOptions"/>, where it is tested as pure
/// logic rather than through a control tree (§0.5, §2.3, §2.5). What is left in this file is labels, boxes
/// and visibility — and that the wiring between the two really is attached is what
/// <c>Ui/ConnectionEditorTests</c> holds.
/// </para>
/// </summary>
public partial class ConnectionDialog : Window
{
    private readonly Guid _id;

    /// <summary>The connection being edited, or null for a new one. Held so <see cref="BuildConnection"/>
    /// can carry forward the fields this dialog does not show — the folder it is filed in (#80). It builds
    /// a fresh record, so anything not re-stated is silently dropped on save.</summary>
    private readonly ConnectionInfo? _existing;
    private readonly string? _existingSshSecret;

    private readonly Func<ConnectionInfo, string?, string?, CancellationToken, Task<bool>> _test;
    private readonly SecretStoragePosture _storage;
    private readonly List<IDbProvider> _providers;

    /// <summary>What Browse Azure lists from, or null to hide the button (tests, the designer).</summary>
    private readonly IAzureCatalog? _azure;

    /// <summary>The AWS profiles the Tunnel tab's AWS fields suggest — the AWS <b>config</b> file's, never the
    /// credentials file's (§1.9c). A function, called only once the AWS fields are shown: a dialog that never
    /// shows them reads no file, and a test hands in its own list.</summary>
    private readonly Func<IReadOnlyList<AwsConfigProfile>> _awsProfiles;

    /// <summary>The form's state for the currently selected engine. Replaced (not mutated) on a provider
    /// switch — <see cref="ConnectionFieldModel.SwitchTo"/> is what carries typed values across.</summary>
    private ConnectionFieldModel _model;

    private IReadOnlyList<CredentialKindOption> _credentialKinds = Array.Empty<CredentialKindOption>();

    /// <summary>The provider's User box, when it declares one — rebuilt with the rows.</summary>
    private Control? _userBox;

    /// <summary>How to redisplay each row's value after the model changed it (a suggestion's fill) — rebuilt
    /// with the rows.</summary>
    private readonly Dictionary<string, Action<string>> _shows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set while the code is writing the combo boxes, so the handlers those writes raise don't
    /// re-enter the rebuild they are part of.</summary>
    private bool _loading;

    /// <summary>How long "Testing…" stays up at the least. A local server answers in a few milliseconds, and
    /// a row that flips straight to its result reads as a flicker rather than as a test having run.</summary>
    private static readonly TimeSpan MinTestingShown = TimeSpan.FromMilliseconds(450);

    /// <summary>The running test's cancellation, or null when none is running — which is also what makes the
    /// button Stop rather than Test.</summary>
    private CancellationTokenSource? _testCts;

    /// <summary>Counts tests started and ended, so an answer that arrives after its test was stopped,
    /// retired by an edit or outlived by the window is recognised as stale and dropped.</summary>
    private int _testRun;

    /// <summary>The settings the shown (or running) test was made with, or null when the row says "Not
    /// tested". An edit is compared against these, so the result is retired only when what it describes
    /// actually changed — switching tabs raises the same events and changes nothing.</summary>
    private (ConnectionInfo Info, string Password, string SshSecret)? _tested;

    // Parameterless ctor for the XAML designer/loader.
    public ConnectionDialog() : this(null, null, (_, _, _, _) => Task.FromResult(false)) { }

    public ConnectionDialog(
        ConnectionInfo? existing,
        string? existingPassword,
        Func<ConnectionInfo, string?, string?, CancellationToken, Task<bool>> test,
        SecretStoragePosture? storage = null,
        IProviderRegistry? providers = null,
        IAzureCatalog? azure = null,
        string? existingSshSecret = null,
        Func<IReadOnlyList<AwsConfigProfile>>? awsProfiles = null)
    {
        InitializeComponent();
        Opened += (_, _) => FitToScreen();
        // A test still running when the window goes is abandoned: its answer has nowhere to land.
        Closed += (_, _) => EndTest(ConnectionTestStatus.NotTested);
        // One listener on the tabs for every kind of edit, since the rows are rebuilt per engine.
        Sections.AddHandler(TextBox.TextChangedEvent, OnFormEdited);
        Sections.AddHandler(SelectingItemsControl.SelectionChangedEvent, OnFormEdited);
        Sections.AddHandler(ToggleButton.IsCheckedChangedEvent, OnFormEdited);
        _test = test;
        _existing = existing;
        _id = existing?.Id ?? Guid.NewGuid();
        _storage = storage ?? SecretStoragePosture.Keychain;
        _azure = azure;
        _awsProfiles = awsProfiles ?? AwsConfigProfiles.ReadDefault;
        // The designer and the no-argument path get the default registry; every real caller passes the
        // app's own, so the picker lists exactly the engines this build composed.
        _providers = (providers ?? new ProviderRegistry()).All.ToList();

        // An edited connection selects its own engine; a new one starts on the first registered provider
        // (PostgreSQL — see ProviderRegistry, whose order is this dropdown's order).
        var provider = existing is not null ? Resolve(existing.ProviderId) : _providers[0];
        _model = ConnectionFieldModel.For(provider, existing);

        _loading = true;
        foreach (var p in _providers) ProviderBox.Items.Add(new ComboBoxItem { Content = p.DisplayName });
        ProviderBox.SelectedIndex = _providers.IndexOf(provider);
        _loading = false;

        if (existing is not null)
        {
            Title = $"Edit connection — {existing.Name}";
            NameBox.Text = existing.Name;
            PasswordBox.Text = existingPassword ?? "";
            EnvBox.Text = existing.Environment ?? "";
            EnvColorBox.Text = existing.EnvironmentColor ?? "";
            ConfirmWritesBox.IsChecked = existing.RequireWriteConfirmation;
            ReadOnlyBox.IsChecked = existing.ReadOnly;
            ManualCommitBox.IsChecked = existing.ManualCommit;
            ConfirmFullScansBox.IsChecked = existing.ConfirmFullScans;
            ExternalAccessBox.IsChecked = ExternalAccessPolicy.IsExposed(existing);
            UserFromLoginBox.IsChecked = existing.UserFromEntraLogin;
            // 0 is "no limit" and shows as an empty box, whose placeholder says 0 — a bare "0" in a field
            // reads as a limit of zero seconds, which is the one thing it does not mean (§1.7).
            StatementTimeoutBox.Text = existing.StatementTimeoutSeconds > SessionPolicy.NoTimeout
                ? existing.StatementTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
                : "";
            DeleteButton.IsVisible = true;
        }
        else
        {
            Title = "New connection";
        }

        _existingSshSecret = existingSshSecret;
        InitTunnel(existing, existingSshSecret);
        RenderFields();
        // Resolve rather than read the field: a project written before the field existed, or a DBeaver
        // import, still carries the mode in the options bag (#23). A new connection's default is computed
        // from the host the provider declared, not from a hardcoded "localhost".
        InitTls(existing is not null ? TlsPolicy.Resolve(existing) : TlsPolicy.DefaultFor(HostValue()));
        // Resolved for the same reason: a connection that set its zone through the options bag shows that zone
        // here, and saving writes it to the field (the bag entry is dropped, see ConnectionFieldModel.Carry).
        InitTimeZone(existing is not null ? SessionTimeZonePolicy.Setting(existing) : SessionTimeZonePolicy.Local);
        // With nowhere to keep a password, a new connection starts on "prompt each time" rather than on a
        // stored password it would silently fail to store. An edited one keeps whatever it was saved as.
        RebuildCredentialKinds(existing?.CredentialKind
            ?? (_storage.CanStore ? CredentialKind.StoredPassword : CredentialKind.Prompt));
        UpdateEngineRows();
    }

    /// <summary>The window opens at its XAML height, which a small or heavily scaled screen may not have room
    /// for — and then Save sits below the bottom edge. Shrink to the working area instead; each tab scrolls,
    /// and the window stays resizable for whoever wants it taller.</summary>
    private void FitToScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var room = screen.WorkingArea.Height / screen.Scaling - 32;
        if (Height > room) Height = Math.Max(MinHeight, room);
    }

    /// <summary>The provider for a persisted id, or the first registered one when this build no longer ships
    /// it. Falling back rather than throwing: a project file naming an engine this build dropped must still
    /// open in the editor so the user can repoint or delete the connection.</summary>
    private IDbProvider Resolve(string providerId)
        => _providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase))
           ?? _providers[0];

    // ---- Engine picker ---------------------------------------------------------------------------

    private void OnProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProviderBox.SelectedIndex < 0 || ProviderBox.SelectedIndex >= _providers.Count) return;
        var next = _providers[ProviderBox.SelectedIndex];
        if (string.Equals(next.Id, _model.ProviderId, StringComparison.OrdinalIgnoreCase)) return;

        // Values first, then the boxes: SwitchTo decides what survives the change (a typed host stays, a
        // port still at the old engine's default becomes the new engine's).
        _model = _model.SwitchTo(next);
        RenderFields();
        RebuildCredentialKinds(SelectedCredentialKind());
        UpdateTimeZone();
        UpdateEngineRows();
    }

    /// <summary>
    /// Show the rows the selected engine can honour and hide the ones it cannot — encryption, manual commit and
    /// the scan confirmation — each by the answer the model gives (provider flags and traits), never by comparing
    /// an engine id here. The session time zone group is the same kind of row and follows the same rule in
    /// <see cref="UpdateTimeZone"/>.
    /// </summary>
    private void UpdateEngineRows()
    {
        TlsGroup.IsVisible = _model.SupportsTlsModes;
        TunnelTab.IsVisible = _model.SupportsTunnel;
        AwsFields.HostLookupOffered = !_model.TunnelUsesHostName;
        ManualCommitBox.IsVisible = _model.SupportsManualCommit;
        ScanGroup.IsVisible = _model.AsksFullScanQuestion;
        ScanNote.Text = ScanGuard.Boundary;
        UpdateSafetyNote();
    }

    // ---- Provider-declared fields ----------------------------------------------------------------

    /// <summary>Build one label + editor row per field the model exposes, replacing whatever was there.
    /// Pure visual work — every value read or written goes through the model.</summary>
    private void RenderFields()
    {
        FieldsHost.Children.Clear();
        _userBox = null;
        _shows.Clear();

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*") };
        foreach (var field in _model.Fields)
        {
            var i = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            var editor = Editor(field);
            Grid.SetRow(editor, i);

            // A field's own hint sits on the next row, under the box (DynamoDB's Endpoint).
            if (field.Field.Hint is { Length: > 0 } hint)
            {
                var below = new TextBlock
                {
                    Name = field.Key + "FieldHint",
                    Text = hint,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                    FontSize = 12,
                    Margin = new Thickness(0, 2, 0, 0),
                };
                Grid.SetRow(below, grid.RowDefinitions.Count);
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetColumn(below, 1);
                grid.Children.Add(below);
            }

            // A checkbox carries its own label as Content and spans both columns, the way this dialog's
            // hand-written ConfirmWritesBox does. It must not sit in the 90px label column: a label like
            // "Trust server certificate" is far wider than that, so a separate label was clipped mid-word
            // with the box overlapping it.
            if (field.Kind == ConnectionFieldKind.Boolean)
            {
                Grid.SetColumn(editor, 0);
                Grid.SetColumnSpan(editor, 2);
                grid.Children.Add(editor);
                continue;
            }

            var label = new TextBlock
            {
                Text = field.Label,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                // A label longer than the column wraps onto a second line rather than losing its tail;
                // the row is Auto-height, so it grows to fit.
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetRow(label, i);
            Grid.SetColumn(label, 0);
            grid.Children.Add(label);

            Grid.SetColumn(editor, 1);
            grid.Children.Add(editor);
        }
        FieldsHost.Children.Add(grid);

        RefreshValidation();
        EndpointHint.Text = _model.EndpointHint ?? "";
        EndpointHint.IsVisible = _model.EndpointHint is not null;
        // The password row's visibility is UpdateCredentialVisibility's alone (it depends on the credential
        // kind as well as on the provider), and every path here ends up calling it.
    }

    /// <summary>The control for one field: a Boolean is a checkbox, a
    /// <see cref="ConnectionFieldKind.Choice"/> with candidates is a dropdown, a text field with suggestions is an
    /// editable dropdown (<see cref="SuggestionFieldBox"/>), everything else — a candidate-less Choice included —
    /// is a text box, with the declared default as its placeholder.
    /// Which values the dropdown lists is <see cref="ConnectionFieldState.Candidates"/>' decision, not this
    /// method's (§2.3). Passwords never reach here (the model excludes them; the dialog's own box owns the
    /// secret).</summary>
    private Control Editor(ConnectionFieldState field)
    {
        if (field.Kind == ConnectionFieldKind.Choice && field.Candidates is { Count: > 0 } candidates)
        {
            var combo = new ComboBox
            {
                // Same {Key}Box naming as the boxes below, for the same reason: it is what makes a
                // code-built row findable from a headless UI test (§4.5).
                Name = field.Key + "Box",
                ItemsSource = candidates,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 6, 0, 0),
            };
            // Candidates always contains the current value when there is one (it prepends it if the provider
            // did not declare it), so this only fails to find a match when the field is genuinely unset —
            // which leaves the box empty rather than silently adopting the first option as the user's choice.
            combo.SelectedIndex = IndexOf(candidates, field.Value);
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex < 0 || combo.SelectedIndex >= candidates.Count) return;
                field.Value = candidates[combo.SelectedIndex];
                RefreshValidation();
            };
            return combo;
        }

        if (field.Kind == ConnectionFieldKind.Boolean)
        {
            var check = new CheckBox
            {
                Name = field.Key + "Box",
                // The label is the checkbox's Content, not a separate cell — see RenderFields.
                Content = field.Label,
                IsChecked = string.Equals(field.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase),
                Margin = new Thickness(0, 6, 0, 0),
            };
            check.IsCheckedChanged += (_, _) =>
            {
                field.Value = check.IsChecked == true ? "true" : "false";
                RefreshValidation();
            };
            return check;
        }

        // Held so the az-login checkbox can disable it; reassigned on every rebuild.
        var isUser = string.Equals(field.Key, "User", StringComparison.OrdinalIgnoreCase);

        // Free text with suggestions (DynamoDB's region and AWS profile): an editable dropdown.
        if (field.Suggestions.Count > 0)
        {
            var combo = SuggestionFieldBox.Build(field, text => Edited(field, text));
            _shows[field.Key] = value => SuggestionFieldBox.Show(combo, value);
            if (isUser) _userBox = combo;
            return combo;
        }

        var box = new TextBox
        {
            // Named as the hand-written rows were ("Host" -> HostBox), so a headless UI test can still find
            // this box by name (§4.5) and so the code-built rows are no less discoverable than the XAML
            // ones they replaced.
            Name = field.Key + "Box",
            Text = field.Value,
            Margin = new Thickness(0, 6, 0, 0),
            PlaceholderText = field.Field.Default ?? "",
        };
        if (isUser) _userBox = box;
        _shows[field.Key] = value => box.Text = value;
        box.TextChanged += (_, _) => Edited(field, box.Text ?? "");
        return box;
    }

    /// <summary>A text row changed: the model stores it and decides what else that changes (a picked AWS
    /// profile's region), and the rows it changed are redisplayed.</summary>
    private void Edited(ConnectionFieldState field, string text)
    {
        var hostChanged = string.Equals(field.Key, "Host", StringComparison.OrdinalIgnoreCase);
        foreach (var key in _model.Edit(field.Key, text))
        {
            if (_shows.TryGetValue(key, out var show)) show(_model.Get(key) ?? "");
            hostChanged |= string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase);
        }
        RefreshValidation();
        // The host is a provider-declared field now, so this hangs off its editor rather than off a named HostBox.
        if (hostChanged)
        {
            OnHostChanged(HostValue());
            // What the chosen tunnel makes of Host — a named instance, or a Name tag that cannot be looked up —
            // is said when it is typed, not first at Save.
            if (_model.SupportsTunnel)
            {
                ShowTunnelProblem(TunnelProblemNow());
            }
        }
    }

    /// <summary>
    /// A new connection's encryption default follows the host (#23) — however the host got there. Typing raises the
    /// box's TextChanged; a value written through the model (Browse Azure) raises nothing, so every such writer calls
    /// this too. One rule, not a copy per writer.
    /// </summary>
    private void OnHostChanged(string host)
    {
        if (_existing is null && !_tlsChosen)
        {
            SelectTls(TlsPolicy.DefaultFor(host));
        }
    }

    /// <summary>Where <paramref name="value"/> sits in <paramref name="candidates"/>, or -1. Trimmed and
    /// case-insensitive, matching how <see cref="ConnectionFieldState.Candidates"/> decides a value is
    /// already among the declared ones — the two must agree, or a value it judged present would select
    /// nothing here.</summary>
    private static int IndexOf(IReadOnlyList<string> candidates, string value)
    {
        var wanted = value.Trim();
        if (wanted.Length == 0) return -1;
        for (var i = 0; i < candidates.Count; i++)
            if (string.Equals(candidates[i], wanted, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The host as the model currently holds it — what the encryption default is computed from.</summary>
    private string HostValue()
        => _model.Fields
            .FirstOrDefault(f => string.Equals(f.Key, "Host", StringComparison.OrdinalIgnoreCase))
            ?.Value ?? "";

    /// <summary>
    /// Show, live, which of the selected provider's required fields are still empty (and which numbers
    /// don't parse). Advisory only — <see cref="OnSaveClick"/> does not consult it.
    /// <para>
    /// It is not a gate because this dialog is the only way to edit a connection that already exists, and a
    /// connection saved before these fields were validated at all may be missing one. Blocking Save would
    /// make those uneditable — you could not even correct the field being complained about without first
    /// filling in every other one. So it warns while you type and clears as you fill it in.
    /// </para>
    /// </summary>
    private void RefreshValidation()
    {
        var problems = _model.Validate(SelectedCredentialKind(), UserFromLogin());
        ValidationHint.Text = problems.Count > 0 ? "⚠ " + string.Join(" ", problems) : "";
        ValidationHint.IsVisible = problems.Count > 0;
    }

    // ---- Browse Azure -----------------------------------------------------------------------------

    private async void OnBrowseAzureClick(object? sender, RoutedEventArgs e)
    {
        if (_azure is null)
        {
            return;
        }
        var pick = await new AzureBrowseDialog(_azure, _model.ProviderId, _model.Provider.DisplayName)
            .ShowDialog<AzurePick?>(this);
        if (pick is null)
        {
            return;
        }

        _model.UseAzureServer(pick.Server.Host, pick.Database);
        RenderFields();
        // RenderFields rebuilt the User box with the rows; it has to be re-disabled if az names the user.
        UpdateCredentialVisibility();
        // Written through the model, so no TextChanged moved the encryption default.
        OnHostChanged(pick.Server.Host);
    }

    // ---- Credential kind -------------------------------------------------------------------------

    /// <summary>Refill the Credential dropdown for the selected engine, keeping <paramref name="preferred"/>
    /// when this engine offers it. It may not: switching away from SQL Server with Windows authentication
    /// selected has to land somewhere, and the stored password is the kind every engine has.</summary>
    private void RebuildCredentialKinds(CredentialKind preferred)
    {
        _credentialKinds = CredentialKindOptions.For(_providers[Math.Max(0, ProviderBox.SelectedIndex)]);
        _loading = true;
        try
        {
            CredentialKindBox.Items.Clear();
            foreach (var option in _credentialKinds)
                CredentialKindBox.Items.Add(new ComboBoxItem { Content = option.Label });
            var index = _credentialKinds.ToList().FindIndex(o => o.Kind == preferred);
            CredentialKindBox.SelectedIndex = index >= 0 ? index : 0;
        }
        finally { _loading = false; }
        UpdateCredentialVisibility();
        UpdateSafetyNote();
    }

    private CredentialKind SelectedCredentialKind()
        => CredentialKindBox.SelectedIndex >= 0 && CredentialKindBox.SelectedIndex < _credentialKinds.Count
            ? _credentialKinds[CredentialKindBox.SelectedIndex].Kind
            : CredentialKind.StoredPassword;

    private void OnCredentialKindChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateCredentialVisibility();
    }

    /// <summary>Only the stored-password kind shows the password box + the no-keychain warning; prompt, Entra
    /// and integrated authentication never persist a secret, and integrated authentication reads no secret at
    /// all. Entra and integrated each show their own hint instead. With no reachable keychain a password
    /// can't be saved at all: the warning says so and, where the probe's reason allows, what to do about it.</summary>
    private void UpdateCredentialVisibility()
    {
        var kind = SelectedCredentialKind();
        var stored = CredentialKindOptions.KeepsAStoredPassword(kind) && _model.HasPasswordField;
        // Re-read on every call: an engine change ends here (RebuildCredentialKinds), and the label is the provider's.
        PasswordLabel.Text = _model.PasswordLabel;
        PasswordLabel.IsVisible = stored;
        PasswordBox.IsVisible = stored;
        NoStorageWarning.IsVisible = stored && !_storage.CanStore;
        if (NoStorageWarning.IsVisible)
            NoStorageWarningText.Text = SecretStorageAdvice.NoStorageWarning(_storage.Reason);
        EntraHint.IsVisible = kind == CredentialKind.EntraToken;
        // Entra is only offered where the engine supports it, so this also keeps it off engines with no Azure flavour.
        BrowseAzureButton.IsVisible = _azure is not null && kind == CredentialKind.EntraToken;
        IntegratedHint.IsVisible = kind == CredentialKind.Integrated;
        DomainHint.IsVisible = kind == CredentialKind.DomainPassword;
        // The sentence is per engine (ProviderTraits.AwsProfileNote): DynamoDB's SDK alone uses the resolved
        // credentials, OpenSearch's requests are signed by Bearing with them, so one shared sentence would be false
        // on one of the two. No note, no hint — an engine without one never offers the kind anyway.
        var awsNote = ProviderTraits.For(_model.ProviderId).AwsProfileNote;
        AwsProfileHint.Text = awsNote ?? "";
        AwsProfileHint.IsVisible = kind == CredentialKind.AwsProfile && awsNote is not null;
        UserFromLoginBox.IsVisible = UserFromLoginOffered();
        if (_userBox is not null)
        {
            _userBox.IsEnabled = !UserFromLogin();
            var placeholder = UserFromLogin() ? "from az login" : "";
            if (_userBox is TextBox text) text.PlaceholderText = placeholder;
            else if (_userBox is ComboBox combo) combo.PlaceholderText = placeholder;
        }
        // The credential kind changes what counts as missing — integrated auth needs no user name — so the
        // advisory hint is recomputed here too, not only when a field is typed into.
        RefreshValidation();
    }

    /// <summary>Whether the az-login user checkbox means anything for the selected engine and kind.</summary>
    private bool UserFromLoginOffered()
        => SelectedCredentialKind() == CredentialKind.EntraToken
           && ProviderTraits.For(_model.ProviderId).EntraTakesUser;

    /// <summary>The box, but only where it applies — what is saved and what validation is told. A tick left
    /// behind on a kind or engine that ignores it is not written, so the record never claims it.</summary>
    private bool UserFromLogin() => UserFromLoginOffered() && UserFromLoginBox.IsChecked == true;

    private void OnUserFromLoginToggled(object? sender, RoutedEventArgs e)
    {
        if (!_loading) UpdateCredentialVisibility();
    }

    // ---- Transport security (#23) ----------------------------------------------------------------

    /// <summary>
    /// Fill the encryption picker, strongest first, and show what the current choice leaves open.
    /// <para>
    /// Strongest first on purpose: listed in the enum's own order the safe choice sits at the bottom under the
    /// familiar default, and the default is the one that silently may or may not encrypt.
    /// </para>
    /// </summary>
    private void InitTls(TlsMode mode)
    {
        TlsBox.ItemsSource = TlsPolicy.Choices.Select(TlsPolicy.Label).ToList();
        SelectTls(mode);
    }

    private TlsMode SelectedTls()
        => TlsBox.SelectedIndex >= 0 && TlsBox.SelectedIndex < TlsPolicy.Choices.Count
            ? TlsPolicy.Choices[TlsBox.SelectedIndex]
            : TlsPolicy.Default;

    /// <summary>
    /// Whether the user has chosen an encryption mode themselves. Until they have, a new connection's mode
    /// follows the host as it is typed — the default is only defensible if it is computed from the host that
    /// ends up in the record, not from the "localhost" the box is pre-filled with.
    /// </summary>
    private bool _tlsChosen;

    /// <summary>Set while the picker is being moved by code, so that does not count as a choice.</summary>
    private bool _settingTls;

    private void OnTlsChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_settingTls) _tlsChosen = true;
        UpdateTlsWarning();
    }

    private void SelectTls(TlsMode mode)
    {
        _settingTls = true;
        try { TlsBox.SelectedIndex = Math.Max(0, TlsPolicy.Choices.ToList().IndexOf(mode)); }
        finally { _settingTls = false; }
        UpdateTlsWarning();
    }

    private void UpdateTlsWarning()
    {
        var mode = SelectedTls();
        TlsWarning.IsVisible = TlsPolicy.NeedsWarning(mode);
        TlsWarningText.Text = TlsPolicy.Advice(mode);
    }

    // ---- Session time zone (#163) -------------------------------------------------------------------

    /// <summary>The picker's three entries, in <see cref="TimeZoneModeBox"/> order.</summary>
    private static readonly string[] TimeZoneModes = ["This machine's zone", "The server's own zone", "A specific zone"];

    private const int TimeZoneSpecific = 2;

    private void InitTimeZone(string setting)
    {
        _loading = true;
        foreach (var mode in TimeZoneModes) TimeZoneModeBox.Items.Add(new ComboBoxItem { Content = mode });
        TimeZoneModeBox.SelectedIndex = SessionTimeZonePolicy.IsLocal(setting) ? 0
            : SessionTimeZonePolicy.IsServer(setting) ? 1
            : TimeZoneSpecific;
        if (TimeZoneModeBox.SelectedIndex == TimeZoneSpecific) TimeZoneBox.Text = setting;
        _loading = false;
        UpdateTimeZone();
    }

    /// <summary>
    /// What the record's <see cref="ConnectionInfo.SessionTimeZone"/> should hold: null for this machine's
    /// zone — the default, so the project file does not gain a line for it — <c>server</c>, or the typed id.
    /// An empty "specific" box is this machine's zone, and the hint says so rather than saving a blank the
    /// policy would read the same way anyway.
    /// </summary>
    private string? TypedSessionTimeZone() => TimeZoneModeBox.SelectedIndex switch
    {
        1 => SessionTimeZonePolicy.Server,
        TimeZoneSpecific when !string.IsNullOrWhiteSpace(TimeZoneBox.Text) => TimeZoneBox.Text.Trim(),
        _ => null,
    };

    private void OnTimeZoneModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateTimeZone();
    }

    private void OnTimeZoneTextChanged(object? sender, TextChangedEventArgs e) => UpdateTimeZone();

    private void UpdateTimeZone()
    {
        // Read live from the picker, like the safety note's engine: switching to SQL Server hides the group.
        TimeZoneGroup.IsVisible = SelectedProvider().SupportsSessionTimeZone;
        TimeZoneBox.IsVisible = TimeZoneModeBox.SelectedIndex == TimeZoneSpecific;
        TimeZoneHint.Text = SessionTimeZonePolicy.Advice(TypedSessionTimeZone() ?? SessionTimeZonePolicy.Local);
    }

    /// <summary>Seconds in the timeout box, or <see cref="SessionPolicy.NoTimeout"/> for empty or
    /// unreadable. Unreadable reads as no limit rather than as some default: inventing a timeout nobody typed
    /// would cancel the user's query for them — but it is <em>said</em> rather than swallowed, see
    /// <see cref="UnreadableTimeout"/>.</summary>
    private int TypedTimeoutSeconds()
        => int.TryParse((StatementTimeoutBox.Text ?? "").Trim(), NumberStyles.Integer,
               CultureInfo.InvariantCulture, out var seconds) && seconds > SessionPolicy.NoTimeout
            // Clamped here as well as in SessionPolicy.TimeoutSeconds, so the record that is saved and the
            // sentence the note shows are both the value the server will actually be given. Reading a
            // "cancels after 2000000000 s" note off a connection that will send 2147483 s is the drift this
            // method's own doc claims cannot happen.
            ? Math.Min(seconds, SessionPolicy.MaxTimeoutSeconds)
            : SessionPolicy.NoTimeout;

    /// <summary>
    /// The text in the timeout box when it is neither a duration nor empty — "30s", "1e3", a value past
    /// <c>int</c> — or null when it reads fine. Empty and "0" are both legitimately no limit.
    /// <para>
    /// Surfaced rather than swallowed: falling back to no timeout is the right value (§1.1 — never invent a
    /// setting nobody asked for), but doing it silently leaves a box that visibly reads like a limit above a
    /// connection saved without one. The posture has to be visible, which is the same rule the keychain and
    /// TLS blocks in this dialog follow.
    /// </para>
    /// </summary>
    private string? UnreadableTimeout()
    {
        var text = (StatementTimeoutBox.Text ?? "").Trim();
        if (text.Length == 0) return null;
        var parsed = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds);
        return parsed && seconds >= SessionPolicy.NoTimeout ? null : text;
    }

    /// <summary>The engine the picker is on, or the first registered one before it has a selection.</summary>
    private IDbProvider SelectedProvider()
        => _providers[Math.Clamp(ProviderBox.SelectedIndex, 0, _providers.Count - 1)];

    /// <summary>The manual-commit box, but only where the engine can hold a transaction: a tick left behind by a
    /// previous engine is not written and not described, so the record never claims it.</summary>
    private bool ManualCommitOn() => _model.SupportsManualCommit && ManualCommitBox.IsChecked == true;

    private void OnSafetyToggled(object? sender, RoutedEventArgs e) => UpdateSafetyNote();

    private void OnTimeoutChanged(object? sender, TextChangedEventArgs e) => UpdateSafetyNote();

    /// <summary>The safety group's note, from the same pure policy the record is built with — so what the
    /// dialog claims and what the connection does cannot drift apart.</summary>
    private void UpdateSafetyNote()
    {
        // The selected engine decides who is said to refuse a write: Postgres asks the server, SQL Server
        // has nothing to ask (§1.9). Read live from the picker rather than captured, so switching engine
        // re-words the note — the same reason ProviderTraits is resolved per connection.
        var advice = SessionPolicy.Advice(
            ReadOnlyBox.IsChecked == true, TypedTimeoutSeconds(), SelectedProvider().EnforcesReadOnlyOnServer);
        // Manual commit's own sentence, appended rather than folded in: it is not a thing the server is
        // asked for (§1.9), so SessionPolicy has nothing to say about it — see CommitPolicy for why the two
        // are separate. On a read-only connection it says the true and slightly odd thing, which is that
        // nothing will ever open a transaction because nothing writes.
        if (CommitPolicy.Advice(ManualCommitOn(), ReadOnlyBox.IsChecked == true) is { Length: > 0 } commit)
            advice = advice.Length > 0 ? advice + "\n" + commit : commit;
        // Where only Bearing refuses a write, the generic sentence above says so; the engine can also say what
        // actually stops one (DynamoDB: an IAM policy). Appended to the read-only note, and only while read-only
        // is on — it explains that setting, not the connection.
        if (ReadOnlyBox.IsChecked == true && _model.WriteBoundary is { Length: > 0 } boundary)
            advice = advice.Length > 0 ? advice + "\n" + boundary : boundary;
        // What exposing it lets in, from the same pure policy the record is built with — and appended
        // rather than folded in, for CommitPolicy's reason: it is not a thing the server is asked for, and
        // the engine still decides one clause of it (who refuses a write, §1.9a).
        if (ExternalAccessPolicy.Advice(
                ExternalAccessBox.IsChecked == true ? ExternalAccess.ReadOnly : ExternalAccess.None,
                SelectedProvider().EnforcesReadOnlyOnServer) is { Length: > 0 } exposed)
            advice = advice.Length > 0 ? advice + "\n" + exposed : exposed;

        if (UnreadableTimeout() is { } typed)
            advice = $"“{typed}” isn't a whole number of seconds, so this connection will be saved "
                     + "with no statement timeout. Enter seconds (30), or leave it empty for no limit."
                     + (advice.Length > 0 ? "\n" + advice : "");

        SafetyNote.IsVisible = advice.Length > 0;
        SafetyNoteText.Text = advice;
    }

    /// <summary>
    /// The options bag, minus the <c>sslmode</c> the typed field now owns (#23). Stripped rather than left
    /// alongside: two sources of truth for a security setting is how one of them ends up ignored, and the bag
    /// is the one that travels in a shared project file.
    /// </summary>
    private static Dictionary<string, string> CarriedOptions(ConnectionInfo? existing)
        => (existing?.Options ?? new Dictionary<string, string>())
            .Where(kv => !string.Equals(kv.Key, TlsPolicy.LegacyOptionKey, StringComparison.OrdinalIgnoreCase))
            // Case-insensitively, as the bag is read: the documented `entra.*` keys are looked up that way.
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    // ---- Environment -----------------------------------------------------------------------------

    /// <summary>The preset buttons' own labels — the set this dialog considers its own to overwrite.</summary>
    private static readonly string[] PresetLabels = ["local", "staging", "production"];

    private void OnPresetColorClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex } b) return;

        EnvColorBox.Text = hex;
        var label = b.Content?.ToString()?.ToLowerInvariant();
        // Re-label when the box is empty or still holds another preset's label — clicking Local and then
        // Production has to end up saying "production". A hand-typed label ("staging-eu") is the user's, and
        // survives.
        var current = EnvBox.Text?.Trim() ?? "";
        if (current.Length == 0 ||
            Array.Exists(PresetLabels, l => string.Equals(l, current, StringComparison.OrdinalIgnoreCase)))
        {
            EnvBox.Text = label;
        }
        // Production defaults to the whole safety group: guarded, read-only, and a server-side timeout
        // (#99 / #105). Read-only is the one that makes "the safe answer is the default" true rather than
        // aspirational — someone who needs to write to production unticks it deliberately. Deliberately not
        // unset when moving back to a lesser preset: dropping a safety setting is the user's call, not a
        // side effect of a click.
        // Manual commit joined the preset with the redesign (docs/redesign/DECISIONS.md #3): the per-tab
        // connection bar shows the commit mode beside Run, so "two clicks per write" is no longer a hidden
        // consequence of a preset button — it is in view on every prod tab. It reversed #131's call, which kept
        // it out because nothing on screen said it was on. Only the dialog's preset changes: connections saved
        // before keep whatever they had.
        if (label == "production")
        {
            ConfirmWritesBox.IsChecked = true;
            ReadOnlyBox.IsChecked = true;
            ManualCommitBox.IsChecked = true;
            if (TypedTimeoutSeconds() == SessionPolicy.NoTimeout)
                StatementTimeoutBox.Text = SessionPolicy.PresetTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            UpdateSafetyNote();
        }
    }

    // The hex box is what gets saved; the picker is a second way to fill it. Each pushes into the other, so
    // the guard is what stops a round trip from re-entering and overwriting what the user is typing.
    private bool _syncingColor;

    private void OnEnvColorTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingColor) return;
        if (Color.TryParse(EnvColorBox.Text, out var color)) SyncPickerColor(color);
    }

    private void OnEnvColorPicked(object? sender, ColorChangedEventArgs e)
    {
        if (_syncingColor) return;
        _syncingColor = true;
        // #RRGGBB: alpha is off on the picker, and an environment colour is a hue, not a translucency.
        try { EnvColorBox.Text = $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}"; }
        finally { _syncingColor = false; }
    }

    private void SyncPickerColor(Color color)
    {
        _syncingColor = true;
        try { EnvColorPicker.Color = color; }
        finally { _syncingColor = false; }
    }

    // ---- Result ----------------------------------------------------------------------------------

    /// <summary>
    /// The edited record. The engine-declared half — provider id, host, port, database, user and the driver
    /// options — is the model's (<see cref="ConnectionFieldModel.Apply"/>, which also carries forward the
    /// options this dialog does not show). Everything else is this dialog's own boxes, or is carried from
    /// the record being edited.
    /// <para>
    /// Internal rather than private so a test can assert the round trip through a control instead of
    /// asserting the control against itself (§4.5).
    /// </para>
    /// </summary>
    internal ConnectionInfo BuildConnection()
    {
        var built = _model.Apply(DialogFields());
        // No user is stored while az names it: a typed one left in the box would be a name the connection
        // never logs in as, and a shared project would carry it to people it is not.
        return UserFromLogin() ? built with { User = "", UserFromEntraLogin = true } : built;
    }

    private ConnectionInfo DialogFields() => new()
    {
        Id = _id,
        Name = string.IsNullOrWhiteSpace(NameBox.Text) ? BuildFallbackName() : NameBox.Text!.Trim(),
        // Restated because the record requires it; the model sets the real value.
        ProviderId = _model.ProviderId,
        Environment = string.IsNullOrWhiteSpace(EnvBox.Text) ? null : EnvBox.Text!.Trim(),
        EnvironmentColor = string.IsNullOrWhiteSpace(EnvColorBox.Text) ? null : EnvColorBox.Text!.Trim(),
        RequireWriteConfirmation = ConfirmWritesBox.IsChecked == true,
        ReadOnly = ReadOnlyBox.IsChecked == true,
        ManualCommit = ManualCommitOn(),
        // Asked only where the engine asks the question; elsewhere the record's own value is carried, so editing a
        // Postgres connection does not rewrite a flag its engine never reads.
        ConfirmFullScans = _model.AsksFullScanQuestion
            ? ConfirmFullScansBox.IsChecked == true
            : _existing?.ConfirmFullScans ?? true,
        ExternalAccess = ExternalAccessBox.IsChecked == true
            ? ExternalAccess.ReadOnly
            : ExternalAccess.None,
        StatementTimeoutSeconds = TypedTimeoutSeconds(),
        // A setting the engine ignores is not saved, for the reason UserFromLogin is not: the record must not
        // claim a zone or an encryption mode that nothing on this engine honours (§1.4).
        SessionTimeZone = _model.SupportsSessionTimeZone ? TypedSessionTimeZone() : null,
        CredentialKind = SelectedCredentialKind(),
        Tls = _model.SupportsTlsModes ? SelectedTls() : TlsPolicy.Default,
        // Not editable here, so carried rather than rebuilt: filing lives in the tree. Omitting it would
        // quietly discard it on every save.
        Folder = _existing?.Folder,
        // Not saved for an engine that cannot be tunnelled, like Tls above: the record must not name a route nothing
        // on this engine takes. The picker holds one choice, so at most one of the two is ever built.
        SshTunnel = _model.SupportsTunnel ? BuildSshTunnel() : null,
        AwsTunnel = _model.SupportsTunnel ? BuildAwsTunnel() : null,
    };

    // ---- Tunnel tab ------------------------------------------------------------------------------

    /// <summary>The picker's three entries, in <c>TunnelKindBox</c> order.</summary>
    private const int TunnelNone = 0;

    private const int TunnelSsh = 1;

    private const int TunnelAws = 2;

    /// <summary>Whether the AWS fields have been handed their suggestions — once, the first time they are shown.</summary>
    private bool _awsSuggestionsOffered;

    /// <summary>Fill both groups from the connection being edited and put the picker on the tunnel it has. A
    /// record naming both (only a hand-edited project can) opens on SSH; saving it keeps the one shown.</summary>
    private void InitTunnel(ConnectionInfo? existing, string? sshSecret)
    {
        InitSsh(existing?.SshTunnel, sshSecret);
        AwsFields.Load(existing?.AwsTunnel);
        AwsFields.Changed += (_, _) => UpdateTunnel();
        TunnelKindBox.SelectedIndex = existing?.SshTunnel is not null ? TunnelSsh
            : existing?.AwsTunnel is not null ? TunnelAws
            : TunnelNone;
        UpdateTunnel();
    }

    private void OnTunnelKindChanged(object? sender, SelectionChangedEventArgs e) => UpdateTunnel();

    /// <summary>The AWS tunnel the fields describe, or null unless the picker is on AWS Session Manager.</summary>
    private AwsTunnel? BuildAwsTunnel() => TunnelKindBox.SelectedIndex == TunnelAws ? AwsFields.Tunnel : null;

    /// <summary>What the chosen tunnel is missing, or null. At most one of the two is built, so at most one
    /// of them has anything to say.</summary>
    private string? TunnelProblemNow()
        => SshTunnelForm.Problem(BuildSshTunnel(), HostValue()) ?? AwsTunnelForm.Problem(BuildAwsTunnel(), HostValue());

    /// <summary>Set by Forget host key: the saved pin is dropped so the next connect pins whatever it sees.</summary>
    private bool _forgetHostKey;

    private void InitSsh(SshTunnel? ssh, string? secret)
    {
        SshAuthBox.SelectedIndex = ssh?.UsesPrivateKey == true ? 1 : 0;
        if (ssh?.UsesPrivateKey == true)
        {
            SshPassphraseBox.Text = secret ?? "";
        }
        else
        {
            SshPasswordBox.Text = secret ?? "";
        }
        SshHostBox.Text = ssh?.Host ?? "";
        SshPortBox.Text = ssh is null || ssh.Port == SshTunnelForm.DefaultPort ? "" : ssh.Port.ToString(CultureInfo.InvariantCulture);
        SshUserBox.Text = ssh?.User ?? "";
        SshKeyBox.Text = ssh?.PrivateKeyPath ?? "";
        foreach (var box in new[] { SshHostBox, SshPortBox, SshUserBox })
        {
            box.TextChanged += (_, _) => UpdateTunnel();
        }
    }

    /// <summary>The SSH tunnel the fields describe, or null unless the picker is on SSH.</summary>
    private SshTunnel? BuildSshTunnel()
        => SshTunnelForm.Build(TunnelKindBox.SelectedIndex == TunnelSsh, SshHostBox.Text, SshPortBox.Text, SshUserBox.Text,
            SelectedSshAuth(), SshKeyBox.Text, _existing?.SshTunnel, _forgetHostKey);

    private SshAuthKind SelectedSshAuth() => SshAuthBox.SelectedIndex == 1 ? SshAuthKind.PrivateKey : SshAuthKind.Password;

    private string SshSecretToStore()
        => SshTunnelForm.SecretToStore(BuildSshTunnel(), SshPasswordBox.Text, SshPassphraseBox.Text);

    private void OnSshAuthChanged(object? sender, SelectionChangedEventArgs e) => UpdateTunnel();

    private void OnSshForgetClick(object? sender, RoutedEventArgs e)
    {
        _forgetHostKey = true;
        UpdateTunnel();
    }

    /// <summary>Show the chosen tunnel's fields — SSH's, AWS Session Manager's, or neither — and what it is
    /// missing.</summary>
    private void UpdateTunnel()
    {
        var on = TunnelKindBox.SelectedIndex == TunnelSsh;
        var aws = TunnelKindBox.SelectedIndex == TunnelAws;
        SshGroup.IsVisible = on;
        AwsFields.IsVisible = aws;
        if (aws && !_awsSuggestionsOffered)
        {
            _awsSuggestionsOffered = true;
            AwsFields.SetSuggestions(_awsProfiles(), AwsRegions.All);
        }
        var key = SelectedSshAuth() == SshAuthKind.PrivateKey;
        SshPasswordLabel.IsVisible = SshPasswordBox.IsVisible = !key;
        SshKeyLabel.IsVisible = SshKeyBox.IsVisible = key;
        SshPassphraseLabel.IsVisible = SshPassphraseBox.IsVisible = key;
        var tunnel = BuildSshTunnel();
        var pin = tunnel?.HostKeyFingerprint;
        SshHostKeyText.Text = !on ? "" : pin ?? "Not seen yet — pinned on first connect.";
        SshForgetButton.IsEnabled = pin is not null;
        ShowTunnelProblem(TunnelProblemNow());
    }

    private void ShowTunnelProblem(string? problem)
    {
        TunnelProblem.Text = problem ?? "";
        TunnelProblem.IsVisible = problem is not null;
    }

    /// <summary>The password to persist: the typed value for a stored-password connection, or empty for
    /// prompt / Entra / integrated (nothing is stored — an empty value deletes any existing secret on
    /// save).</summary>
    private string SecretToStore()
        => CredentialKindOptions.KeepsAStoredPassword(SelectedCredentialKind()) ? (PasswordBox.Text ?? "") : "";

    private string BuildFallbackName()
    {
        var host = HostValue().Trim();
        var db = (_model.Fields
            .FirstOrDefault(f => string.Equals(f.Key, "Database", StringComparison.OrdinalIgnoreCase))
            ?.Value ?? "").Trim();
        return string.IsNullOrEmpty(db) ? (string.IsNullOrEmpty(host) ? "Connection" : host) : $"{host}/{db}";
    }

    /// <summary>Test, or — while one is running — Stop. The test connects with the settings as typed, saving
    /// nothing; the row shows what was tried, then what came back and how long it took.</summary>
    private async void OnTestClick(object? sender, RoutedEventArgs e)
    {
        if (_testCts is not null)
        {
            EndTest(ConnectionTestStatus.Stopped);
            return;
        }

        var info = BuildConnection();
        var password = PasswordBox.Text ?? "";
        var sshSecret = SshSecretToStore();
        var cts = _testCts = new CancellationTokenSource();
        var run = ++_testRun;
        _tested = (info, password, sshSecret);
        TestButton.Content = "Stop";
        TestStatus.Show(ConnectionTestStatus.Testing(info, TimeSpan.Zero));

        var clock = Stopwatch.StartNew();
        var tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) =>
        {
            if (run == _testRun) TestStatus.Show(ConnectionTestStatus.Testing(info, clock.Elapsed));
        };
        tick.Start();

        ConnectionTestStatus result;
        try
        {
            var ok = await _test(info, password, sshSecret, cts.Token);
            result = ok
                ? ConnectionTestStatus.Succeeded(info, clock.Elapsed)
                : ConnectionTestStatus.Failed(null);
        }
        catch (Exception ex)
        {
            // Redacted, not raw: this dialog holds a user-typed, not-yet-saved password, and a connect-time
            // driver failure can quote the whole connection string back at us. Same helper as the executor
            // and connect paths.
            result = ConnectionTestStatus.Failed(SafeErrorText.Of(ex));
        }

        // The duration above is the test's own; the hold below is only about what the eye sees.
        var hold = MinTestingShown - clock.Elapsed;
        if (run == _testRun && hold > TimeSpan.Zero) await Task.Delay(hold);
        tick.Stop();

        // Stopped, retired by an edit, or the window closed while this was in flight: a driver slow to
        // honour the cancellation still answers, and that answer must not overwrite what the row says now.
        if (run != _testRun) return;
        EndTest(result);
    }

    /// <summary>Leave the testing state — cancelling a test still in flight — and show
    /// <paramref name="status"/>. Every way a test ends comes through here.</summary>
    private void EndTest(ConnectionTestStatus status)
    {
        _testRun++;
        if (_testCts is { } cts)
        {
            _testCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        if (status.Phase == ConnectionTestPhase.NotTested) _tested = null;
        TestButton.Content = "Test";
        TestStatus.Show(status);
    }

    /// <summary>An edit retires the result, and abandons a running test: neither describes the settings on
    /// screen any more. Compared rather than assumed, because the same events arrive for a tab switch and for
    /// the rows being rebuilt, which change nothing.</summary>
    private void OnFormEdited(object? sender, RoutedEventArgs e)
    {
        if (_loading || _tested is not { } tested) return;
        if (SameSettings(BuildConnection(), tested.Info)
            && (PasswordBox.Text ?? "") == tested.Password
            && SshSecretToStore() == tested.SshSecret)
            return;
        EndTest(ConnectionTestStatus.NotTested);
    }

    /// <summary>Record equality, with the options bag compared by content — it is a fresh dictionary on every
    /// <see cref="BuildConnection"/>, so by reference no two builds are ever equal.</summary>
    private static bool SameSettings(ConnectionInfo a, ConnectionInfo b)
        => a with { Options = b.Options } == b
           && a.Options.Count == b.Options.Count
           && a.Options.All(o => b.Options.TryGetValue(o.Key, out var value) && value == o.Value);

    /// <summary>Unlike the Connection tab's advisory hints (<see cref="RefreshValidation"/>), a chosen tunnel
    /// that can't connect is a gate: no saved connection predates the tab, and a tunnel with no host — or no
    /// bastion — would be saved as one the tree shows as a direct connection. Not for an engine that takes no
    /// tunnel: its tab is hidden and nothing on it is saved, so it must not stand in the way of a save.</summary>
    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_model.SupportsTunnel && TunnelProblemNow() is { } problem)
        {
            ShowTunnelProblem(problem);
            TunnelTab.IsSelected = true;
            return;
        }
        var tunnel = _model.SupportsTunnel ? BuildSshTunnel() : null;
        Close(new ConnectionDialogResult(BuildConnection(), SecretToStore(), Delete: false,
            SshTunnelForm.SecretToSave(tunnel, _existing?.SshTunnel, _existingSshSecret,
                SshPasswordBox.Text, SshPassphraseBox.Text), _forgetHostKey));
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
        => Close(new ConnectionDialogResult(BuildConnection(), SecretToStore(), Delete: true));

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);
}
