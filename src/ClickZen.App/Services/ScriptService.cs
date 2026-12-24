using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClickZen.Core.Persistence;
using ClickZen.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

// Process objects are handed to ScriptItem and disposed when the child exits or is stopped.
#pragma warning disable CA2000

namespace ClickZen.App.Services;

/// <summary>One external script that can be launched from the Services page.</summary>
public sealed class ScriptDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Display name in the list.</summary>
    public string Name { get; set; } = "";

    /// <summary>Executable used to run the script, e.g. "python", "py" or an absolute path.</summary>
    public string Command { get; set; } = "python";

    /// <summary>Script file, passed as the first argument (absolute or relative to the app data root).</summary>
    public string FilePath { get; set; } = "";

    /// <summary>Extra arguments appended after the script path.</summary>
    public string Arguments { get; set; } = "";

    /// <summary>Empty = the directory containing <see cref="FilePath"/>.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>Start the variable sync service before running, so no separate launch is needed.</summary>
    public bool EnsureSyncService { get; set; } = true;
}

/// <summary>Contents of scripts.json under %LocalAppData%\ClickZen.</summary>
public sealed class ScriptDocument
{
    public int FormatVersion { get; set; } = 1;
    public List<ScriptDefinition> Scripts { get; set; } = [];
}

public enum ScriptState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Faulted,
}

/// <summary>A script definition plus its live process state and captured output.</summary>
public sealed partial class ScriptItem : ObservableObject
{
    private readonly ScriptService _owner;

    internal ScriptItem(ScriptService owner, ScriptDefinition definition)
    {
        _owner = owner;
        Definition = definition;
        StatusText = owner.StateText(ScriptState.Stopped, null);
    }

    internal ScriptDefinition Definition { get; private set; }
    internal Process? Process { get; set; }
    internal bool StopRequested { get; set; }

    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public string FilePath => Definition.FilePath;

    /// <summary>Command + script path + arguments, shown under the name.</summary>
    public string CommandLine
    {
        get
        {
            var sb = new StringBuilder(Definition.Command);
            if (!string.IsNullOrWhiteSpace(Definition.FilePath))
            {
                sb.Append(' ').Append(Definition.FilePath);
            }

            if (!string.IsNullOrWhiteSpace(Definition.Arguments))
            {
                sb.Append(' ').Append(Definition.Arguments);
            }

            return sb.ToString();
        }
    }

    [ObservableProperty]
    public partial ScriptState State { get; private set; }

    [ObservableProperty]
    public partial int? ExitCode { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; }

    public bool IsRunning => State is ScriptState.Running or ScriptState.Starting;

    public bool CanStart => !IsRunning;

    /// <summary>Newest last, bounded by <see cref="ScriptService.MaxOutputLines"/>.</summary>
    public ObservableCollection<string> Output { get; } = [];

    /// <summary>A copy for the edit dialog; the caller passes it back to <see cref="ScriptService.Update"/>.</summary>
    public ScriptDefinition Snapshot() => new()
    {
        Id = Definition.Id,
        Name = Definition.Name,
        Command = Definition.Command,
        FilePath = Definition.FilePath,
        Arguments = Definition.Arguments,
        WorkingDirectory = Definition.WorkingDirectory,
        EnsureSyncService = Definition.EnsureSyncService,
    };

    internal void SetState(ScriptState state, int? exitCode = null)
    {
        State = state;
        ExitCode = exitCode;
        StatusText = _owner.StateText(state, exitCode);
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanStart));
    }

    internal void SetDefinition(ScriptDefinition definition)
    {
        Definition = definition;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(CommandLine));
    }

    internal void Attach(Process process)
    {
        Process = process;
        StopRequested = false;
    }

    internal void AppendOutput(string line)
    {
        Output.Add(line);
        while (Output.Count > ScriptService.MaxOutputLines)
        {
            Output.RemoveAt(0);
        }
    }

    internal void ClearOutput() => Output.Clear();

    internal void OnProcessExited(int code)
    {
        Process?.Dispose();
        Process = null;
        if (StopRequested)
        {
            StopRequested = false;
            SetState(ScriptState.Stopped);
            AppendOutput(_owner.Text("Svc_Stopped"));
        }
        else
        {
            SetState(code == 0 ? ScriptState.Stopped : ScriptState.Faulted, code);
            AppendOutput(_owner.Text(code == 0 ? "Svc_Exited" : "Svc_ExitedFailed"));
        }
    }
}

