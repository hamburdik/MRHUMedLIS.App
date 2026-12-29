using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App;

/// <summary>
/// The Barangay and Municipality dropdowns of the Patient Laboratory Request page, kept in step with each other by one
/// pair of names the page owns and <see cref="SaranganiGeography"/>. A barangay leaves only the town that owns it on
/// offer, and a town leaves only its own barangays, so the pair an operator leaves behind is the pair that exists on
/// the map. A name the catalog does not know is never refused: the fields stay typeable, the other dropdown keeps the
/// whole province on offer, and only a barangay that provably belongs elsewhere is reported when the entry is submitted.
/// </summary>
public sealed partial class LabEntryWindow
{
    private string _town = SaranganiGeography.DefaultMunicipality;
    private string _barangay = string.Empty;
    private bool _townIsPinned;
    private bool _applyingGeography;

    /// <summary>Starts watching both fields. Their entries arrive with the first reset.</summary>
    private void BuildGeography()
    {
        MunicipalityInput.SelectionChanged += (_, _) => TownChosen(ComboText(MunicipalityInput));
        MunicipalityInput.LostFocus += (_, _) => CommitTown();
        // An editable ComboBox has no TextChanged event, so a typed town is noticed the way the patient fields are.
        MunicipalityInput.RegisterPropertyChangedCallback(ComboBox.TextProperty, (_, _) => ReopenIfTownTyped());
        BarangayInput.SelectionChanged += (_, _) => BarangayChosen(ComboText(BarangayInput));
        BarangayInput.LostFocus += (_, _) => CommitBarangay();
        // Watched at the keystroke rather than on focus loss: the box puts its own selection back into the text as it
        // is left, which would hide both the fact that the operator deleted it and the name they typed.
        BarangayInput.RegisterPropertyChangedCallback(ComboBox.TextProperty, (_, _) => HoldTypedBarangay());
    }

    /// <summary>Restores the default pair: the whole province in the municipality box and Malungon's barangays.</summary>
    private void ResetGeography()
    {
        _town = SaranganiGeography.DefaultMunicipality;
        _barangay = string.Empty;
        _townIsPinned = false;
        ApplyGeography();
    }

    /// <summary>Pairs both fields with the text they hold, for the moment the caret is still inside one of them.</summary>
    private void PairGeography()
    {
        TownChosen(ComboText(MunicipalityInput));
        BarangayChosen(ComboText(BarangayInput));
    }

    /// <summary>
    /// A town the operator names is their own decision, so every town goes back on offer and only the barangays narrow
    /// to it. The same town is not a new decision: a dropdown reports the selection it has already applied once its
    /// list is realized, and honouring that echo would undo the town the field is being edited to.
    /// </summary>
    private void TownChosen(string text)
    {
        if (_applyingGeography || _isClosed) return;
        var typed = text.Trim();
        if (typed.Length == 0) return;
        var name = SaranganiGeography.IsKnownMunicipality(typed) ? SaranganiGeography.NameOf(typed) : typed;
        if (string.Equals(name, _town, StringComparison.OrdinalIgnoreCase)) return;
        _town = name;
        _townIsPinned = false;
        ApplyGeography();
    }

