using System.Collections.ObjectModel;
using ClickZen.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClickZen.App.ViewModels;

/// <summary>Selection state for the Services page: the script list and the output of the selected script.</summary>
public sealed partial class ServicesViewModel : ObservableObject
{
    private static readonly ObservableCollection<string> NoOutput = [];

    public ServicesViewModel(ScriptService service) => Service = service;

    public ScriptService Service { get; }

    public ObservableCollection<ScriptItem> Scripts => Service.Scripts;

    [ObservableProperty]
    public partial ScriptItem? Selected { get; set; }

    /// <summary>Lines captured from the selected script (empty when nothing is selected).</summary>
    public ObservableCollection<string> Output => Selected?.Output ?? NoOutput;

    partial void OnSelectedChanged(ScriptItem? value) => OnPropertyChanged(nameof(Output));
}
