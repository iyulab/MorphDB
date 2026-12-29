using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;

namespace MorphDB.Npgsql.Query;

/// <summary>
/// What a view's definition may write before a column, and the table each name stands for: the base table by its name, a
/// joined table by its alias or, given none, by its name. A joined table that has an alias answers to its own name too
/// while nothing else in the view does, so one table can be joined twice and each time be told apart.
/// </summary>
internal sealed class ViewNames
{
    /// <summary>What the statement calls the base table; no join may take it.</summary>
    public const string BaseQualifier = "base_table";

    private readonly Dictionary<string, string> _tables = new(StringComparer.Ordinal);
    private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unaliased = new(StringComparer.Ordinal);
    private readonly HashSet<string> _shared = new(StringComparer.Ordinal);
    private string? _twice;

    private ViewNames()
    {
    }

    /// <summary>Each name and the logical name of the table it stands for.</summary>
    public IReadOnlyDictionary<string, string> Tables => _tables;

    /// <summary>The name <paramref name="join"/> is told apart by.</summary>
    public static string Of(ViewJoinSpec join) => string.IsNullOrEmpty(join.Alias) ? join.Table : join.Alias;

    /// <summary>
    /// The names of <paramref name="definition"/>. One that gives two tables the same name is read with the first of them;
    /// <see cref="Validate"/> refuses it.
    /// </summary>
    public static ViewNames Of(ViewDefinition definition)
    {
        var names = new ViewNames();
        names.Add(definition.BaseTable, definition.BaseTable);
        names._unaliased.Add(definition.BaseTable);
        foreach (var join in definition.Joins)
        {
            names.Add(Of(join), join.Table);
            (string.IsNullOrEmpty(join.Alias) ? names._unaliased : names._aliases).Add(Of(join));
        }

        foreach (var table in definition.Joins.Where(j => !string.IsNullOrEmpty(j.Alias)).GroupBy(j => j.Table, StringComparer.Ordinal))
        {
            if (names._tables.ContainsKey(table.Key))
                continue;

            if (table.Count() == 1)
                names._tables.Add(table.Key, table.Key);
            else
                names._shared.Add(table.Key);
        }

        return names;
    }

    /// <summary>Whether <paramref name="name"/> is an alias a join was given.</summary>
    public bool IsAlias(string name) => _aliases.Contains(name);

    /// <summary>Whether <paramref name="table"/> is read under its own name, as the base table or by a join with no alias.</summary>
    public bool ReadsByItsName(string table) => _unaliased.Contains(table);

    /// <summary>Whether <paramref name="reference"/> is <paramref name="column"/> written after a name of <paramref name="table"/>.</summary>
    public bool Names(string reference, string table, string column) =>
        reference.Split('.', 2) is [var name, var named] && named == column
        && _tables.TryGetValue(name, out var stands) && stands == table;

    /// <summary>Refuses a definition that gives two of its tables one name.</summary>
    public void Validate()
    {
        if (IsAlias(BaseQualifier))
            throw new ValidationException("joins", $"cannot use the alias '{BaseQualifier}'. Choose another one.");

        if (_twice is not null)
        {
            throw new ValidationException(
                "joins", $"read two tables under the name '{_twice}'. Give the join an 'alias' of its own and write it before the columns.");
        }
    }

    /// <summary>Refuses a column written after the name of a table that is joined more than once, each time under an alias.</summary>
    public void ValidateReference(string reference)
    {
        if (reference.Split('.', 2) is [var name, _] && _shared.Contains(name))
        {
            throw new ValidationException(
                "joins", $"read table '{name}' more than once, so '{reference}' does not say which. Write the join's alias before the column.");
        }
    }

    private void Add(string name, string table)
    {
        if (!_tables.TryAdd(name, table))
            _twice ??= name;
    }
}
