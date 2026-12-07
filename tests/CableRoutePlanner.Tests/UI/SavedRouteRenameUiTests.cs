using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteRenameUiTests
{
    [AvaloniaTheory]
    [InlineData(360, 640, true)]
    [InlineData(1280, 850, false)]
    public async Task ListRenamePrefillsCancelsPersistsAndClearsThroughPointerInput(double width, double height, bool useTouch)
    {
        using SavedRouteDirectory directory = new();
        SavedRoute original = SavedRouteDirectory.ElevationSnapshot();
        directory.Store.Add(original);
        using MapViewModel map = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
        using SavedRoutesViewModel list = new(new NavigationHost(), map, directory.Store);
        list.Reload();
        SavedRoutesView view = new() { ViewModel = list };
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        using HeadlessTouch touch = new(window);
        try
        {
            await ClickAsync("Переименовать");
            TextBox input = view.FindControl<TextBox>("RenameRouteName")!;
            Assert.Equal(original.Name, input.Text);
            string beforeCancel = File.ReadAllText(directory.Path);
            await TypeNameAsync("Не сохранять");
            await ClickAsync("Отмена");
            Assert.False(input.IsEffectivelyVisible);
            Assert.Equal(beforeCancel, File.ReadAllText(directory.Path));
            Assert.Equal(original.Name, Assert.Single(list.Routes).Title);

            await ClickAsync("Переименовать");
            Assert.Equal(original.Name, input.Text);
            const string newName = "Кабель до Новинок";
            await TypeNameAsync(newName);
            await ClickAsync("Сохранить название");
            Assert.False(input.IsEffectivelyVisible);
            Assert.Equal(newName, Assert.Single(list.Routes).Title);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), block => block.IsEffectivelyVisible && block.Text == newName);
            SavedRoute renamed = Assert.Single(directory.Store.List());
            Assert.Equal(JsonSerializer.Serialize(original with { Name = newName }), JsonSerializer.Serialize(renamed with { NameRevision = original.NameRevision }));

            using MapViewModel restartedMap = SavedRoutesTests.CreateMap(directory, new SavedRoutesTests.RejectPlanner());
            using SavedRoutesViewModel restarted = new(new NavigationHost(), restartedMap, directory.Store);
            restarted.Reload();
            Assert.Equal(newName, Assert.Single(restarted.Routes).Title);
            Assert.True(restartedMap.OpenSavedRoute(original.Id));
            Assert.Equal(original.Points.Select(point => point.Id), restartedMap.Points.Select(point => point.Id));

            view.ViewModel = restarted;
            HeadlessTouch.Present();
            await ClickAsync("Переименовать");
            Assert.Equal(newName, input.Text);
            await TypeNameAsync("");
            await ClickAsync("Сохранить название");
            SavedRoute cleared = Assert.Single(directory.Store.List());
            Assert.Equal(JsonSerializer.Serialize(original with { Name = "" }), JsonSerializer.Serialize(cleared with { NameRevision = original.NameRevision }));
            SavedRouteRow fallback = new(original with { Name = "" });
            Assert.Equal(fallback.Title, Assert.Single(restarted.Routes).Title);
            Assert.Equal(fallback.Details, Assert.Single(restarted.Routes).Details);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), block => block.IsEffectivelyVisible && block.Text == fallback.Title);
        }
        finally
        {
            window.Close();
        }

        async Task ClickControlAsync(Control control)
        {
            Point point = await touch.TargetAsync(control);
            Assert.True(control.IsEffectivelyVisible);
            Assert.InRange(point.X, 0, width);
            Assert.InRange(point.Y, 0, height);
            if (useTouch)
            {
                touch.Send(RawPointerEventType.TouchBegin, point);
                touch.Send(RawPointerEventType.TouchEnd, point);
            }
            else
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTouch.Present();
            }
        }

        Task ClickAsync(string text) => ClickControlAsync(Assert.Single(view.GetVisualDescendants().OfType<Button>(),
            button => button.IsEffectivelyVisible && Equals(button.Content, text)));

        async Task TypeNameAsync(string name)
        {
            TextBox input = view.FindControl<TextBox>("RenameRouteName")!;
            await ClickControlAsync(input);
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            if (name.Length > 0)
            {
                window.KeyTextInput(name);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(name, input.Text);
        }
    }
}