/// <summary>
/// Owns the script list and their child processes. Starting a script also enables the variable sync
/// service when requested, so a sync client such as clickzen_accounts.py no longer needs two manual launches.
/// </summary>
public sealed class ScriptService : IAsyncDisposable
{
    public const int MaxOutputLines = 500;

    private readonly AppPaths _paths;
    private readonly VariableSyncService _sync;
    private readonly SettingsService _settings;
    private readonly ILocalizer _loc;
    private readonly ILogger<ScriptService> _log;
    private readonly JsonFileStore<ScriptDocument> _store;
    private DispatcherQueue? _ui;
    private bool _disposed;

    public ScriptService(AppPaths paths, VariableSyncService sync, SettingsService settings,
        ILocalizer loc, ILogger<ScriptService> log)
    {
        _paths = paths;
        _sync = sync;
        _settings = settings;
        _loc = loc;
        _log = log;
        _store = new JsonFileStore<ScriptDocument>(Path.Combine(paths.Root, "scripts.json"), log);
        foreach (var def in _store.Load().Scripts ?? [])
        {
            if (def is not null)
            {
                Scripts.Add(new ScriptItem(this, Normalize(def)));
            }
        }
    }

    public ObservableCollection<ScriptItem> Scripts { get; } = [];

    public VariableSyncService Sync => _sync;

    public string ScriptsFile => _store.FilePath;

    /// <summary>Call once from the UI thread so process output can be marshalled to it.</summary>
    public void Initialize(DispatcherQueue ui) => _ui = ui;

    internal string Text(string key) => _loc[key];

    internal string StateText(ScriptState state, int? exitCode) => state switch
    {
        ScriptState.Starting => _loc["Svc_StateStarting"],
        ScriptState.Running => _loc["Svc_StateRunning"],
        ScriptState.Stopping => _loc["Svc_StateStopping"],
        ScriptState.Faulted => exitCode is { } c && c != 0
            ? _loc.Format("Svc_StateFailedCode", c)
            : _loc["Svc_StateFailed"],
        _ => _loc["Svc_StateStopped"],
    };

    // ------------------------------------------------------------------ list management

    public ScriptItem Add(ScriptDefinition definition)
    {
        var item = new ScriptItem(this, Normalize(definition));
        Scripts.Add(item);
        Save();
        return item;
    }

    public void Update(ScriptItem item, ScriptDefinition definition)
    {
        item.SetDefinition(Normalize(definition));
        Save();
    }

    public void Remove(ScriptItem item)
    {
        Scripts.Remove(item);
        Save();
    }

    private void Save()
    {
        try
        {
            _store.Save(new ScriptDocument { Scripts = Scripts.Select(i => i.Definition).ToList() });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Failed to save script definitions to {Path}", _store.FilePath);
        }
    }

    private static ScriptDefinition Normalize(ScriptDefinition d)
    {
        d.Id = string.IsNullOrWhiteSpace(d.Id) ? Guid.NewGuid().ToString("N") : d.Id;
        d.Name = string.IsNullOrWhiteSpace(d.Name)
            ? (string.IsNullOrWhiteSpace(d.FilePath) ? "Script" : Path.GetFileNameWithoutExtension(d.FilePath))
            : d.Name.Trim();
        d.Command = string.IsNullOrWhiteSpace(d.Command) ? "python" : d.Command.Trim();
        d.FilePath = (d.FilePath ?? "").Trim();
        d.Arguments = (d.Arguments ?? "").Trim();
        d.WorkingDirectory = (d.WorkingDirectory ?? "").Trim();
        return d;
    }

