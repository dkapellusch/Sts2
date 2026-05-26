using System;
using Godot;
using STS2Mobile.Launcher.Components;

namespace STS2Mobile.Launcher.Sections;

// "Use offline files" option, shown only when offline source files are
// detected at AppPaths.ExternalRoot AND game files aren't already installed.
// Lets the user copy game files in without signing into Steam.
public class OfflineSection : VBoxContainer
{
    public event Action UseOfflineRequested;

    private readonly Button _useButton;
    private readonly ProgressBar _progressBar;
    private readonly Label _progressLabel;

    public OfflineSection(float scale)
    {
        AddThemeConstantOverride("separation", (int)(6 * scale));
        Visible = false;

        var hint = new StyledLabel(
            $"Offline files detected at\n{AppPaths.ExternalRoot}",
            scale,
            fontSize: 12
        );
        hint.AddThemeColorOverride("font_color", new Color(0.6f, 0.7f, 0.6f));
        hint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        AddChild(hint);

        _useButton = new StyledButton("USE OFFLINE FILES", scale, height: 48);
        _useButton.Pressed += () => UseOfflineRequested?.Invoke();
        AddChild(_useButton);

        _progressBar = new StyledProgressBar(scale);
        _progressBar.Visible = false;
        AddChild(_progressBar);

        _progressLabel = new StyledLabel("", scale, fontSize: 12);
        _progressLabel.AddThemeColorOverride("font_color", new Color(0.6f, 0.6f, 0.65f));
        _progressLabel.Visible = false;
        AddChild(_progressLabel);
    }

    public void ShowProgress(string text)
    {
        _useButton.Disabled = true;
        _progressBar.Visible = true;
        _progressBar.Value = 0;
        _progressLabel.Visible = true;
        _progressLabel.Text = text;
    }

    public void SetProgress(double pct, string text)
    {
        _progressBar.Visible = true;
        _progressBar.Value = pct;
        _progressLabel.Visible = true;
        _progressLabel.Text = text;
    }

    public void SetButtonDisabled(bool disabled) => _useButton.Disabled = disabled;
}
