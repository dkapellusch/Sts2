using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using STS2Mobile.Launcher.Components;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher.Sections;

// Dropdown for selecting the Steam branch ("beta channel") to download. Populated
// from the app's available branches; password-protected branches are marked.
public class BranchSection : VBoxContainer
{
    // Fires the branch name when the user picks a different branch. The controller
    // validates any required access code, then calls CommitSelection or RevertSelection.
    public event Action<string> BranchSelected;

    private readonly OptionButton _dropdown;
    private List<BranchInfo> _branches = new();
    private int _committedIndex;

    public BranchSection(float scale)
    {
        Visible = false;
        AddThemeConstantOverride("separation", (int)(4 * scale));

        var label = new StyledLabel("Branch", scale, fontSize: 12, HorizontalAlignment.Left);
        label.AddThemeColorOverride("font_color", new Color(0.6f, 0.6f, 0.65f));
        AddChild(label);

        _dropdown = new OptionButton();
        _dropdown.CustomMinimumSize = new Vector2(0, (int)(40 * scale));
        _dropdown.AddThemeFontSizeOverride("font_size", (int)(14 * scale));

        var r = (int)(4 * scale);
        _dropdown.AddThemeStyleboxOverride(
            "normal",
            StyledButton.MakeFilled(new Color(0.25f, 0.25f, 0.3f), r)
        );
        _dropdown.AddThemeStyleboxOverride(
            "hover",
            StyledButton.MakeFilled(new Color(0.3f, 0.3f, 0.36f), r)
        );
        _dropdown.AddThemeStyleboxOverride(
            "pressed",
            StyledButton.MakeFilled(new Color(0.2f, 0.2f, 0.25f), r)
        );
        _dropdown.AddThemeStyleboxOverride(
            "disabled",
            StyledButton.MakeFilled(new Color(0.2f, 0.2f, 0.22f), r)
        );
        _dropdown.GetPopup().AddThemeFontSizeOverride("font_size", (int)(14 * scale));

        _dropdown.ItemSelected += OnItemSelected;
        AddChild(_dropdown);
    }

    public BranchInfo GetBranch(string name) =>
        _branches.FirstOrDefault(b =>
            string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)
        );

    public void SetBranches(IReadOnlyList<BranchInfo> branches, string selected)
    {
        _branches = branches.ToList();
        _dropdown.Clear();

        for (int i = 0; i < _branches.Count; i++)
        {
            var b = _branches[i];
            var text = b.IsDefault ? "public (default)" : b.Name;
            if (b.PasswordRequired)
                text += " (locked)";
            _dropdown.AddItem(text, i);
        }

        var idx = _branches.FindIndex(b =>
            string.Equals(b.Name, selected, StringComparison.OrdinalIgnoreCase)
        );
        if (idx < 0)
            idx = _branches.FindIndex(b => b.IsDefault);
        if (idx < 0)
            idx = 0;

        _committedIndex = idx;
        if (_branches.Count > 0)
            _dropdown.Select(idx);

        Visible = _branches.Count > 0;
    }

    // Locks in the user's choice as the new baseline (called after successful
    // selection / access-code validation).
    public void CommitSelection(string name)
    {
        var idx = _branches.FindIndex(b =>
            string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)
        );
        if (idx < 0)
            return;
        _committedIndex = idx;
        _dropdown.Select(idx);
    }

    // Restores the dropdown to the last committed branch (called on cancel or
    // invalid access code). Programmatic Select does not re-fire ItemSelected.
    public void RevertSelection()
    {
        if (_committedIndex >= 0 && _committedIndex < _dropdown.ItemCount)
            _dropdown.Select(_committedIndex);
    }

    public void ShowIfPopulated() => Visible = _branches.Count > 0;

    public void SetDisabled(bool disabled) => _dropdown.Disabled = disabled;

    private void OnItemSelected(long index)
    {
        if (index < 0 || index >= _branches.Count)
            return;
        BranchSelected?.Invoke(_branches[(int)index].Name);
    }
}
