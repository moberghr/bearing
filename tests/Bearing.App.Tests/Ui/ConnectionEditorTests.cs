using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bearing.App.Connections;
using Bearing.App.Controls;
using Bearing.App.Views;
using Bearing.Core.Data;
using Bearing.Data;
using Bearing.Data.DynamoDb;
using Bearing.Data.MySql;
using Bearing.Data.Postgres;
using Bearing.Data.Search;
using Bearing.Data.SqlServer;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// The connection editor against the <b>real</b> provider registry: that the engine picker is the registry,
/// that switching engine rebuilds the provider-declared rows and carries what the user typed, that the
/// Credential dropdown gains and loses Windows authentication with the engine, and that the advisory hint
/// tracks both.
/// <para>
/// Every decision behind these is already unit-tested — <c>ConnectionFieldModel.SwitchTo</c>,
/// <c>CredentialKindOptions.For</c>, <c>Validate</c> (§2.5). What no pure helper can answer is whether the
/// dialog is <em>wired</em> to them: the engine switch runs through a XAML <c>SelectionChanged</c> handler
/// into <c>RenderFields</c>, which throws the row controls away and builds new ones, and a handler that was
/// never attached — or a rebuild that mutated nothing — leaves a form that looks right and saves the
/// previous engine's values. That is the layer <c>WiringTests</c> exists for, and this is the same shape for
/// the second engine's arrival.
/// </para>
/// <para>
/// Nothing here claims a visual (§0.2/§4.3): these read a control's type, text, items and
/// <c>IsVisible</c> flag. Whether the rebuilt grid <em>looks</em> right, whether the 90px label column
/// still fits both engines' labels, and whether the amber hint reads well under the fields all still need
/// the user's eyeball QA.
/// </para>
/// </summary>
[Collection(UiTestCollection.Name)]
public class ConnectionEditorTests
{
    private readonly UiTestSession _ui;

    public ConnectionEditorTests(UiTestSession ui) => _ui = ui;

    /// <summary>The engines this build ships, in the registry's own order, which is also the dropdown's
    /// (<c>ProviderRegistry</c>: PostgreSQL first, because it is the engine every existing project file
    /// names; Amazon DynamoDB, the one non-relational engine, last).</summary>
    private static readonly string[] Engines =
        { "PostgreSQL", "Microsoft SQL Server", "MySQL / MariaDB", "Amazon DynamoDB", "Elasticsearch", "OpenSearch" };

    private const string Integrated = "Windows / integrated authentication";

    // ---- The engine picker -----------------------------------------------------------------------

    [Fact]
    public Task The_engine_picker_is_the_registry() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();

