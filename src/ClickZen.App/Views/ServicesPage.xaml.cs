using System.Collections.Specialized;
using System.Globalization;
using ClickZen.App.Services;
using ClickZen.App.ViewModels;
using ClickZen.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace ClickZen.App.Views;

/// <summary>
/// Services page: manage external sync-client scripts and start/stop them, plus one switch for the
/// variable sync service itself so no separate launch is required.
/// </summary>
public sealed partial class ServicesPage : Page
{
    private readonly ILocalizer _loc;
    private readonly ScriptService _service;
    private readonly VariableSyncService _sync;
    private readonly SettingsService _settings;
    private readonly ILogger<ServicesPage> _log;
    private bool _updatingSyncToggle;
    private bool _busyDialog;

    public ServicesPage()
    {
        var sp = App.Current.Services;
        _loc = sp.GetRequiredService<ILocalizer>();
        _service = sp.GetRequiredService<ScriptService>();
        _settings = sp.GetRequiredService<SettingsService>();
        _log = sp.GetRequiredService<ILogger<ServicesPage>>();
        _sync = _service.Sync;
        ViewModel = new ServicesViewModel(_service);
        InitializeComponent();

        _sync.PropertyChanged += OnSyncPropertyChanged;
        _service.Scripts.CollectionChanged += OnScriptsChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateSync();
        UpdateEmpty();
        UpdateOutputHeader();
    }

    public ServicesViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _sync.PropertyChanged -= OnSyncPropertyChanged;
        _service.Scripts.CollectionChanged -= OnScriptsChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    // ------------------------------------------------------------------ status

