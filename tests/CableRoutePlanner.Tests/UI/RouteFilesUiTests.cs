using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RouteFilesUiTests
{
    [AvaloniaTheory]
    [InlineData(360, 640)]
    [InlineData(1280, 850)]
    public async Task ImportOpenAndExportWorkThroughCompiledBindings(double width, double height)
    {
        SavedRoute snapshot = SavedRouteDirectory.ElevationSnapshot();
        DocumentFiles files = new(new([RouteDocumentEntry.FromSnapshot(snapshot, null) with { Description = "Hidden note" }]));
        PlanningSession session = new(new SavedRoutesTests.RejectPlanner(), TestData.AllowAllValidator);
        MemoryData data = new();
        using MapViewModel map = new(new NavigationHost(), session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(), routeFiles: files);
        RouteFilesView view = new() { ViewModel = map.Files };
        Window window = new() { Content = new ScrollViewer { Content = view }, Width = width, Height = height };
        window.Show();
        using HeadlessTouch touch = new(window);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Button import = view.FindControl<Button>("ImportRoutesButton")!;
            Button export = view.FindControl<Button>("BeginExportButton")!;
            Assert.True(import.IsEffectivelyVisible);
            Assert.False(view.FindControl<CheckBox>("IncludeRouteResults")!.IsEffectivelyVisible);
            Point target = await touch.TargetAsync(import);
            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);
            await HeadlessTouch.UntilAsync(() => map.Files.Entries.Count == 1, "Import did not populate the collection.");
            Dispatcher.UIThread.RunJobs();
            Assert.Single(map.Files.Entries);
            Assert.True(map.Files.IsExpanded);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == "Минск.json · 1" && block.IsEffectivelyVisible);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), block => block.IsEffectivelyVisible && block.Text == "Hidden note");
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<CheckBox>(), box => box.IsEffectivelyVisible);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text?.Contains("сетк", StringComparison.OrdinalIgnoreCase) == true);
            Button open = Assert.Single(view.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Открыть результат"));
            target = await touch.TargetAsync(open);
            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);
            await HeadlessTouch.UntilAsync(() => map.SelectedRoute is not null && export.IsEffectivelyEnabled, "Opening must enable export.");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(snapshot.SelectedAlternativeId, map.SelectedRoute!.Id);
            Assert.False(map.Files.IsExpanded);
            Assert.True(export.IsEffectivelyEnabled);
            target = await touch.TargetAsync(export);
            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);
            Button save = view.FindControl<Button>("SaveFileButton")!;
            await HeadlessTouch.UntilAsync(() => save.IsEffectivelyVisible && save.IsEffectivelyEnabled, "Expected a selected current route.");
            Assert.False(import.IsEffectivelyVisible);
            target = await touch.TargetAsync(save);
            touch.Send(RawPointerEventType.TouchBegin, target);
            touch.Send(RawPointerEventType.TouchEnd, target);
            await HeadlessTouch.UntilAsync(() => files.Exported is not null && import.IsEffectivelyVisible, "Export did not return to the route.");
            Assert.True(Assert.Single(files.Exported!.Entries).HasResult);
            Point location = import.TranslatePoint(default, window)!.Value;
            Assert.InRange(location.X + import.Bounds.Width, 0, width);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class DocumentFiles(RouteDocument document) : IRouteFileService
    {
        public RouteDocument? Exported { get; private set; }
        public Task<OpenedRouteFile?> OpenAsync() => Task.FromResult<OpenedRouteFile?>(new("Минск.json", document));
        public Task<bool> SaveAsync(RouteDocument value)
        {
            Exported = value;
            return Task.FromResult(true);
        }
    }
}