        // Read as labels rather than as a count: a picker listing the right number of the wrong engines is
        // the failure a count cannot see, and the display name is what the user picks by.
        Assert.Equal(Engines, ConnectionEditorProbe.Items(dialog, "ProviderBox"));
        // A new connection starts on the first registered engine, not on whatever was last edited.
        Assert.Equal(0, ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex);
        Assert.Equal("5432", ConnectionEditorProbe.Editor<TextBox>(dialog, "Port").Text);
    });

    [Fact]
    public Task An_edited_connection_opens_on_its_own_engine() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog(Saved("sqlserver", port: 1433));

        Assert.Equal(1, ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex);
        // And on that engine's own fields — the saved port, not the first provider's default.
        Assert.Equal("1433", ConnectionEditorProbe.Editor<TextBox>(dialog, "Port").Text);
    });

    // ---- The provider-declared rows --------------------------------------------------------------

    /// <summary>
    /// The engine switch replaces the row controls rather than editing them in place, which is the part
    /// that can silently half-work: <c>SwitchTo</c> decides what survives, and a stale <c>TextBox</c> left
    /// on screen over a rebuilt model would show the old engine's values while saving the new engine's.
    /// </summary>
    [Fact]
    public Task Switching_engine_rebuilds_the_rows_and_carries_what_the_user_typed() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            // A value the user typed, and one left at the previous engine's default — SwitchTo treats the
            // two differently, and this is the only place the difference shows up on a control.
            ConnectionEditorProbe.Type(dialog, "Database", "sales");
            var portBefore = ConnectionEditorProbe.Editor<TextBox>(dialog, "Port");
            Assert.Equal("5432", portBefore.Text);

            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;

            var portAfter = ConnectionEditorProbe.Editor<TextBox>(dialog, "Port");
            // A fresh control, so the rebuild really happened; the text alone would also pass if the
            // handler had mutated the old box and left it parented to nothing.
            Assert.NotSame(portBefore, portAfter);
            Assert.Equal("1433", portAfter.Text);
            Assert.Equal("sales", ConnectionEditorProbe.Editor<TextBox>(dialog, "Database").Text);
            // Exactly one editor per key, in row order: a rebuild that appended instead of replacing
            // leaves two boxes with the same name, the second of which nobody reads.
            Assert.Equal(new[] { "Host", "Port", "Database", "User" },
                ConnectionEditorProbe.FieldKeys(dialog));
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    /// <summary>
    /// MySQL / MariaDB's own rows: its default port, no Windows authentication, and no session time zone
    /// (see <c>MySqlProvider.SupportsSessionTimeZone</c> for why the setting is not offered). Asserted on
    /// the realized controls, since a rebuild that kept the previous engine's rows would show none of this.
    /// </summary>
    [Fact]
    public Task Switching_to_mysql_offers_its_port_and_none_of_the_other_engines_extras() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 2;

        Assert.Equal("3306", ConnectionEditorProbe.Editor<TextBox>(dialog, "Port").Text);
        Assert.DoesNotContain(Integrated, ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));
        Assert.False(dialog.FindControl<StackPanel>("TimeZoneGroup")!.IsVisible);
        Assert.Equal("mysql", dialog.BuildConnection().ProviderId);
    });

    // ---- The Credential dropdown -----------------------------------------------------------------

    /// <summary>
    /// Windows authentication is SQL Server's alone (<c>IDbProvider.SupportsIntegratedAuth</c>), so the
    /// entry has to arrive and leave with the engine. Offering it on Postgres would be a setting that
    /// silently fails to connect; leaving it selected after a switch away would save a kind Npgsql cannot
    /// use.
    /// </summary>
    [Fact]
    public Task Windows_authentication_arrives_and_leaves_with_the_engine() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var credentials = ConnectionEditorProbe.Combo(dialog, "CredentialKindBox");

        Assert.DoesNotContain(Integrated, ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));

        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;
        var onSqlServer = ConnectionEditorProbe.Items(dialog, "CredentialKindBox");
        Assert.Contains(Integrated, onSqlServer);
        // The two universal kinds stay first and in order — the dropdown's default is its first entry, so
        // an engine-specific kind reaching the top would change what a new connection saves.
        Assert.Equal(new[] { "Stored password", "Prompt each time (not saved)" }, onSqlServer.Take(2));

        // Select it, then switch back: the kind cannot survive, so the selection has to land on something
        // this engine does offer rather than dangle at an index that no longer exists.
        credentials.SelectedIndex = onSqlServer.ToList().IndexOf(Integrated);
        Assert.True(dialog.FindControl<TextBlock>("IntegratedHint")!.IsVisible);
        Assert.False(dialog.FindControl<TextBox>("PasswordBox")!.IsVisible);

        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 0;

        Assert.DoesNotContain(Integrated, ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));
        Assert.Equal(0, credentials.SelectedIndex);
        Assert.False(dialog.FindControl<TextBlock>("IntegratedHint")!.IsVisible);
        // And the password row is back, because the stored-password kind is the one that has one.
        Assert.True(dialog.FindControl<TextBox>("PasswordBox")!.IsVisible);
    });

    [Fact]
    public Task The_az_login_user_is_offered_only_where_the_entra_login_takes_a_user() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var credentials = ConnectionEditorProbe.Combo(dialog, "CredentialKindBox");
        var fromLogin = Assert.IsType<CheckBox>(dialog.FindControl<CheckBox>("UserFromLoginBox"));
        const string entra = "Microsoft Entra token (az login)";

        Assert.False(fromLogin.IsVisible);   // stored password: the user is typed

        credentials.SelectedIndex = ConnectionEditorProbe.Items(dialog, "CredentialKindBox").ToList().IndexOf(entra);
        Assert.True(fromLogin.IsVisible);

        // SQL Server's Entra login is the token's own identity — there is no user for az to supply.
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;
        credentials.SelectedIndex = ConnectionEditorProbe.Items(dialog, "CredentialKindBox").ToList().IndexOf(entra);
        Assert.Equal(CredentialKind.EntraToken, dialog.BuildConnection().CredentialKind);
        Assert.False(fromLogin.IsVisible);
    });

    [Fact]
    public Task Saving_with_the_az_login_user_stores_no_user() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog(Saved("postgres", 5432) with
        {
            CredentialKind = CredentialKind.EntraToken,
        });
        var user = ConnectionEditorProbe.Editor<TextBox>(dialog, "User");
        Assert.Equal("app", user.Text);
        Assert.True(user.IsEnabled);

        dialog.FindControl<CheckBox>("UserFromLoginBox")!.IsChecked = true;

        Assert.False(user.IsEnabled);
        var saved = dialog.BuildConnection();
        Assert.True(saved.UserFromEntraLogin);
        Assert.Equal("", saved.User);   // a typed name it never logs in as is not kept
    });

    // ---- The advisory hint -----------------------------------------------------------------------

    /// <summary>
    /// The hint is advisory rather than a gate (Save never consults it), so the only thing that makes it
    /// worth anything is that it is <em>live</em>: it names what is missing on the selected engine and
    /// clears as the boxes are filled. A hint computed once at construction would go on naming a field the
    /// user has already typed into.
    /// </summary>
    [Fact]
    public Task The_hint_names_the_empty_required_fields_and_clears_as_they_are_filled() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            var hint = dialog.FindControl<TextBlock>("ValidationHint")!;
            Assert.True(hint.IsVisible);
            Assert.Contains("Database is required.", hint.Text);
            Assert.Contains("User is required.", hint.Text);

            ConnectionEditorProbe.Type(dialog, "Database", "sales");
            Assert.True(hint.IsVisible);
            Assert.DoesNotContain("Database is required.", hint.Text);

            ConnectionEditorProbe.Type(dialog, "User", "app");
            Assert.False(hint.IsVisible);
            Assert.Equal("", hint.Text);

            // The other rule: a Number field that does not parse. Typed over the default rather than
            // appended, so what is asserted is the whole box's content and not "5432fifteen".
            ConnectionEditorProbe.Type(dialog, "Port", "fifteen-thirty-three");
            Assert.True(hint.IsVisible);
            Assert.Contains("Port must be a whole number.", hint.Text);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    /// <summary>
    /// Choosing Windows authentication has to re-run the hint, not merely swap the password row: the OS
    /// identity <em>is</em> the login, so a demanded User box would make the kind impossible to save on a
    /// connection that has no user name — and the complaint would name a field the dialog is simultaneously
    /// telling the user to ignore.
    /// </summary>
    [Fact]
    public Task Windows_authentication_stops_the_hint_demanding_a_user_name() => _ui.Run(() =>
    {
        // A saved SQL Server connection with no user name — the shape a Windows-authenticated connection
        // has, and the one the hint used to complain about for ever.
        var dialog = ConnectionEditorProbe.Dialog(Saved("sqlserver", port: 1433) with { User = "" });
        var hint = dialog.FindControl<TextBlock>("ValidationHint")!;
        Assert.True(hint.IsVisible);
        Assert.Contains("User is required.", hint.Text);

        var items = ConnectionEditorProbe.Items(dialog, "CredentialKindBox").ToList();
        ConnectionEditorProbe.Combo(dialog, "CredentialKindBox").SelectedIndex = items.IndexOf(Integrated);

        Assert.False(hint.IsVisible);
        // The password row goes with it — integrated authentication resolves no secret at all, so a
        // password box there would collect one that nothing reads (§1.1).
        Assert.False(dialog.FindControl<TextBox>("PasswordBox")!.IsVisible);
    });

    // ---- The session time zone (#163) ------------------------------------------------------------

    /// <summary>SQL Server has no session zone to set, so the group leaves with the engine rather than
    /// staying on screen as a setting that does nothing — and comes back with Postgres.</summary>
    [Fact]
    public Task The_time_zone_group_is_offered_only_where_the_engine_has_one() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var group = dialog.FindControl<StackPanel>("TimeZoneGroup")!;
        Assert.True(group.IsVisible);

        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;
        Assert.False(group.IsVisible);

        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 0;
        Assert.True(group.IsVisible);
    });

    [Theory]
    [InlineData(null, 0, null)]
    [InlineData("server", 1, "server")]
    [InlineData("UTC", 2, "UTC")]
    public Task A_saved_zone_opens_on_its_own_mode_and_saves_back_unchanged(string? saved, int mode, string? built)
        => _ui.Run(() =>
        {
            var dialog = ConnectionEditorProbe.Dialog(Saved("postgres", port: 5432) with { SessionTimeZone = saved });

            Assert.Equal(mode, ConnectionEditorProbe.Combo(dialog, "TimeZoneModeBox").SelectedIndex);
            var box = dialog.FindControl<TextBox>("TimeZoneBox")!;
            Assert.Equal(mode == 2, box.IsVisible);
            // Null for this machine's zone, not "local": the default adds no line to the project file.
            Assert.Equal(built, dialog.BuildConnection().SessionTimeZone);
        });

    [Fact]
    public Task A_zone_set_through_the_options_bag_moves_to_the_field_on_save() => _ui.Run(() =>
    {
        // Shown as what it resolves to, and saved as the field with the bag entry dropped — otherwise the bag
        // would outrank a "this machine" picked here later, and the dialog would say one thing while the
        // connection ran in another.
        var legacy = Saved("postgres", port: 5432) with
        {
            Options = new Dictionary<string, string> { ["Timezone"] = "UTC", ["search_path"] = "app" },
        };
        var dialog = ConnectionEditorProbe.Dialog(legacy);

        Assert.Equal(2, ConnectionEditorProbe.Combo(dialog, "TimeZoneModeBox").SelectedIndex);
        Assert.Equal("UTC", dialog.FindControl<TextBox>("TimeZoneBox")!.Text);

        var built = dialog.BuildConnection();
        Assert.Equal("UTC", built.SessionTimeZone);
        Assert.DoesNotContain(built.Options.Keys, k => k.Equals("timezone", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("app", built.Options["search_path"]);
    });

    [Fact]
    public Task The_hint_names_the_zone_the_queries_will_run_in() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog(Saved("postgres", port: 5432) with { SessionTimeZone = "server" });
        var hint = dialog.FindControl<TextBlock>("TimeZoneHint")!;
        Assert.Contains("the server's own zone", hint.Text);

        // A selection change is the one thing a test can drive without text input (§4.5) — and the hint has
        // to follow it, or it describes the zone the dialog opened on rather than the one it will save.
        ConnectionEditorProbe.Combo(dialog, "TimeZoneModeBox").SelectedIndex = 0;
        Assert.Contains(SessionTimeZonePolicy.Describe(SessionTimeZonePolicy.Local), hint.Text);
    });

    // ---- Amazon DynamoDB (the fourth engine) ------------------------------------------------------

    private const int DynamoDb = 3;

    private static bool Visible(ConnectionDialog dialog, string name)
        => ConnectionEditorProbe.Named(dialog, name).Cast<Control>().Single().IsVisible;

    private static string NoteText(ConnectionDialog dialog)
        => dialog.FindControl<TextBlock>("SafetyNoteText")!.Text ?? "";

    /// <summary>
    /// What the editor holds for DynamoDB: Region / AWS profile / Endpoint as rows (no port, database or
    /// password), the AWS-profile credential as the one kind, and no password row or keychain warning — asserted
    /// with a posture that has no keychain, since that is the case in which a password-shaped engine would warn.
    /// </summary>
    [Fact]
    public Task The_dynamodb_editor_has_region_profile_and_endpoint_and_only_the_aws_profile_credential() => _ui.Run(() =>
    {
        var dialog = new ConnectionDialog(
            null, null, (_, _, _, _) => Task.FromResult(false),
            new Bearing.App.Services.SecretStoragePosture(Secure: false, CanStore: false, Reason: "no keychain here"),
            ConnectionEditorProbe.Registry());
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

        Assert.Equal(new[] { "Host", "User", "Endpoint" }, ConnectionEditorProbe.FieldKeys(dialog));
        Assert.Equal(new[] { "AWS profile" }, ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));
        Assert.Equal(0, ConnectionEditorProbe.Combo(dialog, "CredentialKindBox").SelectedIndex);
        Assert.Equal(CredentialKind.AwsProfile, dialog.BuildConnection().CredentialKind);

        Assert.False(Visible(dialog, "PasswordBox"));
        Assert.False(Visible(dialog, "PasswordLabel"));
        Assert.False(Visible(dialog, "NoStorageWarning"));
        Assert.True(Visible(dialog, "AwsProfileHint"));
        Assert.False(Visible(dialog, "IntegratedHint"));
        Assert.False(Visible(dialog, "EntraHint"));

        // S7: the claim is about Bearing's own code; the SDK it hands the profile to does read the secret.
        var hint = dialog.FindControl<TextBlock>("AwsProfileHint")!.Text ?? "";
        Assert.Contains("Bearing's own code never reads, stores or asks for an AWS secret", hint);
        Assert.Contains("the AWS SDK resolves the profile", hint);
        Assert.DoesNotContain("Bearing never reads", hint);
    });

    [Fact]
    public Task The_dynamodb_editor_hides_encryption_manual_commit_and_the_session_zone_and_keeps_external_access()
        => _ui.Run(() =>
        {
            var dialog = ConnectionEditorProbe.Dialog();
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

            Assert.False(Visible(dialog, "TlsGroup"));
            Assert.False(Visible(dialog, "ManualCommitBox"));
            Assert.False(Visible(dialog, "TimeZoneGroup"));
            Assert.False(Visible(dialog, "TunnelTab"));    // no host and port to forward
            Assert.Null(dialog.BuildConnection().SshTunnel);
            Assert.True(Visible(dialog, "ExternalAccessBox"));
            // The settings every engine has stay where they were.
            Assert.True(Visible(dialog, "ConfirmWritesBox"));
            Assert.True(Visible(dialog, "ReadOnlyBox"));
            Assert.True(Visible(dialog, "StatementTimeoutBox"));
        });

    [Fact]
    public Task The_scan_confirmation_is_shown_checked_for_a_new_dynamodb_connection_with_the_boundary_note() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

        Assert.True(Visible(dialog, "ScanGroup"));
        var box = dialog.FindControl<CheckBox>("ConfirmFullScansBox")!;
        Assert.Equal("Confirm full table scans", box.Content);
        Assert.True(box.IsChecked);
        // The sentence the confirmation itself says, not a second wording of it.
        Assert.Equal(ScanGuard.Boundary, dialog.FindControl<TextBlock>("ScanNote")!.Text);
        Assert.Contains("dynamodb:FullTableScan", dialog.FindControl<TextBlock>("ScanNote")!.Text);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task The_other_three_engines_show_none_of_the_dynamodb_items(int engine) => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = engine;

        Assert.False(Visible(dialog, "ScanGroup"));
        Assert.False(Visible(dialog, "AwsProfileHint"));
        Assert.DoesNotContain("AWS profile", ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));
        // Their own rows are all still there: the hiding is by the provider's flags, and theirs say yes.
        Assert.True(Visible(dialog, "TlsGroup"));
        Assert.True(Visible(dialog, "ManualCommitBox"));
        Assert.True(Visible(dialog, "PasswordBox"));
        Assert.Equal(new[] { "Stored password", "Prompt each time (not saved)" },
            ConnectionEditorProbe.Items(dialog, "CredentialKindBox").Take(2));
        // Their rows are still plain text boxes with no field hint: suggestions and hints are DynamoDB's alone.
        Assert.All(ConnectionEditorProbe.FieldKeys(dialog),
            key => Assert.IsType<TextBox>(Assert.Single(ConnectionEditorProbe.Named(dialog, key + "Box"))));
        Assert.DoesNotContain(dialog.GetLogicalDescendants().OfType<Control>(),
            c => c.Name?.EndsWith("FieldHint", StringComparison.Ordinal) == true);
    });

    // ---- DynamoDB region / profile pickers and the endpoint hint (user decision 2026-11-19) -------------

    private static SuggestionFieldBox.Item[] SuggestionItems(ConnectionDialog dialog, string key)
        => ConnectionEditorProbe.Editor<ComboBox>(dialog, key).ItemsSource!.Cast<SuggestionFieldBox.Item>().ToArray();

    [Fact]
    public Task Region_and_profile_are_editable_pickers_and_the_endpoint_a_text_box_with_its_hint_under_it()
        => _ui.Run(() =>
        {
            var dialog = ConnectionEditorProbe.Dialog();
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

            Assert.True(ConnectionEditorProbe.Editor<ComboBox>(dialog, "Host").IsEditable);
            var ireland = Assert.Single(SuggestionItems(dialog, "Host"), i => i.ToString() == "eu-west-1");
            Assert.Equal("eu-west-1 — Europe (Ireland)", ireland.Label);

            Assert.True(ConnectionEditorProbe.Editor<ComboBox>(dialog, "User").IsEditable);
            Assert.Equal(new[] { "dev", "ci" }, SuggestionItems(dialog, "User").Select(i => i.ToString()));

            var endpoint = ConnectionEditorProbe.Editor<TextBox>(dialog, DynamoDbConnectionFactory.EndpointOption);
            var hint = Assert.IsType<TextBlock>(Assert.Single(ConnectionEditorProbe.Named(dialog, "EndpointFieldHint")));
            Assert.Equal("Leave blank for AWS; set only for DynamoDB Local or a VPC/FIPS endpoint.", hint.Text);
            Assert.True(hint.IsVisible);
            // Directly under the Endpoint box: the next row of the same grid, in the editor column.
            Assert.Same(endpoint.Parent, hint.Parent);
            Assert.Equal(Grid.GetRow(endpoint) + 1, Grid.GetRow(hint));
            Assert.Equal(Grid.GetColumn(endpoint), Grid.GetColumn(hint));
        });

    [Fact]
    public Task Picking_a_region_saves_its_code_not_the_text_shown_in_the_list() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;
            var region = ConnectionEditorProbe.Editor<ComboBox>(dialog, "Host");

            region.SelectedIndex = Array.FindIndex(SuggestionItems(dialog, "Host"), i => i.ToString() == "eu-west-2");

            Assert.Equal("eu-west-2", region.Text);
            Assert.Equal("eu-west-2", dialog.BuildConnection().Host);
            Assert.DoesNotContain("Region is required", dialog.FindControl<TextBlock>("ValidationHint")!.Text ?? "");
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task A_region_and_profile_nobody_suggested_are_typed_and_saved() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;
            ConnectionEditorProbe.Type(dialog, "Host", "local");
            ConnectionEditorProbe.Type(dialog, "User", "only-in-credentials");

            var saved = dialog.BuildConnection();
            Assert.Equal("local", saved.Host);
            Assert.Equal("only-in-credentials", saved.User);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Picking_a_profile_fills_an_empty_region() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

            ConnectionEditorProbe.Editor<ComboBox>(dialog, "User").SelectedIndex = 0;   // dev, region eu-west-1

            Assert.Equal("eu-west-1", ConnectionEditorProbe.Text(dialog, "Host"));
            var saved = dialog.BuildConnection();
            Assert.Equal("eu-west-1", saved.Host);
            Assert.Equal("dev", saved.User);
            Assert.False(dialog.FindControl<TextBlock>("ValidationHint")!.IsVisible);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Typing_a_profiles_name_fills_the_region_and_typing_on_takes_it_back_out() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

            ConnectionEditorProbe.Type(dialog, "User", "dev");
            Assert.Equal("eu-west-1", dialog.BuildConnection().Host);

            ConnectionEditorProbe.Type(dialog, "User", "dev-other");
            Assert.Equal("", dialog.BuildConnection().Host);
            Assert.Equal("", ConnectionEditorProbe.Text(dialog, "Host"));
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Picking_a_profile_leaves_a_typed_region_alone() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;
            ConnectionEditorProbe.Type(dialog, "Host", "ap-south-1");

            ConnectionEditorProbe.Editor<ComboBox>(dialog, "User").SelectedIndex = 0;   // dev, region eu-west-1

            Assert.Equal("ap-south-1", ConnectionEditorProbe.Text(dialog, "Host"));
            Assert.Equal("ap-south-1", dialog.BuildConnection().Host);
            Assert.Equal("dev", dialog.BuildConnection().User);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Switching_to_dynamodb_and_back_restores_the_rows_the_first_engine_had() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");

        providers.SelectedIndex = DynamoDb;
        Assert.False(Visible(dialog, "TlsGroup"));
        Assert.True(Visible(dialog, "ScanGroup"));

        providers.SelectedIndex = 0;
        Assert.True(Visible(dialog, "TlsGroup"));
        Assert.True(Visible(dialog, "ManualCommitBox"));
        Assert.True(Visible(dialog, "TimeZoneGroup"));
        Assert.False(Visible(dialog, "ScanGroup"));
        Assert.False(Visible(dialog, "AwsProfileHint"));
        Assert.Equal(0, ConnectionEditorProbe.Combo(dialog, "CredentialKindBox").SelectedIndex);
        Assert.Equal(CredentialKind.StoredPassword, dialog.BuildConnection().CredentialKind);
        Assert.True(Visible(dialog, "PasswordBox"));
        Assert.Equal(new[] { "Host", "Port", "Database", "User" }, ConnectionEditorProbe.FieldKeys(dialog));
    });

    /// <summary>
    /// What the dialog saves for DynamoDB, through real text input: region as Host, profile as User, Port 0, the
    /// AWS-profile kind, the scan question on, and the endpoint in the options bag — and nothing for the three
    /// settings the engine has no use for.
    /// </summary>
    [Fact]
    public Task A_dynamodb_connection_saves_region_profile_endpoint_port_zero_and_the_aws_kind() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        try
        {
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;
            ConnectionEditorProbe.Type(dialog, "Host", "eu-west-1");
            ConnectionEditorProbe.Type(dialog, "User", "dev");
            ConnectionEditorProbe.Type(dialog, "Endpoint", "http://localhost:8000");

            var saved = dialog.BuildConnection();

            Assert.Equal("dynamodb", saved.ProviderId);
            Assert.Equal("eu-west-1", saved.Host);
            Assert.Equal("dev", saved.User);
            Assert.Equal(0, saved.Port);
            Assert.Equal("", saved.Database);
            Assert.Equal(CredentialKind.AwsProfile, saved.CredentialKind);
            Assert.True(saved.ConfirmFullScans);
            Assert.Equal("http://localhost:8000", saved.Options["Endpoint"]);
            Assert.Equal(TlsPolicy.Default, saved.Tls);
            Assert.False(saved.ManualCommit);
            Assert.Null(saved.SessionTimeZone);
            Assert.Equal("dev@eu-west-1", ConnectionEndpoint.Full(saved));

            dialog.FindControl<CheckBox>("ConfirmFullScansBox")!.IsChecked = false;
            Assert.False(dialog.BuildConnection().ConfirmFullScans);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task A_dynamodb_connection_with_no_region_is_named_in_the_hint_and_a_blank_profile_is_fine() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

        var hint = dialog.FindControl<TextBlock>("ValidationHint")!;
        Assert.True(hint.IsVisible);
        Assert.Contains("Region is required.", hint.Text);
        Assert.DoesNotContain("profile", hint.Text, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task An_edited_dynamodb_connection_opens_on_its_own_values_and_saves_them_back() => _ui.Run(() =>
    {
        var saved = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "orders",
            ProviderId = "dynamodb",
            Host = "eu-west-1",
            Port = 0,
            User = "dev",
            CredentialKind = CredentialKind.AwsProfile,
            ConfirmFullScans = false,
            Options = new Dictionary<string, string> { ["Endpoint"] = "http://localhost:8000" },
        };
        var dialog = ConnectionEditorProbe.Dialog(saved);

        Assert.Equal(DynamoDb, ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex);
        Assert.Equal("eu-west-1", ConnectionEditorProbe.Text(dialog, "Host"));
        Assert.Equal("dev", ConnectionEditorProbe.Text(dialog, "User"));
        Assert.Equal("http://localhost:8000", ConnectionEditorProbe.Editor<TextBox>(dialog, "Endpoint").Text);
        Assert.False(dialog.FindControl<CheckBox>("ConfirmFullScansBox")!.IsChecked);

        var built = dialog.BuildConnection();
        Assert.Equal(saved.Id, built.Id);
        Assert.Equal(0, built.Port);
        Assert.Equal(CredentialKind.AwsProfile, built.CredentialKind);
        Assert.False(built.ConfirmFullScans);
        Assert.Equal("http://localhost:8000", built.Options["Endpoint"]);
    });

    /// <summary>
    /// A tick left behind by another engine is not written. Ticked on PostgreSQL, hidden on DynamoDB, the record
    /// must not claim manual commit, an encryption mode or a session zone that nothing there honours (§1.4) —
    /// and going back finds the ticks where they were.
    /// </summary>
    [Fact]
    public Task Settings_ticked_on_another_engine_are_not_saved_for_dynamodb_and_come_back_with_it() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");
        dialog.FindControl<CheckBox>("ManualCommitBox")!.IsChecked = true;
        ConnectionEditorProbe.Combo(dialog, "TlsBox").SelectedIndex = 0;   // the strongest mode, not the default
        ConnectionEditorProbe.Combo(dialog, "TimeZoneModeBox").SelectedIndex = 1;   // "server"

        var onPostgres = dialog.BuildConnection();
        Assert.True(onPostgres.ManualCommit);
        Assert.NotEqual(TlsPolicy.Default, onPostgres.Tls);
        Assert.Equal("server", onPostgres.SessionTimeZone);

        providers.SelectedIndex = DynamoDb;
        var onDynamo = dialog.BuildConnection();
        Assert.False(onDynamo.ManualCommit);
        Assert.Equal(TlsPolicy.Default, onDynamo.Tls);
        Assert.Null(onDynamo.SessionTimeZone);
        // And the note does not describe the manual commit this engine will not have.
        Assert.False(Visible(dialog, "SafetyNote"));

        providers.SelectedIndex = 0;
        var back = dialog.BuildConnection();
        Assert.True(back.ManualCommit);
        Assert.Equal(onPostgres.Tls, back.Tls);
    });

    [Fact]
    public Task A_connection_on_an_engine_with_no_scan_question_keeps_its_own_setting() => _ui.Run(() =>
    {
        var existing = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "pg",
            ProviderId = "postgres",
            Host = "db.example.test",
            Database = "sales",
            User = "app",
            ConfirmFullScans = false,
        };
        var dialog = ConnectionEditorProbe.Dialog(existing);

        Assert.False(Visible(dialog, "ScanGroup"));
        // Not asked on this engine, so editing it does not rewrite a flag the engine never reads.
        Assert.False(dialog.BuildConnection().ConfirmFullScans);
        Assert.True(ConnectionEditorProbe.Dialog().BuildConnection().ConfirmFullScans);
    });

    /// <summary>
    /// The read-only note says who refuses. On DynamoDB that is Bearing, and the real boundary is an IAM policy;
    /// PostgreSQL asks the server; SQL Server shares DynamoDB's "only Bearing refuses" wording without the IAM line.
    /// </summary>
    [Fact]
    public Task The_read_only_note_names_iam_on_dynamodb_and_says_the_server_refuses_on_postgres() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");
        dialog.FindControl<CheckBox>("ReadOnlyBox")!.IsChecked = true;

        Assert.Contains("The server refuses writes", NoteText(dialog));
        Assert.DoesNotContain("IAM", NoteText(dialog));

        providers.SelectedIndex = 1;
        Assert.Contains("Bearing refuses writes", NoteText(dialog));
        Assert.DoesNotContain("IAM", NoteText(dialog));

        providers.SelectedIndex = DynamoDb;
        Assert.Contains("Bearing refuses writes", NoteText(dialog));
        Assert.DoesNotContain("The server refuses writes", NoteText(dialog));
        Assert.Contains("IAM policy that grants no write actions", NoteText(dialog));

        // The IAM line explains the read-only setting, so it goes when read-only does.
        dialog.FindControl<CheckBox>("ReadOnlyBox")!.IsChecked = false;
        Assert.DoesNotContain("IAM", NoteText(dialog));
    });

    // ---- The Tunnel tab: None / SSH / AWS Session Manager -----------------------------------------------

    private const int TunnelNone = 0;
    private const int TunnelSsh = 1;
    private const int TunnelAws = 2;

    private static readonly AwsTunnel Bastion = new()
    {
        Profile = "work",
        Region = "eu-west-1",
        BastionName = "db-bastion",
        BastionEnvironment = "prod",
    };

    private static void PickTunnel(ConnectionDialog dialog, int kind)
        => ConnectionEditorProbe.Combo(dialog, "TunnelKindBox").SelectedIndex = kind;

    private static TextBlock TunnelProblem(ConnectionDialog dialog) => dialog.FindControl<TextBlock>("TunnelProblem")!;

    private static AwsTunnelFields AwsFields(ConnectionDialog dialog)
        => Assert.IsType<AwsTunnelFields>(Assert.Single(ConnectionEditorProbe.Named(dialog, "AwsFields")));

    /// <summary>Press Save the way the button does. Whether the dialog then closed is what tells a refused save
    /// from an accepted one, so every test using this watches <c>Closed</c>.</summary>
    private static void PressSave(ConnectionDialog dialog)
    {
        dialog.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(dialog);
    }

    /// <summary>A shown dialog with the Tunnel tab open and the picker on AWS Session Manager — what typing
    /// into the AWS fields needs (§4.5: only the open tab's controls are realized).</summary>
    private static ConnectionDialog ShowOnAws(ConnectionInfo? existing = null)
    {
        var dialog = ConnectionEditorProbe.Show(existing);
        PickTunnel(dialog, TunnelAws);
        ConnectionEditorProbe.Open(dialog, "Tunnel");
        return dialog;
    }

    [Fact]
    public Task The_tunnel_picker_offers_none_ssh_and_aws_and_shows_the_matching_fields() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();

        Assert.Equal(new[] { "None", "SSH", "AWS Session Manager" }, ConnectionEditorProbe.Items(dialog, "TunnelKindBox"));
        // A new connection is direct.
        Assert.Equal(TunnelNone, ConnectionEditorProbe.Combo(dialog, "TunnelKindBox").SelectedIndex);
        Assert.False(Visible(dialog, "SshGroup"));
        Assert.False(Visible(dialog, "AwsFields"));
        Assert.Null(dialog.BuildConnection().SshTunnel);
        Assert.Null(dialog.BuildConnection().AwsTunnel);

        PickTunnel(dialog, TunnelSsh);
        Assert.True(Visible(dialog, "SshGroup"));
        Assert.False(Visible(dialog, "AwsFields"));
        // The SSH fields are inside the group the picker shows, not left behind somewhere else on the tab.
        var sshHost = Assert.Single(ConnectionEditorProbe.Named(dialog, "SshHostBox"));
        Assert.Contains(Assert.Single(ConnectionEditorProbe.Named(dialog, "SshGroup")), sshHost.GetLogicalAncestors());
        Assert.True(sshHost.IsEnabled);
        Assert.NotNull(dialog.BuildConnection().SshTunnel);
        Assert.Null(dialog.BuildConnection().AwsTunnel);

        PickTunnel(dialog, TunnelAws);
        Assert.False(Visible(dialog, "SshGroup"));
        Assert.True(Visible(dialog, "AwsFields"));
        // Never both: the record carries the one the picker is on.
        Assert.Null(dialog.BuildConnection().SshTunnel);
        Assert.NotNull(dialog.BuildConnection().AwsTunnel);

        PickTunnel(dialog, TunnelNone);
        Assert.False(Visible(dialog, "SshGroup"));
        Assert.False(Visible(dialog, "AwsFields"));
        Assert.Null(dialog.BuildConnection().SshTunnel);
        Assert.Null(dialog.BuildConnection().AwsTunnel);
        Assert.False(TunnelProblem(dialog).IsVisible);
    });

    [Fact]
    public Task The_aws_fields_are_a_profile_and_region_picker_two_text_boxes_and_the_note() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        PickTunnel(dialog, TunnelAws);

        Assert.True(ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsProfile").IsEditable);
        Assert.Equal(new[] { "dev — eu-west-1", "ci" }, SuggestionItems(dialog, "AwsProfile").Select(i => i.Label));
        Assert.Equal(new[] { "dev", "ci" }, SuggestionItems(dialog, "AwsProfile").Select(i => i.ToString()));

        Assert.True(ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsRegion").IsEditable);
        var ireland = Assert.Single(SuggestionItems(dialog, "AwsRegion"), i => i.ToString() == "eu-west-1");
        Assert.Equal("eu-west-1 — Europe (Ireland)", ireland.Label);

        // Plain text boxes: nothing is suggested for the tags, and "prod" is a placeholder, not a value.
        ConnectionEditorProbe.Editor<TextBox>(dialog, "AwsBastionName");
        var environment = ConnectionEditorProbe.Editor<TextBox>(dialog, "AwsBastionEnvironment");
        Assert.Equal("prod", environment.PlaceholderText);
        Assert.Equal("", environment.Text ?? "");
        Assert.Null(dialog.BuildConnection().AwsTunnel!.BastionEnvironment);

        var note = Assert.IsType<TextBlock>(Assert.Single(ConnectionEditorProbe.Named(dialog, "AwsTunnelNote")));
        Assert.Equal(AwsTunnelForm.Note, note.Text);
        Assert.Contains("a profile with stored keys is never sent to a login", note.Text);
    });

    /// <summary>The profile list is read from the AWS config file in the real app, so it is asked for only once
    /// the AWS fields are shown — a dialog that never shows them reads no file — and only once.</summary>
    [Fact]
    public Task The_profile_suggestions_are_asked_for_only_when_the_aws_fields_are_shown() => _ui.Run(() =>
    {
        var asked = 0;
        IReadOnlyList<AwsConfigProfile> Profiles()
        {
            asked++;
            return ConnectionEditorProbe.Profiles;
        }
        var dialog = new ConnectionDialog(null, null, (_, _, _, _) => Task.FromResult(false),
            providers: ConnectionEditorProbe.Registry(), awsProfiles: Profiles);

        Assert.Equal(0, asked);
        PickTunnel(dialog, TunnelSsh);
        Assert.Equal(0, asked);

        PickTunnel(dialog, TunnelAws);
        Assert.Equal(1, asked);

        PickTunnel(dialog, TunnelNone);
        PickTunnel(dialog, TunnelAws);
        Assert.Equal(1, asked);
    });

    [Fact]
    public Task Typing_into_the_aws_fields_builds_the_record_the_dialog_saves() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "work");
            ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion");

            // The two required values alone: no region is passed and no Environment filter is sent.
            var minimal = dialog.BuildConnection();
            Assert.Equal(new AwsTunnel { Profile = "work", BastionName = "db-bastion" }, minimal.AwsTunnel);
            Assert.Null(minimal.AwsTunnel!.Region);
            Assert.Null(minimal.AwsTunnel.BastionEnvironment);
            Assert.Null(minimal.SshTunnel);
            Assert.False(TunnelProblem(dialog).IsVisible);

            ConnectionEditorProbe.Type(dialog, "AwsRegion", "eu-west-1");
            ConnectionEditorProbe.Type(dialog, "AwsBastionEnvironment", "prod");

            Assert.Equal(Bastion, dialog.BuildConnection().AwsTunnel);
            // And it is the control's own record the dialog saves, not a second reading of the boxes.
            Assert.Equal(AwsFields(dialog).Tunnel, dialog.BuildConnection().AwsTunnel);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task A_missing_profile_or_bastion_is_shown_and_save_is_refused_on_the_tunnel_tab() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            // Picked while the Connection tab is the open one, so "selects the Tunnel tab" is a change.
            PickTunnel(dialog, TunnelAws);
            var tab = dialog.FindControl<TabItem>("TunnelTab")!;
            Assert.False(tab.IsSelected);
            Assert.True(TunnelProblem(dialog).IsVisible);
            Assert.Equal("AWS profile is required.", TunnelProblem(dialog).Text);

            PressSave(dialog);

            Assert.False(closed);
            Assert.True(tab.IsSelected);
            Assert.True(TunnelProblem(dialog).IsVisible);
            Assert.Equal("AWS profile is required.", TunnelProblem(dialog).Text);

            // The message follows the boxes as they are filled in.
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "work");
            Assert.Equal("Bastion Name tag is required.", TunnelProblem(dialog).Text);
            PressSave(dialog);
            Assert.False(closed);

            ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion");
            Assert.False(TunnelProblem(dialog).IsVisible);
            Assert.Equal("", TunnelProblem(dialog).Text);

            // The same press now saves — so the refusals above were the gate, not a button that does nothing.
            PressSave(dialog);
            Assert.True(closed);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    // ---- Host as an EC2 Name tag ---------------------------------------------------------------------

    private static CheckBox HostIsNameTagBox(ConnectionDialog dialog)
        => Assert.IsType<CheckBox>(Assert.Single(ConnectionEditorProbe.Named(dialog, "AwsHostIsNameTagBox")));

    [Fact]
    public Task Ticking_host_is_a_name_tag_builds_the_flag_and_a_host_that_cannot_be_a_tag_is_said_as_it_is_typed() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "work");
            ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion");
            var box = HostIsNameTagBox(dialog);
            Assert.True(box.IsVisible);
            Assert.NotEqual(true, box.IsChecked);
            Assert.False(dialog.BuildConnection().AwsTunnel!.HostIsNameTag);
            Assert.False(TunnelProblem(dialog).IsVisible);

            box.IsChecked = true;
            Pump(dialog);

            Assert.True(dialog.BuildConnection().AwsTunnel!.HostIsNameTag);
            Assert.Equal(AwsFields(dialog).Tunnel, dialog.BuildConnection().AwsTunnel);
            // A new connection starts on the engine's default host, which is a tag like any other text.
            Assert.False(TunnelProblem(dialog).IsVisible);

            // Host lives on the Connection tab: what the tunnel makes of it is said on the Tunnel tab's line
            // as it is typed, not first at Save.
            ConnectionEditorProbe.Open(dialog, "Connection");
            ConnectionEditorProbe.Type(dialog, "Host", "db-a,db-b");

            Assert.True(TunnelProblem(dialog).IsVisible);
            Assert.Equal("A Name tag holding a comma can't be looked up.", TunnelProblem(dialog).Text);

            ConnectionEditorProbe.Type(dialog, "Host", "db-server");

            Assert.False(TunnelProblem(dialog).IsVisible);
            Assert.Equal("db-server", dialog.BuildConnection().Host);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task A_saved_name_tag_lookup_loads_ticked_and_a_comma_in_host_refuses_the_save() => _ui.Run(() =>
    {
        var lookedUp = Bastion with { HostIsNameTag = true };
        var dialog = ConnectionEditorProbe.Show(Saved("sqlserver", port: 1433) with { Host = "db-a,db-b", AwsTunnel = lookedUp });
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            Assert.Equal(true, HostIsNameTagBox(dialog).IsChecked);
            Assert.Equal(lookedUp, dialog.BuildConnection().AwsTunnel);
            Assert.Equal("A Name tag holding a comma can't be looked up.", TunnelProblem(dialog).Text);

            PressSave(dialog);

            Assert.False(closed);
            Assert.True(dialog.FindControl<TabItem>("TunnelTab")!.IsSelected);
            Assert.Equal("A Name tag holding a comma can't be looked up.", TunnelProblem(dialog).Text);

            // Said as it is typed: the Host edit on the Connection tab clears the Tunnel tab's line.
            ConnectionEditorProbe.Open(dialog, "Connection");
            ConnectionEditorProbe.Type(dialog, "Host", "db-server");
            Assert.False(TunnelProblem(dialog).IsVisible);

            PressSave(dialog);
            Assert.True(closed);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    /// <summary>The control alone: withdrawing the offer changes what a ticked box builds, so it is reported
    /// as an edit — the dialog then re-reads the tunnel and what it is missing. An unticked box builds the same
    /// either way and reports nothing.</summary>
    [Fact]
    public Task Withdrawing_the_host_lookup_from_a_ticked_box_builds_it_off_and_reports_the_change() => _ui.Run(() =>
    {
        var fields = new AwsTunnelFields();
        var changes = 0;
        fields.Changed += (_, _) => changes++;

        fields.Load(Bastion);
        fields.HostLookupOffered = false;
        Assert.Equal(0, changes);
        fields.HostLookupOffered = true;
        Assert.Equal(0, changes);

        fields.Load(Bastion with { HostIsNameTag = true });
        Assert.Equal(0, changes);
        Assert.True(fields.Tunnel.HostIsNameTag);

        fields.HostLookupOffered = false;

        Assert.Equal(1, changes);
        Assert.Equal(Bastion, fields.Tunnel);

        fields.HostLookupOffered = true;

        Assert.Equal(2, changes);
        Assert.True(fields.Tunnel.HostIsNameTag);
    });

    [Fact]
    public Task A_saved_name_tag_lookup_with_a_blank_host_says_host_is_required() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show(
            Saved("sqlserver", port: 1433) with { Host = "", AwsTunnel = Bastion with { HostIsNameTag = true } });
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            Assert.True(TunnelProblem(dialog).IsVisible);
            Assert.Equal("Host is required: with the lookup on, it is the server instance's Name tag.", TunnelProblem(dialog).Text);

            PressSave(dialog);

            Assert.False(closed);
            Assert.True(dialog.FindControl<TabItem>("TunnelTab")!.IsSelected);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    /// <summary>Elasticsearch still uses Host as a name through a tunnel (certificate, Host header), so a tag
    /// there is not offered — and a ticked box is not saved for it.</summary>
    [Fact]
    public Task An_engine_that_uses_the_host_name_through_a_tunnel_is_not_offered_the_lookup_and_saves_it_off() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "work");
            ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion");
            HostIsNameTagBox(dialog).IsChecked = true;
            Pump(dialog);
            Assert.True(dialog.BuildConnection().AwsTunnel!.HostIsNameTag);

            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = Elasticsearch;
            Pump(dialog);

            Assert.True(Visible(dialog, "AwsFields"));
            Assert.False(HostIsNameTagBox(dialog).IsVisible);
            var built = dialog.BuildConnection();
            Assert.Equal("elasticsearch", built.ProviderId);
            Assert.Equal(new AwsTunnel { Profile = "work", BastionName = "db-bastion" }, built.AwsTunnel);
            Assert.False(TunnelProblem(dialog).IsVisible);

            // An engine whose driver only dials the loopback end is offered it again.
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;
            Pump(dialog);

            Assert.True(HostIsNameTagBox(dialog).IsVisible);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task A_sql_server_named_instance_behind_an_aws_tunnel_is_refused_at_save() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show(
            Saved("sqlserver", port: 1433) with { Host = @"sql01\REPORTING", AwsTunnel = Bastion });
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            PressSave(dialog);

            Assert.False(closed);
            Assert.True(dialog.FindControl<TabItem>("TunnelTab")!.IsSelected);
            Assert.Equal(AwsTunnelForm.Problem(Bastion, @"sql01\REPORTING"), TunnelProblem(dialog).Text);
            Assert.Contains("AWS Session Manager tunnel", TunnelProblem(dialog).Text);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Picking_a_profile_with_a_known_region_fills_a_blank_region() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            var changes = 0;
            AwsFields(dialog).Changed += (_, _) => changes++;

            ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsProfile").SelectedIndex = 0;   // dev, region eu-west-1

            Assert.Equal("dev", ConnectionEditorProbe.Text(dialog, "AwsProfile"));
            Assert.Equal("eu-west-1", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
            Assert.Equal("dev", dialog.BuildConnection().AwsTunnel!.Profile);
            Assert.Equal("eu-west-1", dialog.BuildConnection().AwsTunnel!.Region);
            // One edit, one event: the fill is part of the pick.
            Assert.Equal(1, changes);

            // A profile with no region of its own takes the fill back out rather than leaving dev's behind.
            ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsProfile").SelectedIndex = 1;   // ci
            Assert.Equal("", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
            Assert.Null(dialog.BuildConnection().AwsTunnel!.Region);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Picking_a_profile_leaves_a_typed_tunnel_region_alone() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            ConnectionEditorProbe.Type(dialog, "AwsRegion", "ap-south-1");

            ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsProfile").SelectedIndex = 0;   // dev, region eu-west-1

            Assert.Equal("ap-south-1", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
            Assert.Equal(new AwsTunnel { Profile = "dev", Region = "ap-south-1", BastionName = "" },
                dialog.BuildConnection().AwsTunnel);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task Typing_a_known_profile_fills_the_tunnel_region_and_typing_on_takes_it_back_out() => _ui.Run(() =>
    {
        var dialog = ShowOnAws();
        try
        {
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "dev");
            Assert.Equal("eu-west-1", dialog.BuildConnection().AwsTunnel!.Region);

            ConnectionEditorProbe.Type(dialog, "AwsProfile", "dev-other");
            Assert.Equal("dev-other", dialog.BuildConnection().AwsTunnel!.Profile);
            Assert.Null(dialog.BuildConnection().AwsTunnel!.Region);
            Assert.Equal("", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    [Fact]
    public Task An_existing_aws_connection_opens_on_its_tunnel_and_saves_it_back() => _ui.Run(() =>
    {
        var saved = Saved("postgres", port: 5432) with { AwsTunnel = Bastion };
        var dialog = ConnectionEditorProbe.Dialog(saved);

        Assert.Equal(TunnelAws, ConnectionEditorProbe.Combo(dialog, "TunnelKindBox").SelectedIndex);
        Assert.True(Visible(dialog, "AwsFields"));
        Assert.False(Visible(dialog, "SshGroup"));
        Assert.Equal("work", ConnectionEditorProbe.Text(dialog, "AwsProfile"));
        Assert.Equal("eu-west-1", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
        Assert.Equal("db-bastion", ConnectionEditorProbe.Editor<TextBox>(dialog, "AwsBastionName").Text);
        Assert.Equal("prod", ConnectionEditorProbe.Editor<TextBox>(dialog, "AwsBastionEnvironment").Text);
        Assert.False(TunnelProblem(dialog).IsVisible);

        var built = dialog.BuildConnection();
        Assert.Equal(saved.Id, built.Id);
        Assert.Equal(Bastion, built.AwsTunnel);
        Assert.Null(built.SshTunnel);

        // Picking None is how a tunnel is removed.
        PickTunnel(dialog, TunnelNone);
        Assert.Null(dialog.BuildConnection().AwsTunnel);
    });

    /// <summary>A saved blank Region means "the CLI resolves it". Opening the dialog must not fill it from the
    /// profile's config section — that would change the saved route, and so the pool, on an untouched save.</summary>
    [Fact]
    public Task Opening_a_saved_blank_region_does_not_fill_it_from_the_profile() => _ui.Run(() =>
    {
        var tunnel = new AwsTunnel { Profile = "dev", BastionName = "db-bastion" };   // dev's region is eu-west-1
        var dialog = ConnectionEditorProbe.Dialog(Saved("postgres", port: 5432) with { AwsTunnel = tunnel });

        Assert.Equal("dev", ConnectionEditorProbe.Text(dialog, "AwsProfile"));
        Assert.Equal("", ConnectionEditorProbe.Text(dialog, "AwsRegion"));
        Assert.Equal(tunnel, dialog.BuildConnection().AwsTunnel);
    });

    /// <summary>The SSH half of the tab after the checkbox became a picker: a saved SSH connection opens on
    /// SSH with its fields filled, saves back the same tunnel with its pinned host key, and loses the tunnel
    /// only when the picker is moved off SSH.</summary>
    [Fact]
    public Task An_existing_ssh_connection_opens_on_ssh_and_saves_back_the_same_tunnel() => _ui.Run(() =>
    {
        var ssh = new SshTunnel
        {
            Host = "bastion.example",
            Port = 2222,
            User = "jump",
            Auth = SshAuthKind.PrivateKey,
            PrivateKeyPath = "~/.ssh/id_ed25519",
            HostKeyFingerprint = "SHA256:pinned",
        };
        var dialog = ConnectionEditorProbe.Dialog(Saved("postgres", port: 5432) with { SshTunnel = ssh });

        Assert.Equal(TunnelSsh, ConnectionEditorProbe.Combo(dialog, "TunnelKindBox").SelectedIndex);
        Assert.True(Visible(dialog, "SshGroup"));
        Assert.False(Visible(dialog, "AwsFields"));
        Assert.Equal("bastion.example", dialog.FindControl<TextBox>("SshHostBox")!.Text);
        Assert.Equal("2222", dialog.FindControl<TextBox>("SshPortBox")!.Text);
        Assert.Equal("jump", dialog.FindControl<TextBox>("SshUserBox")!.Text);
        Assert.Equal("SHA256:pinned", dialog.FindControl<SelectableTextBlock>("SshHostKeyText")!.Text);
        Assert.True(dialog.FindControl<Button>("SshForgetButton")!.IsEnabled);

        Assert.Equal(ssh, dialog.BuildConnection().SshTunnel);
        Assert.Null(dialog.BuildConnection().AwsTunnel);

        // Away and back: the fields and the pin are still there.
        PickTunnel(dialog, TunnelAws);
        Assert.Null(dialog.BuildConnection().SshTunnel);
        PickTunnel(dialog, TunnelSsh);
        Assert.Equal(ssh, dialog.BuildConnection().SshTunnel);
    });

    [Fact]
    public Task An_ssh_tunnel_with_no_host_is_still_refused_at_save() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            PickTunnel(dialog, TunnelSsh);
            Assert.Equal("SSH host is required.", TunnelProblem(dialog).Text);

            PressSave(dialog);

            Assert.False(closed);
            Assert.True(dialog.FindControl<TabItem>("TunnelTab")!.IsSelected);
            Assert.Equal("SSH host is required.", TunnelProblem(dialog).Text);

            // None has nothing to be missing: the same press saves.
            PickTunnel(dialog, TunnelNone);
            Assert.False(TunnelProblem(dialog).IsVisible);
            PressSave(dialog);
            Assert.True(closed);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    // What Save hands back: the record and what to do with the stored SSH secret. Read off the dialog's own
    // result, so these hold the hand-off itself and not a second reading of the boxes.

    private static readonly SshTunnel PinnedSsh = new()
    {
        Host = "bastion.example",
        Port = 22,
        User = "jump",
        HostKeyFingerprint = "SHA256:pinned",
    };

    /// <summary>The dialog opened the way the app opens it — modally, over an owner — so pressing Save
    /// completes the task with the result.</summary>
    private static (ConnectionDialog Dialog, Task<ConnectionDialogResult?> Result, Window Owner) ShowModal(
        ConnectionInfo existing, string? sshSecret)
    {
        var owner = new Window { Width = 600, Height = 950 };
        owner.Show();
        var dialog = new ConnectionDialog(existing, null, (_, _, _, _) => Task.FromResult(false),
            providers: ConnectionEditorProbe.Registry(), existingSshSecret: sshSecret,
            awsProfiles: () => ConnectionEditorProbe.Profiles)
        {
            Width = 560,
            Height = 900,
        };
        var result = dialog.ShowDialog<ConnectionDialogResult?>(owner);
        Pump(dialog);
        return (dialog, result, owner);
    }

    [Fact]
    public Task Saving_an_untouched_ssh_connection_hands_back_its_tunnel_and_leaves_the_stored_secret_alone() => _ui.Run(() =>
    {
        var (dialog, result, owner) = ShowModal(Saved("postgres", port: 5432) with { SshTunnel = PinnedSsh }, "ssh-pw");
        try
        {
            Assert.Equal("ssh-pw", dialog.FindControl<TextBox>("SshPasswordBox")!.Text);

            PressSave(dialog);

            Assert.True(result.IsCompletedSuccessfully);
            var saved = result.Result!;
            Assert.Equal(PinnedSsh, saved.Connection.SshTunnel);   // the pinned host key included
            Assert.Null(saved.Connection.AwsTunnel);
            Assert.Null(saved.SshSecret);                          // null = leave the keychain alone
            Assert.False(saved.ForgetHostKey);
            Assert.False(saved.Delete);
        }
        finally
        {
            ConnectionEditorProbe.Close(dialog);
            owner.Close();
        }
    });

    /// <summary>Moving the picker off SSH is what unticking the old checkbox was: the SSH tunnel is not saved
    /// and its stored secret is removed (an empty secret deletes it) — and the record carries the AWS tunnel
    /// instead, never both.</summary>
    [Fact]
    public Task Switching_an_ssh_connection_to_aws_saves_the_aws_tunnel_and_removes_the_stored_ssh_secret() => _ui.Run(() =>
    {
        var (dialog, result, owner) = ShowModal(Saved("postgres", port: 5432) with { SshTunnel = PinnedSsh }, "ssh-pw");
        try
        {
            PickTunnel(dialog, TunnelAws);
            ConnectionEditorProbe.Open(dialog, "Tunnel");
            ConnectionEditorProbe.Type(dialog, "AwsProfile", "work");
            ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion");

            PressSave(dialog);

            Assert.True(result.IsCompletedSuccessfully);
            var saved = result.Result!;
            Assert.Null(saved.Connection.SshTunnel);
            Assert.Equal(new AwsTunnel { Profile = "work", BastionName = "db-bastion" }, saved.Connection.AwsTunnel);
            Assert.Equal("", saved.SshSecret);
        }
        finally
        {
            ConnectionEditorProbe.Close(dialog);
            owner.Close();
        }
    });

    [Fact]
    public Task Saving_an_aws_connection_hands_back_no_ssh_secret_to_store_or_remove() => _ui.Run(() =>
    {
        var (dialog, result, owner) = ShowModal(Saved("postgres", port: 5432) with { AwsTunnel = Bastion }, sshSecret: null);
        try
        {
            PressSave(dialog);

            Assert.True(result.IsCompletedSuccessfully);
            var saved = result.Result!;
            Assert.Equal(Bastion, saved.Connection.AwsTunnel);
            Assert.Null(saved.Connection.SshTunnel);
            // There is no secret for an AWS tunnel, and there never was an SSH one: the keychain is not touched.
            Assert.Null(saved.SshSecret);
        }
        finally
        {
            ConnectionEditorProbe.Close(dialog);
            owner.Close();
        }
    });

    /// <summary>DynamoDB has no host and port to forward: the tab is hidden, neither tunnel is saved even with
    /// the picker left on one, and the hidden tab's missing values do not stand in the way of Save.</summary>
    [Fact]
    public Task Dynamodb_hides_the_tunnel_tab_saves_no_tunnel_and_is_not_stopped_by_it() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Show();
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            PickTunnel(dialog, TunnelAws);   // blank profile: a problem on an engine that takes a tunnel
            Assert.NotNull(dialog.BuildConnection().AwsTunnel);

            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = DynamoDb;

            Assert.False(Visible(dialog, "TunnelTab"));
            Assert.Null(dialog.BuildConnection().AwsTunnel);
            Assert.Null(dialog.BuildConnection().SshTunnel);

            PressSave(dialog);
            Assert.True(closed);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    /// <summary>Test hands the dialog's record on as built — the AWS tunnel and no SSH secret — and an edit to
    /// an AWS field afterwards abandons the running test: what it is testing is no longer what is on screen.
    /// Each of the ways a box changes: typed into a text box, typed into a dropdown, picked from one.</summary>
    [Theory]
    [InlineData("type the bastion")]
    [InlineData("type the environment")]
    [InlineData("type the profile")]
    [InlineData("type the region")]
    [InlineData("pick a profile")]
    [InlineData("pick a region")]
    public Task Test_takes_the_aws_tunnel_and_an_edit_to_an_aws_field_abandons_it(string edit) => _ui.Run(() =>
    {
        ConnectionInfo? tested = null;
        string? sshSecret = "unset";
        var calls = 0;
        var never = new TaskCompletionSource<bool>();
        var dialog = new ConnectionDialog(
            Saved("postgres", port: 5432) with { AwsTunnel = Bastion }, null,
            (info, _, secret, _) =>
            {
                calls++;
                tested = info;
                sshSecret = secret;
                return never.Task;
            },
            providers: ConnectionEditorProbe.Registry(), awsProfiles: () => ConnectionEditorProbe.Profiles)
        {
            Width = 560,
            Height = 900,
        };
        dialog.Show();
        ConnectionEditorProbe.Open(dialog, "Tunnel");
        try
        {
            var test = dialog.FindControl<Button>("TestButton")!;
            test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(dialog);

            Assert.Equal(1, calls);
            Assert.Equal(Bastion, tested!.AwsTunnel);
            Assert.Null(tested.SshTunnel);
            Assert.Equal("", sshSecret);
            Assert.Equal("Stop", test.Content);

            // Opening another tab changes nothing, so the test goes on.
            ConnectionEditorProbe.Open(dialog, "Safety");
            ConnectionEditorProbe.Open(dialog, "Tunnel");
            Assert.Equal("Stop", test.Content);

            switch (edit)
            {
                case "type the bastion": ConnectionEditorProbe.Type(dialog, "AwsBastionName", "db-bastion-2"); break;
                case "type the environment": ConnectionEditorProbe.Type(dialog, "AwsBastionEnvironment", "staging"); break;
                case "type the profile": ConnectionEditorProbe.Type(dialog, "AwsProfile", "work-admin"); break;
                case "type the region": ConnectionEditorProbe.Type(dialog, "AwsRegion", "eu-central-1"); break;
                case "pick a profile": ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsProfile").SelectedIndex = 1; break;
                default:
                    ConnectionEditorProbe.Editor<ComboBox>(dialog, "AwsRegion").SelectedIndex =
                        Array.FindIndex(SuggestionItems(dialog, "AwsRegion"), i => i.ToString() == "eu-central-1");
                    break;
            }
            Pump(dialog);

            // The edit reached the record, and the test that was running on the old one is gone.
            Assert.NotEqual(Bastion, dialog.BuildConnection().AwsTunnel);
            Assert.Equal("Test", test.Content);
        }
        finally { ConnectionEditorProbe.Close(dialog); }
    });

    // ---- Browse Azure ----------------------------------------------------------------------------

    [Fact]
    public Task Browse_azure_is_offered_only_on_the_entra_kind_and_only_with_a_catalog() => _ui.Run(() =>
    {
        const string entra = "Microsoft Entra token (az login)";
        var without = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(without, "CredentialKindBox").SelectedIndex =
            ConnectionEditorProbe.Items(without, "CredentialKindBox").ToList().IndexOf(entra);
        Assert.False(without.FindControl<Button>("BrowseAzureButton")!.IsVisible);

        var dialog = ConnectionEditorProbe.Dialog(azure: new FakeAzureCatalog());
        var credentials = ConnectionEditorProbe.Combo(dialog, "CredentialKindBox");
        var browse = dialog.FindControl<Button>("BrowseAzureButton")!;
        Assert.False(browse.IsVisible);   // stored password: nothing says this is an Azure server

        credentials.SelectedIndex = ConnectionEditorProbe.Items(dialog, "CredentialKindBox").ToList().IndexOf(entra);
        Assert.True(browse.IsVisible);

        // An engine switch rebuilds the credential list and keeps Entra where the engine offers it.
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = 1;
        Assert.Equal(CredentialKind.EntraToken, dialog.BuildConnection().CredentialKind);
        Assert.True(browse.IsVisible);

        credentials.SelectedIndex = 0;
        Assert.False(browse.IsVisible);
    });

    [Fact]
    public Task The_browser_lists_servers_filters_them_and_reads_the_picked_ones_databases() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog
        {
            Servers =
            [
                new("/s/1/pg-prod", "pg-prod", "pg-prod.postgres.database.azure.com", "rg-data", "Production", "westeurope", "pgadmin", "Ready"),
                new("/s/2/pg-staging", "pg-staging", "pg-staging.postgres.database.azure.com", "rg-test", "Staging", "westeurope", null, "Stopped"),
            ],
            Databases = { ["pg-staging"] = ["orders", "postgres"] },
        };
        var browser = new AzureBrowseDialog(catalog, "postgres", "PostgreSQL") { Width = 640, Height = 600 };
        browser.Show();
        Pump(browser);

        Assert.Equal(["postgres"], catalog.AskedFor);
        var servers = Named<ListBox>(browser, "ServerList");
        Assert.Equal(2, servers.ItemCount);
        Assert.Equal("2 servers in the Contoso tenant", Named<TextBlock>(browser, "ServerStatus").Text);
        Assert.False(Named<Button>(browser, "UseButton").IsEnabled);

        var filter = Named<TextBox>(browser, "FilterBox");
        filter.Focus();
        Assert.True(filter.IsFocused, "The filter box never took focus, so nothing was typed into it.");
        browser.KeyTextInput("staging");
        Pump(browser);
        Assert.Equal(1, servers.ItemCount);
        Assert.Equal("1 of 2 servers in the Contoso tenant match", Named<TextBlock>(browser, "ServerStatus").Text);

        servers.SelectedIndex = 0;
        Pump(browser);
        Assert.True(Named<Button>(browser, "UseButton").IsEnabled);
        Assert.Equal(["orders", "postgres"], Named<ListBox>(browser, "DatabaseList").Items.Cast<ListBoxItem>().Select(i => i.Content as string));
        browser.Close();
    });

    [Fact]
    public Task Refining_the_filter_keeps_the_picked_server_and_database_without_asking_az_again() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog
        {
            Servers =
            [
                new("/s/1/pg-prod", "pg-prod", "pg-prod.postgres.database.azure.com", "rg-data", "Production", "westeurope", null, "Ready"),
                new("/s/2/pg-staging", "pg-staging", "pg-staging.postgres.database.azure.com", "rg-test", "Staging", "westeurope", null, "Ready"),
            ],
            Databases = { ["pg-staging"] = ["orders", "postgres"] },
        };
        var browser = new AzureBrowseDialog(catalog, "postgres", "PostgreSQL") { Width = 640, Height = 600 };
        browser.Show();
        Pump(browser);

        var servers = Named<ListBox>(browser, "ServerList");
        var databases = Named<ListBox>(browser, "DatabaseList");
        servers.SelectedIndex = 1;
        Pump(browser);
        databases.SelectedIndex = 0;
        Assert.Equal(["pg-staging"], catalog.DatabasesAskedFor);

        var filter = Named<TextBox>(browser, "FilterBox");
        filter.Focus();
        Assert.True(filter.IsFocused, "The filter box never took focus, so nothing was typed into it.");
        browser.KeyTextInput("stag");
        Pump(browser);
        Assert.Equal("stag", filter.Text);

        Assert.Equal(1, servers.ItemCount);
        Assert.Equal("pg-staging", ((servers.SelectedItem as ListBoxItem)?.Tag as AzureServer)?.Name);
        Assert.Equal("orders", (databases.SelectedItem as ListBoxItem)?.Tag);
        Assert.Equal(["pg-staging"], catalog.DatabasesAskedFor);   // one read, not one per keystroke

        // Filtering the pick away is a real pick change: its databases go with it.
        Assert.True(filter.IsFocused);
        browser.KeyTextInput("zzz");
        Pump(browser);
        Assert.Equal("stagzzz", filter.Text);
        Assert.Null(servers.SelectedItem);
        Assert.Equal(0, databases.ItemCount);
        browser.Close();
    });

    [Fact]
    public Task Down_in_the_filter_picks_a_server_while_typing_carries_on() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog
        {
            Servers =
            [
                new("/s/1/pg-a", "pg-a", "pg-a.postgres.database.azure.com", "rg", "Sub", "westeurope", null, null),
                new("/s/2/pg-b", "pg-b", "pg-b.postgres.database.azure.com", "rg", "Sub", "westeurope", null, null),
            ],
        };
        var browser = new AzureBrowseDialog(catalog, "postgres", "PostgreSQL") { Width = 640, Height = 600 };
        browser.Show();
        Pump(browser);
        var filter = Named<TextBox>(browser, "FilterBox");
        filter.Focus();
        Assert.True(filter.IsFocused);

        browser.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        browser.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        browser.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        browser.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Pump(browser);

        Assert.Equal(1, Named<ListBox>(browser, "ServerList").SelectedIndex);
        Assert.True(filter.IsFocused);
        browser.Close();
    });

    [Fact]
    public Task Picks_in_quick_succession_ask_az_once_the_stepping_stops() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog
        {
            Servers =
            [
                new("/s/1/pg-a", "pg-a", "pg-a.postgres.database.azure.com", "rg", "Sub", "westeurope", null, null),
                new("/s/2/pg-b", "pg-b", "pg-b.postgres.database.azure.com", "rg", "Sub", "westeurope", null, null),
                new("/s/3/pg-c", "pg-c", "pg-c.postgres.database.azure.com", "rg", "Sub", "westeurope", null, null),
            ],
            Databases = { ["pg-c"] = ["orders"] },
        };
        var browser = new AzureBrowseDialog(catalog, "postgres", "PostgreSQL") { Width = 640, Height = 600 };
        browser.Show();
        Pump(browser);
        var servers = Named<ListBox>(browser, "ServerList");

        servers.SelectedIndex = 0;   // a lone pick asks at once
        Pump(browser);
        servers.SelectedIndex = 1;   // these two land within the settle window: neither asks yet
        servers.SelectedIndex = 2;
        Pump(browser);
        Assert.Equal(["pg-a"], catalog.DatabasesAskedFor);

        // Once the stepping stops, only the server it landed on is read.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (catalog.DatabasesAskedFor.Count < 2 && DateTime.UtcNow < deadline)
        {
            System.Threading.Thread.Sleep(20);
            Pump(browser);
        }
        Assert.Equal(["pg-a", "pg-c"], catalog.DatabasesAskedFor);
        Assert.Equal(["orders"], Named<ListBox>(browser, "DatabaseList").Items.Cast<ListBoxItem>().Select(i => i.Content as string));
        browser.Close();
    });

    [Fact]
    public Task Typing_before_az_answers_leaves_the_asking_status() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog { ServersPending = new TaskCompletionSource<AzureServerList>() };
        var browser = new AzureBrowseDialog(catalog, "postgres", "PostgreSQL") { Width = 640, Height = 600 };
        browser.Show();
        Pump(browser);
        var filter = Named<TextBox>(browser, "FilterBox");
        filter.Focus();
        Assert.True(filter.IsFocused, "The filter box never took focus, so nothing was typed into it.");
        browser.KeyTextInput("pg");
        Pump(browser);
        Assert.Equal("pg", filter.Text);   // the keystrokes arrived, so the filter did run

        Assert.Equal("Asking az for servers…", Named<TextBlock>(browser, "ServerStatus").Text);
        browser.Close();
    });

    [Fact]
    public Task An_az_failure_is_said_in_the_server_status() => _ui.Run(() =>
    {
        var catalog = new FakeAzureCatalog { ServersThrow = new InvalidOperationException("Azure sign-in required — run `az login`.") };
        var browser = new AzureBrowseDialog(catalog, "sqlserver", "Microsoft SQL Server");
        browser.Show();
        Pump(browser);

        Assert.Equal("✗ Azure sign-in required — run `az login`.", Named<TextBlock>(browser, "ServerStatus").Text);

        // Typing into the filter afterwards must not turn "az failed" into "az found none" (§1.1).
        var filter = Named<TextBox>(browser, "FilterBox");
        filter.Focus();
        Assert.True(filter.IsFocused, "The filter box never took focus, so nothing was typed into it.");
        browser.KeyTextInput("x");
        Pump(browser);
        Assert.Equal("x", filter.Text);   // the keystroke arrived, so the filter did run
        Assert.Equal("✗ Azure sign-in required — run `az login`.", Named<TextBlock>(browser, "ServerStatus").Text);
        browser.Close();
    });

    // ---- Elasticsearch and OpenSearch (the fifth and sixth engines) -------------------------------------

    private const int Elasticsearch = 4;
    private const int OpenSearch = 5;

    /// <summary>DynamoDB's AWS-profile sentence as the dialog carried it before the hint became per engine — kept
    /// word for word here so a change to it is a deliberate edit of this test, not a side effect.</summary>
    private const string DynamoDbAwsNote =
        "Signs in through the AWS SDK with the profile named above (or its default credential chain when blank). "
        + "Bearing's own code never reads, stores or asks for an AWS secret — the AWS SDK resolves the profile.";

    private static string PasswordLabelText(ConnectionDialog dialog)
        => dialog.FindControl<TextBlock>("PasswordLabel")!.Text ?? "";

    private static string AwsHintText(ConnectionDialog dialog)
        => dialog.FindControl<TextBlock>("AwsProfileHint")!.Text ?? "";

    /// <summary>
    /// Each search engine's rows (spec Behaviour 1): Host, Port at 9200, User and the engine's own extra field — no
    /// Database — with TLS and the SSH tab shown and Manual commit and the session zone hidden, and the settings
    /// every engine has still there.
    /// </summary>
    [Theory]
    [InlineData(Elasticsearch, "Authentication")]
    [InlineData(OpenSearch, "Region")]
    public Task A_search_engine_shows_its_fields_tls_and_ssh_and_hides_manual_commit_and_the_zone(int engine, string extra)
        => _ui.Run(() =>
        {
            var dialog = ConnectionEditorProbe.Dialog();
            ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = engine;

            Assert.Equal(new[] { "Host", "Port", "User", extra }, ConnectionEditorProbe.FieldKeys(dialog));
            Assert.Equal("9200", ConnectionEditorProbe.Editor<TextBox>(dialog, "Port").Text);
            Assert.True(Visible(dialog, "TlsGroup"));
            Assert.True(Visible(dialog, "TunnelTab"));
            Assert.False(Visible(dialog, "ManualCommitBox"));
            Assert.False(Visible(dialog, "TimeZoneGroup"));
            Assert.False(Visible(dialog, "ScanGroup"));
            Assert.True(Visible(dialog, "ConfirmWritesBox"));
            Assert.True(Visible(dialog, "ReadOnlyBox"));
            Assert.True(Visible(dialog, "StatementTimeoutBox"));
            Assert.True(Visible(dialog, "ExternalAccessBox"));
            Assert.True(Visible(dialog, "PasswordBox"));
            Assert.True(Visible(dialog, "PasswordLabel"));

            var built = dialog.BuildConnection();
            Assert.Equal(engine == Elasticsearch ? "elasticsearch" : "opensearch", built.ProviderId);
            Assert.Equal(9200, built.Port);
            Assert.False(built.ManualCommit);
        });

    [Fact]
    public Task Elasticsearch_offers_the_two_password_kinds_and_opensearch_adds_the_aws_profile() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");

        providers.SelectedIndex = Elasticsearch;
        Assert.Equal(new[] { "Stored password", "Prompt each time (not saved)" },
            ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));

        providers.SelectedIndex = OpenSearch;
        Assert.Equal(new[] { "Stored password", "Prompt each time (not saved)", "AWS profile" },
            ConnectionEditorProbe.Items(dialog, "CredentialKindBox"));
    });

    /// <summary>The dialog's own password box takes the provider's label (it is not a provider-declared row, so
    /// nothing else would carry it), and gives it back when the engine changes.</summary>
    [Fact]
    public Task The_password_label_follows_the_engine() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");

        Assert.Equal("Password", PasswordLabelText(dialog));

        providers.SelectedIndex = Elasticsearch;
        Assert.Equal("Password or API key", PasswordLabelText(dialog));

        providers.SelectedIndex = OpenSearch;
        Assert.Equal("Password", PasswordLabelText(dialog));

        providers.SelectedIndex = Elasticsearch;
        providers.SelectedIndex = 0;
        Assert.Equal("Password", PasswordLabelText(dialog));
    });

    [Fact]
    public Task An_edited_elasticsearch_connection_opens_with_its_label() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog(Saved("elasticsearch", port: 9200));

        Assert.Equal(Elasticsearch, ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex);
        Assert.Equal("Password or API key", PasswordLabelText(dialog));
        Assert.Equal("9200", ConnectionEditorProbe.Editor<TextBox>(dialog, "Port").Text);
    });

    /// <summary>
    /// The AWS-profile hint is the engine's own sentence (<see cref="ProviderTraits.AwsProfileNote"/>): OpenSearch's
    /// says Bearing signs with the resolved credentials, which DynamoDB's "Bearing's own code never reads … an AWS
    /// secret" would contradict; DynamoDB's is unchanged.
    /// </summary>
    [Fact]
    public Task The_aws_profile_hint_is_the_engines_own_sentence() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        var providers = ConnectionEditorProbe.Combo(dialog, "ProviderBox");

        providers.SelectedIndex = OpenSearch;
        // Not on a password kind: the hint is the AWS kind's alone.
        Assert.False(Visible(dialog, "AwsProfileHint"));
        ConnectionEditorProbe.Combo(dialog, "CredentialKindBox").SelectedIndex = 2;
        Assert.Equal(CredentialKind.AwsProfile, dialog.BuildConnection().CredentialKind);
        Assert.True(Visible(dialog, "AwsProfileHint"));
        Assert.Equal(ProviderTraits.OpenSearch.AwsProfileNote, AwsHintText(dialog));
        Assert.Contains("keeps what it resolved in memory; Bearing signs with it", AwsHintText(dialog));
        Assert.DoesNotContain("never stores", AwsHintText(dialog));
        Assert.DoesNotContain("never reads", AwsHintText(dialog));
        // The password row goes, as for DynamoDB: nothing is stored under this kind.
        Assert.False(Visible(dialog, "PasswordBox"));

        providers.SelectedIndex = DynamoDb;
        Assert.True(Visible(dialog, "AwsProfileHint"));
        Assert.Equal(DynamoDbAwsNote, AwsHintText(dialog));

        // Back to an engine with no AWS sign-in: the kind cannot be kept, and the hint goes with it.
        providers.SelectedIndex = Elasticsearch;
        Assert.False(Visible(dialog, "AwsProfileHint"));
    });

    [Fact]
    public Task A_new_elasticsearch_connection_starts_on_user_and_password() => _ui.Run(() =>
    {
        var dialog = ConnectionEditorProbe.Dialog();
        ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex = Elasticsearch;

        var auth = ConnectionEditorProbe.Editor<ComboBox>(dialog, "Authentication");
        Assert.Equal(new[] { "User and password", "API key" }, auth.Items.Cast<string>());
        Assert.Equal(0, auth.SelectedIndex);
        Assert.Single(ConnectionEditorProbe.Named(dialog, "AuthenticationFieldHint"));
        // The default is not written (the factory reads an absent key as "User and password").
        Assert.False(dialog.BuildConnection().Options.ContainsKey("Authentication"));

        auth.SelectedIndex = 1;
        Assert.Equal("API key", dialog.BuildConnection().Options["Authentication"]);
    });

    [Fact]
    public Task A_saved_elasticsearch_api_key_connection_reopens_with_that_choice() => _ui.Run(() =>
    {
        var saved = Saved("elasticsearch", port: 9243) with
        {
            Database = "",
            Options = new Dictionary<string, string> { ["Authentication"] = "API key" },
        };
        var dialog = ConnectionEditorProbe.Dialog(saved);

        var auth = ConnectionEditorProbe.Editor<ComboBox>(dialog, "Authentication");
        Assert.Equal(1, auth.SelectedIndex);
        Assert.Equal("API key", auth.SelectedItem);

        var built = dialog.BuildConnection();
        Assert.Equal("API key", built.Options["Authentication"]);
        Assert.Equal(9243, built.Port);
        Assert.Equal("db.example.test", built.Host);
    });

    [Fact]
    public Task A_saved_opensearch_region_reopens_in_its_box_and_saves_back() => _ui.Run(() =>
    {
        var saved = Saved("opensearch", port: 443) with
        {
            Database = "",
            CredentialKind = CredentialKind.AwsProfile,
            Options = new Dictionary<string, string> { ["Region"] = "eu-west-1" },
        };
        var dialog = ConnectionEditorProbe.Dialog(saved);

        Assert.Equal(OpenSearch, ConnectionEditorProbe.Combo(dialog, "ProviderBox").SelectedIndex);
        Assert.Equal("eu-west-1", ConnectionEditorProbe.Text(dialog, "Region"));
        Assert.True(Visible(dialog, "AwsProfileHint"));
        Assert.Equal(ProviderTraits.OpenSearch.AwsProfileNote, AwsHintText(dialog));

        var built = dialog.BuildConnection();
        Assert.Equal(CredentialKind.AwsProfile, built.CredentialKind);
        Assert.Equal("eu-west-1", built.Options["Region"]);
        Assert.Equal(443, built.Port);
    });

    private static T Named<T>(Window window, string name) where T : Control
        => Assert.IsType<T>(window.GetLogicalDescendants().OfType<Control>().Where(c => c.Name == name).Distinct().Single());

    private static void Pump(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static ConnectionInfo Saved(string providerId, int port) => new()
    {
        Id = Guid.NewGuid(),
        Name = "saved",
        ProviderId = providerId,
        Host = "db.example.test",
        Port = port,
        Database = "sales",
        User = "app",
    };
}

