using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Schema;
using MorphDB.Tests.Fixtures;
using static MorphDB.Tests.Integration.RowLevelSecurityHarness;

namespace MorphDB.Tests.Integration;

/// <summary>
/// What a relation's <c>onDelete</c> does for a row deleted by marking does not depend on what the caller may see, on
/// which version created the table, or on a child being written at the same moment.
/// </summary>
[Collection("PostgreSQL")]
public class SoftDeleteReferencesTests
{
    private readonly PostgresFixture _fixture;
    private readonly RowLevelSecurityHarness _rls;

    public SoftDeleteReferencesTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _rls = new RowLevelSecurityHarness(fixture);
    }

    private async Task<(TableMetadata Folders, TableMetadata Documents, Guid Folder, Guid Document)> SceneAsync(OnDeleteAction onDelete)
    {
        var folders = await _rls.CreateDocumentsAsync(Guid.NewGuid(), "sdr_folder", softDelete: true);
        var documents = await _rls.CreateDocumentsAsync(folders.ProjectId, "sdr_doc", softDelete: true);
        await _rls.Schema.CreateRelationAsync(new CreateRelationRequest
        {
            ProjectId = folders.ProjectId,
            LogicalName = $"sdr_{Guid.NewGuid():N}"[..20],
            SourceTableId = documents.TableId,
            SourceColumnId = documents.Columns.Single(c => c.LogicalName == "folder_id").ColumnId,
            TargetTableId = folders.TableId,
            TargetColumnId = folders.Columns.Single(c => c.LogicalName == SystemColumns.Id).ColumnId,
            RelationType = RelationType.OneToMany,
            OnDelete = onDelete,
        });
        var folder = await _rls.SeedAsync(folders, new Dictionary<string, object?> { ["title"] = "folder", ["owner"] = UserA });
        var document = await _rls.SeedAsync(documents, new Dictionary<string, object?> { ["title"] = "doc", ["owner"] = UserB, ["folder_id"] = folder });
        foreach (var table in new[] { folders, documents })
        {
            await _rls.CreatePolicyAsync(table, "owner = {{user_id}}", "own_rows", PolicyType.All);
        }

        return (folders, documents, folder, document);
    }

    [Fact]
    public async Task A_row_the_caller_may_not_see_still_holds_its_parent()
    {
        var s = await SceneAsync(OnDeleteAction.Restrict);

        var delete = () => As(User(s.Folders.ProjectId, UserA), () => _rls.Data.DeleteAsync(s.Folders.ProjectId, s.Folders.LogicalName, s.Folder));

        await delete.Should().ThrowAsync<RowReferencedException>();
        (await _rls.StoredAsync(s.Folders, s.Folder)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_row_the_caller_may_not_see_still_goes_with_its_parent()
    {
        var s = await SceneAsync(OnDeleteAction.Cascade);

        await As(User(s.Folders.ProjectId, UserA), () => _rls.Data.DeleteAsync(s.Folders.ProjectId, s.Folders.LogicalName, s.Folder));

        (await _rls.StoredAsync(s.Folders, s.Folder)).Should().BeNull();
        (await _rls.StoredAsync(s.Documents, s.Document)).Should().BeNull();
    }

    [Fact]
    public async Task A_table_made_by_a_version_that_did_not_follow_references_does_after_a_start()
    {
        var s = await SceneAsync(OnDeleteAction.Restrict);
        await _rls.ExecuteAsSystemAsync($"DROP TRIGGER {SoftDeleteReferences.TriggerName} ON \"{s.Folders.PhysicalName}\"");

        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);
        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);

        var delete = () => As(SecurityContext.Service(s.Folders.ProjectId), () => _rls.Data.DeleteAsync(s.Folders.ProjectId, s.Folders.LogicalName, s.Folder));
        await delete.Should().ThrowAsync<RowReferencedException>();
    }

    /// <summary>The child is written and not yet committed: the delete waits for it, and then finds it.</summary>
    [Fact]
    public async Task A_child_being_written_at_the_same_moment_holds_its_parent()
    {
        var s = await SceneAsync(OnDeleteAction.Restrict);
        var folder = await _rls.SeedAsync(s.Folders, new Dictionary<string, object?> { ["title"] = "empty", ["owner"] = UserA });
        var column = s.Documents.Columns.Single(c => c.LogicalName == "folder_id").PhysicalName;

        await using var writer = await _fixture.Connections.OpenSystemAsync(TestContext.Current.CancellationToken);
        await writer.ExecuteAsync($"SET ROLE {_fixture.Connections.BypassRole}");
        await using var writing = await writer.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await writer.ExecuteAsync(
            $"UPDATE \"{s.Documents.PhysicalName}\" SET \"{column}\" = @folder WHERE \"_id\" = @document",
            new { folder, document = s.Document },
            writing);

        var deleting = As(SecurityContext.Service(s.Folders.ProjectId), () => _rls.Data.DeleteAsync(s.Folders.ProjectId, s.Folders.LogicalName, folder));
        (await Task.WhenAny(deleting, Task.Delay(500, TestContext.Current.CancellationToken))).Should().NotBeSameAs(deleting, "it waits for the writer");
        await writing.CommitAsync(TestContext.Current.CancellationToken);

        await ((Func<Task>)(() => deleting)).Should().ThrowAsync<RowReferencedException>();
    }
}
