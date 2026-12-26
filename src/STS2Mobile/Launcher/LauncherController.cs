using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Patches;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

// Wires model events to view updates and handles the launcher UI state machine.
// All model callbacks are marshalled to the main thread before updating the view.
public class LauncherController
{
    private readonly LauncherModel _model;
    private readonly LauncherView _view;
    private readonly Action<Action> _runOnMainThread;
    private volatile bool _checkingForUpdates;
    private bool _loginRejected;
    private bool _downloading;

    public LauncherController(
        LauncherModel model,
        LauncherView view,
        Action<Action> runOnMainThread
    )
    {
        _model = model;
        _view = view;
        _runOnMainThread = runOnMainThread;
    }

    public void Start()
    {
        _model.SessionStateChanged += s => _runOnMainThread(() => UpdateUI(s));
        _model.LogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        PatchHelper.LogEmitted += msg =>
        {
            if (msg.StartsWith("[Cloud]"))
                _runOnMainThread(() => _view.AppendLog(msg));
        };
        _model.CodeNeeded += wasIncorrect =>
            _runOnMainThread(() =>
            {
                _view.Login.Visible = false;
                _view.Code.Show(wasIncorrect);
            });
        _model.DownloadProgressChanged += p =>
            _runOnMainThread(() =>
            {
                _view.Download.SetProgress(
                    p.Percentage,
                    $"{LauncherModel.FormatSize(p.DownloadedBytes)} / {LauncherModel.FormatSize(p.TotalBytes)} ({p.Percentage:F1}%)"
                );
                _view.AppendLog(p.CurrentFile);
            });
        _model.DownloadLogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        _model.DownloadCompleted += () =>
            _runOnMainThread(() =>
            {
                _downloading = false;
                _view.SetStatus("Download complete! Restart to play.");
                _view.Download.Visible = false;
                _view.Branch.SetDisabled(false);
                if (LauncherModel.GameFilesReady())
                {
                    var text = _model.LaunchText;
                    _view.Actions.ShowLaunch(text, showCloudSync: false, showUpdate: false);
                    _view.Branch.ShowIfPopulated();
                }
                else
                    _view.Actions.ShowRetry();
            });
        _model.DownloadFailed += msg =>
            _runOnMainThread(() =>
            {
                _downloading = false;
                _view.Branch.SetDisabled(false);
                if (msg == null)
                {
                    _view.Download.Reset();
                    return;
                }
                _view.SetStatus($"Download failed: {msg}");
                _view.Download.Reset("RETRY DOWNLOAD");
                _view.Actions.ShowLogOut();
            });
        _model.DownloadCancelled += () =>
            _runOnMainThread(() =>
            {
                _downloading = false;
                _view.Branch.SetDisabled(false);
                _view.SetStatus("Download cancelled");
                _view.Download.SetButtonDisabled(false);
                _view.Actions.ShowLogOut();
            });
        _model.UpdateCheckCompleted += hasUpdate =>
            _runOnMainThread(() =>
            {
                if (hasUpdate)
                {
                    _view.Actions.HideAll();
                    _view.Download.Visible = true;
                    _view.Download.Reset("UPDATE GAME FILES");
                    _view.SetStatus("Update available!");
                }
                else
                {
                    _view.Actions.SetUpdateButtonText("Up to Date");
                }
            });
        _model.UpdateCheckFailed += msg =>
            _runOnMainThread(() =>
            {
                _view.Actions.SetUpdateButtonText("Check Failed");
                _view.Actions.SetUpdateButtonDisabled(false);
                _view.AppendLog($"Update check failed: {msg}");
            });

        _view.Login.LoginRequested += OnLoginPressed;
        _view.Code.CodeSubmitted += OnCodeSubmitPressed;
        _view.Branch.BranchSelected += OnBranchSelected;
        _view.Offline.UseOfflineRequested += OnUseOfflinePressed;
        _model.OfflineCopyProgressChanged += p =>
            _runOnMainThread(() =>
                _view.Offline.SetProgress(
                    p.Percentage,
                    $"{LauncherModel.FormatSize(p.CopiedBytes)} / {LauncherModel.FormatSize(p.TotalBytes)} — {p.CurrentFile}"
                )
            );
        _model.OfflineCopyCompleted += () =>
            _runOnMainThread(() =>
            {
                _view.SetStatus("Offline copy complete! Restart to play.");
                _view.AppendLog("Offline files copied. Tap PLAY to restart and launch the game.");
                _view.Offline.Visible = false;
                var text = _model.LaunchText;
                _view.Actions.ShowLaunch(text, showCloudSync: false, showUpdate: false);
            });
        _model.OfflineCopyFailed += msg =>
            _runOnMainThread(() =>
            {
                _view.SetStatus($"Offline copy failed: {msg}");
                _view.AppendLog($"Offline copy failed: {msg}");
                _view.Offline.SetButtonDisabled(false);
            });
        _view.Download.DownloadRequested += OnDownloadPressed;
        _view.Actions.LaunchPressed += OnLaunchPressed;
        _view.Actions.RetryPressed += OnRetryPressed;
        _view.Actions.LocalBackupToggled += OnLocalBackupToggled;
        _view.Actions.CloudSyncToggled += OnCloudSyncToggled;
        _view.Actions.CloudPushPressed += OnCloudPushPressed;
        _view.Actions.CloudPullPressed += OnCloudPullPressed;
        _view.Actions.CheckForUpdatesPressed += OnCheckForUpdatesPressed;
        _view.Actions.LogOutPressed += OnLogOutPressed;
        SteamConnection.LoginRejected += token => _runOnMainThread(() => OnLoginRejected(token));

        var localBackupPref = LauncherModel.LoadLocalBackupPref();
        _view.Actions.SetLocalBackupChecked(localBackupPref);
        CloudSyncCoordinator.LocalBackupEnabled = localBackupPref;
        if (localBackupPref)
            AppPaths.EnsureExternalDirectories();
        _view.Actions.SetCloudSyncChecked(LauncherModel.LoadCloudSyncPref());

        var result = _model.StartSession();
        HandleFastPath(result);
        RefreshOfflineVisibility();
    }