/// <summary>
/// How a realized <see cref="ConnectionDialog"/> is read and driven from a test. Shared with
/// <see cref="ChoiceFieldTests"/> rather than copied — the <c>{Key}Box</c> lookup is the one thing every
/// test of this dialog needs, and two copies of it would drift the moment the naming convention moved.
/// </summary>
internal static class ConnectionEditorProbe
{
    /// <summary>A dialog over the app's real registry, so the engine list under test is the one this build
    /// composed. The test delegate is never invoked from here: nothing presses Test.</summary>
    public static ConnectionDialog Dialog(ConnectionInfo? existing = null, IAzureCatalog? azure = null)
        => new(existing, null, (_, _, _, _) => Task.FromResult(false), providers: Registry(), azure: azure,
            // The Tunnel tab's AWS fields are offered the same test profiles: the default reads this machine's
            // ~/.aws/config, which a test must never do.
            awsProfiles: () => Profiles);

    /// <summary>The AWS profiles the DynamoDB editor — and the Tunnel tab's AWS fields — are offered here: one
    /// with a region, one without.</summary>
    public static readonly IReadOnlyList<AwsConfigProfile> Profiles =
        [new AwsConfigProfile("dev", "eu-west-1"), new AwsConfigProfile("ci", null)];

    /// <summary>
    /// The registry <see cref="ProviderRegistry"/> builds by default — the same six engines in the same order —
    /// except that DynamoDB's AWS profiles come from <see cref="Profiles"/>: the default reads this machine's
    /// <c>~/.aws/config</c>, which a test must never do. (The search engines' region suggestions are the SDK's
    /// built-in table, no file.)
    /// </summary>
    public static ProviderRegistry Registry()
        => new([
            new PostgresProvider(), new SqlServerProvider(), new MySqlProvider(), new DynamoDbProvider(() => Profiles),
            SearchProvider.Elasticsearch(), SearchProvider.OpenSearch(),
        ]);