    /// <summary>
    /// Holds the barangay in the pair as it is written, and releases the town it implied the moment the field is emptied.
    /// The name goes on the list with it, because the box keeps text only while an entry answers for it and takes back
    /// what it was never offered as the caret leaves. Only entries move here: committing the pair instead would repaint
    /// both boxes and take the text and the selection out from under the caret.
    /// </summary>
    private void HoldTypedBarangay()
    {
        if (_applyingGeography || _isClosed) return;
        var typed = (BarangayInput.Text ?? string.Empty).Trim();
        if (typed.Length == 0)
        {
            BarangayChosen(string.Empty);
            return;
        }
        _barangay = typed;
        var offered = BarangayEntries();
        _applyingGeography = true;
        try
        {
            foreach (var entry in BarangayInput.Items.OfType<string>()
                         .Where(name => !offered.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList())
                BarangayInput.Items.Remove(entry);
            if (!Contains(BarangayInput, typed)) BarangayInput.Items.Add(typed);
        }
        finally { _applyingGeography = false; }
    }

    /// <summary>
    /// Pairs the field with the barangay it was left holding, which is the name written at the keyboard rather than
    /// whatever the box fell back to as it was left, and lets that barangay answer for the town as a picked one does.
    /// </summary>
    private void CommitBarangay()
    {
        if (_applyingGeography || _isClosed) return;
        var typed = ComboText(BarangayInput);
        BarangayChosen(typed.Length > 0 ? typed : _barangay);
    }

    /// <summary>
    /// A barangay answers for its town: the municipality box keeps only that town and shows it. A blank barangay
    /// withdraws that answer instead of standing as a choice, so the whole province goes back on offer rather than
    /// staying narrowed to the town the cleared entry implied. The town already showing is left in place; only the
    /// restriction on its list is lifted.
    /// </summary>
    private void BarangayChosen(string text)
    {
        if (_applyingGeography || _isClosed) return;
        var typed = text.Trim();
        if (typed.Length == 0)
        {
            if (_barangay.Length == 0 && !_townIsPinned) return;
            _barangay = string.Empty;
            _townIsPinned = false;
            ApplyGeography();
            return;
        }
        _barangay = typed;
        var implied = SaranganiGeography.ResolveMunicipality(typed, _town);
        _townIsPinned = implied is not null;
        if (implied is not null) _town = implied;
        ApplyGeography();
    }

    /// <summary>
    /// Narrowing to one town is an answer to the barangay, not a cage: text the pinned box cannot answer for is the
    /// operator naming another town, so the towns that were taken away come back. The typed name is captured into the
    /// pair as it is written, because a programmatic edit that matches no entry is dropped by the box before focus
    /// leaves it, and only entries are added, so neither the text nor the selection moves out from under the caret.
    /// </summary>
    private void ReopenIfTownTyped()
    {
        if (_applyingGeography || _isClosed) return;
        var typed = (MunicipalityInput.Text ?? string.Empty).Trim();
        if (typed.Length == 0) return;
        if (SaranganiGeography.IsKnownMunicipality(typed)) _town = SaranganiGeography.NameOf(typed);
        if (!_townIsPinned) return;
        _townIsPinned = false;
        foreach (var town in SaranganiGeography.Items)
            if (!Contains(MunicipalityInput, town)) MunicipalityInput.Items.Add(town);
    }

    /// <summary>Paints the town the operator finished typing back into the box, with its province and zip code.</summary>
    private void CommitTown()
    {
        if (_applyingGeography || _isClosed) return;
        var typed = ComboText(MunicipalityInput);
        if (typed.Length > 0) TownChosen(typed);
        ApplyGeography();
    }

    /// <summary>Paints both dropdowns from the pair, leaving a list that already offers the same entries alone.</summary>
    private void ApplyGeography()
    {
        _applyingGeography = true;
        try
        {
            var item = SaranganiGeography.Item(_town);
            IReadOnlyList<string> towns = _townIsPinned ? new[] { item } : SaranganiGeography.Items;
            Fill(MunicipalityInput, towns, item);
            Fill(BarangayInput, BarangayEntries(), _barangay);
        }
        finally { _applyingGeography = false; }
    }

    /// <summary>
    /// The barangays of the town on the pair, with a typed name the catalog does not hold put on the list behind them.
    /// The box keeps text only while an entry answers for it, so what the operator wrote goes on offer rather than being
    /// taken back as the caret leaves.
    /// </summary>
    private IReadOnlyList<string> BarangayEntries()
    {
        var entries = SaranganiGeography.BarangaysOf(_town).ToList();
        if (_barangay.Length > 0 && !entries.Contains(_barangay, StringComparer.OrdinalIgnoreCase)) entries.Add(_barangay);
        return entries;
    }

    private static void Fill(ComboBox box, IReadOnlyList<string> entries, string text)
    {
        if (!Offers(box, entries))
        {
            box.Items.Clear();
            foreach (var entry in entries) box.Items.Add(entry);
        }
        ShowText(box, text);
    }

    /// <summary>Selects the matching entry so the dropdown highlights it, and keeps a typed name the list does not hold.</summary>
    private static void ShowText(ComboBox box, string text)
    {
        for (var index = 0; index < box.Items.Count; index++)
        {
            if (box.Items[index] as string is not string item) continue;
            if (!string.Equals(item, text, StringComparison.OrdinalIgnoreCase)) continue;
            if (box.SelectedIndex != index) box.SelectedIndex = index;
            return;
        }
        if (box.SelectedIndex != -1) box.SelectedIndex = -1;
        if (!string.Equals(box.Text, text, StringComparison.Ordinal)) box.Text = text;
    }

    /// <summary>True while the box already offers exactly these entries, whatever order they came back in.</summary>
    private static bool Offers(ComboBox box, IReadOnlyList<string> entries)
    {
        if (box.Items.Count != entries.Count) return false;
        foreach (var entry in entries)
            if (!Contains(box, entry)) return false;
        return true;
    }

    private static bool Contains(ComboBox box, string text)
    {
        foreach (var entry in box.Items)
            if (entry as string is string item && string.Equals(item, text, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Names the problem when a known barangay was paired with a town that does not own it.</summary>
    private static string? GeographyProblem(string barangay, string municipality)
    {
        if (!SaranganiGeography.IsMismatch(barangay, municipality)) return null;
        var owners = SaranganiGeography.OwnersOf(barangay);
        // One owner can be quoted in full, with its province and zip code; a shared name only needs the towns.
        var where = owners.Count == 1
            ? SaranganiGeography.Item(owners[0])
            : string.Join(", ", owners.Take(owners.Count - 1)) + " or " + owners[owners.Count - 1];
        return $"'{barangay}' is not a barangay of {municipality}. It belongs to {where}. Select the municipality that owns the barangay.";
    }
}
