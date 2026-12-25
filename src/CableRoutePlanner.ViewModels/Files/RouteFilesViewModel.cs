using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using CableRoutePlanner.Application;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed class RouteFileRow(RouteDocumentEntry entry, string? source = null) : ReactiveObject
{
    public RouteDocumentEntry Entry { get; } = entry;
    [Reactive] public bool IsSelected { get; set; }
    public string Title => string.IsNullOrWhiteSpace(Entry.Name) ? "Маршрут без названия" : Entry.Name;
    public string ExportTitle => source is null || string.IsNullOrWhiteSpace(Entry.Name)
        ? source ?? Title
        : $"{source} · {Title}";
    public string BuildLabel => HasResult ? "Перестроить" : "Построить";
    public bool HasResult => Entry.HasResult;
}

public sealed class RouteFilesViewModel : ReactiveObject, IDisposable
{
    private readonly MapViewModel _map;
    private readonly IRouteFileService? _files;
    private readonly ISavedRouteStore? _saved;
    private readonly CompositeDisposable _lifetime = new();
    public ObservableCollection<RouteFileRow> Entries { get; } = [];
    [Reactive] public IReadOnlyList<RouteFileRow> ExportRows { get; private set; } = [];
    [Reactive] public int SelectionCount { get; private set; }
    [Reactive] public bool HasSelectedResults { get; private set; }
    [Reactive] public bool IsExporting { get; private set; }
    [Reactive] public bool HasMultipleChoices { get; private set; }
    [Reactive] public string SourceFileName { get; private set; } = "";
    public string ImportHeader => $"{SourceFileName} · {Entries.Count}";
    public bool IsAvailable => _files is not null;
    public bool HasEntries => Entries.Count > 0;
    [Reactive] public bool IsBusy { get; private set; }
    [Reactive] public bool IncludeResults { get; set; } = true;
    [Reactive] public bool IsExpanded { get; set; }
    [Reactive] public string Status { get; private set; } = "";
    public ReactiveCommand<Unit, Unit> Import { get; }
    public ReactiveCommand<Unit, Unit> BeginExport { get; }
    public ReactiveCommand<Unit, Unit> ExportSelection { get; }
    public ReactiveCommand<Unit, Unit> CancelExport { get; }
    public ReactiveCommand<RouteFileRow, bool> Open { get; }
    public ReactiveCommand<RouteFileRow, bool> Rebuild { get; }

    public RouteFilesViewModel(MapViewModel map, IRouteFileService? files, ISavedRouteStore? saved)
    {
        _map = map;
        _files = files;
        _saved = saved;
        IObservable<bool> idle = this.WhenAnyValue(vm => vm.IsBusy).Select(busy => !busy && IsAvailable);
        Import = ReactiveCommand.CreateFromTask(ImportAsync, idle).DisposeWith(_lifetime);
        BeginExport = ReactiveCommand.Create(PrepareExport, idle).DisposeWith(_lifetime);
        CancelExport = ReactiveCommand.Create(CloseExport, idle).DisposeWith(_lifetime);
        ExportSelection = ReactiveCommand.CreateFromTask(SaveAsync,
            idle.CombineLatest(this.WhenAnyValue(vm => vm.SelectionCount), (ready, count) => ready && count > 0))
            .DisposeWith(_lifetime);
        Open = ReactiveCommand.Create<RouteFileRow, bool>(row => OpenEntry(row, rebuild: false), idle).DisposeWith(_lifetime);
        Rebuild = ReactiveCommand.CreateFromTask<RouteFileRow, bool>(RebuildAsync, idle).DisposeWith(_lifetime);
    }

    private void PrepareExport()
    {
        try
        {
            List<RouteFileRow> rows = [];
            if (_map.PointCount >= 2)
            {
                rows.Add(new(_map.CaptureDocumentEntry(), "Текущий маршрут") { IsSelected = true });
            }
            IReadOnlyList<SavedRoute> saved = _saved?.List() ?? [];
            string? source = rows.Count > 0 || saved.Count > 0 ? SourceFileName : null;
            rows.AddRange(Entries.Select(row => new RouteFileRow(row.Entry, source)));
            rows.AddRange(saved.Select(snapshot =>
                new RouteFileRow(RouteDocumentEntry.FromSnapshot(snapshot, null), "Сохранённый")));
            if (rows.Count == 0)
            {
                Status = "Сначала укажите две точки на карте или импортируйте маршрут.";
                return;
            }
            if (rows.Count == 1)
            {
                rows[0].IsSelected = true;
            }
            foreach (RouteFileRow row in rows)
            {
                row.PropertyChanged += SelectionChanged;
            }
            ExportRows = rows;
            HasMultipleChoices = rows.Count > 1;
            UpdateSelection();
            IncludeResults = true;
            Status = "";
            IsExporting = true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            Status = "Не удалось подготовить экспорт: " + error.Message;
        }
    }

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => UpdateSelection();

    private void UpdateSelection()
    {
        SelectionCount = ExportRows.Count(row => row.IsSelected);
        HasSelectedResults = ExportRows.Any(row => row.IsSelected && row.HasResult);
    }

    private void CloseExport()
    {
        foreach (RouteFileRow row in ExportRows)
        {
            row.PropertyChanged -= SelectionChanged;
        }
        IsExporting = false;
        ExportRows = [];
        UpdateSelection();
        Status = "";
    }

    private async Task ImportAsync()
    {
        IsBusy = true;
        try
        {
            OpenedRouteFile? opened = await _files!.OpenAsync();
            if (opened is null)
            {
                return;
            }
            RouteDocument document = opened.Document;
            foreach (RouteDocumentEntry entry in document.Entries)
            {
                entry.Validate();
            }
            SourceFileName = opened.FileName;
            Entries.Clear();
            foreach (RouteDocumentEntry entry in document.Entries)
            {
                Entries.Add(new(entry));
            }
            this.RaisePropertyChanged(nameof(HasEntries));
            this.RaisePropertyChanged(nameof(ImportHeader));
            IsExpanded = true;
            Status = "";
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

    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            IEnumerable<RouteDocumentEntry> selected = ExportRows.Where(row => row.IsSelected).Select(row => row.Entry);
            RouteDocument document = new(selected.Select(entry => IncludeResults ? entry : entry with
            {
                Alternatives = [],
                SelectedAlternativeId = null,
                Origin = null
            }).ToArray());
            if (await _files!.SaveAsync(document))
            {
                CloseExport();
                Status = $"Записано в файл: {document.Entries.Count}.";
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
                Status = "В этой записи только точки и настройки. Нажмите «Построить».";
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

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or JsonException or PlanningException or ArgumentException or InvalidOperationException;

    public void Dispose() => _lifetime.Dispose();
}
