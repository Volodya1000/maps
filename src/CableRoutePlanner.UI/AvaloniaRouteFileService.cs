using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CableRoutePlanner.Application;

namespace CableRoutePlanner.UI;

public sealed class AvaloniaRouteFileService(IRouteDocumentCodec codec) : IRouteFileService
{
    private static readonly FilePickerFileType JsonFiles = new("Маршруты JSON")
    {
        Patterns = ["*.json"],
        MimeTypes = ["application/json", "text/plain"]
    };

    public async Task<RouteDocument?> OpenAsync()
    {
        IStorageProvider storage = Storage();
        if (!storage.CanOpen)
        {
            throw new PlanningException("Выбор файла недоступен на этой платформе.");
        }
        IReadOnlyList<IStorageFile> selected = await storage.OpenFilePickerAsync(new()
        {
            Title = "Импортировать маршруты",
            AllowMultiple = false,
            FileTypeFilter = [JsonFiles, FilePickerFileTypes.All]
        });
        if (selected.Count == 0)
        {
            return null;
        }
        using IStorageFile file = selected[0];
        await using Stream stream = await file.OpenReadAsync();
        return await Task.Run(() => codec.ReadAsync(stream, CancellationToken.None));
    }

    public async Task<bool> SaveAsync(RouteDocument document)
    {
        using MemoryStream encoded = new();
        await Task.Run(() => codec.WriteAsync(encoded, document, CancellationToken.None));
        IStorageProvider storage = Storage();
        if (!storage.CanSave)
        {
            throw new PlanningException("Сохранение файла недоступно на этой платформе.");
        }
        using IStorageFile? file = await storage.SaveFilePickerAsync(new()
        {
            Title = "Экспортировать маршруты",
            // Android appends DefaultExtension to the suggested name unconditionally.
            SuggestedFileName = OperatingSystem.IsAndroid() ? "routes" : "routes.json",
            DefaultExtension = "json",
            FileTypeChoices = [JsonFiles],
            ShowOverwritePrompt = true
        });
        if (file is null)
        {
            return false;
        }
        await using Stream output = await file.OpenWriteAsync();
        encoded.Position = 0;
        await encoded.CopyToAsync(output);
        if (output.CanSeek)
        {
            output.SetLength(output.Position);
        }
        await output.FlushAsync();
        return true;
    }

    private static IStorageProvider Storage()
    {
        TopLevel? topLevel = Avalonia.Application.Current?.ApplicationLifetime switch
        {
            IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow,
            ISingleViewApplicationLifetime single when single.MainView is { } view => TopLevel.GetTopLevel(view),
            _ => null
        };
        return topLevel?.StorageProvider ?? throw new PlanningException("Файловый диалог недоступен.");
    }
}
