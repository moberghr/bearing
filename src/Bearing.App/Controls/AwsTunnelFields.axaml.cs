using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Bearing.App.Connections;
using Bearing.App.Views;
using Bearing.Core.Data;
using Bearing.Data.DynamoDb;

namespace Bearing.App.Controls;

/// <summary>
/// The Tunnel tab's AWS Session Manager fields: AWS profile, Region, the bastion's Name tag and its Environment
/// tag, whether Host is the server's Name tag, and the note under them. Visuals and wiring only (§2.3) — <see cref="Tunnel"/> is
/// <see cref="AwsTunnelForm.Build"/> over the boxes, and what a picked profile does to the Region box is
/// <see cref="AwsTunnelForm.RegionFill"/>.
/// <para>
/// <b>It reads no file.</b> The profile and region lists are handed in (<see cref="SetSuggestions"/>): the
/// dialog passes the AWS config file's profiles and the SDK's region table, a test passes its own — so a
/// headless test never opens this machine's <c>~/.aws/config</c>, and the rule that the profile list is the
/// config file only (§1.9c) stays with whoever reads it.
/// </para>
/// </summary>
public partial class AwsTunnelFields : UserControl
{
    private IReadOnlyList<AwsConfigProfile> _profiles = [];

    /// <summary>What the last profile change wrote into the Region box, or null when it wrote nothing — the
    /// box is ours to rewrite only while it still holds this (<see cref="AwsTunnelForm.RegionFill"/>).</summary>
    private string? _regionFill;

    /// <summary>Set while code writes the boxes, so loading a connection or its suggestions neither fills the
    /// Region box nor reports an edit.</summary>
    private bool _writing;

    private bool _hostLookupOffered = true;

    public AwsTunnelFields()
    {
        InitializeComponent();
        AwsTunnelNote.Text = AwsTunnelForm.Note;

        // The connection editor's own suggestion entry: the list shows "value — description", the box takes
        // the value alone (SuggestionFieldBox.Item.ToString). No recycling: the row's text is set once.
        var entry = new FuncDataTemplate<SuggestionFieldBox.Item>(
            (item, _) => new TextBlock { Text = item?.Label ?? "" }, supportsRecycling: false);
        AwsProfileBox.ItemTemplate = entry;
        AwsRegionBox.ItemTemplate = entry;

        AwsProfileBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == ComboBox.TextProperty) OnProfileEdited();
        };
        AwsRegionBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == ComboBox.TextProperty) OnEdited();
        };
        AwsBastionNameBox.TextChanged += (_, _) => OnEdited();
        AwsBastionEnvironmentBox.TextChanged += (_, _) => OnEdited();
        AwsHostIsNameTagBox.IsCheckedChanged += (_, _) => OnEdited();
    }

    /// <summary>
    /// Whether the "Host is an EC2 Name tag" box is offered. False for an engine that still uses the host as a
    /// name through a tunnel (<see cref="IDbProvider.TunnelUsesHostName"/>, handed in by the dialog — this
    /// control knows no engine): the box is hidden and <see cref="Tunnel"/> is built with the lookup off,
    /// whatever a loaded record said, so saving never keeps a lookup the connect would refuse.
    /// </summary>
    public bool HostLookupOffered
    {
        get => _hostLookupOffered;
        set
        {
            if (_hostLookupOffered == value)
            {
                return;
            }
            _hostLookupOffered = value;
            AwsHostIsNameTagBox.IsVisible = value;
            // Only a ticked box changes what is built.
            if (AwsHostIsNameTagBox.IsChecked == true)
            {
                OnEdited();
            }
        }
    }

    /// <summary>A box changed — typed, picked, or filled from a picked profile. Raised once per edit: a profile
    /// pick that also fills the Region box is one change.</summary>
    public event EventHandler? Changed;

    /// <summary>The tunnel the boxes describe now. Never null: whether there is an AWS tunnel at all is the
    /// dialog's picker, and what a blank box means is <see cref="AwsTunnelForm.Problem"/>.</summary>
    public AwsTunnel Tunnel
        => AwsTunnelForm.Build(
            AwsProfileBox.Text, AwsRegionBox.Text, AwsBastionNameBox.Text, AwsBastionEnvironmentBox.Text,
            _hostLookupOffered && AwsHostIsNameTagBox.IsChecked == true);

    /// <summary>
    /// Hand in what the two dropdowns offer: the profiles (each with the region its config section sets, if
    /// any) and the regions. Either list may be empty — the boxes still take any typed value. What is already
    /// in the boxes is kept, and nothing is filled: a suggestion is offered, not applied.
    /// </summary>
    public void SetSuggestions(IReadOnlyList<AwsConfigProfile> profiles, IReadOnlyList<AwsRegion> regions)
    {
        _profiles = profiles;
        var profile = AwsProfileBox.Text;
        var region = AwsRegionBox.Text;
        _writing = true;
        try
        {
            AwsProfileBox.ItemsSource = profiles
                .Select(p => new SuggestionFieldBox.Item(new ConnectionSuggestion(p.Name, p.Region)))
                .ToList();
            AwsRegionBox.ItemsSource = regions
                .Select(r => new SuggestionFieldBox.Item(new ConnectionSuggestion(r.Code, r.Name)))
                .ToList();
            // After ItemsSource, as SuggestionFieldBox does: a value that is one of the entries also selects it,
            // and a new list must not blank a box that was already filled.
            Show(AwsProfileBox, profile);
            Show(AwsRegionBox, region);
        }
        finally
        {
            _writing = false;
        }
    }

    /// <summary>
    /// Put a saved tunnel into the boxes, or empty them for none. A saved blank Region stays blank even when
    /// the profile's config section names one: blank means "the CLI resolves it", and filling it here would
    /// change the saved route just by opening the dialog.
    /// </summary>
    public void Load(AwsTunnel? tunnel)
    {
        _writing = true;
        try
        {
            Show(AwsProfileBox, tunnel?.Profile);
            Show(AwsRegionBox, tunnel?.Region);
            AwsBastionNameBox.Text = tunnel?.BastionName ?? "";
            AwsBastionEnvironmentBox.Text = tunnel?.BastionEnvironment ?? "";
            AwsHostIsNameTagBox.IsChecked = tunnel?.HostIsNameTag ?? false;
            _regionFill = null;
        }
        finally
        {
            _writing = false;
        }
    }

    private static void Show(ComboBox box, string? value)
    {
        if (!string.Equals(box.Text ?? "", value ?? "", StringComparison.Ordinal))
        {
            box.Text = value ?? "";
        }
    }

    private void OnProfileEdited()
    {
        if (_writing)
        {
            return;
        }
        // Compared as written: AWS profile names are case-sensitive.
        var typed = (AwsProfileBox.Text ?? "").Trim();
        var known = _profiles.FirstOrDefault(p => string.Equals(p.Name, typed, StringComparison.Ordinal));
        if (AwsTunnelForm.RegionFill(AwsRegionBox.Text, _regionFill, known?.Region) is { } fill)
        {
            _writing = true;
            try
            {
                AwsRegionBox.Text = fill;
            }
            finally
            {
                _writing = false;
            }
            _regionFill = fill.Length > 0 ? fill : null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnEdited()
    {
        if (_writing)
        {
            return;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