    /// <summary>
    /// The same dialog, shown and laid out — which only the tests that <see cref="Type"/> need, because
    /// text input has to reach a focused presenter (§4.5). Everything else here is readable off the
    /// constructor's own logical tree.
    /// </summary>
    public static ConnectionDialog Show(ConnectionInfo? existing = null)
    {
        var dialog = Dialog(existing);
        // Room for every row: the fields host is a stack of Auto-height rows, and a window too short to
        // lay them all out is a window whose last box has no presenter to type into.
        dialog.Width = 560;
        dialog.Height = 900;
        dialog.Show();
        Pump(dialog);
        return dialog;
    }

    /// <summary>
    /// Bring one of the dialog's tabs forward and lay it out. Only the selected tab is in the visual tree, so
    /// anything asserted about a realized control — its bounds, its template, a binding that resolves on
    /// attach — needs its tab open first; the logical tree holds every tab regardless.
    /// </summary>
    public static void Open(Window dialog, string tab)
    {
        var sections = dialog.GetLogicalDescendants().OfType<TabControl>().Single(t => t.Name == "Sections");
        sections.SelectedItem = sections.Items.OfType<TabItem>().Single(i => i.Header as string == tab);
        for (var i = 0; i < 2; i++)
        {
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        }
    }

    public static void Close(ConnectionDialog dialog)
    {
        try { dialog.Close(); } catch { /* already closing */ }
    }

