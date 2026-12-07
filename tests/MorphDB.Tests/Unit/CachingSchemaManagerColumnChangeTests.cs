using Microsoft.Extensions.Logging.Abstractions;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Caching;
using MorphDB.Npgsql.Repositories;

namespace MorphDB.Tests.Unit;

/// <summary>
/// A column's change is written into other tables too: the lookups and rollups that name it, and the relations at whose
/// other end they are. A cached definition of any of them is out of date with the column's own table.
/// </summary>
public class CachingSchemaManagerColumnChangeTests
{
    [Theory]
    [InlineData("update")]
    [InlineData("rename")]
    [InlineData("delete")]
    public async Task A_column_change_forgets_every_table_of_the_project(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        var project = Guid.NewGuid();
        TableMetadata Table(string name) => new() { TableId = Guid.NewGuid(), ProjectId = project, LogicalName = name, PhysicalName = "tbl_" + name };
        var (own, other) = (Table("own"), Table("other"));
        var column = new ColumnMetadata
        {
            ColumnId = Guid.NewGuid(),
            TableId = own.TableId,
            LogicalName = "a",
            PhysicalName = "col_a",
            DataType = MorphDataType.Text,
            NativeType = "text",
        };

        var inner = new Mock<ISchemaManager>();
        inner.Setup(m => m.GetTableByIdAsync(own.TableId, ct)).ReturnsAsync(own);
        inner.Setup(m => m.ListTablesAsync(project, ct)).ReturnsAsync([own, other]);
        inner.Setup(m => m.UpdateColumnAsync(It.IsAny<UpdateColumnRequest>(), ct)).ReturnsAsync(column);
        inner.Setup(m => m.RenameColumnAsync(It.IsAny<RenameColumnRequest>(), ct)).ReturnsAsync(column);
        var repository = new Mock<IMetadataRepository>();
        repository.Setup(r => r.GetColumnByIdAsync(column.ColumnId, ct)).ReturnsAsync(column);
        var cache = new Mock<ISchemaCache>();
        var manager = new CachingSchemaManagerDecorator(
            inner.Object, cache.Object, repository.Object, NullLogger<CachingSchemaManagerDecorator>.Instance);

        await (change switch
        {
            "update" => manager.UpdateColumnAsync(new UpdateColumnRequest { ColumnId = column.ColumnId, ExpectedVersion = 1 }, ct),
            "rename" => manager.RenameColumnAsync(new RenameColumnRequest { ColumnId = column.ColumnId, NewLogicalName = "b", ExpectedVersion = 1 }, ct),
            _ => manager.DeleteColumnAsync(column.ColumnId, ct),
        });

        foreach (var table in (TableMetadata[])[own, other])
        {
            cache.Verify(c => c.InvalidateTableAsync(table.TableId, ct));
            cache.Verify(c => c.InvalidateTableAsync(project, table.LogicalName, ct));
        }
    }
}
