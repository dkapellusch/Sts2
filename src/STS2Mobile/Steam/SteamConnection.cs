using System;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam;

public enum ConnectionState
{
    Idle,
    Connecting,
    Connected,
    Backoff,
}

// Steam answered a request with something other than OK.
public class SteamRequestException : InvalidOperationException
{
    public EResult Result { get; }

    public SteamRequestException(string method, EResult result)
        : base($"Cloud.{method} failed: {result}")
    {
        Result = result;
    }
}

// General-purpose on-demand Steam connection. Connects when a handler is accessed,
// auto-disconnects after idle timeout, reconnects with exponential backoff on failure.
// Reuses the same SteamClient instance across reconnects for handler/service persistence.
//
// State machine:
//   Idle → Connecting       : Handler property accessed or RPC sent
//   Connecting → Connected  : Auth succeeds
//   Connecting → Backoff    : Connect/auth fails
//   Connected → Idle        : Idle timeout or Disconnect, or an RPC got no answer
//   Connected → Backoff     : WebSocket drops
//   Backoff → Connecting    : Next use, once the backoff has passed
public class SteamConnection : IDisposable
{
    private const int MaxBackoffMs = 32_000;
    private const int ConnectTimeoutMs = 15_000;
    private const int MaxConcurrentRpcs = 6;

    // SteamKit cancels a job after 10 s, except one sent just as the connection
    // closes: nothing would ever complete that one.
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(20);

    // Steam allows one session per account, address and login ID, and SteamKit's
    // default ID is the same for every session on the device. Without this the
    // launcher's connection and the cloud's log each other out.
    private readonly uint _loginId = (uint)Random.Shared.Next(1, int.MaxValue);

    private readonly string _accountName;
    private readonly string _refreshToken;
    private readonly int _defaultIdleTimeoutMs;

    private readonly SteamClient _client;
    private readonly CallbackManager _callbackManager;
    private readonly SteamUser _steamUser;
    private readonly SteamApps _steamApps;
    private readonly SteamContent _steamContent;
    private readonly SteamUnifiedMessages _unifiedMessages;

    private Thread _callbackThread;
    private CancellationTokenSource _callbackStop;

    // Held while connecting or disconnecting. Steam callbacks never take it.
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _rpcSlots = new(MaxConcurrentRpcs);
    private readonly ManualResetEventSlim _connectedGate = new(false);
    private readonly Timer _idleTimer;
    private int _backoffMs;
    private long _retryAt;
    private volatile Exception _connectError;
    private int _idleSuspendCount;
    private int _activeRpcs;
    private volatile int _connectAttempts;
    private volatile int _sessionNumber;
    private volatile bool _disposed;
    private volatile ConnectionState _state = ConnectionState.Idle;

    // Steam no longer accepts this refresh token; the player has to log in again.
    // Raised on a background thread.
    public static event Action<string> LoginRejected;

    public ConnectionState State => _state;
    public ulong AppAccessToken { get; set; }

    public SteamClient Client => _client;
    public SteamConfiguration Configuration => _client.Configuration;

    public SteamApps Apps
    {
        get
        {
            EnsureConnected();
            return _steamApps;
        }
    }

    public SteamContent Content
    {
        get
        {
            EnsureConnected();
            return _steamContent;
        }
    }