    private void HandleFastPath(FastPathResult result)
    {
        switch (result)
        {
            case FastPathResult.ReadyToLaunch:
                if (!LauncherModel.GameFilesReady())
                {
                    _view.SetStatus(
                        $"Welcome back, {_model.AccountName}. Game files are missing or incomplete."
                    );
                    _view.Download.Visible = true;
                    _view.Download.Reset("DOWNLOAD GAME FILES");
                    _view.Actions.ShowLogOut();
                    _view.Branch.ShowIfPopulated();
                    break;
                }
                _view.SetStatus($"Welcome back, {_model.AccountName}");
                StartCloudFetch();
                var text = _model.LaunchText;
                _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: true);
                _view.Branch.ShowIfPopulated();
                break;

            case FastPathResult.AutoConnect:
                _model.Connect();
                StartConnectionTimeout();
                break;

            case FastPathResult.ShowLogin:
                ShowLogin("Enter your Steam credentials");
                break;
        }
    }

    private async void StartConnectionTimeout()
    {
        await Task.Delay(10000);

        if (_model.ConnectionResolved)
            return;

        var state = _model.SessionState;
        if (
            state
            is SessionState.Connecting
                or SessionState.Authenticating
                or SessionState.VerifyingOwnership
        )
        {
            if (_model.HasOwnershipMarker() && LauncherModel.GameFilesReady())
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("No connection — saved credentials will be used");
                    _view.AppendLog("Connection timed out. Valid ownership marker found.");
                    var text = _model.LaunchText;
                    _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: false);
                });
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("Connection failed. Internet required for first launch.");
                    _view.Actions.ShowRetry();
                });
            }
        }
    }

    // Updates visible sections and status text based on session state transitions.
    private void UpdateUI(SessionState state)
    {
        if (
            _model.AwaitingCode
            && state
                is SessionState.Connecting
                    or SessionState.WaitingForCredentials
                    or SessionState.Authenticating
        )
            return;

        if (_checkingForUpdates)
            return;

        // After successful login, ignore session disconnects — cloud ops use
        // their own token-based connections, so the launcher session dropping is expected.
        if (state == SessionState.Disconnected && _model.ConnectionResolved)
            return;

        _view.HideAllSections();

        switch (state)
        {
            case SessionState.Connecting:
                _view.SetStatus("Connecting to Steam...");
                break;

            case SessionState.WaitingForCredentials:
                ShowLogin("Enter your Steam credentials");
                break;

            case SessionState.Authenticating:
                _view.SetStatus("Authenticating...");
                break;

            case SessionState.VerifyingOwnership:
                _view.SetStatus("Verifying game ownership...");
                break;

            case SessionState.LoggedIn:
                _model.ConnectionResolved = true;
                _view.SetStatus($"Logged in as {_model.AccountName}");
                if (LauncherModel.GameFilesReady())
                {
                    StartCloudFetch();
                    var text = _model.LaunchText;
                    _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: true);
                }
                else
                {
                    _view.Download.Visible = true;
                    if (!_downloading)
                    {
                        _view.Download.SetButtonDisabled(false);
                        _view.Actions.ShowLogOut();
                    }
                }
                _view.Branch.ShowIfPopulated();
                RefreshBranchesAsync();
                break;

            case SessionState.Failed:
                _model.ConnectionResolved = true;
                ShowLogin(
                    _loginRejected
                        ? "Enter your Steam credentials"
                        : $"Error: {_model.FailReason}"
                );
                break;

            case SessionState.Disconnected:
                ShowLogin("Enter your Steam credentials");
                break;
        }

        RefreshOfflineVisibility();
    }

    private void ShowLogin(string status)
    {
        _view.SetStatus(status);
        _view.Login.Visible = true;
        _view.Login.SetUsername(_model.AccountName);
        _view.Login.SetDisabled(false);
        if (_model.CanPlay)
            _view.Actions.ShowLaunch(_model.LaunchText, showCloudSync: false, showUpdate: false);
    }

    private void OnLoginRejected(string token)
    {
        if (
            token != LauncherPatches.SavedRefreshToken
            || _model.SessionState == SessionState.Authenticating
        )
            return;
        _loginRejected = true;
        _checkingForUpdates = false; // or the login's own updates would be ignored
        _view.HideAllSections();
        ShowLogin("Enter your Steam credentials");
    }

    private void OnLogOutPressed() => ShowConfirmation($"Log out {_model.AccountName}?", LogOut);

    // Restarts, because requests that are still running belong to the old login.
    private async void LogOut()
    {
        _view.HideAllSections();
        _model.LogOut();
        try
        {
            await CloseCloud();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Closing failed: {ex.Message}");
        }
        LauncherModel.Restart();
    }

    private Task CloseCloud() => _model.InGameMode ? CloseCloudSession() : Task.CompletedTask;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task CloseCloudSession() => CloudSession.Close();

    private async void OnLoginPressed(string username, string password)
    {
        _view.Login.SetDisabled(true);
        _view.Login.ClearPassword();
        _loginRejected = false;
        _ = CloseCloud();
        await _model.LoginAsync(username, password);
    }

    private void OnCodeSubmitPressed(string code)
    {
        _view.SetStatus("Verifying code...");
        _model.SubmitCode(code);
    }

    private async void OnDownloadPressed()
    {
        _view.Branch.SetDisabled(true);
        _downloading = true;
        _view.Actions.HideAll();
        _view.Download.ShowProgress("Connecting to Steam...");
        await _model.StartDownloadAsync();
    }

    private void OnBranchSelected(string branch)
    {
        var info = _view.Branch.GetBranch(branch);

        if (info != null && info.PasswordRequired)
        {
            _view.ShowInputPrompt(
                $"Enter the beta access code for '{branch}':",
                "Access code",
                pw => ValidateAndSetBranchAsync(branch, pw),
                onCancel: () => _view.Branch.RevertSelection()
            );
            return;
        }

        _model.SetBranch(branch, null);
        _view.Branch.CommitSelection(branch);
        _view.SetStatus($"Branch set to '{branch}'. Use Check for Updates to download.");
        _view.AppendLog($"Branch set to '{branch}'.");
    }

    private async void ValidateAndSetBranchAsync(string branch, string password)
    {
        _view.AppendLog($"Validating access code for '{branch}'...");
        _view.Branch.SetDisabled(true);
        try
        {
            bool ok = await _model.ValidateBetaPasswordAsync(branch, password);
            _runOnMainThread(() =>
            {
                _view.Branch.SetDisabled(false);
                if (ok)
                {
                    _model.SetBranch(branch, password);
                    _view.Branch.CommitSelection(branch);
                    _view.SetStatus($"Branch set to '{branch}'. Use Check for Updates to download.");
                    _view.AppendLog($"Access code accepted. Branch set to '{branch}'.");
                }
                else
                {
                    _view.AppendLog($"Invalid access code for '{branch}'.");
                    _view.Branch.RevertSelection();
                }
            });
        }
        catch (Exception ex)
        {
            _runOnMainThread(() =>
            {
                _view.Branch.SetDisabled(false);
                _view.AppendLog($"Branch validation failed: {ex.Message}");
                _view.Branch.RevertSelection();
            });
        }
    }

    private async void RefreshBranchesAsync()
    {
        try
        {
            var branches = await _model.GetBranchesAsync();
            _runOnMainThread(() => _view.Branch.SetBranches(branches, _model.SelectedBranch));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] Branch list fetch failed: {ex.Message}");
        }
    }

    private async void OnCheckForUpdatesPressed()
    {
        _checkingForUpdates = true;
        _view.Actions.SetUpdateButtonDisabled(true);
        _view.Actions.SetUpdateButtonText("Checking...");
        _view.Actions.SetChecking(true);

        // Check for launcher (APK) updates from GitHub in parallel with game file updates.
        var appUpdateTask = CheckAppUpdateAsync();
        await _model.CheckForUpdatesAsync();
        await appUpdateTask;

        _view.Actions.SetChecking(false);
        if (_loginRejected || !_checkingForUpdates)
            return;
        _checkingForUpdates = false;

        // Now that we're online, (re)populate the branch dropdown.
        RefreshBranchesAsync();
    }

    private static readonly Color YellowLog = new(1f, 0.85f, 0.2f);

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var result = await AppUpdateChecker.CheckAsync();
            if (!result.HasUpdate)
            {
                _runOnMainThread(() => _view.AppendLog("Launcher is up to date"));
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.AppendColoredLog(
                        $"Launcher update available: v{result.LatestVersion} — "
                            + "download at https://github.com/Ekyso/StS2-Launcher/releases/latest",
                        YellowLog
                    );
                    _view.SetStatus(
                        $"Launcher update available! Visit GitHub to download v{result.LatestVersion}"
                    );
                });
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] App update check failed: {ex.Message}");
        }
    }

    private void OnLocalBackupToggled(bool pressed)
    {
        if (pressed && !AppPaths.HasStoragePermission())
            AppPaths.RequestStoragePermission();

        if (pressed)
            AppPaths.EnsureExternalDirectories();

        LauncherModel.SaveLocalBackupPref(pressed);
        CloudSyncCoordinator.LocalBackupEnabled = pressed;
    }

    private void OnCloudSyncToggled(bool pressed)
    {
        LauncherModel.SaveCloudSyncPref(pressed);
        LauncherPatches.CloudSyncEnabled = pressed;
        if (pressed)
            StartCloudFetch();
    }

    // Fetches the cloud saves while the player is still in the launcher. Without
    // the game (InGameMode false) CloudSession's types can't be loaded.
    private void StartCloudFetch()
    {
        try
        {
            if (LauncherPatches.CloudSyncEnabled && _model.InGameMode)
                StartCloudSession();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not start fetching saves: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartCloudSession() =>
        CloudSession.Start(LauncherPatches.SavedAccountName, LauncherPatches.SavedRefreshToken);

    // Runs a manual push or pull in the background and reports the outcome.
    // The game can't start meanwhile, it would use the same files.
    private async void RunCloudTransfer(string name, Func<Task<bool>> transfer)
    {
        _view.Actions.SetTransferring(true);
        string result;
        try
        {
            result = await transfer() ? $"{name} complete." : $"{name} incomplete, see above.";
        }
        catch (Exception ex)
        {
            result = $"{name} failed: {ex.Message}";
        }
        _runOnMainThread(() =>
        {
            _view.AppendLog(result);
            _view.Actions.SetTransferring(false);
        });
    }

    private void OnCloudPushPressed()
    {
        ShowConfirmation(
            "Push local saves to cloud?\nThis will overwrite your cloud saves.",
            () =>
            {
                _view.AppendLog("Pushing local saves to cloud...");
                RunCloudTransfer(
                    "Push",
                    () =>
                        CloudSession.PushAsync(
                            LauncherPatches.SavedAccountName,
                            LauncherPatches.SavedRefreshToken
                        )
                );
            }
        );
    }

    private void OnCloudPullPressed()
    {
        ShowConfirmation(
            "Pull cloud saves to local?\nThis will overwrite your local saves.",
            () =>
            {
                _view.AppendLog("Pulling cloud saves to local...");
                RunCloudTransfer(
                    "Pull",
                    () =>
                        CloudSession.PullAsync(
                            LauncherPatches.SavedAccountName,
                            LauncherPatches.SavedRefreshToken
                        )
                );
            }
        );
    }

    private void ShowConfirmation(string message, Action onConfirmed)
    {
        _view.ShowConfirmation(message, onConfirmed);
    }

    private void OnRetryPressed()
    {
        var result = _model.Retry();
        HandleFastPath(result);
    }

    private void OnLaunchPressed() => _model.Launch();

    private async void OnUseOfflinePressed()
    {
        if (!OfflineFiles.IsSourceAvailable())
        {
            _view.AppendLog(
                $"Offline files not found at {AppPaths.ExternalRoot}. "
                    + "Copy SlayTheSpire2.pck and data_sts2_windows_x86_64/ there first."
            );
            return;
        }

        if (!AppPaths.HasStoragePermission())
        {
            AppPaths.RequestStoragePermission();
            _view.AppendLog("Granted storage permission? Tap USE OFFLINE FILES again.");
            return;
        }

        _view.HideAllSections();
        _view.Offline.Visible = true;
        _view.Offline.ShowProgress("Copying offline files...");
        _view.SetStatus("Copying offline files into app data...");
        await _model.CopyOfflineFilesAsync();
    }

    // Surfaces the offline section whenever (a) game files aren't installed yet
    // and (b) the user has copied source files to AppPaths.ExternalRoot. Called
    // after every state transition so the option is offered consistently.
    private void RefreshOfflineVisibility()
    {
        _view.Offline.Visible =
            !LauncherModel.GameFilesReady() && OfflineFiles.IsSourceAvailable();
    }
}
