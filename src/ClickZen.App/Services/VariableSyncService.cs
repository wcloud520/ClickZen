using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClickZen.Core.Automation;
using ClickZen.Core.Persistence;
using ClickZen.Core.Settings;
using ClickZen.Core.Variables;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

namespace ClickZen.App.Services;

/// <summary>
/// Owns the <see cref="VariableSyncServer"/>: started/stopped from settings (independent of any page),
/// exposes the global variable store plus the sync direction of each name, and keeps the client list
/// observable for the Variables page. The token is stored DPAPI-protected (current user).
/// </summary>
public sealed partial class VariableSyncService : ObservableObject, IAsyncDisposable
{
    private readonly SettingsService _settings;
    private readonly VariableStore _globals;
    private readonly ILogger<VariableSyncService> _log;
    private readonly ILoggerFactory _loggers;
    private readonly JsonFileStore<DeclaredVariablesDocument> _declaredStore;
    private readonly Dictionary<string, SyncDirection> _directions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VariableDefinition> _scriptDeclared = new(StringComparer.Ordinal);
    private readonly HashSet<string> _schemeNames = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private VariableSyncServer? _server;
    private DispatcherQueue? _ui;

    private const int MaxScriptDeclared = 256;

    public VariableSyncService(AppPaths paths, SettingsService settings, VariableStore globals, ILoggerFactory loggers)
    {
        _settings = settings;
        _globals = globals;
        _loggers = loggers;
        _log = loggers.CreateLogger<VariableSyncService>();
        _declaredStore = new JsonFileStore<DeclaredVariablesDocument>(Path.Combine(paths.Root, "declared-variables.json"), _log);

        foreach (var def in _declaredStore.Load().Variables)
        {
            if (string.IsNullOrWhiteSpace(def.Name) || !VariableDeclaration.IsValidName(def.Name))
            {
                continue;
            }

            def.Scope = VariableScope.Global;
            _scriptDeclared[def.Name] = def;
            if (def.Sync != SyncDirection.None)
            {
                _directions[def.Name] = def.Sync;
            }

            if (!_globals.Contains(def.Name))
            {
                _globals.Declare(def.Name, def.Type, def.Initial.ConvertTo(def.Type));
            }
        }
    }

    /// <summary>Variables shared by every device run; the sync server exposes this store.</summary>
    public VariableStore Globals => _globals;

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    [ObservableProperty]
    public partial int Port { get; private set; }