    private static void Pump(ConnectionDialog dialog)
    {
        for (var i = 0; i < 2; i++)
        {
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// The editor built for one provider-declared field, found by the <c>{Key}Box</c> name the dialog
    /// stamps on every code-built row (§4.5). The logical tree suffices — the rows are built in the
    /// constructor and in the engine-switch handler, so a reader needs no layout pass and no window.
    /// </summary>
    public static T Editor<T>(ConnectionDialog dialog, string key) where T : Control
    {
        // Single, not First: a rebuild that appended rather than replaced would leave two controls under
        // the same name, and First would happily read the stale one.
        var control = Assert.Single(Named(dialog, key + "Box"));
        // Asserted as a type rather than cast, so a regression to the wrong control reads as "this field
        // is a TextBox" instead of as a null-reference further down.
        return Assert.IsType<T>(control);
    }

    /// <summary>
    /// Type <paramref name="text"/> into a provider-declared field the way the user does: focus it, select
    /// whatever is there, and send real text input, so the dialog's own <c>TextChanged</c> handler runs and
    /// the model is written through the control.
    /// <para>
    /// Assigning <c>TextBox.Text</c> instead does <b>not</b> work, and silently: Avalonia 12.1 raises
    /// <c>TextChanged</c> from the edit path, not from the property, so a programmatic assignment updates
    /// the box and nothing else. A test written that way asserts the box against itself while the model
    /// under it never moves — measured, not assumed (§4.5).
    /// </para>
    /// </summary>
    public static void Type(ConnectionDialog dialog, string key, string text)
    {
        // A field with suggestions is an editable dropdown; its text is typed into the box in its template,
        // which needs the dialog shown (Show) and laid out since the rows were last rebuilt.
        Pump(dialog);
        var box = Assert.Single(Named(dialog, key + "Box")) switch
        {
            ComboBox { IsEditable: true } combo => combo.GetVisualDescendants().OfType<TextBox>().Single(),
            var other => Assert.IsType<TextBox>(other),
        };
        box.Focus();
        // Asserted before typing: without focus the input goes nowhere and every assertion below would be
        // about a box nobody edited.
        Assert.True(box.IsFocused, $"{key}Box never took focus, so nothing was typed into it.");
        box.SelectAll();
        dialog.KeyTextInput(text);
        Pump(dialog);
    }

    /// <summary>The provider-declared field keys currently on the form, in row order. The password is not
    /// among them by design — it belongs to the secret store, so the model excludes it and the dialog's own
    /// box owns it (§1.1).</summary>
    public static IReadOnlyList<string> FieldKeys(ConnectionDialog dialog)
        // Scoped to FieldsHost, the panel RenderFields builds, rather than filtered by name over the whole
        // dialog. The filter was a list of the dialog's own hand-written boxes, so every control added to
        // the form elsewhere — main's read-only and statement-timeout rows, for two — joined the provider's
        // fields and broke this. The container is what "provider-declared" actually means.
        => dialog.GetLogicalDescendants()
            .OfType<Control>()
            .First(c => c.Name == "FieldsHost")
            .GetLogicalDescendants()
            .OfType<Control>()
            .Where(c => c.Name is { } n && n.EndsWith("Box", StringComparison.Ordinal)
                        && c is TextBox or CheckBox or ComboBox)
            .Distinct()
            .Select(c => c.Name![..^3])
            .ToList();

    /// <summary>What a text row shows, whether it is a text box or an editable dropdown.</summary>
    public static string Text(ConnectionDialog dialog, string key)
        => Assert.Single(Named(dialog, key + "Box")) switch
        {
            ComboBox { IsEditable: true } combo => combo.Text ?? "",
            var other => Assert.IsType<TextBox>(other).Text ?? "",
        };

    public static ComboBox Combo(ConnectionDialog dialog, string name)
        => Assert.IsType<ComboBox>(Assert.Single(Named(dialog, name)));

    /// <summary>A dropdown's labels. The engine and credential pickers hold <see cref="ComboBoxItem"/>s
    /// built in code, so the label is the item's Content rather than the item itself.</summary>
    public static IReadOnlyList<string> Items(ConnectionDialog dialog, string name)
        => Combo(dialog, name).Items.Select(i => i switch
        {
            ComboBoxItem item => item.Content as string ?? "",
            string s => s,
            _ => i?.ToString() ?? "",
        }).ToList();

    /// <summary>Distinct: the open tab's content is reachable twice in the logical tree once the dialog is
    /// shown — from its <c>TabItem</c> and from the <c>TabControl</c>'s presenter — and that is one control,
    /// not the stale duplicate <see cref="Editor{T}"/>'s <c>Single</c> is there to catch.</summary>
    internal static IReadOnlyList<Control> Named(ConnectionDialog dialog, string name)
        => dialog.GetLogicalDescendants().OfType<Control>().Where(c => c.Name == name).Distinct().ToList();
}
