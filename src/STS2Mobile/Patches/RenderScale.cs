using Godot;
using STS2Mobile.Launcher;

namespace STS2Mobile.Patches;

// How much of the screen's resolution the game renders at. The size of the
// interface stays the same and Android stretches the picture to the full screen,
// so a lower value only trades sharpness for less work. GodotApp stores the value
// and applies it; this adds the row for it to the graphics settings.
public static class RenderScale
{
    public static readonly int[] Options = { 100, 85, 75, 65, 50 };

    private const string RowName = "RenderScale";
    private static readonly StringName IsRenderScale = "is_render_scale";

    public static int Percent
    {
        get => LauncherModel.GetGodotApp()?.Call("getRenderScale").AsInt32() ?? 100;
        set => LauncherModel.GetGodotApp()?.Call("setRenderScale", value);
    }

    // The dropdown is a copy of the UI scale one and shares its class.
    public static bool Owns(object dropdown) => ((Node)dropdown).HasMeta(IsRenderScale);

    // A dropdown lives next to the list of rows, not inside its row; an anchor in
    // the row keeps it in place.
    public static void AddRow(Node panel, Node content, Node uiScaleRow)
    {
        if (content.HasNode(RowName))
            return;

        var uiScaleDropdown = panel.GetNode("ResolutionDropdown");
        var dropdown = uiScaleDropdown.Duplicate();
        dropdown.Name = RowName + "Dropdown";
        dropdown.SetMeta(IsRenderScale, true); // it fills itself on entering the tree
        uiScaleDropdown.AddSibling(dropdown);

        var row = uiScaleRow.Duplicate();
        row.Name = RowName;
        row.GetNode("Label").Set("text", "Render Scale");
        row.GetNode("ResolutionDropdownAnchor").Set("_dropdownNode", dropdown);
        var divider = content.GetChild(uiScaleRow.GetIndex() + 1);
        divider.AddSibling(row);
        row.AddSibling(divider.Duplicate());

        panel.Call("RefreshSize");
        panel.Call("UpdateNavigation");
    }
}