    [ObservableProperty]
    public partial string? LastError { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<VariableSyncClientInfo> Clients { get; private set; } = [];

    /// <summary>Raised when the direction table changes (a scheme was loaded or edited).</summary>
    public event EventHandler? DirectionsChanged;

    /// <summary>Raised when a script sends a <c>progress</c> line for the progress log pane.</summary>
    public event EventHandler<VariableSyncProgressEventArgs>? ProgressReceived;

    /// <summary>Starts the server if enabled in settings. Call once from the UI thread.</summary>
    public async Task InitializeAsync(DispatcherQueue ui)
    {
        _ui = ui;
        if (_settings.Current.Sync.Enabled)
        {
            await StartAsync();
        }
    }

    // ------------------------------------------------------------------ directions

    public SyncDirection DirectionOf(string name)
    {
        lock (_lock)
        {
            return _directions.GetValueOrDefault(name, SyncDirection.None);
        }
    }

    public IReadOnlyDictionary<string, SyncDirection> Directions
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, SyncDirection>(_directions, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Global declarations created by sync clients, editable from the Variables page.</summary>
    public IReadOnlyList<VariableDefinition> ScriptDeclarations
    {
        get
        {
            lock (_lock)
            {
                return _scriptDeclared.Values.ToArray();
            }
        }
    }

    public bool IsScriptDeclaration(VariableDefinition? def)
    {
        if (def is null)
        {
            return false;
        }

        lock (_lock)
        {
            return _scriptDeclared.TryGetValue(def.Name, out var stored) && ReferenceEquals(stored, def);
        }
    }

    /// <summary>Persists edits made in the Variables page to a script-declared global.</summary>
    public void UpdateScriptDeclaration(VariableDefinition def)
    {
        lock (_lock)
        {
            if (!_scriptDeclared.TryGetValue(def.Name, out var stored) || !ReferenceEquals(stored, def))
            {
                return;
            }

            def.Scope = VariableScope.Global;
            def.UserEdited = true;
            if (def.Sync == SyncDirection.None)
            {
                _directions.Remove(def.Name);
            }
            else
            {
                _directions[def.Name] = def.Sync;
            }

            if (_globals.DeclaredType(def.Name) != def.Type || !_globals.Contains(def.Name))
            {
                _globals.Declare(def.Name, def.Type, def.Initial.ConvertTo(def.Type));
            }

            SaveDeclared();
        }

        DirectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes a script-declared global from the persistent declaration table.</summary>
    public void RemoveScriptDeclaration(VariableDefinition def)
    {
        lock (_lock)
        {
            if (!_scriptDeclared.TryGetValue(def.Name, out var stored) || !ReferenceEquals(stored, def))
            {
                return;
            }

            _scriptDeclared.Remove(def.Name);
            if (!_schemeNames.Contains(def.Name))
            {
                _directions.Remove(def.Name);
            }

            SaveDeclared();
        }

        DirectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Takes the sync directions declared by a scheme. Global-scope variables are declared in the
    /// shared store immediately so remote clients can read/write them before the scheme runs.
    /// </summary>
    public void ApplyScheme(Scheme? scheme)
    {
        VariableDefinition[] scriptDefs;
        lock (_lock)
        {
            _schemeNames.Clear();
            _directions.Clear();
            foreach (var def in scheme?.Variables ?? [])
            {
                if (string.IsNullOrWhiteSpace(def.Name))
                {
                    continue;
                }

                _schemeNames.Add(def.Name);
                if (def.Sync != SyncDirection.None)
                {
                    _directions[def.Name] = def.Sync;
                }
            }

            // Script-declared variables fill the gaps; explicit scheme declarations always win.
            scriptDefs = _scriptDeclared.Values.ToArray();
            foreach (var def in scriptDefs)
            {
                if (def.Sync != SyncDirection.None)
                {
                    _directions.TryAdd(def.Name, def.Sync);
                }
            }
        }

        foreach (var def in scheme?.Variables ?? [])
        {
            if (def.Scope == VariableScope.Global && !string.IsNullOrWhiteSpace(def.Name) && !_globals.Contains(def.Name))
            {
                _globals.Declare(def.Name, def.Type, def.Initial.ConvertTo(def.Type));
            }
        }

        foreach (var def in scriptDefs)
        {
            if (!_globals.Contains(def.Name))
            {
                _globals.Declare(def.Name, def.Type, def.Initial.ConvertTo(def.Type));
            }
        }

        DirectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Handles a client's <c>declare</c> request. Declarations are persisted independently of schemes,
    /// are idempotent (existing values are never overwritten), and cannot bypass an explicit scheme setting.
    /// Returns null on success or an error code for the client.
    /// </summary>
    private string? DeclareFromClient(VariableDeclaration req)
    {
        lock (_lock)
        {
            // A name explicitly declared in the scheme with sync disabled must not be opened by a script.
            if (_schemeNames.Contains(req.Name) && !_directions.ContainsKey(req.Name))
            {
                return "read_only";
            }

            if (_directions.TryGetValue(req.Name, out var dir) && dir is SyncDirection.None or SyncDirection.Send)
            {
                return "read_only";
            }

            if (_scriptDeclared.TryGetValue(req.Name, out var existing))
            {
                if (existing.Type != req.Type)
                {
                    return "conflict";
                }

                // Once edited in the UI, the user's settings win over repeated script declarations.
                if (!existing.UserEdited && existing.Sync != req.Sync)
                {
                    existing.Sync = req.Sync;
                    _directions[req.Name] = req.Sync;
                    SaveDeclared();
                }

                return null;
            }

            if (_globals.DeclaredType(req.Name) is { } declaredType && declaredType != req.Type)
            {
                return "conflict";
            }

            if (_directions.ContainsKey(req.Name))
            {
                // Already declared by the scheme with a compatible type: no-op, keep its value.
                return null;
            }

            if (_scriptDeclared.Count >= MaxScriptDeclared)
            {
                return "limit";
            }

            var def = new VariableDefinition
            {
                Name = req.Name,
                Type = req.Type,
                Initial = req.Initial,
                Scope = VariableScope.Global,
                Sync = req.Sync,
            };
            _scriptDeclared[req.Name] = def;
            _directions[req.Name] = req.Sync;
            if (!_globals.Contains(req.Name))
            {
                _globals.Declare(req.Name, req.Type, req.Initial.ConvertTo(req.Type));
            }

            SaveDeclared();
        }

        DirectionsChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    private void SaveDeclared()
    {
        _declaredStore.Save(new DeclaredVariablesDocument
        {
            Variables = _scriptDeclared.Values.ToList(),
        });
    }

    // ------------------------------------------------------------------ token

    /// <summary>The plain token (empty = no authentication).</summary>
    public string Token
    {
        get => Unprotect(_settings.Current.Sync.ProtectedToken);
        set
        {
            _settings.Update(s => s.Sync.ProtectedToken = Protect(value ?? ""));
            OnPropertyChanged();
        }
    }

    public static string Protect(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "";
        }

        var bytes = Dpapi.Protect(Encoding.UTF8.GetBytes(token), Entropy);
        return Convert.ToBase64String(bytes);
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return "";
        }

        try
        {
            return Encoding.UTF8.GetString(Dpapi.Unprotect(Convert.FromBase64String(stored), Entropy));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return ""; // Settings copied from another user/machine – treat as unset.
        }
    }

    private static readonly byte[] Entropy = "ClickZen.VariableSync.v1"u8.ToArray();

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Enables/disables the service, persisting the choice.</summary>
    public async Task SetEnabledAsync(bool enabled)
    {
        _settings.Update(s => s.Sync.Enabled = enabled);
        if (enabled)
        {
            await StartAsync();
        }
        else
        {
            await StopAsync();
        }
    }

    /// <summary>Applies port/token/limit changes by restarting a running server.</summary>
    public async Task RestartIfRunningAsync()
    {
        if (_server is not null)
        {
            await StopAsync();
            await StartAsync();
        }
    }

    public async Task StartAsync()
    {
        if (_server is not null)
        {
            return;
        }

        var s = _settings.Current.Sync;
        var server = new VariableSyncServer(_globals, DirectionOf, new VariableSyncOptions
        {
            Port = s.Port,
            Token = Token,
            MaxClients = Math.Max(1, s.MaxClients),
        }, _loggers.CreateLogger<VariableSyncServer>(), DeclareFromClient);
        try
        {
            server.Start();
        }
        catch (SocketException ex)
        {
            await server.DisposeAsync();
            _log.LogWarning(ex, "Variable sync server could not listen on port {Port}", s.Port);
            Ui(() =>
            {
                LastError = ex.Message;
                IsRunning = false;
            });
            return;
        }

        server.ClientsChanged += (_, _) => Ui(() => Clients = server.Clients);
        server.ProgressReceived += (_, e) => ProgressReceived?.Invoke(this, e);
        _server = server;
        Ui(() =>
        {
            LastError = null;
            Port = server.Port;
            IsRunning = true;
            Clients = [];
        });
    }

    public async Task StopAsync()
    {
        var server = _server;
        _server = null;
        if (server is not null)
        {
            await server.DisposeAsync();
        }

        Ui(() =>
        {
            IsRunning = false;
            Clients = [];
        });
    }

    /// <summary>IPv4 addresses of active, non-loopback interfaces (shown so users know where to connect).</summary>
    public static IReadOnlyList<string> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private void Ui(Action action)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            action();
        }
        else
        {
            _ui.TryEnqueue(() => action());
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

/// <summary>Persisted global variables declared by sync clients through the declare protocol.</summary>
public sealed class DeclaredVariablesDocument
{
    public List<VariableDefinition> Variables { get; set; } = [];
}
