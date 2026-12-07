using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteConcurrencyTests
{
    [Fact]
    public void IndependentStoresRejectStaleRevisionEvenWhenTheNameChangesBack()
    {
        using SavedRouteDirectory directory = new();
        JsonSavedRouteStore first = new(directory.Path);
        JsonSavedRouteStore second = new(directory.Path);
        SavedRoute original = SavedRouteDirectory.ElevationSnapshot();
        first.Add(original);
        SavedRoute draft = first.Read(original.Id);
        SavedRouteRenameResult changed = second.Rename(original.Id, "Другое имя", original.NameRevision);
        Assert.True(changed.IsSaved);
        SavedRouteRenameResult changedBack = second.Rename(original.Id, original.Name, changed.Current.NameRevision);
        Assert.True(changedBack.IsSaved);
        Assert.NotEqual(changed.Current.NameRevision, changedBack.Current.NameRevision);
        string before = File.ReadAllText(directory.Path);

        SavedRouteRenameResult stale = first.Rename(original.Id, "Устаревший черновик", draft.NameRevision);

        Assert.False(stale.IsSaved);
        Assert.Equal(changedBack.Current.NameRevision, stale.Current.NameRevision);
        Assert.Equal(before, File.ReadAllText(directory.Path));
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(stale.Current with { NameRevision = original.NameRevision }));
        Assert.Single(first.List());
    }

    [Fact]
    public void UnrelatedAdditionAndDeletionDoNotConflictWithOrLoseARename()
    {
        using SavedRouteDirectory directory = new();
        JsonSavedRouteStore first = new(directory.Path);
        JsonSavedRouteStore second = new(directory.Path);
        SavedRoute original = SavedRouteDirectory.Snapshot();
        first.Add(original);
        SavedRoute draft = first.Read(original.Id);
        SavedRoute other = original with { Id = Guid.NewGuid() };
        second.Add(other);

        SavedRouteRenameResult result = first.Rename(original.Id, "Новое имя", draft.NameRevision);

        Assert.True(result.IsSaved);
        Assert.Equal(2, second.List().Count);
        Assert.Equal(JsonSerializer.Serialize(other), JsonSerializer.Serialize(second.Read(other.Id)));
        second.Delete(other.Id);
        SavedRoute remaining = Assert.Single(first.List());
        Assert.Equal(JsonSerializer.Serialize(original with { Name = "Новое имя", NameRevision = result.Current.NameRevision }),
            JsonSerializer.Serialize(remaining));
        string before = File.ReadAllText(directory.Path);
        second.Delete(original.Id);
        string deleted = File.ReadAllText(directory.Path);
        Assert.NotEqual(before, deleted);
        Assert.Throws<PlanningException>(() => first.Rename(original.Id, "Не восстанавливать", result.Current.NameRevision));
        Assert.Equal(deleted, File.ReadAllText(directory.Path));
        Assert.Empty(first.List());
    }
}