    public SteamConnection(string accountName, string refreshToken, int idleTimeoutMs = 30_000)
    {
        _accountName = accountName;
        _refreshToken = refreshToken;
        _defaultIdleTimeoutMs = idleTimeoutMs;
        _idleTimer = new Timer(_ => OnIdle(), null, Timeout.Infinite, Timeout.Infinite);

        var config = SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket));
        _client = new SteamClient(config);
        _callbackManager = new CallbackManager(_client);
        _steamUser = _client.GetHandler<SteamUser>();
        _steamApps = _client.GetHandler<SteamApps>();
        _steamContent = _client.GetHandler<SteamContent>();
        _unifiedMessages = _client.GetHandler<SteamUnifiedMessages>();
        _unifiedMessages.CreateService<Cloud>();

        _callbackManager.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            _steamUser.LogOn(
                new SteamUser.LogOnDetails
                {
                    Username = _accountName,
                    AccessToken = _refreshToken,
                    ShouldRememberPassword = true,
                    LoginID = _loginId,
                }
            );
        });

        _callbackManager.Subscribe<SteamClient.DisconnectedCallback>(cb =>
        {
            if (State == ConnectionState.Connected)
            {
                PatchHelper.Log("[Connection] Dropped unexpectedly");
                EnterBackoff();
            }
            else if (State == ConnectionState.Connecting && !cb.UserInitiated)
            {
                // Fail now instead of waiting out the timeout, e.g. when offline.
                _connectError ??= new SteamUnavailableException("Could not connect to Steam");
                _connectedGate.Set();
            }
        });

        // Steam ended the login but may leave the socket open. Requests sent now
        // would be anonymous, so log in again before the next one.
        _callbackManager.Subscribe<SteamUser.LoggedOffCallback>(cb =>
        {
            if (State == ConnectionState.Connected)
            {
                PatchHelper.Log($"[Connection] Logged off by Steam: {cb.Result}");
                EnterBackoff();
            }
        });

        _callbackManager.Subscribe<SteamUser.LoggedOnCallback>(cb =>
        {
            var rejected = cb.Result
                is EResult.InvalidPassword
                    or EResult.AccessDenied
                    or EResult.Expired
                    or EResult.Revoked
                    or EResult.AccountDisabled;
            if (cb.Result != EResult.OK)
                _connectError = new SteamUnavailableException($"Login failed: {cb.Result}")
                {
                    LoginRejected = rejected,
                };
            _connectedGate.Set();
            if (rejected)
                LoginRejected?.Invoke(_refreshToken);
        });
    }

    // Sends a CCloud RPC, connecting first if needed. Never blocks the caller.
    public async Task<TResult> SendCloud<TRequest, TResult>(string method, TRequest request)
        where TRequest : ProtoBuf.IExtensible, new()
        where TResult : ProtoBuf.IExtensible, new()
    {
        await _rpcSlots.WaitAsync().ConfigureAwait(false);
        Interlocked.Increment(ref _activeRpcs);
        try
        {
            if (State != ConnectionState.Connected)
                await Task.Run(EnsureConnected).ConfigureAwait(false);

            var session = _sessionNumber;
            SteamUnifiedMessages.ServiceMethodResponse<TResult> response;
            try
            {
                response = await _unifiedMessages
                    .SendMessage<TRequest, TResult>($"Cloud.{method}#1", request)
                    .ToTask()
                    .WaitAsync(RpcTimeout)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is OperationCanceledException or TimeoutException or AsyncJobFailedException)
            {
                // No answer: the connection is probably dead (the phone slept or
                // changed networks). Start a new one for whoever comes next.
                CloseSession(session, "no answer from Steam");
                throw new OperationCanceledException($"Cloud.{method}: no answer from Steam", ex);
            }

            if (response.Result != EResult.OK)
                throw new SteamRequestException(method, response.Result);
            return response.Body;
        }
        finally
        {
            Interlocked.Decrement(ref _activeRpcs);
            _rpcSlots.Release();
            ResetIdleTimer();
        }
    }

    public void SuspendIdleTimeout() => Interlocked.Increment(ref _idleSuspendCount);

    public void ResumeIdleTimeout()
    {
        Interlocked.Decrement(ref _idleSuspendCount);
        ResetIdleTimer();
    }

    // Closes the connection; the next use opens a new one.
    public void Disconnect() => CloseSession(_sessionNumber, "not needed for now");

    // Lets running RPCs finish, up to 5 s, then disconnects.
    public void Flush()
    {
        var deadline = Environment.TickCount64 + 5000;
        while (Volatile.Read(ref _activeRpcs) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(50);
        Disconnect();
    }

    public void Dispose()
    {
        _disposed = true; // running requests may finish, but nothing reconnects
        Flush();
        lock (_stateLock)
        {
            TransitionTo(ConnectionState.Idle);
            Teardown();
            Monitor.PulseAll(_stateLock);
        }
        _idleTimer.Dispose();
    }

    private void CloseSession(int session, string reason)
    {
        lock (_stateLock)
        {
            if (session != _sessionNumber || State != ConnectionState.Connected)
                return;
            PatchHelper.Log($"[Connection] Disconnecting: {reason}");
            TransitionTo(ConnectionState.Idle);
            Teardown();
        }
    }

    private void EnsureConnected()
    {
        if (State == ConnectionState.Connected)
        {
            ResetIdleTimer();
            return;
        }

        var attempts = _connectAttempts;
        lock (_stateLock)
        {
            while (true)
            {
                // Someone else tried while we waited: share the outcome.
                if (State != ConnectionState.Connected && attempts != _connectAttempts)
                    throw _connectError
                        ?? new SteamUnavailableException("Could not connect to Steam");
                if (_disposed && State != ConnectionState.Connected)
                    throw new SteamUnavailableException("The connection is no longer needed");
                var wait = _retryAt - Environment.TickCount64;
                if (State != ConnectionState.Backoff || wait <= 0)
                    break;
                Monitor.Wait(_stateLock, (int)wait);
            }

            if (State != ConnectionState.Connected)
                Connect();
            ResetIdleTimer();
        }
    }

    // Caller holds _stateLock.
    private void Connect()
    {
        // Discard what is left of the last session, or its disconnect would be
        // mistaken for a failure of this attempt.
        if (_callbackThread is not { IsAlive: true })
            _callbackManager.RunCallbacks();

        _connectError = null;
        _connectedGate.Reset();
        TransitionTo(ConnectionState.Connecting);

        try
        {
            StartCallbackThread();
            _client.Connect();
            if (!_connectedGate.Wait(ConnectTimeoutMs))
                _connectError = new SteamUnavailableException("Steam connection timed out");
        }
        catch (Exception ex)
        {
            _connectError = new SteamUnavailableException(ex.Message);
        }
        _connectAttempts++;

        if (_connectError != null)
        {
            PatchHelper.Log($"[Connection] {_connectError.Message}");
            EnterBackoff();
            Teardown();
            throw _connectError;
        }

        _backoffMs = 0;
        _sessionNumber++;
        TransitionTo(ConnectionState.Connected);
        PatchHelper.Log("[Connection] Connected to Steam");
    }

    private void StartCallbackThread()
    {
        if (_callbackThread is { IsAlive: true })
            return;

        var stop = new CancellationTokenSource();
        _callbackStop = stop;
        _callbackThread = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
                _callbackManager.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
        })
        {
            IsBackground = true,
            Name = "SteamConnectionCallbacks",
        };
        _callbackThread.Start();
    }

    private void Teardown()
    {
        _callbackStop?.Cancel();
        try
        {
            _steamUser?.LogOff();
        }
        catch { }
        try
        {
            _client?.Disconnect();
        }
        catch { }
        if (Thread.CurrentThread != _callbackThread)
            _callbackThread?.Join(2000);
        _callbackThread = null;
    }

    private void EnterBackoff()
    {
        _backoffMs = _backoffMs == 0 ? 2000 : Math.Min(_backoffMs * 2, MaxBackoffMs);
        _retryAt = Environment.TickCount64 + _backoffMs;
        TransitionTo(ConnectionState.Backoff);
    }

    private void ResetIdleTimer()
    {
        try
        {
            _idleTimer.Change(_defaultIdleTimeoutMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private void OnIdle()
    {
        if (Volatile.Read(ref _activeRpcs) > 0 || Volatile.Read(ref _idleSuspendCount) > 0)
            ResetIdleTimer();
        else
            CloseSession(_sessionNumber, "idle");
    }

    private void TransitionTo(ConnectionState newState) => _state = newState;
}
