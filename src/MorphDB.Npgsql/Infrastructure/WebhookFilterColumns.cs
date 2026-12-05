using System.Text;
using System.Text.Json;
using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The columns a webhook <c>filter</c> names. A filter is a flat object keyed by logical column names, and a row without
/// a key it names never matches (<c>WebhookFilterMatcher</c>), so a filter left naming a column the table no longer has
/// under that name would stop its webhook from being delivered, with no error. A rename follows the column in every
/// filter of the table — a paused webhook's too — and a delete is refused while a filter names the column. A key is
/// matched exactly, as the matcher looks it up.
/// </summary>
internal static class WebhookFilterColumns
{
    /// <summary>
    /// Every filter of <paramref name="table"/> that names <paramref name="from"/>, rewritten to name it as
    /// <paramref name="to"/>: the webhook and its new filter. Read on the transaction of the rename, before anything is
    /// written, so a refusal changes nothing.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_WEBHOOK</c>: a filter that names the column already names <paramref name="to"/> as well.
    /// </exception>
    public static async Task<List<(Guid WebhookId, string Filter)>> PlanRenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string from,
        string to,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<(Guid WebhookId, string Filter)>();
        foreach (var webhook in await ReadNamingAsync(connection, transaction, table, from, cancellationToken))
        {
            using var filter = JsonDocument.Parse(webhook.Filter);
            if (filter.RootElement.TryGetProperty(to, out _))
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_WEBHOOK",
                    $"Column '{from}' of table '{table.LogicalName}' cannot be renamed to '{to}': the filter of webhook "
                    + $"'{webhook.Name}' names both. Change the webhook's filter first.");
            }

            rewritten.Add((webhook.WebhookId, Rename(filter.RootElement, from, to)));
        }

        return rewritten;
    }

    /// <summary>Writes the filters <see cref="PlanRenameAsync"/> planned, on the transaction of the rename.</summary>
    public static async Task WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<(Guid WebhookId, string Filter)> filters,
        CancellationToken cancellationToken)
    {
        foreach (var (webhookId, filter) in filters)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE morphdb._morph_webhooks SET filter = @Filter::jsonb, updated_at = NOW() WHERE webhook_id = @WebhookId",
                new { WebhookId = webhookId, Filter = filter },
                transaction,
                cancellationToken: cancellationToken));
        }
    }

    /// <summary>Refuses to delete <paramref name="column"/> while a webhook filter of its table names it.</summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_WEBHOOK</c>, naming the webhooks.</exception>
    public static async Task EnsureNoneNamesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string column,
        CancellationToken cancellationToken)
    {
        var naming = await ReadNamingAsync(connection, transaction, table, column, cancellationToken);
        if (naming.Count == 0)
            return;

        throw new SchemaException(
            "COLUMN_USED_BY_WEBHOOK",
            $"Column '{column}' of table '{table.LogicalName}' cannot be deleted: the filter of "
            + (naming.Count == 1 ? "webhook " : "webhooks ")
            + string.Join(", ", naming.Select(w => $"'{w.Name}'"))
            + " names it. Change the filter or delete the webhook first.");
    }

    private static async Task<List<(Guid WebhookId, string Name, string Filter)>> ReadNamingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string column,
        CancellationToken cancellationToken)
    {
        var webhooks = await connection.QueryAsync<(Guid WebhookId, string Name, string Filter)>(new CommandDefinition(
            """
            SELECT webhook_id, logical_name, filter::text
            FROM morphdb._morph_webhooks
            WHERE table_id = @TableId AND jsonb_typeof(filter) = 'object'
            ORDER BY logical_name
            """,
            new { table.TableId },
            transaction,
            cancellationToken: cancellationToken));

        return [.. webhooks.Where(w => Names(w.Filter, column))];
    }

    /// <summary>Whether the filter <paramref name="filter"/> (a JSON object) has the key <paramref name="column"/>.</summary>
    internal static bool Names(string filter, string column)
    {
        using var document = JsonDocument.Parse(filter);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.EnumerateObject().Any(p => p.Name == column);
    }

    /// <summary>The filter with the key <paramref name="from"/> written as <paramref name="to"/>, every value and the order kept.</summary>
    internal static string Rename(JsonElement filter, string from, string to)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in filter.EnumerateObject())
            {
                writer.WritePropertyName(property.Name == from ? to : property.Name);
                property.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
