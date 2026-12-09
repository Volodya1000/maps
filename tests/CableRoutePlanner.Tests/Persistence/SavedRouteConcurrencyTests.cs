using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SavedRouteConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteAndReinsertSameIdentityRejectsThePriorNameRevision(bool hasRevision)
    {
        using SavedRouteDirectory directory = new();
        SavedRoute original = SavedRouteDirectory.ElevationSnapshot() with
        {
            NameRevision = hasRevision ? Guid.NewGuid() : Guid.Empty,
        };
        // Seed an existing file, including the legacy empty-revision case.
        // This setup must not depend on Add's new-insertion revision policy.
        File.WriteAllText(directory.Path, JsonSerializer.Serialize(new { Version = 2, Routes = new[] { original } }));
        JsonSavedRouteStore windowA = new(directory.Path);
        JsonSavedRouteStore windowB = new(directory.Path);
        SavedRoute draft = windowA.Read(original.Id);
        Assert.Equal(original.NameRevision, draft.NameRevision);
        windowB.Delete(original.Id);
        SavedRoute replacement = draft with { Name = "Новая вставка того же ID" };
        windowB.Add(replacement);
        SavedRoute inserted = windowB.Read(original.Id);
        string before = File.ReadAllText(directory.Path);

        SavedRouteRenameResult stale = windowA.Rename(original.Id, "Старый черновик", draft.NameRevision);

        Assert.False(stale.IsSaved);
        Assert.NotEqual(Guid.Empty, inserted.NameRevision);
        Assert.NotEqual(draft.NameRevision, inserted.NameRevision);
        SavedRoute expected = replacement with { NameRevision = inserted.NameRevision };
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(inserted));
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(stale.Current));
        Assert.Equal(before, File.ReadAllText(directory.Path));
        Assert.Equal(original.Id, Assert.Single(new JsonSavedRouteStore(directory.Path).List()).Id);
        Assert.Equal(draft.NameRevision, replacement.NameRevision);
    }

    [Fact]
    public void IndependentStoresRejectStaleRevisionEvenWhenTheNameChangesBack()
    {
        using SavedRouteDirectory directory = new();
        JsonSavedRouteStore first = new(directory.Path);
        JsonSavedRouteStore second = new(directory.Path);
        SavedRoute original = SavedRouteDirectory.ElevationSnapshot();
        first.Add(original);
        SavedRoute draft = first.Read(original.Id);
        SavedRouteRenameResult changed = second.Rename(original.Id, "Другое имя", draft.NameRevision);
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
        Assert.Equal(JsonSerializer.Serialize(other), JsonSerializer.Serialize(second.Read(other.Id) with { NameRevision = other.NameRevision }));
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
