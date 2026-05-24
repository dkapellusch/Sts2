using System;
using Godot;

namespace STS2Mobile.Launcher.Components;

// Modal dialog with a single text field, OK/Cancel. Used to collect a beta
// access code. Mirrors StyledDialog's look.
public class InputDialog : ColorRect
{
    public event Action<string> Submitted;
    public event Action Cancelled;

    private readonly LineEdit _field;

    public InputDialog(string message, string placeholder, float scale, bool secret = true)
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        Color = new Color(0, 0, 0, 0.6f);

        var center = new CenterContainer();
        center.SetAnchorsPreset(LayoutPreset.FullRect);

        var dialogBox = new PanelContainer();
        var boxStyle = new StyleBoxFlat();
        boxStyle.BgColor = new Color(0.15f, 0.15f, 0.18f);
        boxStyle.SetCornerRadiusAll((int)(8 * scale));
        boxStyle.SetContentMarginAll((int)(24 * scale));
        dialogBox.AddThemeStyleboxOverride("panel", boxStyle);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", (int)(16 * scale));
        dialogBox.AddChild(vbox);

        var label = new StyledLabel(message, scale, fontSize: 16);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.CustomMinimumSize = new Vector2((int)(300 * scale), 0);
        vbox.AddChild(label);

        _field = new StyledLineEdit(placeholder, scale, secret);
        _field.CustomMinimumSize = new Vector2((int)(300 * scale), _field.CustomMinimumSize.Y);
        _field.TextSubmitted += _ => Submit();
        vbox.AddChild(_field);

        var buttonRow = new HBoxContainer();
        buttonRow.AddThemeConstantOverride("separation", (int)(12 * scale));
        buttonRow.Alignment = BoxContainer.AlignmentMode.Center;
        vbox.AddChild(buttonRow);

        var cancelButton = new StyledButton("Cancel", scale, fontSize: 14, height: 44);
        cancelButton.CustomMinimumSize = new Vector2(
            (int)(120 * scale),
            cancelButton.CustomMinimumSize.Y
        );
        cancelButton.Pressed += () =>
        {
            QueueFree();
            Cancelled?.Invoke();
        };
        buttonRow.AddChild(cancelButton);

        var okButton = new StyledButton("OK", scale, fontSize: 14, height: 44);
        okButton.CustomMinimumSize = new Vector2((int)(120 * scale), okButton.CustomMinimumSize.Y);
        okButton.Pressed += Submit;
        buttonRow.AddChild(okButton);

        center.AddChild(dialogBox);
        AddChild(center);

        _field.GrabFocus();
    }

    private void Submit()
    {
        var text = _field.Text.Trim();
        if (string.IsNullOrEmpty(text))
            return;
        QueueFree();
        Submitted?.Invoke(text);
    }
}