    private void OnSyncPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VariableSyncService.IsRunning) or nameof(VariableSyncService.Port)
            or nameof(VariableSyncService.Clients) or nameof(VariableSyncService.LastError))
        {
            UpdateSync();
        }
    }

    private void OnScriptsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmpty();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.Selected))
        {
            UpdateOutputHeader();
        }
    }

    private void UpdateSync()
    {
        var port = _sync.IsRunning ? _sync.Port : _settings.Current.Sync.Port;
        _updatingSyncToggle = true;
        SyncToggle.IsOn = _sync.IsRunning;
        _updatingSyncToggle = false;

        SyncStatusText.Text = _sync.IsRunning
            ? _loc.Format("Svc_SyncRunning", _sync.Port, _sync.Clients.Count)
            : _sync.LastError is not null
                ? _loc.Format("Svc_SyncFailed", _sync.LastError)
                : _loc["Svc_SyncStopped"];
        SyncPortText.Text = port.ToString(CultureInfo.InvariantCulture);
        var token = _sync.Token;
        SyncTokenText.Text = token.Length == 0 ? _loc["Svc_NoToken"] : token;
        var addresses = VariableSyncService.LocalAddresses();
        SyncAddressText.Text = addresses.Count == 0
            ? _loc["Svc_NoAddresses"]
            : string.Join("\n", addresses.Select(a => $"{a}:{port}"));
    }

    private void UpdateEmpty() =>
        EmptyText.Visibility = _service.Scripts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateOutputHeader() =>
        OutputHeader.Text = ViewModel.Selected is { } item
            ? _loc.Format("Svc_OutputFor", item.Name)
            : _loc["Svc_OutputHeader"];

    private async void OnSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_updatingSyncToggle)
        {
            return;
        }

        await _sync.SetEnabledAsync(SyncToggle.IsOn);
        UpdateSync();
    }

    private void OnCopyTokenClick(object sender, RoutedEventArgs e)
    {
        CopyText(_sync.Token);
        Shell(_loc["Svc_TokenCopied"], InfoBarSeverity.Success);
    }

    private async void OnProtocolClick(object sender, RoutedEventArgs e) =>
        await Launcher.LaunchUriAsync(new Uri("https://github.com/Exmeaning/ClickZen/blob/main/docs/variable-sync-protocol.md"));

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(_service.ScriptsFile) ?? "";
        if (dir.Length == 0)
        {
            return;
        }

        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\"");
    }

    // ------------------------------------------------------------------ scripts

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScriptItem item })
        {
            await _service.StartAsync(item);
            UpdateSync();
        }
    }

    private async void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScriptItem item })
        {
            await _service.StopAsync(item);
        }
    }

    private void OnClearOutputClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is { } item)
        {
            _service.ClearOutput(item);
        }
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        var path = await PickScriptAsync();
        if (path is null)
        {
            return;
        }

        var def = new ScriptDefinition
        {
            Name = Path.GetFileNameWithoutExtension(path),
            Command = GuessCommand(path),
            FilePath = path,
        };
        if (await EditDialogAsync(def, isNew: true) is { } result)
        {
            ViewModel.Selected = _service.Add(result);
        }
    }

    private void OnScriptMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScriptItem item } button)
        {
            return;
        }

        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = _loc["Svc_Edit"], Icon = new FontIcon { Glyph = "\uE70F" } };
        edit.Click += async (_, _) => await EditAsync(item);
        menu.Items.Add(edit);
        var remove = new MenuFlyoutItem { Text = _loc["Svc_Remove"], Icon = new FontIcon { Glyph = "\uE74D" } };
        remove.Click += async (_, _) => await RemoveAsync(item);
        menu.Items.Add(remove);
        menu.ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private async Task EditAsync(ScriptItem item)
    {
        if (await EditDialogAsync(item.Snapshot(), isNew: false) is { } def)
        {
            _service.Update(item, def);
            UpdateOutputHeader();
        }
    }

    private async Task RemoveAsync(ScriptItem item)
    {
        if (!await ConfirmAsync(_loc["Svc_RemoveTitle"], _loc.Format("Svc_RemoveConfirm", item.Name), _loc["Svc_Remove"]))
        {
            return;
        }

        await _service.StopAsync(item);
        _service.Remove(item);
        if (ViewModel.Selected == item)
        {
            ViewModel.Selected = null;
        }
    }

    // ------------------------------------------------------------------ dialogs

    private async Task<ScriptDefinition?> EditDialogAsync(ScriptDefinition def, bool isNew)
    {
        var nameBox = Field(def.Name);
        var commandBox = Field(def.Command);
        var pathBox = Field(def.FilePath);
        var argsBox = Field(def.Arguments);
        var dirBox = Field(def.WorkingDirectory);
        var ensure = new CheckBox { Content = _loc["Svc_EnsureSync"], IsChecked = def.EnsureSyncService };
        var browse = new Button { Content = _loc["Svc_Browse"] };
        browse.Click += async (_, _) =>
        {
            if (await PickScriptAsync() is { } p)
            {
                pathBox.Text = p;
                if (nameBox.Text.Length == 0)
                {
                    nameBox.Text = Path.GetFileNameWithoutExtension(p);
                }
            }
        };

        var pathRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pathBox.MinWidth = 300;
        pathRow.Children.Add(pathBox);
        pathRow.Children.Add(browse);

        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(Labeled(_loc["Svc_FieldName"], nameBox));
        panel.Children.Add(Labeled(_loc["Svc_FieldCommand"], commandBox));
        panel.Children.Add(Labeled(_loc["Svc_FieldPath"], pathRow));
        panel.Children.Add(Labeled(_loc["Svc_FieldArgs"], argsBox));
        panel.Children.Add(Labeled(_loc["Svc_FieldDir"], dirBox));
        panel.Children.Add(ensure);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _loc[isNew ? "Svc_AddTitle" : "Svc_EditTitle"],
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            PrimaryButtonText = _loc["Common_Ok"],
            CloseButtonText = _loc["Common_Cancel"],
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        return new ScriptDefinition
        {
            Id = def.Id,
            Name = nameBox.Text.Trim(),
            Command = commandBox.Text.Trim(),
            FilePath = pathBox.Text.Trim(),
            Arguments = argsBox.Text.Trim(),
            WorkingDirectory = dirBox.Text.Trim(),
            EnsureSyncService = ensure.IsChecked == true,
        };
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = _loc["Common_Cancel"],
            DefaultButton = ContentDialogButton.Close,
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_busyDialog)
        {
            return ContentDialogResult.None;
        }

        _busyDialog = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Services dialog could not be shown");
            return ContentDialogResult.None;
        }
        finally
        {
            _busyDialog = false;
        }
    }

    private async Task<string?> PickScriptAsync()
    {
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List,
            };
            foreach (var ext in new[] { ".py", ".ps1", ".cmd", ".bat", ".js", ".exe" })
            {
                picker.FileTypeFilter.Add(ext);
            }

            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex)
        {
            Shell(ex.Message, InfoBarSeverity.Error);
            return null;
        }
    }

    private static string GuessCommand(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".ps1" => "powershell.exe",
        ".cmd" or ".bat" => "cmd.exe",
        ".js" => "node",
        _ => "python",
    };

    private static TextBox Field(string text) => new() { Text = text };

    private static StackPanel Labeled(string label, UIElement control)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        panel.Children.Add(control);
        return panel;
    }

    private static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text ?? "");
        Clipboard.SetContent(package);
    }

    private static void Shell(string message, InfoBarSeverity severity) => App.Current.MainWindow?.ShowInfo(message, severity);
}