    // ------------------------------------------------------------------ process lifecycle

    public async Task StartAsync(ScriptItem item)
    {
        if (_disposed || item.IsRunning)
        {
            return;
        }

        var def = item.Definition;
        if (string.IsNullOrWhiteSpace(def.FilePath) || !File.Exists(def.FilePath))
        {
            Ui(() =>
            {
                item.SetState(ScriptState.Faulted);
                item.AppendOutput(_loc["Svc_MissingFile"]);
            });
            return;
        }

        // One click starts both ends of the sync link (and persists "enabled" for the next launch).
        if (def.EnsureSyncService && !_sync.IsRunning)
        {
            await _sync.SetEnabledAsync(true);
            if (!_sync.IsRunning)
            {
                Ui(() =>
                {
                    item.SetState(ScriptState.Faulted);
                    item.AppendOutput(_loc.Format("Svc_SyncFailed", _sync.LastError ?? ""));
                });
                return;
            }
        }

        Ui(() => item.SetState(ScriptState.Starting));

        var fullPath = Path.GetFullPath(def.FilePath);
        var args = new StringBuilder();
        // cmd.exe needs "/c" before the script; other interpreters take the file as their first argument.
        if (Path.GetFileNameWithoutExtension(def.Command).Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            args.Append("/c ");
        }

        args.Append('"').Append(fullPath).Append('"');
        if (def.Arguments.Length > 0)
        {
            args.Append(' ').Append(def.Arguments);
        }

        var workDir = def.WorkingDirectory.Length > 0 ? def.WorkingDirectory : Path.GetDirectoryName(fullPath) ?? _paths.Root;
        if (!Directory.Exists(workDir))
        {
            workDir = _paths.Root;
        }

        var psi = new ProcessStartInfo(def.Command)
        {
            Arguments = args.ToString(),
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Scripts can read these instead of hard-coding host/port/token.
        psi.Environment["CLICKZEN_SYNC_HOST"] = "127.0.0.1";
        psi.Environment["CLICKZEN_SYNC_PORT"] = (_sync.IsRunning ? _sync.Port : _settings.Current.Sync.Port).ToString(CultureInfo.InvariantCulture);
        psi.Environment["CLICKZEN_SYNC_TOKEN"] = _sync.Token;
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Ui(() => item.AppendOutput(e.Data)); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Ui(() => item.AppendOutput(e.Data)); };
        process.Exited += (_, _) =>
        {
            int code;
            try
            {
                code = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                code = -1;
            }

            Ui(() => item.OnProcessExited(code));
        };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                Ui(() =>
                {
                    item.SetState(ScriptState.Faulted);
                    item.AppendOutput(_loc["Svc_StartFailed"]);
                });
                return;
            }

            item.Attach(process);
            Ui(() => item.SetState(ScriptState.Running));
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _log.LogInformation("Script {Name} started (pid {Pid})", def.Name, process.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            Ui(() =>
            {
                item.SetState(ScriptState.Faulted);
                item.AppendOutput(_loc.Format("Svc_StartFailedDetail", ex.Message));
            });
            _log.LogWarning(ex, "Could not start script {Name}", def.Name);
        }
    }

    public async Task StopAsync(ScriptItem item)
    {
        var p = item.Process;
        if (p is null)
        {
            Ui(() => item.SetState(ScriptState.Stopped));
            return;
        }

        item.StopRequested = true;
        Ui(() => item.SetState(ScriptState.Stopping));
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }

            await Task.Run(() => p.WaitForExit(5000));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to stop script {Name}", item.Name);
        }

        if (item.Process == p)
        {
            p.Dispose();
            item.Process = null;
            item.StopRequested = false;
            Ui(() => item.SetState(ScriptState.Stopped));
        }
    }

    public void ClearOutput(ScriptItem item) => Ui(() => item.ClearOutput());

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

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var item in Scripts.ToArray())
        {
            await StopAsync(item);
        }
    }
}
