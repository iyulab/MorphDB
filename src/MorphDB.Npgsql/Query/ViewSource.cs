using MorphDB.Core.Models;

namespace MorphDB.Npgsql.Query;

/// <summary>
/// What a view reads from under one name: a table, or another view. A table's columns are called by their physical names in
/// the statement; a view answers only to the names it gives, so its columns — an <c>_id</c> among them — are the ones it
/// names. A view shows its own project's rows and none that are marked deleted already, so neither is asked of it again.
/// </summary>
internal sealed record ViewSource
{
    private ViewSource()
    {
    }

    /// <summary>Whether this is a view rather than a table.</summary>
    public required bool IsView { get; init; }

    public required string PhysicalName { get; init; }

    /// <summary>Whether a row of it may be one that is marked deleted.</summary>
    public required bool SoftDeleteEnabled { get; init; }

    public required IReadOnlyList<(string LogicalName, string PhysicalName, MorphDataType DataType)> Columns { get; init; }

    /// <summary>The columns a view over this one has when it names none.</summary>
    public required IReadOnlyList<ViewColumnSpec> DefaultColumns { get; init; }

    public static ViewSource Of(TableMetadata table) => new()
    {
        IsView = false,
        PhysicalName = table.PhysicalName,
        SoftDeleteEnabled = table.SoftDeleteEnabled,
        Columns = [.. table.Columns.Select(c => (c.LogicalName, c.PhysicalName, c.DataType))],
        DefaultColumns =
        [
            Taken(SystemColumns.Id, MorphDataType.Uuid),
            Taken(SystemColumns.CreatedAt, MorphDataType.DateTime),
            Taken(SystemColumns.UpdatedAt, MorphDataType.DateTime),
            .. table.Columns
                .Where(c => c is { IsSystemColumn: false, IsActive: true, IsDerived: false })
                .OrderBy(c => c.OrdinalPosition)
                .Select(c => Taken(c.LogicalName, c.DataType)),
        ],
    };

    public static ViewSource Of(ViewMetadata view) => new()
    {
        IsView = true,
        PhysicalName = view.PhysicalName,
        SoftDeleteEnabled = false,
        Columns = [.. view.Columns.Select(c => (c.LogicalName, c.LogicalName, c.DataType))],
        DefaultColumns = [.. view.Columns.OrderBy(c => c.OrdinalPosition).Select(c => Taken(c.LogicalName, c.DataType))],
    };

    /// <summary>The physical name of the column called <paramref name="name"/>, or <c>null</c> when there is none.</summary>
    public string? PhysicalColumn(string name)
    {
        foreach (var column in Columns)
        {
            if (column.LogicalName == name)
                return column.PhysicalName;
        }

        return null;
    }

    /// <summary>The type of the column called <paramref name="name"/>, or <c>null</c> when it is not known.</summary>
    public MorphDataType? TypeOf(string name)
    {
        foreach (var column in Columns)
        {
            if (column.LogicalName == name)
                return column.DataType;
        }

        return name switch
        {
            SystemColumns.Id => MorphDataType.Uuid,
            SystemColumns.CreatedAt or SystemColumns.UpdatedAt => MorphDataType.DateTime,
            _ => null,
        };
    }

    private static ViewColumnSpec Taken(string name, MorphDataType type) => new() { Source = name, Alias = name, DataType = type };
}
