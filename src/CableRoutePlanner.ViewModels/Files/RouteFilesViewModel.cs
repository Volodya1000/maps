using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using CableRoutePlanner.Application;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed class RouteFileRow(RouteDocumentEntry entry) : ReactiveObject
{
    public RouteDocumentEntry Entry { get; } = entry;
    [Reactive] public bool IsSelected { get; set; } = true;
    public string Title => string.IsNullOrWhiteSpace(Entry.Name) ? "Маршрут без названия" : Entry.Name;
    public string Details => $"Точек: {Entry.Points.Count} · сетка {Entry.Options.CellSizeMetres:N0} м · "
        + (Entry.HasResult ? $"вариантов: {Entry.Alternatives.Count}" : "нужно построить");
    public string Description => Entry.Description ?? "";
    public bool HasResult => Entry.HasResult;
}

public sealed class RouteFilesViewModel : ReactiveObject, IDisposable
{
    private readonly MapViewModel _map;
    private readonly IRouteFileService? _files;
    private readonly ISavedRouteStore? _saved;
    private readonly CompositeDisposable _lifetime = new();
    public ObservableCollection<RouteFileRow> Entries { get; } = [];
    public bool IsAvailable => _files is not null;
    public bool HasEntries => Entries.Count > 0;
    [Reactive] public bool IsBusy { get; private set; }
    [Reactive] public bool IncludeResults { get; set; } = true;
    [Reactive] public bool IsExpanded { get; set; }
    [Reactive] public string Status { get; private set; } = "";
    public ReactiveCommand<Unit, Unit> Import { get; }
    public ReactiveCommand<Unit, Unit> ExportCurrent { get; }
    public ReactiveCommand<Unit, Unit> ExportSelection { get; }
    public ReactiveCommand<Unit, Unit> AddCurrent { get; }
    public ReactiveCommand<Unit, Unit> AddSaved { get; }
    public ReactiveCommand<Unit, Unit> Clear { get; }
    public ReactiveCommand<RouteFileRow, bool> Open { get; }
    public ReactiveCommand<RouteFileRow, bool> Rebuild { get; }

    public RouteFilesViewModel(MapViewModel map, IRouteFileService? files, ISavedRouteStore? saved)
    {
        _map = map;
        _files = files;
        _saved = saved;
        IObservable<bool> idle = this.WhenAnyValue(vm => vm.IsBusy).Select(busy => !busy && IsAvailable);
        Import = ReactiveCommand.CreateFromTask(ImportAsync, idle).DisposeWith(_lifetime);
        ExportCurrent = ReactiveCommand.CreateFromTask(() => SaveAsync([_map.CaptureDocumentEntry()]),
            idle.CombineLatest(map.WhenAnyValue(vm => vm.PointCount), (ready, count) => ready && count >= 2))
            .DisposeWith(_lifetime);
        ExportSelection = ReactiveCommand.CreateFromTask(() => SaveAsync(Entries.Where(row => row.IsSelected).Select(row => row.Entry).ToArray()), idle)
            .DisposeWith(_lifetime);
        AddCurrent = ReactiveCommand.Create(() => Run(() => AddEntries([_map.CaptureDocumentEntry()])),
            idle.CombineLatest(map.WhenAnyValue(vm => vm.PointCount), (ready, count) => ready && count >= 2))
            .DisposeWith(_lifetime);
        AddSaved = ReactiveCommand.Create(() => Run(() => AddEntries(_saved?.List()
            .Select(snapshot => RouteDocumentEntry.FromSnapshot(snapshot, null)).ToArray() ?? [])), idle).DisposeWith(_lifetime);
        Clear = ReactiveCommand.Create(() => { Entries.Clear(); this.RaisePropertyChanged(nameof(HasEntries)); }, idle).DisposeWith(_lifetime);
        Open = ReactiveCommand.Create<RouteFileRow, bool>(row => OpenEntry(row, rebuild: false), idle).DisposeWith(_lifetime);
        Rebuild = ReactiveCommand.CreateFromTask<RouteFileRow, bool>(RebuildAsync, idle).DisposeWith(_lifetime);
        foreach (IObservable<Exception> errors in new[] { ExportCurrent.ThrownExceptions, ExportSelection.ThrownExceptions })
        {
            errors.Subscribe(error => Status = "Не удалось экспортировать маршрут: " + error.Message).DisposeWith(_lifetime);
        }
    }

    private void AddEntries(IReadOnlyList<RouteDocumentEntry> entries)
    {
        foreach (RouteDocumentEntry entry in entries)
        {
            Entries.Add(new(entry));
        }
        this.RaisePropertyChanged(nameof(HasEntries));
        IsExpanded = true;
        Status = $"В подборке маршрутов: {Entries.Count}. Выберите записи для экспорта.";
    }

    private async Task ImportAsync()
    {
        IsBusy = true;
        try
        {
            RouteDocument? document = await _files!.OpenAsync();
            if (document is null)
            {
                return;
            }
            foreach (RouteDocumentEntry entry in document.Entries)
            {
                entry.Validate();
            }
            Entries.Clear();
            AddEntries(document.Entries);
            Status = $"Прочитано маршрутов: {Entries.Count}. Откройте результат или постройте заново.";
        }
        catch (Exception error) when (IsFileError(error))
        {
            Status = "Не удалось импортировать маршруты: " + error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveAsync(IReadOnlyList<RouteDocumentEntry> entries)
    {
        IsBusy = true;
        try
        {
            if (entries.Count == 0)
            {
                Status = "Выберите хотя бы один маршрут в подборке.";
                return;
            }
            RouteDocument document = new(entries.Select(entry => IncludeResults ? entry : entry with
            {
                Alternatives = [],
                SelectedAlternativeId = null,
                Origin = null
            }).ToArray());
            if (await _files!.SaveAsync(document))
            {
                Status = $"Экспортировано маршрутов: {entries.Count}. Файл можно передать другому пользователю.";
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            Status = "Не удалось экспортировать маршруты: " + error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool OpenEntry(RouteFileRow row, bool rebuild)
    {
        try
        {
            if (!rebuild && !row.HasResult)
            {
                Status = "В этой записи только точки и настройки. Нажмите «Построить заново».";
                return false;
            }
            _map.OpenDocumentEntry(row.Entry, useResult: !rebuild);
            IsExpanded = false;
            Status = "";
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            Status = "Не удалось открыть маршрут: " + error.Message;
            return false;
        }
    }

    private async Task<bool> RebuildAsync(RouteFileRow row)
    {
        if (!OpenEntry(row, rebuild: true))
        {
            return false;
        }
        IsBusy = true;
        try
        {
            await _map.BuildRoutes.Execute();
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (IsFileError(error))
        {
            Status = error.Message;
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or JsonException or PlanningException or ArgumentException or InvalidOperationException;

    public void Dispose() => _lifetime.Dispose();
}
